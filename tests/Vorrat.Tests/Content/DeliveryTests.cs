// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Hosting;
using Vorrat.Tests.Sync;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.UpdateFiles;

/// <summary>Update-Dateien am Windows-Zugang: was herausgeht, an wen, und in welchen Teilen.</summary>
public sealed class DeliveryTests
{
    private static readonly FakeFile FileA = Standard().Single(u => u.Identity.UpdateId == ChildA).Files[0], FileB = Standard().Single(u => u.Identity.UpdateId == ChildB).Files[0];
    private static readonly string Address = ContentAddress.PathOf(FileA.Sha1, FileA.Name);

    private static async Task<UpstreamServer> StartAsync(params Guid[] approved)
    {
        var test = await UpstreamServer.StartAsync();
        await test.SelectAsync();
        await test.SyncAsync();
        await test.ApproveAsync(approved);
        foreach (var id in approved) await test.WaitAsync(id, ContentState.Ready);
        return test;
    }

    [Fact]
    public async Task Only_ready_files_of_approved_updates_go_out()
    {
        await using var test = await StartAsync(BundleA);
        using var windows = test.Server.WindowsSide();
        Assert.Equal(FileA.Content, await windows.GetByteArrayAsync(Address));
        Assert.Equal(FileA.Content, await windows.GetByteArrayAsync(Address.ToLowerInvariant())); // Windows ändert die Schreibweise mitunter
        Assert.Equal(HttpStatusCode.NotFound, (await windows.GetAsync(ContentAddress.PathOf(FileB.Sha1, FileB.Name))).StatusCode);
        foreach (var path in new[] { "/Content/", "/Content/00/" + Address.Split('/')[^1], $"/Content/{FileA.Sha1[^2..]}/{FileA.Sha256}", $"/Content/{FileA.Sha256[..2]}/{FileA.Sha256[2..4]}/{FileA.Sha256}", "/Content/%2e%2e/vorrat.db", "/Content/..%2f..%2fvorrat.db/x", "/Content/vorrat-inhalt.txt" })
            Assert.Equal(HttpStatusCode.NotFound, (await windows.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await windows.PostAsync(Address, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await test.Server.Anonymous().GetAsync("~" + Address)).Status); // nicht über die Verwaltung

        await test.ApproveAsync(BundleB);
        Assert.Equal(HttpStatusCode.NotFound, (await windows.GetAsync(Address)).StatusCode); // sofort, obwohl die Datei noch liegt
        Assert.True(File.Exists(test.PathOf(FileA)));
        await test.ApproveAsync(BundleA);
        File.Delete(test.PathOf(FileA));
        Assert.Equal(HttpStatusCode.NotFound, (await windows.GetAsync(Address)).StatusCode);
    }

    [Theory]
    [InlineData("bytes=0-0", 0, 0)]
    [InlineData("bytes=100-199", 100, 199)]
    [InlineData("bytes=199990-", 199_990, 199_999)]
    [InlineData("bytes=199990-500000", 199_990, 199_999)]
    [InlineData("bytes=-10", 199_990, 199_999)]
    [InlineData("bytes=-999999", 0, 199_999)]
    [InlineData("bytes=300000-, 5-9", 5, 9)] // was es nicht gibt, fällt weg
    public async Task A_single_range_is_answered_exactly(string range, int from, int to)
    {
        await using var test = await StartAsync(BundleA);
        using var windows = test.Server.WindowsSide();
        using var answer = await SendAsync(windows, HttpMethod.Get, ("Range", range));
        Assert.Equal(HttpStatusCode.PartialContent, answer.StatusCode);
        Assert.Equal($"bytes {from}-{to}/200000", answer.Content.Headers.ContentRange!.ToString());
        Assert.Equal(FileA.Content[from..(to + 1)], await answer.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Headers_conditions_and_impossible_ranges()
    {
        await using var test = await StartAsync(BundleA);
        using var windows = test.Server.WindowsSide();
        using var head = await SendAsync(windows, HttpMethod.Head, ("Range", "bytes=0-9"));
        Assert.Equal((HttpStatusCode.OK, 200_000L, "bytes"), (head.StatusCode, head.Content.Headers.ContentLength, head.Headers.AcceptRanges.Single()));
        var (tag, modified) = (head.Headers.ETag!.ToString(), head.Content.Headers.LastModified!.Value);
        Assert.False(head.Headers.ETag.IsWeak);

        async Task Expect(HttpStatusCode status, int length, params (string, string)[] headers)
        {
            using var answer = await SendAsync(windows, HttpMethod.Get, headers);
            Assert.Equal((status, length), (answer.StatusCode, (await answer.Content.ReadAsByteArrayAsync()).Length));
        }

        await Expect(HttpStatusCode.RequestedRangeNotSatisfiable, 0, ("Range", "bytes=200000-"));
        await Expect(HttpStatusCode.RequestedRangeNotSatisfiable, 0, ("Range", "bytes=0-,0-,0-,0-")); // überlappend: zusammen mehr als die Datei
        await Expect(HttpStatusCode.OK, 200_000, ("Range", "bytes=9-5"));
        await Expect(HttpStatusCode.OK, 200_000, ("Range", "zeilen=1-5"));
        await Expect(HttpStatusCode.PartialContent, 10, ("Range", "bytes=0-9"), ("If-Range", tag));
        await Expect(HttpStatusCode.PartialContent, 10, ("Range", "bytes=0-9"), ("If-Range", modified.ToString("R")));
        await Expect(HttpStatusCode.OK, 200_000, ("Range", "bytes=0-9"), ("If-Range", "\"anders\"")); // eine andere Datei: von vorn
        await Expect(HttpStatusCode.PartialContent, 10, ("Range", "bytes=0-9"), ("If-Unmodified-Since", modified.ToString("R"))); // so fragt BITS
        await Expect(HttpStatusCode.PreconditionFailed, 0, ("If-Unmodified-Since", modified.AddSeconds(-1).ToString("R")));
        await Expect(HttpStatusCode.PreconditionFailed, 0, ("If-Match", "\"anders\""));
        await Expect(HttpStatusCode.NotModified, 0, ("If-None-Match", tag));
        await Expect(HttpStatusCode.NotModified, 0, ("If-Modified-Since", modified.ToString("R")));
    }

    /// <summary>Über das Netz mit dem echten Webserver: Nur dort zeigt sich, ob Länge und Rahmen der Antwort stimmen.</summary>
    [Fact]
    public async Task Several_ranges_arrive_in_order_with_an_exact_length()
    {
        using var folder = new TempFolder();
        var options = new VorratOptions { DataFolder = folder.Path, Urls = ["http://127.0.0.1:0"], ClientUrls = ["http://127.0.0.1:0"], PasswordIterations = 1000, Log = new LogOptions { File = false, Level = "error" } };
        var usage = new FakeUsage { Wanted = [BundleA] };
        await using var app = ServerHost.Build(options, b =>
        {
            b.Services.AddSingleton(new Core.Sync.UpstreamEndpoints { Service = new Uri("http://127.0.0.1:1"), ContentHosts = [] });
            b.Services.AddSingleton<IContentUsage>(usage);
            b.Services.AddSingleton(new DiskSpace(_ => 500L << 30)); // Baurechner haben oft weniger frei als die verlangte Reserve
        });
        await app.StartAsync();
        await app.Services.GetRequiredService<SetupService>().CompleteAsync(new SetupInput { Code = app.Services.GetRequiredService<ServerStart>().SetupCode, InstanceName = "Test", Language = "de", TimeZone = "Europe/Berlin", Admin = new SetupAdmin { UserName = "admin", DisplayName = "Anna Admin", Password = VorratFixture.Password } }, new ClientInfo("127.0.0.1", null));
        var writer = app.Services.GetRequiredService<Core.Catalog.ICatalogWriter>();
        await writer.ImportAsync(Actor.System(), Standard().AsSources());
        await writer.PublishAsync(Actor.System());
        await app.Services.GetRequiredService<IContentFiles>().AddAsync(new ContentDescription(FileA.Sha256, FileA.Sha1, FileA.Content.Length, FileA.Name), new MemoryStream(FileA.Content));
        using var http = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Services.GetRequiredService<Listeners>().Addresses(client: true))) };

        (int From, int To)[] wanted = [(150_000, 199_999), (0, 0), (1_000, 99_999)];
        using var answer = await SendAsync(http, HttpMethod.Get, ("Range", "bytes=" + string.Join(", ", wanted.Select(w => $"{w.From}-{w.To}"))));
        var body = await answer.Content.ReadAsByteArrayAsync();
        Assert.Equal((HttpStatusCode.PartialContent, (long)body.Length), (answer.StatusCode, answer.Content.Headers.ContentLength));
        Assert.Null(answer.Headers.TransferEncodingChunked);
        var type = answer.Content.Headers.ContentType!;
        Assert.Equal("multipart/byteranges", type.MediaType);
        var at = 0;
        foreach (var (from, to) in wanted)
        {
            Take($"\r\n--{type.Parameters.Single().Value}\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes {from}-{to}/200000\r\n\r\n");
            Assert.True(body.AsSpan(at, to - from + 1).SequenceEqual(FileA.Content.AsSpan(from, to - from + 1)));
            at += to - from + 1;
        }
        Take($"\r\n--{type.Parameters.Single().Value}--\r\n");
        Assert.Equal(body.Length, at);

        // Viele zugleich auf derselben Verbindung und auf neuen
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => http.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { Range = new RangeHeaderValue(i * 1000, (i * 1000) + 70_000) } })));
        for (var i = 0; i < results.Length; i++) Assert.True((await results[i].Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(FileA.Content.AsSpan(i * 1000, 70_001)));
        await app.StopAsync();

        void Take(string text)
        {
            Assert.Equal(text, Encoding.ASCII.GetString(body, at, Math.Min(text.Length, body.Length - at)));
            at += text.Length;
        }
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, Address);
        foreach (var (name, value) in headers) Assert.True(request.Headers.TryAddWithoutValidation(name, value));
        return client.SendAsync(request);
    }
}
