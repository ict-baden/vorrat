// SPDX-License-Identifier: MIT
using System.Net;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Core.Transfer;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Tests.Computers.ComputerData;

namespace Vorrat.Tests.Approvals;

/// <summary>Freigeben, ablehnen, zurücknehmen, Wartungsfenster und die Übergabe an einen anderen Server.</summary>
public sealed class ApprovalTests
{
    [DbTheory]
    public async Task An_approval_applies_to_its_groups_requests_the_files_and_can_be_undone(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.TestId));

        var deadline = scene.Now.AddDays(7);
        var answer = (await approver.PostAsync("/approvals", new { updateIds = new[] { Update(1) }, groupIds = new[] { ComputerGroup.TestId, ComputerGroup.PilotId }, deadline, comment = "Geprüft" }).Ok()).Json;
        Assert.Equal((2, 1), ((int)answer["changed"]!, (int)answer["content"]!["files"]!));
        Assert.Equal([Update(1)], scene.Files.Requested);
        var decision = (await scene.DecisionAsync(1, ComputerGroup.TestId))!;
        Assert.Equal((DecisionReason.Approved, deadline.ToUnixTimeMilliseconds()), (decision.Reason, decision.Deadline!.Value.ToUnixTimeMilliseconds()));
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.ProductionId));
        Assert.Equal([Update(1)], (await scene.Server.Db.ReadAsync(r => scene.Server.Get<IApprovals>().ApprovedAsync(r, ComputerGroup.PilotId))).Keys);

        var detail = (await approver.GetAsync($"/updates/{Update(1)}").Ok()).Json["approvals"]!;
        Assert.Equal(("partlyApproved", 2, "install", null), ((string)detail["summary"]!, (int)detail["approvedGroups"]!, (string)detail["groups"]![0]!["action"]!, (string?)detail["groups"]![2]!["action"]));
        async Task<int> Listed(string filter) => (await approver.GetAsync($"/updates?{filter}").Ok()).Json["items"]!.AsArray().Count;
        Assert.Equal((1, 2, 1, 0), (await Listed("filter.decision=approved"), await Listed("filter.decision=undecided,declined"), await Listed($"filter.approvedFor={ComputerGroup.PilotId}"), await Listed($"filter.approvedFor={ComputerGroup.ProductionId}")));

        // Dasselbe noch einmal ändert nichts, auch nicht im Verlauf.
        Assert.Equal(0, (int)(await approver.PostAsync("/approvals", new { updateIds = new[] { Update(1) }, groupIds = new[] { ComputerGroup.TestId }, deadline, comment = "Geprüft" }).Ok()).Json["changed"]!);

        scene.Server.Time.Advance(TimeSpan.FromMinutes(10));
        await approver.PostAsync("/approvals/reset", new { updateIds = new[] { Update(1) }, groupIds = new[] { ComputerGroup.TestId } }).Ok();
        var undone = (await scene.DecisionAsync(1, ComputerGroup.TestId))!;
        Assert.Equal(DecisionReason.Undecided, undone.Reason);
        Assert.InRange(undone.Since, scene.Now.AddMinutes(-1), scene.Now); // Rechner müssen davon erfahren
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, ComputerGroup.PilotId));
        Assert.Equal(2L, await scene.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE area = 'approvals'")));
    }

    [DbTheory]
    public async Task Declining_holds_for_everybody_until_it_is_withdrawn(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        await scene.ApproveAsync([1]);
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        var decliner = await scene.Server.SignInWithAsync(Permissions.UpdatesDecline);
        var body = new { updateIds = new[] { Update(1) } };
        await approver.PostAsync("/approvals/decline", body).Fails(CommonErrors.Forbidden);
        await decliner.PostAsync("/approvals/reset", body).Fails(CommonErrors.Forbidden); // Freigaben zurücknehmen darf nur, wer freigibt
        await decliner.PostAsync("/approvals/decline", new { body.updateIds, comment = "Druckt nicht mehr" }).Ok();

        Assert.Null(await scene.DecisionAsync(1, ComputerGroup.TestId));
        Assert.Empty(await scene.Server.Db.ReadAsync(r => scene.Server.Get<IContentUsage>().WantedAsync(r)));
        var refused = await approver.PostAsync("/approvals", new { body.updateIds, allGroups = true }).Fails(ApprovalErrors.Declined);
        Assert.StartsWith("Update 1", (string)refused.Json["error"]!["args"]!["title"]!);
        await approver.PostAsync("/approvals/reset", body).Fails(CommonErrors.Forbidden);
        Assert.Equal("declined", (string)(await decliner.GetAsync($"/updates/{Update(1)}").Ok()).Json["approvals"]!["summary"]!);

        await decliner.PostAsync("/approvals/reset", body).Ok();
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.TestId));
        await approver.PostAsync("/approvals", new { body.updateIds, allGroups = true }).Ok();
    }

    [DbTheory]
    public async Task What_cannot_be_installed_cannot_be_approved(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var withEula = Updates(8, 1)[^1];
        withEula = withEula with { Xml = withEula.Xml.Replace("MsrcSeverity=", "EulaID=\"e0000000-0000-4000-8000-000000000001\" RequiresReacceptanceOfEula=\"false\" MsrcSeverity=", StringComparison.Ordinal) };
        await scene.Server.AddUpdatesAsync([Updates(7, 1)[^1].Expired(), withEula]);
        await scene.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE catalog_updates SET has_eula = 1 WHERE update_id = @id", new { id = UpdateIds.Text(Update(8)) }));
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        Task<Answer> Approve(object body) => approver.PostAsync("/approvals", body);

        await Approve(new { updateIds = new[] { Update(1), Update(7) }, allGroups = true }).Fails(ApprovalErrors.NotOfferable);
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.TestId)); // alles oder nichts
        await Approve(new { updateIds = new[] { Guid.NewGuid() }, allGroups = true }).Fails(CommonErrors.NotFound);
        await Approve(new { updateIds = new[] { FakeCatalog.ChildA }, allGroups = true }).Fails(CommonErrors.NotFound); // ein Teil ist kein Update
        Assert.NotEmpty((await Approve(new { updateIds = new[] { Update(1) }, groupIds = new[] { "weg" } }).Fails(CommonErrors.Invalid)).FieldErrors("groupIds"));
        Assert.NotEmpty((await Approve(new { updateIds = new[] { Update(1) } }).Fails(CommonErrors.Invalid)).FieldErrors("groupIds"));
        Assert.NotEmpty((await Approve(new { updateIds = new[] { Update(1) }, allGroups = true, deadline = scene.Now.AddHours(-1) }).Fails(CommonErrors.Invalid)).FieldErrors("deadline"));

        await Approve(new { updateIds = new[] { Update(8) }, groupIds = new[] { ComputerGroup.TestId } }).Fails(ApprovalErrors.EulaRequired);
        await Approve(new { updateIds = new[] { Update(8) }, groupIds = new[] { ComputerGroup.TestId }, acceptEula = true }).Ok();
        await Approve(new { updateIds = new[] { Update(8) }, groupIds = new[] { ComputerGroup.PilotId } }).Ok(); // einmal zugestimmt genügt
    }

    [DbTheory]
    public async Task Simultaneous_decisions_end_in_exactly_one_state(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(async n =>
        {
            try
            {
                if (n % 4 == 3) await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1)] });
                else if (n % 4 == 2) await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1)] });
                else await scene.ApproveAsync([1]);
                return true;
            }
            catch (ApiException ex) when (ex.Code == ApprovalErrors.Declined.Code)
            {
                return false;
            }
        }));
        Assert.Contains(true, results);
        var (declined, approved) = await scene.Server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(*) FROM approvals WHERE group_id IS NULL"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM approvals WHERE group_id IS NOT NULL")));
        Assert.Contains((declined, approved), new[] { (1L, 0L), (0L, 4L), (0L, 0L) });
        Assert.Equal(declined == 1 ? null : approved == 4 ? DecisionReason.Approved : DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.TestId));
    }

    [DbTheory]
    public async Task Decisions_are_kept_until_something_changes(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var approvals = scene.Server.Get<IApprovals>();
        var before = await approvals.DecideAsync(ComputerGroup.TestId);
        Assert.Same(before, await approvals.DecideAsync(ComputerGroup.TestId));
        await scene.ApproveAsync([1], ComputerGroup.PilotId); // eine andere Gruppe zählt auch: Der Stand gilt für alle
        var after = await approvals.DecideAsync(ComputerGroup.TestId);
        Assert.True(after.Stamp > before.Stamp);
        await scene.Server.AddUpdatesAsync(Updates(4, 1));
        Assert.Equal(4, (await approvals.DecideAsync(ComputerGroup.TestId)).Updates.Count);
    }

    [DbTheory]
    public async Task Maintenance_windows_and_blackouts_hold_installations_back(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        await scene.ApproveAsync([1]);
        var manager = await scene.Server.SignInWithAsync(Permissions.ComputersManage);
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        await approver.PostAsync("/maintenance/windows", new { groupId = ComputerGroup.TestId, days = new[] { "wednesday" }, start = "22:00", durationMinutes = 480 }).Fails(CommonErrors.Forbidden);

        // Mittwoch 14 Uhr in Berlin; das Fenster beginnt um 22 Uhr.
        var window = (await manager.PostAsync("/maintenance/windows", new { groupId = ComputerGroup.TestId, days = new[] { "wednesday" }, start = "22:00", durationMinutes = 480 }).Ok(HttpStatusCode.Created)).Json;
        Assert.Equal(("06:00", "Europe/Berlin"), ((string)window["end"]!, (string)window["timeZone"]!));
        Assert.Equal((DecisionReason.WaitingForWindow, DecisionReason.Approved), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(1, ComputerGroup.PilotId)));
        scene.Server.Time.Advance(TimeSpan.FromHours(8.5));
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, ComputerGroup.TestId)); // ohne Änderung in der Datenbank, nur durch die Uhr
        manager = await scene.Server.SignInWithAsync(Permissions.ComputersManage); // die Sitzung ist abgelaufen

        var blackout = (await manager.PostAsync("/maintenance/blackouts", new { startsAt = scene.Now, endsAt = scene.Now.AddDays(2), reason = "Inventur" }).Ok(HttpStatusCode.Created)).Json;
        Assert.Equal((DecisionReason.WaitingForWindow, DecisionReason.WaitingForWindow), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(1, ComputerGroup.PilotId)));
        var overview = (await manager.GetAsync("/maintenance").Ok()).Json;
        Assert.Equal("Europe/Berlin", (string)overview["timeZone"]!);
        var test = overview["groups"]!.AsArray().Single(g => (string)g!["group"]!["id"]! == ComputerGroup.TestId)!;
        Assert.False((bool)test["open"]!);
        var opening = Assert.Single(test["openings"]!.AsArray())!; // das laufende Fenster fällt in die Sperrzeit, das nächste ist am Mittwoch danach
        Assert.Equal((new DateTimeOffset(2026, 5, 20, 20, 0, 0, TimeSpan.Zero), DateTimeOffset.Parse((string)overview["to"]!, System.Globalization.CultureInfo.InvariantCulture)), ((DateTimeOffset)opening["start"]!, (DateTimeOffset)opening["end"]!));
        var blocked = Assert.Single(test["blocked"]!.AsArray())!; // so kann die Oberfläche sagen, welcher Termin ausfällt
        Assert.Equal((new DateTimeOffset(2026, 5, 13, 20, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 5, 14, 4, 0, 0, TimeSpan.Zero)), ((DateTimeOffset)blocked["start"]!, (DateTimeOffset)blocked["end"]!));
        Assert.Empty(overview["groups"]!.AsArray().Single(g => (string)g!["group"]!["id"]! == ComputerGroup.PilotId)!["blocked"]!.AsArray()); // ohne Fenster kann keines ausfallen
        await manager.DeleteAsync($"/maintenance/blackouts/{blackout["id"]}").Ok();
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, ComputerGroup.PilotId));

        Assert.NotEmpty((await manager.PostAsync("/maintenance/windows", new { groupId = ComputerGroup.TestId, days = Array.Empty<string>(), start = "25:00", durationMinutes = 5, timeZone = "Mars" }).Fails(CommonErrors.Invalid)).FieldErrors("start"));
        Assert.NotEmpty((await manager.PostAsync("/maintenance/blackouts", new { startsAt = scene.Now.AddDays(1), endsAt = scene.Now }).Fails(CommonErrors.Invalid)).FieldErrors("endsAt"));
        await manager.GetAsync("/maintenance?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z").Fails(CommonErrors.BadRequest);
        var changed = (await manager.PutAsync($"/maintenance/windows/{window["id"]}", new { version = 1, start = "10:00", durationMinutes = 60 }).Ok()).Json;
        Assert.Equal(("11:00", 2), ((string)changed["end"]!, (int)changed["version"]!));
        await manager.PutAsync($"/maintenance/windows/{window["id"]}", new { version = 1, start = "10:00" }).Fails(CommonErrors.Changed);
        Assert.Equal(DecisionReason.WaitingForWindow, await scene.ReasonAsync(1, ComputerGroup.TestId));

        await manager.DeleteAsync($"/maintenance/windows/{window["id"]}").Ok();
        var free = (await scene.DecisionAsync(1, ComputerGroup.TestId))!;
        Assert.Equal(DecisionReason.Approved, free.Reason);
        Assert.InRange(free.Since, scene.Now.AddMinutes(-1), scene.Now);
    }

    [DbTheory]
    public async Task The_history_of_an_update_names_groups_people_and_comments_newest_first(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove, Permissions.UpdatesView);
        var ids = new[] { Update(1) };
        await approver.PostAsync("/approvals", new { updateIds = ids, groupIds = new[] { ComputerGroup.TestId, ComputerGroup.PilotId }, comment = "Geprüft" }).Ok();
        scene.Server.Time.Advance(TimeSpan.FromMinutes(5));
        await approver.PostAsync("/approvals/reset", new { updateIds = ids, groupIds = new[] { ComputerGroup.PilotId } }).Ok();
        scene.Server.Time.Advance(TimeSpan.FromMinutes(5));
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = ids });

        var items = (await approver.GetAsync($"/approvals/history/{Update(1)}").Ok()).Json["items"]!.AsArray();
        Assert.Equal(["declined", "withdrawn", "install"], items.Select(i => (string)i!["action"]!));
        Assert.Null(items[0]!["groups"]); // gilt für alle
        Assert.Equal([ComputerGroup.TestId, ComputerGroup.PilotId], items[2]!["groups"]!.AsArray().Select(g => (string)g!["id"]!));
        Assert.Equal(("Geprüft", "user"), ((string)items[2]!["comment"]!, (string)items[2]!["actor"]!["kind"]!));
        Assert.Empty((await approver.GetAsync($"/approvals/history/{Update(2)}").Ok()).Json["items"]!.AsArray());
        await (await scene.Server.SignInWithAsync(Permissions.ComputersView)).GetAsync($"/approvals/history/{Update(1)}").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Updates_replaced_everywhere_are_suggested_for_declining(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 2);
        await scene.Server.AddUpdatesAsync([.. Updates(5, 1, supersedes: [Update(1), Update(2)]), .. Updates(6, 1, supersedes: [Update(5)])]);
        await scene.ApproveAsync([1], ComputerGroup.TestId, ComputerGroup.PilotId);
        await scene.ApproveAsync([2], ComputerGroup.TestId);
        await scene.ApproveAsync([6], ComputerGroup.TestId);
        async Task<Guid[]> Suggested() => [.. (await scene.Approvals.ReplacedAsync(scene.Server.System, "de")).Select(r => r.Id)];
        Assert.Equal([Update(2)], await Suggested()); // über eine Zwischenstufe ersetzt; 1 braucht die Pilotgruppe noch
        await scene.ApproveAsync([5], ComputerGroup.PilotId);
        Assert.Equal([Update(1), Update(2)], (await Suggested()).Order());
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1), Update(2)] });
        Assert.Empty(await Suggested());
    }

    [DbTheory]
    public async Task Decisions_travel_to_another_server_by_group_name_and_overrule_nobody(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 4);
        await using var other = await ApprovalScene.StartAsync(kind, updates: 4);
        var line = await scene.Server.Get<ComputerGroupService>().CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Linie 1" });
        await scene.ApproveAsync([1], ComputerGroup.TestId, line.Id);
        await scene.ApproveAsync([2], ComputerGroup.TestId);
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(3), Update(4)] });
        await other.Approvals.DeclineAsync(other.Server.System, new DecisionInput { UpdateIds = [Update(2)] });
        await other.ApproveAsync([4], ComputerGroup.PilotId);

        var content = await Source(scene).ExportAsync(scene.Server.System, new TransferScope([Update(1), Update(2), Update(3), Update(4)]), default);
        var sender = new TransferSender("00000", "Büro");
        var viewer = await other.Server.Get<IAccessFactory>().ForUserAsync((await other.Server.CreateUserAsync("viktor", Permissions.TransferImport)).Id);
        await other.Server.Db.WriteAsync(tx => Source(other).ImportAsync(tx, viewer!, sender, content!)).Throws(CommonErrors.Forbidden);
        var lines = await Source(other).DescribeAsync(viewer!, sender, content!, default);
        Assert.Equal([("approvals.transfer.approve", "KB9100001"), ("approvals.transfer.approve", "KB9100001, KB9100002"), ("approvals.transfer.decline", "KB9100003, KB9100004"), ("approvals.transfer.conflict", "KB9100004")], lines.Select(l => (l.Key, (string)l.Args!["updates"]!)));
        Assert.Equal(new LocalizedText("computers.group.test"), lines[1].Args!["group"]);
        var hints = await other.Server.Db.WriteAsync(tx => Source(other).ImportAsync(tx, other.Server.System, sender, content!));
        Assert.Equal(["approvals.transfer.imported", "approvals.transfer.groupsMissing", "approvals.transfer.conflict"], hints.Select(h => h.Key));
        Assert.Equal("Linie 1", hints[1].Args!["groups"]);
        Assert.Equal((DecisionReason.Approved, null, null, DecisionReason.Approved),
            (await other.ReasonAsync(1, ComputerGroup.TestId), await other.ReasonAsync(2, ComputerGroup.TestId), await other.ReasonAsync(3, ComputerGroup.TestId), await other.ReasonAsync(4, ComputerGroup.PilotId)));
        foreach (var broken in new[] { "", "[]", "{}", """{"format":2,"entries":[]}""" }) await other.Server.Db.WriteAsync(tx => Source(other).ImportAsync(tx, other.Server.System, sender, System.Text.Encoding.UTF8.GetBytes(broken))).Throws(TransferErrors.Unreadable);

        Assert.Equal(1, await other.EventsAsync(ApprovalTopics.TransferConflict)); // 4 ist drüben abgelehnt und hier freigegeben

        static ITransferSource Source(ApprovalScene scene) => scene.Server.Get<IEnumerable<ITransferSource>>().Single(s => s.Name == "approvals");
    }
}
