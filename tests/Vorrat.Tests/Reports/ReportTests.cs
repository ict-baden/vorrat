// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Reports;
using Vorrat.Core.Security;
using Vorrat.Tests.Approvals;
using static Vorrat.Tests.Computers.ComputerData;

namespace Vorrat.Tests.Reports;

/// <summary>Der eine Maßstab für „aktuell“, Verlauf und Nachweis.</summary>
public sealed class ReportTests
{
    private const string Group = ComputerGroup.TestId;
    private static readonly Guid[] All = [Update(1), Update(2), Update(3)];

    [DbTheory]
    public async Task A_computer_is_up_to_date_when_every_approved_update_it_needs_is_installed(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var pc = await scene.AddComputersAsync(Group, 8);
        await scene.ApproveAsync([1, 2], Group);
        await Report(0, installed: [Update(1), Update(2)]);
        await Report(1, installed: [Update(1)]); // 2 passt nicht
        await Report(2, installed: [Update(1), Update(2)], needed: [Update(3)]); // 3 ist nicht freigegeben
        await Report(3, installed: [Update(1)], needed: [Update(2)]);
        await Report(4, installed: [Update(1)], pending: [Update(2)]);
        await Report(5, needed: [Update(1)], failed: [Update(2)]);
        await scene.Server.ReportAsync(pc[6], [Update(1)], installed: [Update(1)]); // 2 hat er nicht geprüft, obwohl es schon freigegeben war
        var expected = new[] { Standing.Current, Standing.Current, Standing.Current, Standing.Behind, Standing.Behind, Standing.Failed, Standing.Behind, Standing.Silent };
        Assert.Equal(expected, await StandingsAsync());
        Assert.Equal(new GroupStanding(Group, 3, 3, 1, 1) { Approved = 2, Undecided = 1 }, Assert.Single(await scene.Server.Get<IStandings>().GroupsAsync()));

        // Eine weitere Freigabe macht aus Aktuellen Rückständige, eine Ablehnung nimmt sie wieder aus der Rechnung.
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.ApproveAsync([3], Group);
        Assert.Equal(Standing.Behind, (await StandingsAsync())[2]);
        Assert.Equal(Standing.Current, (await StandingsAsync())[0]);
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(2), Update(3)] });
        Assert.Equal([Standing.Current, Standing.Current, Standing.Current, Standing.Current, Standing.Current, Standing.Behind, Standing.Current, Standing.Silent], await StandingsAsync());

        // Von einem später erschienenen Update weiß noch kein Rechner etwas. Drei Tage lang ist das kein Rückstand.
        await scene.Server.AddUpdatesAsync([.. Updates(4, 1)]);
        await scene.ApproveAsync([4], Group);
        scene.Server.Time.Advance(TimeSpan.FromDays(2.9));
        Assert.Equal(Standing.Current, (await StandingsAsync())[0]);
        scene.Server.Time.Advance(TimeSpan.FromDays(0.2));
        Assert.Equal(Standing.Behind, (await StandingsAsync())[0]);

        scene.Server.Time.Advance(TimeSpan.FromDays(12));
        Assert.All(await StandingsAsync(), s => Assert.Equal(Standing.Silent, s));

        Task Report(int n, Guid[]? needed = null, Guid[]? installed = null, Guid[]? pending = null, Guid[]? failed = null) => scene.Server.ReportAsync(pc[n], All, needed, installed, pending, failed);
        async Task<Standing[]> StandingsAsync()
        {
            var found = await scene.Server.Db.ReadAsync(r => scene.Server.Get<IStandings>().ComputersAsync(r, Group));
            return [.. pc.Select(id => found[id])];
        }
    }

    /// <summary>„Aktuell“ misst nur an Freigegebenem. Eine Gruppe, an die niemand gedacht hat, darf deshalb nicht wie eine gepflegte aussehen.</summary>
    [DbTheory]
    public async Task A_forgotten_group_does_not_look_up_to_date(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var reports = scene.Server.Get<ReportService>();
        var pc = (await scene.AddComputersAsync(ComputerGroup.ProductionId, 1))[0];
        await scene.Server.ReportAsync(pc, All, needed: All);
        var status = await reports.StatusAsync(scene.Server.System);
        Assert.Equal((null, 1, 1, 1), (status.Total.Percent, status.Total.Current, status.Total.Undecided, status.Total.NothingApproved)); // frisch eingerichtet
        await scene.ApproveAsync([1, 2, 3], ComputerGroup.ProductionId);
        Assert.Equal((0, 1, 0, 0), (await reports.StatusAsync(scene.Server.System)).Total is var t ? (t.Percent, t.Behind, t.Undecided, t.NothingApproved) : default);

        var line = await scene.Server.Get<ComputerGroupService>().CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Linie 5", Wave = new Optional<Wave?>(Wave.Production, true) });
        await scene.Server.Get<ComputerService>().AssignAsync(scene.Server.System, [pc], line.Id);
        await scene.Server.ReportAsync((await scene.AddComputersAsync(ComputerGroup.ProductionId, 1))[0], All, installed: All);
        status = await reports.StatusAsync(scene.Server.System);
        var group = status.Groups.Single(g => g.Group.Id == line.Id);
        Assert.Equal((0, null, 1), (group.Approved, group.Counts.Percent, group.Counts.Undecided));
        Assert.Equal((50, 1), (status.Total.Percent, status.Total.NothingApproved));
        await scene.Server.RunAsync("reports.standings");
        scene.Server.Time.Advance(TimeSpan.FromDays(1));
        var yesterday = (await reports.TrendAsync(scene.Server.System, 2))[0].Total;
        Assert.Equal((50, 1, 1), (yesterday.Percent, yesterday.Undecided, yesterday.NothingApproved));

        // Das Angebot dazu: die Freigaben einer anderen Gruppe übernehmen.
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        await scene.Approvals.ApproveAsync(scene.Server.System, new ApprovalInput { UpdateIds = [Update(1)], GroupIds = [line.Id], Action = ApprovalAction.DetectOnly });
        await scene.Approvals.ApproveAsync(scene.Server.System, new ApprovalInput { UpdateIds = [Update(3)], GroupIds = [ComputerGroup.ProductionId], Deadline = scene.Now.AddHours(2) });
        Assert.Equal(2, (int)(await approver.PostAsync("/approvals/copy", new { fromGroupId = ComputerGroup.ProductionId, toGroupId = line.Id }).Ok()).Json["changed"]!);
        Assert.Equal((DecisionReason.DetectOnly, DecisionReason.Approved, null), (await scene.ReasonAsync(1, line.Id), await scene.ReasonAsync(2, line.Id), (await scene.DecisionAsync(3, line.Id))!.Deadline)); // zwei Stunden wären ein Überfall
        Assert.Equal(1, (await reports.StatusAsync(scene.Server.System)).Groups.Single(g => g.Group.Id == line.Id).Counts.Behind);
        await approver.PostAsync("/approvals/copy", new { fromGroupId = line.Id, toGroupId = line.Id }).Fails(CommonErrors.Invalid);
        await (await scene.Server.SignInWithAsync(Permissions.ComputersManage)).PostAsync("/approvals/copy", new { fromGroupId = ComputerGroup.ProductionId, toGroupId = line.Id }).Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Counting_per_computer_agrees_with_the_single_states(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 12);
        var random = new Random(7);
        string[] pc = [.. await scene.AddComputersAsync(Group, 6), .. await scene.AddComputersAsync(ComputerGroup.PilotId, 6)];
        for (var round = 0; round < 40; round++)
        {
            Guid[] offered = [.. Enumerable.Range(1, 12).Where(_ => random.Next(4) > 0).Select(Update)];
            var lists = offered.ToLookup(_ => random.Next(7));
            await scene.Server.ReportAsync(pc[random.Next(10)], offered, [.. lists[0]], [.. lists[1]], [.. lists[2]], [.. lists[3]], [.. lists[4]]);
        }
        Guid[] asked = [.. Enumerable.Range(2, 8).Select(Update)];
        await scene.Server.Db.SnapshotAsync(async r =>
        {
            var computers = scene.Server.Get<IComputers>();
            foreach (var group in new[] { Group, ComputerGroup.PilotId, null })
            {
                var states = new Dictionary<string, List<ComputerUpdateState>>();
                await foreach (var state in computers.StatesAsync(r, asked, group)) (states.TryGetValue(state.ComputerId, out var list) ? list : states[state.ComputerId] = []).Add(state);
                var counts = await computers.ComputerCountsAsync(r, asked.ToDictionary(u => u, _ => scene.Now), group);
                Assert.Equal(group is null ? 12 : 6, counts.Count);
                foreach (var (id, count) in counts)
                {
                    var own = states.GetValueOrDefault(id) ?? [];
                    var expected = Vorrat.Protocol.UpdateStateCounts.Of([.. own.Select(s => s.State), .. Enumerable.Repeat(Vorrat.Protocol.UpdateState.Unknown, asked.Length - own.Count)]);
                    Assert.Equal(expected, count.States);
                }
            }
            return true;
        });
    }

    [DbTheory]
    public async Task Every_day_leaves_one_line_per_group_even_after_the_group_is_gone(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var groups = scene.Server.Get<ComputerGroupService>();
        var line = await groups.CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Linie 1" });
        var pc = (await scene.AddComputersAsync(line.Id, 1))[0];
        await scene.ApproveAsync([1], line.Id);
        await scene.Server.RunAsync("reports.standings");
        await scene.Server.ReportAsync(pc, All, installed: [Update(1)]);
        await scene.Server.RunAsync("reports.standings"); // derselbe Tag: der spätere Stand gilt
        scene.Server.Time.Advance(TimeSpan.FromHours(11)); // 23 Uhr UTC ist in Berlin schon der nächste Tag
        await scene.Server.ReportAsync(pc, All, failed: [Update(1)]);
        await scene.Server.RunAsync("reports.standings");
        scene.Server.Time.Advance(TimeSpan.FromDays(2)); // dazwischen war der Server aus
        await groups.DeleteAsync(scene.Server.System, line.Id, null, line.Version);

        var viewer = await scene.Server.SignInWithAsync(Permissions.ComputersView);
        var days = (await viewer.GetAsync("/reports/trend").Ok()).Json["items"]!.AsArray();
        Assert.Equal(["2026-05-13", "2026-05-14", "2026-05-16"], days.Select(d => (string)d!["day"]!));
        Assert.Equal([100, 0, null], days.Select(d => (int?)d!["total"]!["percent"])); // zuletzt ohne eine einzige Freigabe: nichts zu messen
        Assert.Equal(("Linie 1", 1), ((string)days[1]!["groups"]![0]!["name"]!, (int)days[1]!["groups"]![0]!["counts"]!["failed"]!));
        Assert.Equal("Unassigned", (string)days[2]!["groups"]![0]!["name"]!);
        Assert.Single((await viewer.GetAsync("/reports/trend?days=1").Ok()).Json["items"]!.AsArray());
        await viewer.GetAsync("/reports/trend?days=0").Fails(CommonErrors.BadRequest);
        scene.Server.Time.Advance(TimeSpan.FromDays(ReportDays.Keep));
        await scene.Server.RunAsync("reports.standings");
        Assert.Equal(1L, await scene.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM report_standings")));
    }

    [DbTheory]
    public async Task The_evidence_tells_who_decided_what_became_of_it_and_why_something_is_open(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 4);
        var pc = await scene.AddComputersAsync(Group, 4);
        await scene.Server.ReportAsync(pc[0], All, installed: [Update(1)]); // brachte er schon mit
        await scene.Server.CreateUserAsync("ute", Permissions.UpdatesApprove, Permissions.UpdatesDecline, Permissions.ComputersManage, Permissions.ReportsView);
        var approver = await scene.Server.SignInAsync("ute");
        await approver.PostAsync("/approvals", new { updateIds = new[] { Update(1), Update(2), Update(3) }, groupIds = new[] { Group }, comment = "Geprüft am Prüfstand" }).Ok();
        scene.Server.Time.Advance(TimeSpan.FromMinutes(10));
        await approver.PostAsync("/approvals/decline", new { updateIds = new[] { Update(3) } }).Ok();
        scene.Server.Time.Advance(TimeSpan.FromDays(1));
        approver = await scene.Server.SignInAsync("ute");
        await scene.Server.ReportAsync(pc[0], All, installed: [Update(1), Update(2)]);
        await scene.Server.ReportAsync(pc[1], All, installed: [Update(1)], failed: [Update(2)]);
        await scene.Server.Get<IComputers>().ReportAsync(pc[1], scene.Now, [Event(182, scene.Now, Update(2), unchecked((int)0x80070070))], []);
        await scene.Server.ReportAsync(pc[2], [Update(1)]); // 2 nie geprüft
        await approver.PutAsync("/reports/reasons", new { computerId = pc[1], updateId = Update(2), text = "=Platte wird getauscht" }).Ok();
        await approver.PutAsync("/reports/reasons", new { computerId = pc[3], text = "Außer Betrieb" }).Ok();
        scene.Server.Time.Advance(TimeSpan.FromDays(30));
        approver = await scene.Server.SignInAsync("ute");
        await approver.PostAsync("/approvals", new { updateIds = new[] { Update(4) }, groupIds = new[] { Group } }).Ok(); // nach dem Zeitraum
        foreach (var id in pc[..3]) await scene.Server.Get<IComputers>().SeenAsync(id, null, null);

        var query = $"group={Group}&from=2026-05-01&to=2026-05-31&language=de";
        var report = (await approver.GetAsync($"/reports/evidence?{query}").Ok()).Json;
        Assert.Equal(["install", "install", "install", "declined"], report["decisions"]!.AsArray().Select(d => (string)d!["action"]!));
        Assert.Equal("Geprüft am Prüfstand", (string)report["decisions"]![0]!["comment"]!);
        Assert.Equal("Name ute", (string)report["decisions"]![0]!["actor"]!["name"]!);
        Assert.Equal([(Update(1), 1, 1), (Update(2), 1, 1)], report["updates"]!.AsArray().Select(u => ((Guid)u!["status"]!["id"]!, (int)u["status"]!["installed"]! - (Update(1) == (Guid)u["status"]!["id"]! ? 1 : 0), (int)u["installedInPeriod"]!)));
        Assert.Equal(["silent", "failed", "behind", "behind"], [(string)Computer(3)["standing"]!, (string)Computer(1)["standing"]!, (string)Computer(2)["standing"]!, (string)Computer(0)["standing"]!]); // 4 ist inzwischen auch freigegeben, und 0 hat sich seit Wochen nicht vollständig gemeldet
        var open = report["open"]!.AsArray();
        Assert.Equal((3, 3), (open.Count, (int)report["openTotal"]!));
        var failed = open.Single(o => (string)o!["state"]! == "failed")!;
        Assert.Equal(("0x80070070", "=Platte wird getauscht"), ((string)failed["error"]!["code"]!, (string)failed["reason"]!["text"]!));
        var silent = open.Single(o => o!["update"] is null)!;
        Assert.Equal((pc[3], "Außer Betrieb"), ((string)silent["computer"]!["id"]!, (string)silent["reason"]!["text"]!));
        Assert.Equal(pc[2], (string)open.Single(o => o!["update"] is not null && (string)o["state"]! == "unknown")!["computer"]!["id"]!);

        var csv = (await approver.GetAsync($"/reports/evidence/export?{query}").Ok()).Text.TrimEnd().Split("\r\n");
        Assert.Equal(1 + 2 + 2 + 1 + 1, csv.Length);
        Assert.StartsWith("Test;PC-2-0;", csv[1]);
        Assert.Contains(csv, l => l.Contains("KB9100002;") && l.Contains("Gescheitert") && l.Contains("0x80070070") && l.EndsWith(";'=Platte wird getauscht", StringComparison.Ordinal));
        var book = await approver.GetAsync($"/reports/evidence/export?{query}&format=xlsx").Ok();
        using (var zip = new ZipArchive(new MemoryStream(book.Bytes))) Assert.NotNull(zip.GetEntry("xl/worksheets/sheet1.xml"));
        Assert.Equal(2L, await scene.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'report.exported'")));
        foreach (var list in new[] { "updates", "computers" }) Assert.True((await approver.GetAsync($"/reports/{list}/export?group={Group}&language=en").Ok()).Text.Split("\r\n").Length > 3);

        await approver.GetAsync($"/reports/evidence?group={Group}&from=2026-05-02&to=2026-05-01").Fails(CommonErrors.Invalid);
        await approver.GetAsync($"/reports/evidence?group={Group}&from=2024-05-02&to=2026-05-01").Fails(CommonErrors.Invalid);
        await approver.GetAsync("/reports/evidence?group=nichts&from=2026-05-01&to=2026-05-01").Fails(CommonErrors.NotFound);
        await approver.PutAsync("/reports/reasons", new { computerId = pc[1], updateId = Update(2), text = "" }).Ok();
        Assert.Equal(1L, await scene.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM report_reasons")));
        await approver.PutAsync("/reports/reasons", new { computerId = "nichts", text = "x" }).Fails(CommonErrors.NotFound);

        System.Text.Json.Nodes.JsonNode Computer(int n) => report["computers"]!.AsArray().Single(c => (string)c!["id"]! == pc[n])!;
    }

    [DbTheory]
    public async Task The_status_names_what_needs_attention(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var pc = await scene.AddComputersAsync(Group, 2);
        await scene.Server.AddComputerAsync("NEU-1");
        await scene.Server.ReportAsync(pc[0], All, needed: [Update(1), Update(2)]);
        await scene.Server.ReportAsync(pc[1], All, needed: [Update(2)]);
        await scene.ApproveAsync([1], Group);
        var admin = await scene.Server.SignInAsync();
        var status = (await admin.GetAsync("/reports/status").Ok()).Json;
        Assert.Equal((1, 0, 1), ((int)status["attention"]!["updatesToDecide"]!, (int)status["attention"]!["rolloutsPaused"]!, (int)status["attention"]!["computersUnassigned"]!));
        Assert.Equal((3, 1, 1, 0, 1, 33), ((int)status["total"]!["computers"]!, (int)status["total"]!["current"]!, (int)status["total"]!["behind"]!, (int)status["total"]!["failed"]!, (int)status["total"]!["silent"]!, (int)status["total"]!["percent"]!));
        Assert.Equal(["test", "pilot", "production", null], status["groups"]!.AsArray().Select(g => (string?)g!["wave"]));
        Assert.Equal((1, 0), ((int)status["groups"]![0]!["approved"]!, (int)status["groups"]![1]!["approved"]!));
        Assert.Contains("vorrat_computers{standing=\"behind\"} 1", (await admin.GetAsync("~/metrics").Ok()).Text);
        var update = Assert.Single((await admin.GetAsync("/reports/updates").Ok()).Json["items"]!.AsArray())!;
        Assert.Equal((1, 1, 0), ((int)update["open"]!, (int)update["notApplicable"]!, (int)update["percent"]!));
        Assert.Equal([pc[0]], (await admin.GetAsync("/reports/computers?standing=behind").Ok()).Json["items"]!.AsArray().Select(c => (string)c!["id"]!));
        await admin.GetAsync("/reports/computers?standing=gut").Fails(CommonErrors.BadRequest);
    }
}
