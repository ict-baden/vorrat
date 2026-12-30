// SPDX-License-Identifier: MIT
using System.Net;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Tests.Computers;
using static Vorrat.Tests.Computers.ComputerData;

namespace Vorrat.Tests.Approvals;

/// <summary>Verteilungen in Wellen: wann es weitergeht, wann sie anhält und was dann noch installiert wird.</summary>
public sealed class RolloutTests
{
    private const string Test = ComputerGroup.TestId, Pilot = ComputerGroup.PilotId, Production = ComputerGroup.ProductionId;

    [DbTheory]
    public async Task A_rollout_runs_through_its_waves_by_itself(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var test = await scene.AddComputersAsync(Test, 5);
        var pilot = await scene.AddComputersAsync(Pilot, 2);
        var id = await scene.StartRolloutAsync([1, 2], percent: 80, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Pilot, true, 48), new(Wave.Production, true, 72));
        Assert.Equal((DecisionReason.Approved, DecisionReason.WaitingForWave, DecisionReason.WaitingForWave), (await scene.ReasonAsync(1, Test), await scene.ReasonAsync(1, Pilot), await scene.ReasonAsync(2, Production)));
        Assert.Equal([Update(1), Update(2)], scene.Files.Requested.Distinct().Order()); // gleich für alle Wellen

        // Solange Dateien fehlen, läuft keine Wartezeit.
        await scene.AdvanceAsync(100);
        Assert.Null((await scene.RolloutAsync(id)).Waves[0].WaitUntil);
        scene.Files.Finish(scene.Now);
        Assert.Equal(scene.Now.AddHours(24).ToUnixTimeSeconds(), (await scene.RolloutAsync(id)).Waves[0].WaitUntil!.Value.ToUnixTimeSeconds(), 5.0);

        // Drei fertig, einer zur Hälfte, zu einem passt nichts: 75 % sind zu wenig. Mit dem vierten geht es weiter.
        foreach (var computer in test[..3]) await scene.Server.ReportAsync(computer, [Update(1), Update(2)], installed: [Update(1), Update(2)]);
        await scene.Server.ReportAsync(test[3], [Update(1), Update(2)], installed: [Update(1)], pending: [Update(2)]);
        await scene.Server.ReportAsync(test[4], [Update(1), Update(2)]);
        await scene.AdvanceAsync(23);
        var standing = (await scene.RolloutAsync(id)).Waves[0].Computers!;
        Assert.Equal((3, 0, 1, 1, 75), (standing.Installed, standing.Failed, standing.Open, standing.NotApplicable, standing.Percent));
        await scene.Server.ReportAsync(test[3], [Update(1), Update(2)], installed: [Update(1), Update(2)]);
        await scene.AdvanceAsync(0.5);
        Assert.Equal(Wave.Test, (await scene.RolloutAsync(id)).Wave); // Wartezeit
        await scene.AdvanceAsync(0.6);
        Assert.Equal((DecisionReason.Approved, DecisionReason.WaitingForWave), (await scene.ReasonAsync(1, Pilot), await scene.ReasonAsync(1, Production)));

        foreach (var computer in pilot) await scene.Server.ReportAsync(computer, [Update(1), Update(2)], installed: [Update(1), Update(2)]);
        await scene.AdvanceAsync(49);
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(2, Production));
        await scene.AdvanceAsync(73);
        var finished = await scene.RolloutAsync(id);
        Assert.Equal(RolloutState.Finished, finished.State);
        Assert.Equal(["finished", "waveStarted", "waveStarted", "waveStarted", "started"], finished.Events.Select(e => e.Type));
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, Test)); // die Freigaben bleiben
        Assert.Equal(1, await scene.EventsAsync(ApprovalTopics.RolloutFinished));
    }

    [DbTheory]
    public async Task Too_many_errors_stop_it_until_somebody_has_looked(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var test = await scene.AddComputersAsync(Test, 4);
        var id = await scene.StartRolloutAsync([1], percent: 50, maxFailed: 1, new(Wave.Test, true, 24), new(Wave.Pilot, true, 24));
        await scene.ApproveAsync([2]);
        scene.Files.Finish(scene.Now);
        await scene.Server.ReportAsync(test[0], [Update(1)], failed: [Update(1)]);
        await scene.AdvanceAsync(1);
        Assert.Equal(RolloutState.Running, (await scene.RolloutAsync(id)).State); // einer ist erlaubt
        await scene.Server.ReportAsync(test[1], [Update(1)], failed: [Update(1)]);
        await scene.AdvanceAsync(1);

        var stopped = await scene.RolloutAsync(id);
        Assert.Equal((RolloutState.Paused, RolloutPause.TooManyFailed), (stopped.State, stopped.PausedReason));
        Assert.Equal((DecisionReason.Paused, DecisionReason.Approved), (await scene.ReasonAsync(1, Test), await scene.ReasonAsync(2, Test)));
        Assert.Equal(1, await scene.EventsAsync(ApprovalTopics.RolloutPaused));
        var message = (await scene.Server.Get<EventHistory>().ListAsync(scene.Server.System, new ListQuery().With("type", ApprovalTopics.RolloutPaused))).Items[0].Message;
        Assert.Equal("Die Verteilung „Mai“ hat sich selbst angehalten: 2 Rechner mit Fehlern, erlaubt sind 1", TextArgs.Get(scene.Server.Get<ITexts>(), "de", message.Key, message.Args));
        await scene.AdvanceAsync(1);
        Assert.Equal(1, await scene.EventsAsync(ApprovalTopics.RolloutPaused)); // nicht jede Minute

        // Fortgesetzt: Die alten Fehler sind hingenommen, neue halten wieder an.
        await scene.Rollouts.ResumeAsync(scene.Server.System, id, stopped.Version);
        Assert.Equal(1, await scene.EventsAsync(ApprovalTopics.RolloutHandled));
        await scene.AdvanceAsync(1);
        Assert.Equal((RolloutState.Running, DecisionReason.Approved), ((await scene.RolloutAsync(id)).State, await scene.ReasonAsync(1, Test)));
        await scene.Server.ReportAsync(test[2], [Update(1)], failed: [Update(1)]);
        await scene.Server.ReportAsync(test[3], [Update(1)], failed: [Update(1)]);
        await scene.AdvanceAsync(1);
        Assert.Equal(RolloutState.Paused, (await scene.RolloutAsync(id)).State);
    }

    /// <summary>Derselbe Rechner scheitert nach dem Fortsetzen noch einmal: Das ist ein neuer Fehler. Dass die Zustandsmeldung den alten wieder aufzählt, ist keiner.</summary>
    [DbTheory]
    public async Task A_computer_that_fails_again_stops_it_again(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var test = await scene.AddComputersAsync(Test, 10);
        var id = await scene.StartRolloutAsync([1], percent: 80, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Production, true, 24));
        scene.Files.Finish(scene.Now);
        foreach (var computer in test[1..]) await scene.Server.ReportAsync(computer, [Update(1)], installed: [Update(1)]);
        await FailAsync();
        await scene.AdvanceAsync(1);
        var stopped = await scene.RolloutAsync(id);
        Assert.Equal(RolloutPause.TooManyFailed, stopped.PausedReason);

        await scene.Rollouts.ResumeAsync(scene.Server.System, id, stopped.Version);
        scene.Server.Time.Advance(TimeSpan.FromHours(1));
        await scene.Server.ReportAsync(test[0], [Update(1)], failed: [Update(1)]);
        await scene.AdvanceAsync();
        Assert.Equal(RolloutState.Running, (await scene.RolloutAsync(id)).State);
        await FailAsync();
        await scene.AdvanceAsync(30);
        Assert.Equal((RolloutPause.TooManyFailed, DecisionReason.WaitingForWave), ((await scene.RolloutAsync(id)).PausedReason, await scene.ReasonAsync(1, Production)));

        Task FailAsync() => scene.Server.Get<IComputers>().ReportAsync(test[0], scene.Now, [ComputerData.Event(182, scene.Now, Update(1), unchecked((int)0x80070643))], [Update(1)]);
    }

    [DbTheory]
    public async Task Too_few_finished_computers_hold_the_next_wave_but_not_the_present_one(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var test = await scene.AddComputersAsync(Test, 2);
        var id = await scene.StartRolloutAsync([1], percent: 100, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Production, true, 0));
        scene.Files.Finish(scene.Now);
        await scene.Server.ReportAsync(test[0], [Update(1)], installed: [Update(1)]);
        await scene.AdvanceAsync(25);
        var stalled = await scene.RolloutAsync(id);
        Assert.Equal((RolloutState.Paused, RolloutPause.TooFewInstalled), (stalled.State, stalled.PausedReason));
        Assert.Equal((DecisionReason.Approved, DecisionReason.WaitingForWave), (await scene.ReasonAsync(1, Test), await scene.ReasonAsync(1, Production)));
        Assert.Equal(1, await scene.EventsAsync(ApprovalTopics.RolloutStalled));
        Assert.Equal((1L, 2L, 100L), (stalled.Events[0].Args["installed"], stalled.Events[0].Args["computers"], stalled.Events[0].Args["percent"]) is var a ? (Number(a.Item1), Number(a.Item2), Number(a.Item3)) : default);

        await scene.Rollouts.ResumeAsync(scene.Server.System, id, stalled.Version);
        await scene.AdvanceAsync(23);
        Assert.Equal(RolloutState.Running, (await scene.RolloutAsync(id)).State); // die Wartezeit begann neu
        await scene.Server.ReportAsync(test[1], [Update(1)], installed: [Update(1)]);
        await scene.AdvanceAsync(2);
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, Production));

        static long Number(object? value) => ((System.Text.Json.JsonElement)value!).GetInt64();
    }

    [DbTheory]
    public async Task Computers_that_name_their_group_themselves_do_not_decide_about_a_wave_that_has_begun(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        await scene.Server.ChangeAsync<ComputerSettings>(s => s with { Assignment = GroupAssignment.Policy });
        var known = await JoinAsync("PC-0"); // schon vorher in der Gruppe
        var wanderer = await JoinAsync("PC-1", "Pilot"); // bekannt, aber in einer anderen
        scene.Server.Time.Advance(TimeSpan.FromHours(2));
        var id = await scene.StartRolloutAsync([1], percent: 80, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Production, true, 24));
        scene.Files.Finish(scene.Now);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));

        // Neun erfundene behaupten, es sei installiert, einer meldet einen Fehler, und der Bekannte wechselt die Gruppe.
        for (var n = 0; n < 9; n++) await scene.Server.ReportAsync(await JoinAsync($"ERFUNDEN-{n}"), [Update(1)], installed: [Update(1)]);
        await scene.Server.ReportAsync(await JoinAsync("STÖRER"), [Update(1)], failed: [Update(1)]);
        Assert.Equal(ComputerGroup.TestId, (await scene.Server.Get<IComputers>().IdentifyAsync(new ComputerHello("PC-1", "PC-1", "Test", null)))!.GroupId);
        await scene.Server.ReportAsync(wanderer, [Update(1)], installed: [Update(1)]);
        await scene.AdvanceAsync(1);
        var running = await scene.RolloutAsync(id);
        Assert.Equal((RolloutState.Running, 0, 0, 1, 11), (running.State, running.Waves[0].Computers!.Installed, running.Waves[0].Computers!.Failed, running.Waves[0].Computers!.Open, running.Waves[0].Computers!.Unconfirmed));
        await scene.AdvanceAsync(24);
        var stalled = await scene.RolloutAsync(id);
        Assert.Equal((RolloutPause.TooFewInstalled, DecisionReason.WaitingForWave), (stalled.PausedReason, await scene.ReasonAsync(1, Production)));
        Assert.EndsWith("nötig sind 80 %. 11 Rechner zählen nicht mit, weil sie noch niemand zugeordnet hat", scene.Server.Get<ITexts>() is var texts ? TextArgs.Get(texts, "de", "approvals.rollout.event.stalled", stalled.Events[0].Args) : "", StringComparison.Ordinal);

        // Bestätigt ist einer, sobald ihn jemand zuordnet, auch dorthin, wo er schon ist. Dann zählt, was er meldet.
        await scene.Server.Get<ComputerService>().AssignAsync(scene.Server.System, [wanderer], Test);
        await scene.Server.ReportAsync(known, [Update(1)], installed: [Update(1)]);
        await scene.Rollouts.ResumeAsync(scene.Server.System, id, stalled.Version);
        await scene.AdvanceAsync(25);
        var next = await scene.RolloutAsync(id);
        Assert.Equal((Wave.Production, 2, 10), (next.Wave, next.Waves[0].Computers!.Installed, next.Waves[0].Computers!.Unconfirmed));

        async Task<string> JoinAsync(string name, string group = "Test") => (await scene.Server.Get<IComputers>().IdentifyAsync(new ComputerHello(name, name, group, null)))!.Id;
    }

    /// <summary>Die Uhr ging vor, als die Verteilung begann oder jemand sie fortsetzte: Sie wartet nicht bis zu jenem Tag, und Fehler zählen gleich wieder.</summary>
    [DbTheory]
    public async Task A_rollout_goes_on_after_the_clock_ran_ahead_for_a_while(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var computer = (await scene.AddComputersAsync(Test, 1))[0];
        scene.Server.Time.Advance(TimeSpan.FromDays(300));
        var id = await scene.StartRolloutAsync([1], percent: 80, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Production, true, 24));
        scene.Files.Finish(scene.Now);
        await scene.Rollouts.PauseAsync(scene.Server.System, id, (await scene.RolloutAsync(id)).Version);
        await scene.Rollouts.ResumeAsync(scene.Server.System, id, (await scene.RolloutAsync(id)).Version);
        scene.Server.Time.Advance(TimeSpan.FromDays(-300));
        await scene.AdvanceAsync();
        await scene.AdvanceAsync(1);
        await scene.Server.ReportAsync(computer, [Update(1)], failed: [Update(1)]);
        await scene.AdvanceAsync();
        var stopped = await scene.RolloutAsync(id);
        Assert.Equal(RolloutPause.TooManyFailed, stopped.PausedReason);

        await scene.Rollouts.ResumeAsync(scene.Server.System, id, stopped.Version);
        await scene.Server.ReportAsync(computer, [Update(1)], installed: [Update(1)]);
        await scene.AdvanceAsync(25);
        Assert.Equal(Wave.Production, (await scene.RolloutAsync(id)).Wave);
    }

    [DbTheory]
    public async Task A_wave_with_unconfirmed_computers_only_has_tried_nothing(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        await scene.Server.ChangeAsync<ComputerSettings>(s => s with { Assignment = GroupAssignment.Policy });
        var id = await scene.StartRolloutAsync([1], percent: 80, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Production, true, 24));
        scene.Files.Finish(scene.Now);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.Get<IComputers>().IdentifyAsync(new ComputerHello("PC-1", "PC-1", "Test", null));
        await scene.AdvanceAsync(25);
        Assert.Equal((Wave.Test, RolloutPause.TooFewInstalled), await scene.RolloutAsync(id) is var r ? (r.Wave, r.PausedReason) : default);
    }

    [DbTheory]
    public async Task Waves_can_be_started_paused_and_cancelled_by_hand(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        var viewer = await scene.Server.SignInWithAsync(Permissions.UpdatesView);
        var body = new { updateIds = new[] { Update(1) }, plan = new { waves = new object[] { new { wave = "pilot", automatic = false, waitHours = 0 }, new { wave = "test", automatic = false, waitHours = 0 } }, minInstalledPercent = 80, maxFailed = 0 } };
        await viewer.PostAsync("/rollouts", body).Fails(CommonErrors.Forbidden);
        var started = (await approver.PostAsync("/rollouts", body).Ok(HttpStatusCode.Created)).Json;
        Assert.StartsWith("Update 1", (string)started["name"]!);
        Assert.Equal(["test", "pilot"], started["waves"]!.AsArray().Select(w => (string)w!["wave"]!)); // immer in der Reihenfolge der Wellen
        Assert.Null(started["waves"]![0]!["computers"]); // darf keine Rechner sehen
        var path = $"/rollouts/{started["id"]}";
        scene.Files.Finish(scene.Now);
        await scene.AdvanceAsync(500);
        (approver, viewer) = (await scene.Server.SignInWithAsync(Permissions.UpdatesApprove), await scene.Server.SignInWithAsync(Permissions.UpdatesView)); // die Sitzungen sind abgelaufen
        Assert.Equal(DecisionReason.WaitingForWave, await scene.ReasonAsync(1, Pilot)); // wartet auf jemanden

        await approver.PostAsync("/rollouts", body).Fails(ApprovalErrors.AlreadyInRollout);
        await approver.PostAsync($"{path}/pause").Fails(CommonErrors.VersionRequired);
        var version = (int)(await viewer.GetAsync(path).Ok()).Json["version"]!;
        var paused = (await approver.PostAsync($"{path}/pause?version={version}").Ok()).Json;
        await approver.PostAsync($"{path}/next?version={version}").Fails(CommonErrors.Changed);
        await approver.PostAsync($"{path}/pause?version={paused["version"]}").Fails(ApprovalErrors.RolloutState);
        Assert.Equal(("manual", DecisionReason.Paused), ((string)paused["pausedReason"]!, await scene.ReasonAsync(1, Test)));
        await scene.AdvanceAsync(0.5);
        var next = (await approver.PostAsync($"{path}/next?version={paused["version"]}").Ok()).Json;
        Assert.Equal(("running", "pilot", DecisionReason.Approved), ((string)next["state"]!, (string)next["wave"]!, await scene.ReasonAsync(1, Pilot)));

        await scene.ApproveAsync([1], Test); // von Hand bestätigt: gehört nicht mehr zur Verteilung
        var cancelled = (await approver.PostAsync($"{path}/cancel?version={next["version"]}").Ok()).Json;
        Assert.Equal(("cancelled", DecisionReason.Approved, DecisionReason.Undecided, DecisionReason.Undecided), ((string)cancelled["state"]!, await scene.ReasonAsync(1, Test), await scene.ReasonAsync(1, Pilot), await scene.ReasonAsync(1, Production)));
        Assert.InRange((await scene.DecisionAsync(1, Pilot))!.Since, scene.Now.AddMinutes(-1), scene.Now);
        await approver.PostAsync($"{path}/resume?version={cancelled["version"]}").Fails(ApprovalErrors.RolloutState);
        Assert.Single((await viewer.GetAsync($"/rollouts?filter.state=cancelled&filter.update={Update(1)}").Ok()).Json["items"]!.AsArray());
    }

    [DbTheory]
    public async Task The_wait_begins_with_the_first_maintenance_window(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind); // Mittwoch 12 Uhr UTC
        await scene.AddComputersAsync(Test, 1);
        await scene.Server.Get<MaintenanceService>().CreateWindowAsync(scene.Server.System, new MaintenanceWindowInput { GroupId = Test, Days = new Optional<IReadOnlyList<DayOfWeek>>([DayOfWeek.Saturday], true), Start = "20:00", DurationMinutes = 120, TimeZone = "UTC" });
        var id = await scene.StartRolloutAsync([1], percent: 100, maxFailed: 0, new(Wave.Test, true, 24), new(Wave.Pilot));
        scene.Files.Finish(scene.Now);
        await scene.AdvanceAsync(60); // die 24 Stunden wären längst um, aber installieren konnte noch niemand
        var rollout = await scene.RolloutAsync(id);
        Assert.Equal((RolloutState.Running, new DateTimeOffset(2026, 5, 17, 20, 0, 0, TimeSpan.Zero)), (rollout.State, rollout.Waves[0].WaitUntil!.Value));
    }

    [DbTheory]
    public async Task Declined_and_withdrawn_updates_leave_a_running_rollout(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var test = await scene.AddComputersAsync(Test, 1);
        var id = await scene.StartRolloutAsync([1, 2, 3], percent: 100, maxFailed: 0, new(Wave.Test, true, 1), new(Wave.Pilot, true, 1));
        scene.Files.Finish(scene.Now);
        await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1)], GroupIds = [Test] }).Throws(ApprovalErrors.AlreadyInRollout);
        var decliner = await scene.Server.SignInWithAsync(Permissions.UpdatesDecline);
        await scene.Server.Db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM approvals WHERE update_id = @id", new { id = Core.Catalog.UpdateIds.Text(Update(2)) })); // noch ohne Freigabe, aber Teil der Verteilung
        await decliner.PostAsync("/approvals/reset", new { updateIds = new[] { Update(2) } }).Fails(CommonErrors.Forbidden);
        await decliner.PostAsync("/approvals/decline", new { updateIds = new[] { Update(1) } }).Ok(); // zurückhalten darf er
        await scene.Server.AddUpdatesAsync(Updates(2, 1)[^1].Revised(201).Expired());
        await scene.Server.ReportAsync(test[0], [Update(3)], installed: [Update(3)]);
        await scene.AdvanceAsync(1.1);
        Assert.Equal((null, null, DecisionReason.Approved), (await scene.ReasonAsync(1, Pilot), await scene.ReasonAsync(2, Pilot), await scene.ReasonAsync(3, Pilot)));

        await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1), Update(3)] });
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, Test)); // kommt nicht von selbst zurück
        await scene.AdvanceAsync();
        Assert.Equal(RolloutState.Cancelled, (await scene.RolloutAsync(id)).State); // nur noch Zurückgezogenes übrig
    }

    [DbTheory]
    public async Task Groups_that_join_a_started_wave_get_its_approvals(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var id = await scene.StartRolloutAsync([1]);
        var groups = scene.Server.Get<ComputerGroupService>();
        var late = await groups.CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Labor", Wave = new Optional<Wave?>(Wave.Production, true) });
        Assert.Equal(DecisionReason.WaitingForWave, await scene.ReasonAsync(1, late.Id));
        late = await groups.UpdateAsync(scene.Server.System, late.Id, new ComputerGroupInput { Wave = new Optional<Wave?>(Wave.Test, true) }, late.Version);
        await scene.AdvanceAsync();
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, late.Id));

        await groups.DeleteAsync(scene.Server.System, late.Id, null, late.Version).Throws(ComputerErrors.GroupInRollout);
        await scene.Rollouts.CancelAsync(scene.Server.System, id, (await scene.RolloutAsync(id)).Version);
        await groups.DeleteAsync(scene.Server.System, late.Id, null, late.Version);
    }

    [DbTheory]
    public async Task Without_waves_there_is_nothing_to_roll_out(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var groups = scene.Server.Get<ComputerGroupService>();
        await groups.DeleteAsync(scene.Server.System, Pilot, null, 1);
        var id = await scene.StartRolloutAsync([1]);
        Assert.Equal([Wave.Test, Wave.Production], (await scene.RolloutAsync(id)).Waves.Select(w => w.Wave)); // leere Wellen entfallen
        await scene.Rollouts.CancelAsync(scene.Server.System, id, (await scene.RolloutAsync(id)).Version);
        foreach (var group in new[] { Test, Production }) await groups.UpdateAsync(scene.Server.System, group, new ComputerGroupInput { Wave = new Optional<Wave?>(null, true) }, 1);
        await scene.StartRolloutAsync([1]).Throws(ApprovalErrors.NoWaves);
    }

    [DbTheory]
    public async Task Looking_at_it_from_several_sides_advances_it_once(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var id = await scene.StartRolloutAsync([1], percent: 0, maxFailed: 0, new(Wave.Test, true, 0), new(Wave.Pilot, true, 24), new(Wave.Production, true, 24));
        scene.Files.Finish(scene.Now);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => scene.Rollouts.StepAsync(id, default)));
        var rollout = await scene.RolloutAsync(id);
        Assert.Equal((Wave.Pilot, 2), (rollout.Wave, rollout.Events.Count(e => e.Type == "waveStarted")));
    }

    [DbTheory]
    public async Task A_restored_backup_starts_no_wave(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var id = await scene.StartRolloutAsync([1], percent: 0, maxFailed: 0, new(Wave.Test, true, 0), new(Wave.Pilot));
        scene.Files.Finish(scene.Now);
        await scene.Server.Db.WriteAsync(async tx =>
        {
            foreach (var cleanup in scene.Server.Get<IEnumerable<IRestoreCleanup>>().OfType<ApprovalRestoreCleanup>()) await cleanup.RunAsync(tx, default);
        });
        await scene.AdvanceAsync(100);
        var rollout = await scene.RolloutAsync(id);
        Assert.Equal((RolloutState.Paused, RolloutPause.Restored, Wave.Test, DecisionReason.Paused), (rollout.State, rollout.PausedReason, rollout.Wave, await scene.ReasonAsync(1, Test)));
    }
}
