// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Tests.Computers.ComputerData;

namespace Vorrat.Tests.Approvals;

/// <summary>Automatische Regeln: worüber sie entscheiden, und vor allem, worüber nicht.</summary>
public sealed class RuleTests
{
    /// <summary>„Definitionen des Virenschutzes sofort überall“: Neues kommt gleich, Ersetztes geht wieder, sobald der Nachfolger geladen ist.</summary>
    [DbTheory]
    public async Task Definitions_go_everywhere_at_once_and_old_ones_disappear(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 1);
        await scene.ApproveAsync([1], ComputerGroup.TestId); // von Hand
        await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.AdvanceAsync();
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.PilotId)); // lag schon im Katalog

        await scene.Server.AddUpdatesAsync(Updates(2, 1, supersedes: [Update(1)]));
        await scene.AdvanceAsync();
        Assert.All(new[] { ComputerGroup.TestId, ComputerGroup.ProductionId, ComputerGroup.UnassignedId }, g => Assert.Equal(DecisionReason.Approved, scene.ReasonAsync(2, g).Result));
        Assert.Contains(Update(2), scene.Files.Requested);
        await scene.Server.AddUpdatesAsync(Updates(3, 1, supersedes: [Update(2), Update(1)]));
        scene.Files.Set(FakeFileOf(2), Core.Content.ContentState.Loading);
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Approved, DecisionReason.Approved), (await scene.ReasonAsync(2, ComputerGroup.TestId), await scene.ReasonAsync(3, ComputerGroup.TestId))); // noch nicht geladen: keine Lücke
        scene.Files.Finish(scene.Now);
        await scene.AdvanceAsync();
        Assert.Equal((null, DecisionReason.Approved, DecisionReason.Approved), (await scene.ReasonAsync(2, ComputerGroup.TestId), await scene.ReasonAsync(3, ComputerGroup.TestId), await scene.ReasonAsync(1, ComputerGroup.TestId))); // was Menschen freigaben, bleibt
    }

    [DbTheory]
    public async Task A_rule_does_not_overrule_people(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        var rule = await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(1, 3));
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1)] });
        await scene.Approvals.ApproveAsync(scene.Server.System, new ApprovalInput { UpdateIds = [Update(2)], GroupIds = [ComputerGroup.ProductionId], Action = ApprovalAction.DetectOnly });
        await scene.AdvanceAsync();
        Assert.Equal((null, DecisionReason.DetectOnly, DecisionReason.Approved), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(2, ComputerGroup.ProductionId), await scene.ReasonAsync(2, ComputerGroup.TestId)));

        // Zurückgenommen bleibt zurückgenommen, bis jemand die Regel ausdrücklich noch einmal anwendet.
        await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(3)] });
        await scene.AdvanceAsync();
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(3, ComputerGroup.TestId));
        Assert.Equal(1, await scene.Server.Get<ApprovalRuleService>().RunAsync(scene.Server.System, rule.Id));
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(3, ComputerGroup.TestId));
        Assert.Equal(2, (await scene.Server.Get<ApprovalRuleService>().GetAsync(scene.Server.System, rule.Id)).Decided);
    }

    /// <summary>Ein Bündel kann vor seinen Teilen eintreffen. Vollständig wird es erst später, aber seine Aufnahme liegt dann schon zurück.</summary>
    [DbTheory]
    public async Task An_update_that_becomes_complete_later_is_not_forgotten(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        var all = Updates(1, 1);
        var part = FakeUpdate.Software(new Guid("c0000000-0000-4000-8000-000000000077"), "Part", [new FakeFile("p.cab", FakeCatalog.Content(100, 9))]);
        var bundle = FakeUpdate.Bundle(Update(5), "Update 5", "5", FakeCatalog.ProductA, FakeCatalog.Security, [part]);
        await scene.Server.AddUpdatesAsync([.. all, bundle]);
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Approved, null), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(5, ComputerGroup.TestId)));
        await scene.Server.AddUpdatesAsync(part);
        await scene.AdvanceAsync();
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(5, ComputerGroup.TestId));
    }

    /// <summary>Wer ein fehlerhaftes Update zurückzieht, darf es nicht eine Minute später wiederhaben, nur weil eine zweite Regel auch passt.</summary>
    [DbTheory]
    public async Task What_somebody_withdraws_stays_withdrawn_for_every_rule(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        await CreateAsync(scene, Everywhere());
        await CreateAsync(scene, new ApprovalRuleDefinition { Products = [FakeCatalog.ProductA], AllGroups = true }, "Zweite");
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(1, 3));
        await scene.Approvals.ApproveAsync(scene.Server.System, new ApprovalInput { UpdateIds = [Update(2)], AllGroups = true });
        var rollout = await scene.StartRolloutAsync([3]);
        await scene.AdvanceAsync();
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, ComputerGroup.TestId));

        await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(1)] }); // gab die erste Regel frei
        await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(2)], GroupIds = [.. (await scene.Server.Get<IComputers>().GroupsAsync()).Select(g => g.Id)] }); // gab ein Mensch frei
        await scene.Rollouts.CancelAsync(scene.Server.System, rollout, (await scene.RolloutAsync(rollout)).Version);
        var line = await scene.Server.Get<ComputerGroupService>().CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Linie 5" });
        await scene.AdvanceAsync(0.1);
        foreach (var group in new[] { ComputerGroup.TestId, ComputerGroup.ProductionId, line.Id })
        {
            Assert.All(Enumerable.Range(1, 3), n => Assert.Equal(DecisionReason.Undecided, scene.ReasonAsync(n, group).Result));
        }
    }

    /// <summary>Der Nachfolger hält eine Regel nur auf, wenn er auch wirklich an die Stelle des alten Updates tritt.</summary>
    [DbTheory]
    public async Task A_security_update_is_not_skipped_for_a_successor_nobody_approves(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync([.. Updates(1, 1), .. Updates(2, 1, supersedes: [Update(1)], classification: FakeCatalog.Updates)]); // beide auf einmal, der Nachfolger ist kein Sicherheitsupdate
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Approved, DecisionReason.Undecided), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(2, ComputerGroup.TestId)));

        // Freigegeben löst er es ab, abgelehnt nicht mehr: Dann gibt die Regel das alte von selbst wieder frei.
        await scene.ApproveAsync([2]);
        scene.Files.Finish(scene.Now);
        await scene.AdvanceAsync();
        Assert.Null(await scene.ReasonAsync(1, ComputerGroup.TestId));
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(2)] });
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(1, ComputerGroup.TestId));
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Approved, null), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(2, ComputerGroup.TestId)));
    }

    /// <summary>Kommen ein Update und sein Nachfolger zusammen an, verteilt eine Regel nur den Nachfolger, auch nicht eine Minute später daneben noch das alte.</summary>
    [DbTheory]
    public async Task A_rule_does_not_distribute_what_it_is_already_replacing(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        var definition = new ApprovalRuleDefinition { Products = [FakeCatalog.ProductA], Action = ApprovalRuleAction.Rollout, Rollout = new RolloutPlan() };
        await CreateAsync(scene, definition);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync([.. Updates(1, 1), .. Updates(2, 1, supersedes: [Update(1)])]);
        for (var i = 0; i < 3; i++) await scene.AdvanceAsync(0.1);
        Assert.Equal((DecisionReason.WaitingForWave, null), (await scene.ReasonAsync(2, ComputerGroup.ProductionId), await scene.ReasonAsync(1, ComputerGroup.ProductionId)));
        var rollout = Assert.Single(await scene.Rollouts.OpenAsync(default));
        var preview = await scene.Server.Get<ApprovalRuleService>().PreviewAsync(scene.Server.System, definition, "de");
        Assert.Equal([(Update(2), RuleEffect.InRollout), (Update(1), RuleEffect.Replaced)], preview.Items.Select(i => (i.Id, i.Effect)));

        // Abgebrochen ersetzt er nichts mehr: Dann kommt das alte an die Reihe.
        await scene.Rollouts.CancelAsync(scene.Server.System, rollout, (await scene.RolloutAsync(rollout)).Version);
        await scene.AdvanceAsync(0.1);
        Assert.Equal((DecisionReason.Undecided, DecisionReason.WaitingForWave), (await scene.ReasonAsync(2, ComputerGroup.ProductionId), await scene.ReasonAsync(1, ComputerGroup.ProductionId)));
    }

    [DbTheory]
    public async Task A_rule_made_while_the_clock_ran_ahead_does_not_sleep_until_then(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 1);
        scene.Server.Time.Advance(TimeSpan.FromDays(300));
        await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromDays(-300));
        await scene.AdvanceAsync(0.1);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(2, 1));
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Undecided, DecisionReason.Approved), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(2, ComputerGroup.TestId)));
    }

    [DbTheory]
    public async Task A_rule_for_all_groups_adds_new_ones_but_only_those(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 1);
        var groups = scene.Server.Get<ComputerGroupService>();
        var rules = scene.Server.Get<ApprovalRuleService>();
        var rule = await CreateAsync(scene, Everywhere());
        await rules.RunAsync(scene.Server.System, rule.Id); // auch das alte
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(2, 2));
        await scene.AdvanceAsync(0.1);
        await scene.Approvals.ResetAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(2)], GroupIds = [ComputerGroup.ProductionId] });
        var line = await groups.CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Linie 5", Wave = new Optional<Wave?>(Wave.Production, true) });
        await scene.AdvanceAsync(0.1);
        Assert.All(Enumerable.Range(1, 3), n => Assert.Equal(DecisionReason.Approved, scene.ReasonAsync(n, line.Id).Result));
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(2, ComputerGroup.ProductionId)); // nur dort zurückgenommen, und dabei bleibt es
        Assert.Equal(3, (await rules.GetAsync(scene.Server.System, rule.Id)).Decided);

        // Nach einer Änderung gilt die Regel ab jetzt; neue Gruppen bekommen trotzdem, was sie früher freigegeben hat.
        await rules.UpdateAsync(scene.Server.System, rule.Id, new ApprovalRuleInput { Definition = Everywhere() with { DeadlineDays = 5 } }, 1);
        await scene.AdvanceAsync(0.1);
        var next = await groups.CreateAsync(scene.Server.System, new ComputerGroupInput { Name = "Linie 6" });
        await scene.AdvanceAsync(0.1);
        Assert.Equal((DecisionReason.Approved, DecisionReason.Undecided), (await scene.ReasonAsync(1, next.Id), await scene.ReasonAsync(2, ComputerGroup.ProductionId)));
    }

    [DbTheory]
    public async Task A_new_revision_does_not_make_an_old_update_new(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 1);
        scene.Server.Time.Advance(TimeSpan.FromDays(100));
        await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync([Updates(1, 1)[^1].Revised(201), .. Updates(2, 1)]);
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Undecided, DecisionReason.Approved), (await scene.ReasonAsync(1, ComputerGroup.ProductionId), await scene.ReasonAsync(2, ComputerGroup.ProductionId)));
    }

    /// <summary>Bis die Verteilung des Nachfolgers fertig ist, kann sie noch angehalten oder abgebrochen werden. So lange bleibt das alte Update freigegeben.</summary>
    [DbTheory]
    public async Task An_old_approval_stays_until_its_successor_is_distributed(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        await CreateAsync(scene, Everywhere());
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(1, 1));
        await scene.AdvanceAsync();
        await scene.Server.AddUpdatesAsync(Updates(2, 1, supersedes: [Update(1)], classification: FakeCatalog.Updates));
        var rollout = await scene.StartRolloutAsync([2], percent: 0, maxFailed: 0, new RolloutWavePlan(Wave.Test, true, 24));
        scene.Files.Finish(scene.Now);
        await scene.AdvanceAsync(0.1);
        await scene.Rollouts.PauseAsync(scene.Server.System, rollout, (await scene.RolloutAsync(rollout)).Version);
        await scene.AdvanceAsync(0.1);
        Assert.Equal((DecisionReason.Approved, DecisionReason.Paused), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(2, ComputerGroup.TestId)));
        Assert.Empty(await scene.Approvals.ReplacedAsync(scene.Server.System, "de"));

        await scene.Rollouts.ResumeAsync(scene.Server.System, rollout, (await scene.RolloutAsync(rollout)).Version);
        await scene.AdvanceAsync(25);
        Assert.Equal(RolloutState.Finished, (await scene.RolloutAsync(rollout)).State);
        await scene.AdvanceAsync();
        Assert.Equal((null, DecisionReason.Approved), (await scene.ReasonAsync(1, ComputerGroup.TestId), await scene.ReasonAsync(2, ComputerGroup.TestId)));
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, ComputerGroup.PilotId)); // dorthin kam der Nachfolger nicht
    }

    /// <summary>Nach einem Neustart mitten in der Aufnahme sind die schon gespeicherten Revisionen sichtbar. Darüber entscheidet noch nichts von selbst, und keine Welle beginnt.</summary>
    [DbTheory]
    public async Task A_half_imported_catalogue_decides_nothing(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 1);
        await CreateAsync(scene, Everywhere());
        var computer = (await scene.AddComputersAsync(ComputerGroup.TestId, 1))[0];
        var rollout = await scene.StartRolloutAsync([1], percent: 0, maxFailed: 0, new(Wave.Test, true, 1), new(Wave.Pilot, true, 1));
        scene.Files.Finish(scene.Now);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.Get<ICatalogWriter>().ImportAsync(Actor.System(), Updates(2, 1).AsSources());
        await scene.Server.RestartAsync(services: s => s.AddSingleton<IContentFiles>(scene.Files));
        Assert.True((await scene.Server.Get<ICatalog>().GraphAsync()).IsProvisional);
        await scene.AdvanceAsync(2);
        await scene.Server.RunAsync("catalog.cleanup"); // auch das Aufräumen veröffentlicht nichts nebenbei
        await scene.AdvanceAsync();
        Assert.Equal((DecisionReason.Undecided, Wave.Test), (await scene.ReasonAsync(2, ComputerGroup.TestId), (await scene.RolloutAsync(rollout)).Wave));
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        Assert.Contains((await approver.GetAsync("/notices").Ok()).Json["items"]!.AsArray(), n => (string)n!["id"]! == "catalog.unpublished");

        // Anhalten bei Fehlern geht auch jetzt.
        await scene.Server.ReportAsync(computer, [Update(1)], failed: [Update(1)]);
        await scene.AdvanceAsync();
        var stopped = await scene.RolloutAsync(rollout);
        Assert.Equal(RolloutPause.TooManyFailed, stopped.PausedReason);
        await scene.Rollouts.ResumeAsync(scene.Server.System, rollout, stopped.Version);

        await scene.Server.Get<ICatalogWriter>().PublishAsync(Actor.System());
        await scene.AdvanceAsync(2);
        Assert.Equal((DecisionReason.Approved, Wave.Pilot), (await scene.ReasonAsync(2, ComputerGroup.TestId), (await scene.RolloutAsync(rollout)).Wave));
        Assert.DoesNotContain((await (await scene.Server.SignInWithAsync(Permissions.UpdatesApprove)).GetAsync("/notices").Ok()).Json["items"]!.AsArray(), n => (string)n!["id"]! == "catalog.unpublished");
    }

    [DbTheory]
    public async Task The_dry_run_says_what_would_happen_and_changes_nothing(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        await scene.Server.AddUpdatesAsync([.. Updates(1, 5), .. Updates(6, 1, severity: "Low"), .. Updates(7, 1, product: FakeCatalog.ProductB), .. Updates(8, 1, classification: FakeCatalog.Updates), .. Updates(9, 1, supersedes: [Update(5)])]);
        await scene.ApproveAsync([1]);
        await scene.StartRolloutAsync([2]);
        await scene.Approvals.DeclineAsync(scene.Server.System, new DecisionInput { UpdateIds = [Update(3)] });
        await scene.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE catalog_updates SET has_eula = 1 WHERE update_id = @id", new { id = UpdateIds.Text(Update(4)) }));
        var viewer = await scene.Server.SignInWithAsync(Permissions.UpdatesView);
        var preview = (await viewer.PostAsync("/approval-rules/preview", new { products = new[] { FakeCatalog.ProductA }, classifications = new[] { FakeCatalog.Security }, severities = new[] { "critical" }, allGroups = true }).Ok()).Json;

        var effects = preview["items"]!.AsArray().ToDictionary(i => Guid.Parse((string)i!["id"]!), i => (string)i!["effect"]!);
        Assert.Equal(new Dictionary<Guid, string> { [Update(1)] = "alreadyDecided", [Update(2)] = "inRollout", [Update(3)] = "alreadyDecided", [Update(4)] = "eulaRequired", [Update(5)] = "replaced", [Update(9)] = "applies" }, effects);
        Assert.Equal((5, 1, 1), ((int)preview["total"]!, (int)preview["applies"]!, (int)preview["replaced"]!));
        var last = preview["items"]!.AsArray()[^1]!; // Ersetztes steht zuletzt und nennt den Nachfolger
        Assert.Equal((Update(5), Update(9)), (Guid.Parse((string)last["id"]!), Guid.Parse((string)last["replacedBy"]![0]!["id"]!)));
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(9, ComputerGroup.TestId));
    }

    [DbTheory]
    public async Task A_rule_can_start_a_rollout(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind, updates: 0);
        await CreateAsync(scene, new ApprovalRuleDefinition { Classifications = [FakeCatalog.Security], Action = ApprovalRuleAction.Rollout, Rollout = new RolloutPlan { MaxFailed = 3 } });
        var groups = scene.Server.Get<ComputerGroupService>();
        foreach (var id in new[] { ComputerGroup.TestId, ComputerGroup.PilotId, ComputerGroup.ProductionId }) await groups.UpdateAsync(scene.Server.System, id, new ComputerGroupInput { Wave = new Optional<Wave?>(null, true) }, 1);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(1, 2));
        await scene.AdvanceAsync(); // ohne Wellen geschieht nichts, und die Aufgabe scheitert nicht daran
        Assert.Empty((await scene.Rollouts.ListAsync(scene.Server.System, new ListQuery())).Items);

        await groups.UpdateAsync(scene.Server.System, ComputerGroup.TestId, new ComputerGroupInput { Wave = new Optional<Wave?>(Wave.Test, true) }, 2);
        await scene.AdvanceAsync();
        await scene.AdvanceAsync();
        var rollout = Assert.Single((await scene.Rollouts.ListAsync(scene.Server.System, new ListQuery())).Items);
        Assert.Equal((2, "Regel 2026-05-13", 3), (rollout.Updates, rollout.Name, (await scene.RolloutAsync(rollout.Id)).MaxFailed));
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(1, ComputerGroup.TestId));
    }

    [DbTheory]
    public async Task Rules_are_checked_and_start_afresh_when_changed(DatabaseKind kind)
    {
        await using var scene = await ApprovalScene.StartAsync(kind);
        var approver = await scene.Server.SignInWithAsync(Permissions.UpdatesApprove);
        await (await scene.Server.SignInWithAsync(Permissions.UpdatesView)).PostAsync("/approval-rules", new { name = "x" }).Fails(CommonErrors.Forbidden);
        Assert.NotEmpty((await approver.PostAsync("/approval-rules", new { name = "Alles", definition = new { allGroups = true } }).Fails(CommonErrors.Invalid)).FieldErrors("definition.classifications"));
        Assert.NotEmpty((await approver.PostAsync("/approval-rules", new { name = "Alles", definition = new { classifications = new[] { FakeCatalog.Security }, groupIds = new[] { "weg" } } }).Fails(CommonErrors.Invalid)).FieldErrors("definition.groupIds"));

        var definition = new { classifications = new[] { FakeCatalog.Updates }, allGroups = true };
        var rule = (await approver.PostAsync("/approval-rules", new { name = "Regel", enabled = false, definition }).Ok(HttpStatusCode.Created)).Json;
        await approver.PostAsync("/approval-rules", new { name = "REGEL", definition }).Fails(CommonErrors.NameTaken);
        scene.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await scene.Server.AddUpdatesAsync(Updates(4, 1));
        await scene.AdvanceAsync(0.1);
        var changed = (await approver.PutAsync($"/approval-rules/{rule["id"]}", new { version = 1, enabled = true, definition = new { classifications = new[] { FakeCatalog.Security }, allGroups = true } }).Ok()).Json;
        Assert.True((DateTimeOffset)changed["appliesFrom"]! > (DateTimeOffset)rule["appliesFrom"]!);
        await scene.AdvanceAsync();
        Assert.Equal(DecisionReason.Undecided, await scene.ReasonAsync(4, ComputerGroup.TestId)); // kam, als die Regel aus war
        Assert.Equal(4, (int)(await approver.PostAsync($"/approval-rules/{rule["id"]}/run").Ok()).Json["updates"]!);
        await approver.DeleteAsync($"/approval-rules/{rule["id"]}").Ok();
        Assert.Equal(DecisionReason.Approved, await scene.ReasonAsync(4, ComputerGroup.TestId));
    }

    private static ApprovalRuleDefinition Everywhere() => new() { Products = [FakeCatalog.ProductA], Classifications = [FakeCatalog.Security], AllGroups = true };

    private static Task<ApprovalRuleItem> CreateAsync(ApprovalScene scene, ApprovalRuleDefinition definition, string name = "Regel") => scene.Server.Get<ApprovalRuleService>().CreateAsync(scene.Server.System, new ApprovalRuleInput { Name = name, Definition = definition });

    private static string FakeFileOf(int number) => Updates(number, 1).Single(u => u.Files.Count > 0).Files[0].Sha256;
}
