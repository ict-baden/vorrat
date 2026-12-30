// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Serving;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Serving;

/// <summary>Was ein Windows-Rechner bei der Suche bekommt und was sich ändert, wenn sich Freigaben ändern.</summary>
public sealed class ScanTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [DbTheory]
    public async Task A_first_scan_brings_what_is_needed_in_stages_and_the_update_can_be_installed(DatabaseKind kind)
    {
        await using var server = await ServingServer.StartAsync(kind: kind);
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var client = server.Computer();
        var scan = await client.ScanAsync();

        Assert.Equal([BundleA], scan.Install);
        Assert.Empty(scan.DetectOnly);
        // Vier Stufen: Hersteller, Klassifikationen und Regel; Produkte; Teil; Bündel. Vom anderen Produkt kommt nur die Kategorie.
        Assert.Equal(4, scan.SoftwareRounds);
        Assert.Equal(["GetConfig", "GetAuthorizationCookie", "GetCookie", "RegisterComputer", .. Enumerable.Repeat("SyncUpdates", 5), "GetExtendedUpdateInfo"], client.Calls);
        Assert.Equal((DeploymentAction.Install, DeploymentAction.Bundle, DeploymentAction.Evaluate, DeploymentAction.Evaluate), (client.Find(BundleA)!.Action, client.Find(ChildA)!.Action, client.Find(X64)!.Action, client.Find(ProductA)!.Action));
        Assert.Null(client.Find(BundleB));
        Assert.Null(client.Find(ChildB)); // Seine Regel trifft zu, sein Bündel aber nicht.

        Assert.Equal("2026-01 Cumulative Update for Example OS 1 (KB9000001) (deutsch)", client.Find(BundleA)!.Title);
        Assert.All(client.FileUrls.Values, url => Assert.StartsWith("http://updates.example/Content/", url));
        Assert.Equal(1, await client.DownloadAsync(BundleA));
        client.Install(BundleA);
        await client.ReportAsync([client.Event(183, BundleA)]);
        var report = Assert.Single(server.Computers.Reports);
        Assert.Equal(await server.IdOfAsync(client), report.ComputerId);
        Assert.Contains(BundleA, report.Offered);
        Assert.Equal(UpdateState.Installed, ComputerReport.From(report.Events).Updates.Single(u => u.UpdateId == BundleA).State);
    }

    [Fact]
    public async Task A_second_scan_brings_nothing_new()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var client = server.Computer();
        await client.ScanAsync();
        client.Calls.Clear();
        var again = await client.ScanAsync();
        Assert.Equal([BundleA], again.Install);
        Assert.Equal((0, 0, 0), (again.NewRevisions.Count, again.ChangedRevisions.Count, again.ForgottenRevisions.Count));
        Assert.Equal(["SyncUpdates", "SyncUpdates"], client.Calls);

        // Auch nach einem Neustart: Der Stand im Cookie ist nicht mehr bekannt, der neue Plan ergibt aber denselben.
        await server.RestartAsync();
        client = client.MoveTo(server.Server.WindowsSide("10.0.0.1"));
        await client.ReportAsync();
        Assert.Equal([BundleA, BundleB], Assert.Single(server.Computers.Reports).Offered.Order());
        again = await client.ScanAsync();
        Assert.Equal((0, 0, 0), (again.NewRevisions.Count, again.ChangedRevisions.Count, again.ForgottenRevisions.Count));
        Assert.DoesNotContain(client.Calls, c => c.Contains('!'));
    }

    [Fact]
    public async Task Approving_changing_the_deadline_and_withdrawing_arrive()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly);
        var undecided = client.Find(BundleA)!;

        var deadline = new DateTimeOffset(2027, 2, 1, 18, 0, 0, TimeSpan.Zero);
        server.Server.Time.Advance(TimeSpan.FromHours(1));
        await server.DecideAsync(BundleA, DecisionReason.Approved, deadline);
        var scan = await client.ScanAsync();
        Assert.Equal([BundleA], scan.Install);
        Assert.Equal([undecided.RevisionId], scan.ChangedRevisions); // nur das Geänderte
        var approved = client.Find(BundleA)!;
        Assert.Equal(deadline, approved.Deadline);
        Assert.NotEqual(undecided.DeploymentId, approved.DeploymentId);

        server.Server.Time.Advance(TimeSpan.FromHours(23));
        await server.DecideAsync(BundleA, DecisionReason.Approved, deadline.AddDays(1));
        scan = await client.ScanAsync();
        Assert.Equal([approved.RevisionId], scan.ChangedRevisions);
        Assert.Equal((deadline.AddDays(1), approved.DeploymentId, server.Now.ToString("yyyy-MM-dd")), (client.Find(BundleA)!.Deadline, client.Find(BundleA)!.DeploymentId, client.Find(BundleA)!.LastChange));

        await server.DecideAsync(BundleA, DecisionReason.Undecided);
        scan = await client.ScanAsync();
        Assert.Empty(scan.Install);
        Assert.Equal([BundleA], scan.DetectOnly);
        Assert.Null(client.Find(BundleA)!.Deadline);
    }

    [Fact]
    public async Task A_declined_update_disappears_with_everything_only_it_needed()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var client = server.Computer();
        await client.ScanAsync();
        await server.DeclineAsync(BundleA);
        var scan = await client.ScanAsync();
        Assert.Empty(scan.Install.Concat(scan.DetectOnly));
        Assert.All(new[] { BundleA, ChildA, ProductA, FakeCatalog.Security }, id => Assert.Null(client.Find(id)));
        Assert.NotNull(client.Find(ProductB)); // braucht das andere Bündel noch
    }

    [Fact]
    public async Task A_newer_update_replaces_the_old_one_unless_that_is_approved()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        await client.ScanAsync();
        var newer = Guid.NewGuid();
        var child = FakeUpdate.Software(Guid.NewGuid(), "Child", [new FakeFile("windows-kb9000003-x64.cab", Content(1000, 3))], prerequisites: [X64]);
        await server.AddAsync([child, FakeUpdate.Bundle(newer, "2026-02 Cumulative Update", "9000003", ProductA, FakeCatalog.Security, [child], supersedes: [BundleA])]);
        var scan = await client.ScanAsync();
        Assert.Equal([newer], scan.DetectOnly);
        Assert.Null(client.Find(BundleA));

        await server.DecideAsync(BundleA, DecisionReason.Approved);
        scan = await client.ScanAsync();
        Assert.Equal([BundleA], scan.Install); // Freigegeben ist das alte; das neue bleibt „nur feststellen“.
        Assert.Equal([newer], scan.DetectOnly);
    }

    [Fact]
    public async Task A_new_revision_takes_the_place_of_the_old_one()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var client = server.Computer();
        await client.ScanAsync();
        var (bundle, rule) = (client.Find(BundleA)!, client.Find(X64)!);
        await server.AddAsync([Standard().Single(u => u.Identity.UpdateId == BundleA).Revised(201), Standard().Single(u => u.Identity.UpdateId == X64).Revised(101)]);
        var scan = await client.ScanAsync();
        Assert.Equal([BundleA], scan.Install);
        Assert.Equal((201, 101), (client.Find(BundleA)!.Identity.RevisionNumber, client.Find(X64)!.Identity.RevisionNumber));
        Assert.Equal(new[] { bundle.RevisionId, rule.RevisionId }.Order(), scan.ForgottenRevisions.Order());
        Assert.Equal(2, scan.NewRevisions.Count);
    }

    [Fact]
    public async Task A_computer_in_another_group_gets_its_approvals_even_if_they_are_old()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved, group: "linie-1");
        server.Server.Time.Advance(TimeSpan.FromHours(2));
        var client = server.Computer();
        Assert.Empty((await client.ScanAsync()).Install);
        server.Moved[await server.IdOfAsync(client)] = "linie-1";
        Assert.Equal([BundleA], (await client.ScanAsync()).Install); // die Freigabe ist älter als der letzte Abgleich
        server.Moved.Clear();
        Assert.Empty((await client.ScanAsync()).Install);
    }

    [Fact]
    public async Task Nothing_is_installed_while_the_window_is_closed_or_files_are_missing()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        await server.DecideAsync(BundleA, DecisionReason.Approved, ready: false);
        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly);
        await server.FinishFilesAsync();
        Assert.Equal([BundleA], (await client.ScanAsync()).Install);

        // Das Fenster schließt, ohne dass jemand etwas ändert: kein Stand steigt, nur die Zeit vergeht.
        server.Approvals.ValidUntil = server.Now.AddMinutes(30);
        await server.BumpAsync(ApprovalTopics.Stamp);
        Assert.Equal([BundleA], (await client.ScanAsync()).Install);
        server.Approvals.Set(ServingServer.Group, BundleA, DecisionReason.WaitingForWindow, server.Now.AddMinutes(30));
        Assert.Equal([BundleA], (await client.ScanAsync()).Install);
        server.Server.Time.Advance(TimeSpan.FromMinutes(31));
        var closed = await client.ScanAsync();
        Assert.Empty(closed.Install);
        Assert.Equal([BundleA], closed.DetectOnly);
    }

    [Fact]
    public async Task Updates_of_products_no_longer_synchronised_are_left_out_unless_approved()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer(installed: [Company, ProductA, ProductB, FakeCatalog.Security, Updates, X64]);
        Task Select(params Guid[] ids) => server.Server.Db.WriteAsync(async tx =>
        {
            await server.Server.Get<IStamps>().BumpAsync(tx, Vorrat.Core.Sync.SyncTopics.SelectionStamp);
            await tx.ExecuteAsync("DELETE FROM sync_selection");
            foreach (var id in ids) await tx.ExecuteAsync("INSERT INTO sync_selection (category_id, kind, added_at) VALUES (@id, @kind, 0)", new { id = UpdateIds.Text(id), kind = id == FakeCatalog.Security || id == Updates ? "classification" : "product" });
        });
        await Select(ProductA, FakeCatalog.Security, Updates);
        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly);
        await Select(Company, FakeCatalog.Security, Updates); // der Hersteller umfasst seine Produkte
        Assert.Equal([BundleA, BundleB], (await client.ScanAsync()).DetectOnly);
        await Select(Company, FakeCatalog.Security);
        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly);
        await server.DecideAsync(BundleB, DecisionReason.Approved);
        Assert.Equal([BundleB], (await client.ScanAsync()).Install);
    }

    [Fact]
    public async Task Answers_are_limited_in_number_and_size_and_the_scan_still_ends()
    {
        var (updates, bundles) = Many(60);
        await using var server = await ServingServer.StartAsync(updates);
        await server.Server.ChangeAsync<ServingSettings>(s => s with { MaxRevisions = 10 });
        var client = server.Computer();
        var scan = await client.ScanAsync();
        Assert.Equal(bundles.Order(), scan.DetectOnly);
        Assert.Equal(2 + 6 + 6, scan.SoftwareRounds); // Wurzeln, Produkt, je sechs Antworten für Teile und Bündel

        await server.Server.ChangeAsync<ServingSettings>(s => s with { MaxRevisions = 200, MaxAnswerMegabytes = 1 });
        var large = Enumerable.Range(0, 3).Select(i => FakeUpdate.Software(Guid.NewGuid(), "Large", [new FakeFile($"large{i}.cab", Content(100, 5000 + i))], prerequisites: [X64])).Select(u => u with { Xml = u.Xml.Replace("</upd:Update>", $"<upd:ApplicabilityRules><upd:IsInstalled><upd:Text Value=\"{new string('x', 700_000)}\" /></upd:IsInstalled></upd:ApplicabilityRules></upd:Update>", StringComparison.Ordinal) }).ToList();
        await server.AddAsync([.. large, FakeUpdate.Bundle(Guid.NewGuid(), "Large", "9100000", ProductA, FakeCatalog.Security, large)]);
        scan = await client.ScanAsync();
        Assert.Equal(4, scan.NewRevisions.Count);
        Assert.Equal(4, scan.SoftwareRounds); // Teile einzeln, dann das Bündel
    }

    [Fact]
    public async Task Withdrawn_parts_of_a_valid_bundle_are_served()
    {
        await using var server = await ServingServer.StartAsync([.. Standard().Select(u => u.Identity.UpdateId == ChildA ? u.Expired() : u)]);
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var client = server.Computer();
        Assert.Equal([BundleA], (await client.ScanAsync()).Install);
        await client.DownloadAsync(BundleA);
    }

    /// <summary>Je Update geht nur eine Revision hinaus. Nennen zwei Bündel verschiedene, bekommt das freigegebene genau sein Teil, und das andere weicht, statt stumm als „passt nicht“ zu gelten.</summary>
    [Fact]
    public async Task An_approved_bundle_gets_exactly_the_part_it_names()
    {
        Guid part = new("c0000000-0000-4000-8000-000000000071"), older = new("c0000000-0000-4000-8000-000000000072"), newer = new("c0000000-0000-4000-8000-000000000073");
        FakeUpdate Part(int revision) => FakeUpdate.Software(part, "Part", [new FakeFile($"p{revision}.cab", Content(100, (byte)revision))], revision, [X64]);
        var categories = Standard().Where(u => u.IsCategory).ToList();
        await using var server = await ServingServer.StartAsync([.. categories, Part(200), Part(201), FakeUpdate.Bundle(older, "Older", "1", ProductA, FakeCatalog.Security, [Part(200)]), FakeUpdate.Bundle(newer, "Newer", "2", ProductA, FakeCatalog.Security, [Part(201)])]);
        await server.DecideAsync(older, DecisionReason.Approved);
        var plan = await PlanAsync();
        Assert.Equal((DeploymentAction.Install, 200), (Action(plan, older), plan.Revisions.Single(r => r.Node.UpdateId == part).Node.Identity.Revision));
        Assert.Equal([older], plan.Offered); // vom anderen erfährt der Rechner nichts, also schließt auch niemand etwas aus seinem Schweigen
        Assert.Equal([older], (await server.Computer().ScanAsync()).Install);

        // Beide freigegeben: Das neuere gewinnt, und das alte bleibt sichtbar offen.
        await server.DecideAsync(newer, DecisionReason.Approved);
        plan = await PlanAsync();
        Assert.Equal(201, plan.Revisions.Single(r => r.Node.UpdateId == part).Node.Identity.Revision);
        Assert.Equal([newer], plan.Offered);

        Task<ServingPlan> PlanAsync() => server.Server.Get<IServingPlan>().PlanAsync(ServingServer.Group);
        static DeploymentAction Action(ServingPlan plan, Guid id) => plan.Revisions.Single(r => r.Node.UpdateId == id).Action;
    }

    [Fact]
    public async Task A_scan_can_be_limited_to_a_product()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer(installed: [Company, ProductA, ProductB, FakeCatalog.Security, Updates, X64]);
        client.Categories = [ProductB, Guid.NewGuid()];
        var scan = await client.ScanAsync();
        Assert.Equal([BundleB], scan.DetectOnly);
        Assert.Contains("StartCategoryScan", client.Calls);

        client.Categories = [];
        Assert.Equal([BundleA, BundleB], (await client.ScanAsync()).DetectOnly);
        // Was außerhalb der Kategorien liegt, bleibt beim Rechner, und seine Änderung geht nicht verloren.
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        client.Categories = [ProductB];
        scan = await client.ScanAsync();
        Assert.Empty(scan.ForgottenRevisions.Concat(scan.ChangedRevisions));
        client.Categories = [];
        Assert.Equal([BundleA], (await client.ScanAsync()).Install);
    }

    [Fact]
    public async Task Two_hundred_computers_at_once()
    {
        var (updates, bundles) = Many(300);
        await using var server = await ServingServer.StartAsync(updates);
        var approved = bundles.Take(20).ToList();
        foreach (var id in approved) await server.DecideAsync(id, DecisionReason.Approved);
        var before = server.Plans;
        var clients = Enumerable.Range(0, 200).Select(i => server.Computer($"PLATZ-{i:000}", $"10.1.{i / 200}.{i % 200 + 1}")).ToList();
        async Task<(TimeSpan Total, List<TimeSpan> Each, ScanResult[] Results)> ScanAllAsync()
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var each = new System.Collections.Concurrent.ConcurrentBag<TimeSpan>();
            var results = await Task.WhenAll(clients.Select(c => Task.Run(async () =>
            {
                var own = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = await c.ScanAsync();
                each.Add(System.Diagnostics.Stopwatch.GetElapsedTime(own));
                return result;
            })));
            return (System.Diagnostics.Stopwatch.GetElapsedTime(start), [.. each.Order()], results);
        }
        var first = await ScanAllAsync();
        Assert.All(first.Results, r => Assert.Equal((20, 280), (r.Install.Count, r.DetectOnly.Count)));
        Assert.Equal(1, server.Plans - before); // einer rechnet für alle
        var second = await ScanAllAsync();
        Assert.All(second.Results, r => Assert.Empty(r.NewRevisions.Concat(r.ChangedRevisions)));
        await Task.WhenAll(clients.Select(c => Task.Run(() => c.ReportAsync())));
        Assert.Equal(200, server.Computers.Reports.Count);
        output.WriteLine($"200 Rechner, {updates.Count} Revisionen im Katalog. Erste Suche: {first.Total.TotalSeconds:F1} s insgesamt, je Rechner Mitte {first.Each[100].TotalSeconds:F1} s, längste {first.Each[^1].TotalSeconds:F1} s, {first.Results[0].SoftwareRounds} Antworten; zweite: {second.Total.TotalSeconds:F2} s, Mitte {second.Each[100].TotalMilliseconds:F0} ms.");
    }

    /// <summary>Ein Katalog mit vielen Bündeln für das erste Produkt.</summary>
    private static (IReadOnlyList<FakeUpdate> Updates, IReadOnlyList<Guid> Bundles) Many(int count)
    {
        var children = Enumerable.Range(0, count).Select(i => FakeUpdate.Software(Guid.NewGuid(), $"Child {i}", [new FakeFile($"kb91{i:00000}.cab", Content(200, 100 + i))], prerequisites: [X64])).ToList();
        var bundles = children.Select((c, i) => FakeUpdate.Bundle(Guid.NewGuid(), $"Update {i}", $"91{i:00000}", ProductA, FakeCatalog.Security, [c])).ToList();
        return ([.. Standard().Where(u => u.IsCategory), .. children, .. bundles], [.. bundles.Select(b => b.Identity.UpdateId)]);
    }
}
