// SPDX-License-Identifier: MIT
using Vorrat.Upstream.Metadata;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Upstream.Tests;

public class UpstreamClientTests
{
    private static readonly UpstreamFilter Everything = new([FakeCatalog.ProductA, FakeCatalog.ProductB], [FakeCatalog.Security, FakeCatalog.Updates]);

    [Fact]
    public async Task VollstaendigerAbgleich()
    {
        await using var server = await FakeUpstream.StartAsync();
        using var client = Client(server);

        Assert.Equal(new UpstreamServerInfo(true, 5, "1.20"), await client.GetServerInfoAsync());
        var categories = await client.GetCategoryRevisionsAsync();
        Assert.Equal((6, true), (categories.Revisions.Count, categories.IsComplete));
        var updates = await client.GetUpdateRevisionsAsync(Everything);
        Assert.Equal(4, updates.Revisions.Count);

        var progress = new List<UpstreamProgress>();
        var loaded = await LoadAsync(client, categories.Revisions.Concat(updates.Revisions), new Recorder(progress));

        Assert.Equal(categories.Revisions.Concat(updates.Revisions), loaded.Select(u => u.Identity));
        Assert.Equal(Enumerable.Range(1, 10), progress.Select(p => p.Done));
        Assert.True(progress[^1].ReceivedBytes > 1000);
        foreach (var update in loaded)
        {
            var original = FakeCatalog.Standard().Single(u => u.Identity == update.Identity);
            Assert.Equal(original.XmlBytes, update.Xml.ToArray()); // unverändert
            Assert.Equal(original.Files.Select(f => new UpstreamFileUrl(f.Sha1, server.UrlOf(f))), update.Files);
            Assert.Equal(update.Identity, UpdateMetadataParser.Parse(update.Xml).Identity);
        }
        Assert.All(server.Requests.Where(r => r.Operation == "GetUpdateData"), r => Assert.True(r.Body.Split("<UpdateIdentity>").Length - 1 <= 5));
        Assert.Equal(1, server.Requests.Count(r => r.Operation == "GetCookie"));
    }

    [Theory]
    [InlineData(FakeCompression.Stored)]
    [InlineData(FakeCompression.MsZip)]
    [InlineData(null)]
    public async Task AndereVerpackungen(FakeCompression? compression)
    {
        await using var server = await FakeUpstream.StartAsync();
        server.Compression = compression;
        using var client = Client(server);
        var expected = FakeCatalog.Standard()[8];
        Assert.Equal(expected.XmlBytes, Assert.Single(await LoadAsync(client, [expected.Identity])).Xml.ToArray());
    }

    [Fact]
    public async Task SendetNurDieKennungDerInstallation()
    {
        await using var server = await FakeUpstream.StartAsync();
        var account = Guid.NewGuid();
        using var client = new UpstreamClient(Options(server) with { AccountId = account });
        await client.GetCategoryRevisionsAsync();

        var login = server.Requests.Single(r => r.Operation == "GetAuthorizationCookie").Body;
        Assert.Equal(3, login.Split(account.ToString()).Length); // Name und Kennung sind dieselbe Zufallszahl
        Assert.All(server.Requests, r =>
        {
            Assert.DoesNotContain(Environment.MachineName, r.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain($">{Environment.UserName}<", r.Body, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task FilterWirktUndTeileDesBuendelsKommenMit()
    {
        await using var server = await FakeUpstream.StartAsync();
        using var client = Client(server);

        var list = await client.GetUpdateRevisionsAsync(new UpstreamFilter([FakeCatalog.ProductA], [FakeCatalog.Security, FakeCatalog.Updates]));
        Assert.Equal([FakeCatalog.ChildA, FakeCatalog.BundleA], list.Revisions.Select(r => r.UpdateId));
        Assert.Empty((await client.GetUpdateRevisionsAsync(new UpstreamFilter([FakeCatalog.ProductA], [FakeCatalog.Updates]))).Revisions);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetUpdateRevisionsAsync(new UpstreamFilter([FakeCatalog.ProductA], [])));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetUpdateRevisionsAsync(new UpstreamFilter([], [FakeCatalog.Updates])));
    }

    [Fact]
    public async Task AnkerLiefertNurNeues()
    {
        await using var server = await FakeUpstream.StartAsync();
        using var client = Client(server);
        var onlyA = new UpstreamFilter([FakeCatalog.ProductA], [FakeCatalog.Security, FakeCatalog.Updates]);
        var first = await client.GetUpdateRevisionsAsync(onlyA);
        var categories = await client.GetCategoryRevisionsAsync();

        var unchanged = await client.GetUpdateRevisionsAsync(onlyA, first.Anchor);
        Assert.Equal((0, false), (unchanged.Revisions.Count, unchanged.IsComplete));

        var child = FakeUpdate.Software(FakeCatalog.ChildA, "Child A2", [], revision: 201);
        server.Publish(child, FakeUpdate.Bundle(FakeCatalog.BundleA, "Neu", "9000001", FakeCatalog.ProductA, FakeCatalog.Security, [child], revision: 201), FakeUpdate.Detectoid(Guid.NewGuid(), "arm64"));
        Assert.Equal([201, 201], (await client.GetUpdateRevisionsAsync(onlyA, first.Anchor)).Revisions.Select(r => r.Revision));
        Assert.Single((await client.GetCategoryRevisionsAsync(categories.Anchor)).Revisions);

        // Ein neu gewähltes Produkt kommt ganz, das alte nur mit Änderungen.
        var both = Everything with { AddedSinceAnchor = [FakeCatalog.ProductB] };
        Assert.Equal([FakeCatalog.ChildB, FakeCatalog.BundleB, FakeCatalog.ChildA, FakeCatalog.BundleA], (await client.GetUpdateRevisionsAsync(both, first.Anchor)).Revisions.Select(r => r.UpdateId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UngueltigerAnkerBeginntVonVorn(bool forgotten)
    {
        await using var server = await FakeUpstream.StartAsync();
        using var client = Client(server);
        var anchor = (await client.GetCategoryRevisionsAsync()).Anchor;
        if (forgotten) server.ForgetAnchors();
        else anchor = "Unfug";

        var list = await client.GetCategoryRevisionsAsync(anchor);
        Assert.Equal((6, true), (list.Revisions.Count, list.IsComplete));
    }

    [Fact]
    public async Task AbgelaufeneCookiesWerdenErneuert()
    {
        await using var server = await FakeUpstream.StartAsync();
        server.MaxUpdatesPerRequest = 1;
        using var client = Client(server);
        await client.GetServerInfoAsync();
        server.ExpireCookies();

        Assert.Equal(10, (await LoadAsync(client, FakeCatalog.Standard().Select(u => u.Identity))).Count(u => u.Failure == UpstreamUpdateFailure.None));
        Assert.Equal(2, server.Requests.Count(r => r.Operation == "GetCookie")); // trotz paralleler Anfragen nur einmal
    }

    [Fact]
    public async Task FalscheUhrFuehrtNichtZurAnmeldeschleife()
    {
        await using var server = await FakeUpstream.StartAsync();
        server.CookieLifetime = TimeSpan.FromDays(-3);
        using var client = Client(server);
        await client.GetCategoryRevisionsAsync();
        await client.GetCategoryRevisionsAsync();
        Assert.Equal(1, server.Requests.Count(r => r.Operation == "GetCookie"));
    }

    [Fact]
    public async Task DauerhaftAbgelehnteAnmeldungEndet()
    {
        await using var server = await FakeUpstream.StartAsync();
        server.Fail("GetRevisionIdList", FakeFault.Soap("InvalidCookie"), 20);
        using var client = Client(server);
        Assert.Equal(UpstreamError.Unauthorized, (await Assert.ThrowsAsync<UpstreamException>(() => client.GetCategoryRevisionsAsync())).Error);
        Assert.Equal(3, server.Requests.Count(r => r.Operation == "GetCookie"));
    }

    public static TheoryData<string, FakeFault> Passing() => new()
    {
        { "GetAuthConfig", FakeFault.Http(503) },
        { "GetAuthorizationCookie", FakeFault.Http(429) },
        { "GetCookie", FakeFault.Webpage },
        { "GetConfigData", FakeFault.Abort() },
        { "GetRevisionIdList", FakeFault.Soap("ServerBusy") },
        { "GetRevisionIdList", FakeFault.Soap("InternalServerError") },
        { "GetRevisionIdList", FakeFault.Webpage },
    };

    [Theory]
    [MemberData(nameof(Passing))]
    public async Task VoruebergehendeFehlerWerdenWiederholt(string operation, FakeFault fault)
    {
        await using var server = await FakeUpstream.StartAsync();
        server.Fail(operation, fault, 2);
        using var client = Client(server);
        Assert.Equal(6, (await client.GetCategoryRevisionsAsync()).Revisions.Count);
        Assert.Equal(3, server.Requests.Count(r => r.Operation == operation));
    }

    [Fact]
    public async Task BleibendeFehlerBehaltenIhreArt()
    {
        await using var server = await FakeUpstream.StartAsync();
        using var client = Client(server);
        server.Fail("GetRevisionIdList", FakeFault.Http(503), 3);
        Assert.Equal(UpstreamError.ServerBusy, await ErrorAsync());
        server.Fail("GetRevisionIdList", FakeFault.Webpage, 3);
        Assert.Equal(UpstreamError.InvalidResponse, await ErrorAsync());
        server.Fail("GetRevisionIdList", FakeFault.Http(403));
        Assert.Equal(UpstreamError.Rejected, await ErrorAsync());
        server.Fail("GetRevisionIdList", FakeFault.Http(302));
        Assert.Equal(UpstreamError.Rejected, await ErrorAsync());
        server.Fail("GetRevisionIdList", FakeFault.Soap("IncompatibleProtocolVersion"));
        Assert.Equal(UpstreamError.IncompatibleProtocol, await ErrorAsync());

        async Task<UpstreamError> ErrorAsync() => (await Assert.ThrowsAsync<UpstreamException>(() => client.GetCategoryRevisionsAsync())).Error;
    }

    [Fact]
    public async Task SchweigenderServerUndEndloseAntwort()
    {
        await using var server = await FakeUpstream.StartAsync();
        server.Fail("GetAuthConfig", FakeFault.Hang);
        server.Fail("GetAuthConfig", FakeFault.Endless);
        using var client = new UpstreamClient(Options(server) with { RequestTimeout = TimeSpan.FromMilliseconds(500), MaxResponseBytes = 100_000, MaxAttempts = 1 });

        Assert.Equal(UpstreamError.Unreachable, (await Assert.ThrowsAsync<UpstreamException>(() => client.GetServerInfoAsync())).Error);
        Assert.Equal(UpstreamError.InvalidResponse, (await Assert.ThrowsAsync<UpstreamException>(() => client.GetServerInfoAsync())).Error);
        Assert.True(client.ReceivedBytes <= 100_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnbekannteRevisionenVerderbenDasPaketNicht(bool named)
    {
        await using var server = await FakeUpstream.StartAsync();
        server.NamesMissingRevisions = named;
        server.MaxUpdatesPerRequest = 100;
        using var client = Client(server);
        var unknown = new UpdateIdentity(Guid.NewGuid(), 1);
        var wanted = FakeCatalog.Standard().Select(u => u.Identity).ToList();
        wanted.Insert(3, unknown);

        var loaded = await LoadAsync(client, wanted);

        Assert.Equal(wanted, loaded.Select(u => u.Identity));
        Assert.Equal(unknown, Assert.Single(loaded, u => u.Failure != UpstreamUpdateFailure.None).Identity);
        Assert.Equal(UpstreamUpdateFailure.NotDelivered, loaded[3].Failure);
        if (named) Assert.Equal(2, server.Requests.Count(r => r.Operation == "GetUpdateData"));
    }

    [Fact]
    public async Task AusgelasseneUpdatesWerdenNachverlangt()
    {
        await using var server = await FakeUpstream.StartAsync();
        server.DeliverAtMost = 2;
        using var client = Client(server);
        var loaded = await LoadAsync(client, FakeCatalog.Standard().Select(u => u.Identity));
        Assert.Equal(10, loaded.Count(u => u.Failure == UpstreamUpdateFailure.None));
    }

    [Fact]
    public async Task AusfallBeimLadenBeendetDieAufzaehlung()
    {
        await using var server = await FakeUpstream.StartAsync(Enumerable.Range(0, 40).Select(i => FakeUpdate.Detectoid(new Guid(i + 1, 0, 0, new byte[8]), $"{i}")));
        server.MaxUpdatesPerRequest = 100;
        server.Fail("GetUpdateData", FakeFault.Soap("InternalServerError"), 1000);
        using var client = Client(server);
        var all = (await client.GetCategoryRevisionsAsync()).Revisions;
        Assert.Equal("InternalServerError", (await Assert.ThrowsAsync<UpstreamException>(() => LoadAsync(client, all))).ServerCode);
        Assert.InRange(server.Requests.Count(r => r.Operation == "GetUpdateData"), 2, 40); // kein Dauerfeuer
    }

    [Fact]
    public async Task ZuGrossesUpdateIstNurSelbstBetroffen()
    {
        await using var server = await FakeUpstream.StartAsync();
        var big = FakeUpdate.Detectoid(Guid.NewGuid(), new string('x', 50_000));
        server.Publish(big);
        using var client = new UpstreamClient(Options(server) with { MaxXmlBytes = 50_000 });
        var loaded = await LoadAsync(client, [FakeCatalog.Standard()[0].Identity, big.Identity]);
        Assert.Equal([UpstreamUpdateFailure.None, UpstreamUpdateFailure.Unreadable], loaded.Select(u => u.Failure));
        Assert.True(loaded[1].Xml.IsEmpty);
    }

    [Fact]
    public async Task AbbruchUndVorzeitigesEnde()
    {
        await using var server = await FakeUpstream.StartAsync();
        server.MaxUpdatesPerRequest = 1;
        using var client = Client(server);
        var all = FakeCatalog.Standard().Select(u => u.Identity).ToList();
        await foreach (var _ in client.GetUpdatesAsync(all)) break; // räumt laufende Anfragen weg

        server.Fail("GetUpdateData", FakeFault.Hang, 20);
        using var stop = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LoadAsync(client, all, ct: stop.Token));
    }

    [Fact]
    public async Task FremdeAdresseFuerDieAnmeldungWirdNichtBefolgt()
    {
        await using var server = await FakeUpstream.StartAsync();
        foreach (var url in (string[])["http://127.0.0.1:1/DssAuth.asmx", "//example.invalid/DssAuth.asmx", "https://example.invalid/"])
        {
            server.AuthServiceUrl = url;
            using var client = Client(server);
            Assert.Equal(UpstreamError.InvalidResponse, (await Assert.ThrowsAsync<UpstreamException>(() => client.GetServerInfoAsync())).Error);
        }
        Assert.DoesNotContain(server.Requests, r => r.Operation == "GetAuthorizationCookie");
    }

    [Theory]
    [InlineData("http://sws.update.microsoft.com")]
    [InlineData("ftp://127.0.0.1")]
    [InlineData("https://benutzer:kennwort@127.0.0.1")]
    public void UnsichereAdressenWerdenAbgelehnt(string address) =>
        Assert.Throws<ArgumentException>(() => new UpstreamClient(new UpstreamOptions { AccountId = Guid.NewGuid(), BaseAddress = new Uri(address) }));

    private static UpstreamOptions Options(FakeUpstream server) => new() { AccountId = Guid.NewGuid(), BaseAddress = server.Address, RetryDelay = TimeSpan.FromMilliseconds(1), MaxRetryDelay = TimeSpan.FromMilliseconds(5), MaxAttempts = 3 };

    private static UpstreamClient Client(FakeUpstream server) => new(Options(server));

    private static async Task<List<UpstreamUpdate>> LoadAsync(UpstreamClient client, IEnumerable<UpdateIdentity> ids, IProgress<UpstreamProgress>? progress = null, CancellationToken ct = default)
    {
        var result = new List<UpstreamUpdate>();
        await foreach (var update in client.GetUpdatesAsync(ids, progress, ct)) result.Add(update);
        return result;
    }

    private sealed class Recorder(List<UpstreamProgress> list) : IProgress<UpstreamProgress>
    {
        public void Report(UpstreamProgress value) => list.Add(value);
    }
}
