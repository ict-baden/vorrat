// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Reports;
using Vorrat.Protocol;
using Vorrat.Tests.Computers;
using Vorrat.Upstream.Metadata;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Serving;

/// <summary>
/// Windows nennt jedes kumulative Update „installiert“, dessen Stand niedriger ist als der eigene, auch das für eine ganz andere Fassung. Der Server erkennt an den Regeln, was auf den Rechner
/// gar nicht passen kann.
/// </summary>
public sealed class OtherVersionTests
{
    private static readonly int[] Builds = [22631, 26100, 26200, 26300, 28000];

    private static Guid Cumulative(int build) => new($"b5000000-0000-4000-8000-{build:d12}");

    /// <summary>Je Fassung von Windows ein kumulatives Update, alle zum selben Produkt.</summary>
    private static IReadOnlyList<FakeUpdate> Updates()
    {
        var parts = Builds.ToDictionary(b => b, b => FakeUpdate.Software(new Guid($"c5000000-0000-4000-8000-{b:d12}"), $"Part {b}", [new FakeFile($"windows-{b}.cab", Content(1000, b))], prerequisites: [X64]).ForWindows(b, 10251));
        return
        [
            .. Standard(), .. parts.Values,
            .. Builds.Select(b => FakeUpdate.Bundle(Cumulative(b), $"Cumulative Update ({b}.10251)", "9000100", ProductA, FakeCatalog.Security, [parts[b]])),
        ];
    }

    [DbTheory]
    public async Task What_cannot_fit_is_not_installed_until_the_computer_gets_that_version(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Updates()]);
        var client = new WindowsClientSimulator(server.WindowsSide("10.0.0.1"), "PLATZ-01") { Windows = new Version(10, 0, 26200, 9000) };
        client.Installed.UnionWith([Company, ProductA, FakeCatalog.Security, X64, BundleA]);

        // Der Rechner selbst: braucht das für seine Fassung und nennt die beiden älteren „installiert“.
        Assert.Equal([Cumulative(26200)], (await client.ScanAsync()).DetectOnly);
        await client.ReportAsync();
        var id = (await server.Db.ReadAsync(r => server.Get<IComputers>().ListAsync(r))).Single().Id;
        Assert.Equal("22631 notApplicable, 26100 notApplicable, 26200 needed, 26300 notApplicable, 28000 notApplicable", await StatesAsync(server, id));
        Assert.Equal(UpdateState.Installed, (await server.StateAsync(id, BundleA))!.State); // Updates ohne solche Regel bleiben, wie gemeldet

        client.Install(Cumulative(26200));
        await client.ReportAsync([client.Event(183, Cumulative(26200))]);
        Assert.Equal("22631 notApplicable, 26100 notApplicable, 26200 installed, 26300 notApplicable, 28000 notApplicable", await StatesAsync(server, id));

        // Zählungen, Berichte und Listen sagen dasselbe.
        var ids = Builds.Select(Cumulative).ToList();
        var counts = (await server.Db.ReadAsync(r => server.Get<IComputers>().CountsAsync(r, ids))).ToDictionary(c => c.UpdateId, c => c.Counts);
        Assert.Equal([0, 0, 1, 0, 0], ids.Select(u => counts[u].Installed));
        Assert.Equal([1, 1, 0, 1, 1], ids.Select(u => counts[u].NotApplicable));
        var own = (await server.Db.ReadAsync(r => server.Get<IComputers>().ComputerCountsAsync(r, ids.ToDictionary(u => u, _ => server.Time.GetUtcNow()))))[id].States;
        Assert.Equal((1, 4, 0), (own.Installed, own.NotApplicable, own.Unknown));

        // Neue Fassung von Windows: Mit der nächsten vollständigen Meldung wird alles neu beurteilt.
        client.Windows = new Version(10, 0, 26300, 9000);
        Assert.Equal([Cumulative(26300)], (await client.ScanAsync()).DetectOnly);
        await client.ReportAsync();
        Assert.Equal("22631 notApplicable, 26100 notApplicable, 26200 notApplicable, 26300 needed, 28000 notApplicable", await StatesAsync(server, id));
        var detail = await server.Get<ComputerService>().GetAsync(server.System, id, "de");
        Assert.Equal((26300, "10.0.26300.9000"), (detail.OsBuild, detail.WindowsVersion));
    }

    [DbTheory]
    public async Task Without_the_exact_version_the_registration_counts_and_not_the_servicing_branch(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Updates()]);
        var client = new WindowsClientSimulator(server.WindowsSide("10.0.0.1"), "PLATZ-01") { Windows = new Version(10, 0, 26300, 10251), TellsVersion = false }; // nennt nur LCUVer=10.0.26100.10251
        client.Installed.UnionWith([Company, ProductA, FakeCatalog.Security, X64]);
        await client.ScanAsync();
        await client.ReportAsync();
        var id = (await server.Db.ReadAsync(r => server.Get<IComputers>().ListAsync(r))).Single().Id;
        Assert.Equal("22631 notApplicable, 26100 notApplicable, 26200 notApplicable, 26300 installed, 28000 notApplicable", await StatesAsync(server, id));
    }

    [DbTheory]
    public async Task Approved_for_all_versions_only_the_fitting_one_counts(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Updates()]);
        await server.Get<ApprovalService>().ApproveAsync(server.System, new ApprovalInput { UpdateIds = [.. Builds.Select(Cumulative)], GroupIds = [ComputerGroup.TestId] });
        var (one, two) = (await AddAsync(server, "PC-01", 26200), await AddAsync(server, "PC-02", 26300));
        var offered = Builds.Select(Cumulative).ToList();
        await server.ReportAsync(one, offered, installed: [Cumulative(22631), Cumulative(26100), Cumulative(26200)]);
        await server.ReportAsync(two, offered, installed: [Cumulative(22631), Cumulative(26100), Cumulative(26200)], needed: [Cumulative(26300)]);

        var evidence = await server.Get<ReportService>().UpdatesAsync(server.System, ComputerGroup.TestId, "en");
        Assert.Equal(["26200 1/0/1", "26300 0/1/1"], evidence.Where(u => u.Installed + u.Open > 0).Select(u => $"{Builds.Single(b => Cumulative(b) == u.Id)} {u.Installed}/{u.Open}/{u.NotApplicable}").Order());
    }

    [DbTheory]
    public async Task Single_events_and_unknown_versions(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Updates()]);
        var offered = Builds.Select(Cumulative).ToList();
        var computers = server.Get<IComputers>();
        var id = await AddAsync(server, "PC-01", 26300);
        await server.ReportAsync(id, offered, needed: [Cumulative(26100)]); // was er selbst zu brauchen meint, bleibt stehen
        Assert.Equal(UpdateState.Needed, (await server.StateAsync(id, Cumulative(26100)))!.State);
        await computers.ReportAsync(id, server.Time.GetUtcNow(), [ComputerData.Event(183, server.Time.GetUtcNow(), Cumulative(26100)), ComputerData.Event(183, server.Time.GetUtcNow(), Cumulative(26300))], offered);
        Assert.Equal((UpdateState.NotApplicable, UpdateState.Installed), ((await server.StateAsync(id, Cumulative(26100)))!.State, (await server.StateAsync(id, Cumulative(26300)))!.State));

        // Unbekannte oder ganz andere Fassung: Es gilt die Meldung.
        foreach (var (name, version) in new[] { ("PC-02", (Version?)null), ("PC-03", new Version(6, 3, 9600, 1)) })
        {
            var other = await server.AddComputerAsync(name);
            await computers.SeenAsync(other, null, new WindowsVersions(version, new Version(10, 0, 26100, 1)));
            await server.ReportAsync(other, offered, installed: [Cumulative(26100)]);
            Assert.Equal(UpdateState.Installed, (await server.StateAsync(other, Cumulative(26100)))!.State);
        }
    }

    [Fact]
    public async Task A_bundle_fits_where_one_of_its_parts_fits()
    {
        await using var server = await VorratFixture.StartAsync();
        FakeUpdate Part(int number, int? build)
        {
            var part = FakeUpdate.Software(new Guid($"c6000000-0000-4000-8000-{number:d12}"), $"Part {number}", [new FakeFile($"part{number}.cab", Content(100, number))], prerequisites: [X64]);
            return build is { } b ? part.ForWindows(b, 1) : part;
        }
        FakeUpdate Bundle(int number, Guid classification, params FakeUpdate[] parts) => FakeUpdate.Bundle(new Guid($"b6000000-0000-4000-8000-{number:d12}"), $"Bundle {number}", "1", ProductA, classification, parts);
        var (a, b, open, missing) = (Part(1, 26100), Part(2, 26200), Part(3, null), Part(4, 26300));
        FakeUpdate[] bundles = [Bundle(1, FakeCatalog.Security, a, b), Bundle(2, FakeCatalog.Security, a, open), Bundle(3, FakeCatalog.Security, a, missing), Bundle(4, KnownClassifications.Upgrades, a)];
        await server.AddUpdatesAsync([.. Standard(), FakeUpdate.Category(KnownClassifications.Upgrades, "UpdateClassification", "Upgrades"), a, b, open, .. bundles]);

        var graph = await server.Get<ICatalog>().GraphAsync();
        // Neue Fassungen von Windows sind ausgenommen: Nach der Installation passt der Rechner nie mehr zu ihrer Regel.
        Assert.Equal(["26100,26200", null, null, null], bundles.Select(u => graph.Find(u.Identity)!.Builds?.ToString()));
        Assert.Equal((true, false, true), (graph.Find(bundles[0].Identity)!.CanApplyTo(26200), graph.Find(bundles[0].Identity)!.CanApplyTo(26300), graph.Find(bundles[1].Identity)!.CanApplyTo(26300)));
        await server.RestartAsync();
        Assert.Equal("26100,26200", (await server.Get<ICatalog>().GraphAsync()).Find(bundles[0].Identity)!.Builds?.ToString());
    }

    private static async Task<string> AddAsync(VorratFixture server, string name, int build)
    {
        var id = await server.AddComputerAsync(name, ComputerGroup.TestId);
        await server.Get<IComputers>().SeenAsync(id, null, new WindowsVersions(new Version(10, 0, build, 9000), new Version(10, 0, 26100, 9000)));
        return id;
    }

    private static async Task<string> StatesAsync(VorratFixture server, string computerId)
    {
        var states = new List<string>();
        foreach (var build in Builds) states.Add($"{build} {EnumText.Of((await server.StateAsync(computerId, Cumulative(build)))?.State ?? UpdateState.Unknown)}");
        return string.Join(", ", states);
    }
}
