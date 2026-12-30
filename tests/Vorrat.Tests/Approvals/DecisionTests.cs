// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Upstream;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Tests.Approvals;

/// <summary>Die Entscheidung je Update und Gruppe und die Regel, nach der eine Verteilung weitergeht, ohne Datenbank.</summary>
public sealed class DecisionTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Imported = Now.AddDays(-30);
    private static readonly DateTimeOffset Approved = Now.AddDays(-2);

    [Fact]
    public void Undecided_updates_are_only_checked_and_replaced_ones_left_out()
    {
        var graph = Graph(3, supersedes: (2, 1));
        var result = DecisionRules.Decide(Facts(graph), Now);
        Assert.Equal([Id(2), Id(3)], result.Updates.Keys.Order());
        Assert.All(result.Updates.Values, d => Assert.Equal((DecisionReason.Undecided, false, Imported), (d.Reason, d.Install, d.Since)));
        Assert.Equal((true, null, null), (result.WindowOpen, result.ValidUntil, result.NextWindowAt));
    }

    /// <summary>Wer den fehlerhaften Nachfolger ablehnt, muss über das alte Update wieder entscheiden können, und eine Vorabfassung löst nichts Fertiges ab.</summary>
    [Fact]
    public void A_declined_successor_or_a_preview_replaces_nothing()
    {
        var graph = Graph(3, supersedes: (2, 1));
        Assert.Equal([Id(1), Id(3)], DecisionRules.Decide(Facts(graph) with { Declined = new HashSet<Guid> { Id(2) } }, Now).Updates.Keys.Order());
        Assert.Equal([Id(1), Id(2), Id(3)], DecisionRules.Decide(Facts(Graph(3, supersedes: (2, 1), beta: [2])), Now).Updates.Keys.Order());
        Assert.Equal([Id(2), Id(3)], DecisionRules.Decide(Facts(Graph(3, supersedes: (2, 1), beta: [1, 2])), Now).Updates.Keys.Order()); // unter Vorabfassungen schon
    }

    /// <summary>Windows wartet am Ende der Frist weder auf sein Fenster noch auf den Server. Es erfährt sie deshalb erst in dem Fenster, in das sie fällt.</summary>
    [Fact]
    public void A_deadline_after_the_window_is_not_passed_on()
    {
        var weekly = new MaintenanceSchedule([new MaintenanceWindow(4, null, 20 * 60, 120, "UTC")], []); // mittwochs 20 bis 22 Uhr
        Assert.Null(At(weekly, Now.AddDays(3), Now.AddHours(8)));
        Assert.Equal(Now.AddDays(3), At(weekly, Now.AddDays(3), Now.AddDays(7).AddHours(8))); // eine Woche später ist sie um: gleich im Fenster
        Assert.Equal(Now.AddHours(9), At(weekly, Now.AddHours(9), Now.AddHours(8)));
        var blackout = new MaintenanceSchedule([], [new TimeSlot(Now.AddDays(2), Now.AddDays(4))]);
        Assert.Null(At(blackout, Now.AddDays(3), Now));
        Assert.Equal(Now.AddDays(1), At(blackout, Now.AddDays(1), Now));
        Assert.Equal(Now.AddDays(300), At(new MaintenanceSchedule([], []), Now.AddDays(300), Now));

        static DateTimeOffset? At(MaintenanceSchedule schedule, DateTimeOffset deadline, DateTimeOffset now)
        {
            var decision = DecisionRules.Decide(Facts(Graph(1)) with { Approvals = Of(1, ApprovalAction.Install, deadline), Schedule = schedule }, now).Updates[Id(1)];
            Assert.Equal(DecisionReason.Approved, decision.Reason);
            return decision.Deadline;
        }
    }

    [Theory]
    [InlineData(ApprovalAction.Install, DecisionReason.Approved)]
    [InlineData(ApprovalAction.DetectOnly, DecisionReason.DetectOnly)]
    public void An_own_decision_counts_for_replaced_updates_too(ApprovalAction action, DecisionReason expected)
    {
        var graph = Graph(2, supersedes: (2, 1));
        var decision = DecisionRules.Decide(Facts(graph) with { Approvals = Of(1, action, deadline: Now) }, Now).Updates[Id(1)];
        Assert.Equal((expected, Approved, action == ApprovalAction.Install ? Now : null), (decision.Reason, decision.Since, decision.Deadline));
    }

    [Fact]
    public void Declined_beats_every_approval_and_withdrawn_updates_disappear()
    {
        var graph = Graph(2, expired: 2);
        var facts = Facts(graph) with { Approvals = Of(1, ApprovalAction.Install).Concat(Of(2, ApprovalAction.Install)).ToDictionary(), Declined = new HashSet<Guid> { Id(1) } };
        Assert.Empty(DecisionRules.Decide(facts, Now).Updates);
    }

    [Fact]
    public void Outside_the_window_an_approval_waits_and_shows_no_deadline()
    {
        // mittwochs 20 bis 21 Uhr UTC
        var schedule = new MaintenanceSchedule([new MaintenanceWindow(4, null, 20 * 60, 60, "UTC")], []);
        var facts = Facts(Graph(1)) with { Approvals = Of(1, ApprovalAction.Install, deadline: Now.AddDays(-1)), Schedule = schedule };

        var waiting = DecisionRules.Decide(facts, Now);
        Assert.Equal((DecisionReason.WaitingForWindow, null, Approved), (waiting.Updates[Id(1)].Reason, waiting.Updates[Id(1)].Deadline, waiting.Updates[Id(1)].Since)); // die Frist öffnet kein Fenster
        Assert.Equal((false, Now.AddHours(8), Now.AddHours(8)), (waiting.WindowOpen, waiting.ValidUntil, waiting.NextWindowAt));

        var open = DecisionRules.Decide(facts, Now.AddHours(8));
        Assert.Equal((DecisionReason.Approved, Now.AddDays(-1), Now.AddHours(8)), (open.Updates[Id(1)].Reason, open.Updates[Id(1)].Deadline, open.Updates[Id(1)].Since));
        Assert.Equal(Now.AddHours(9), open.ValidUntil);

        var closed = DecisionRules.Decide(facts, Now.AddHours(9));
        Assert.Equal((DecisionReason.WaitingForWindow, Now.AddHours(9)), (closed.Updates[Id(1)].Reason, closed.Updates[Id(1)].Since)); // das Ende des Fensters ist eine Änderung
    }

    [Fact]
    public void A_stopped_rollout_holds_back_only_its_own_approvals()
    {
        var facts = Facts(Graph(2)) with
        {
            Approvals = Of(1, ApprovalAction.Install, rollout: "r").Concat(Of(2, ApprovalAction.Install)).ToDictionary(),
            Rollouts = new Dictionary<string, RolloutFact> { ["r"] = new(true, Now.AddHours(-1)) },
        };
        var stopped = DecisionRules.Decide(facts, Now).Updates;
        Assert.Equal((DecisionReason.Paused, Now.AddHours(-1), DecisionReason.Approved), (stopped[Id(1)].Reason, stopped[Id(1)].Since, stopped[Id(2)].Reason));
        // Fortgesetzt: wieder freigegeben, und zwar seit eben, damit die Rechner davon erfahren.
        var resumed = DecisionRules.Decide(facts with { Rollouts = new Dictionary<string, RolloutFact> { ["r"] = new(false, Now) } }, Now).Updates[Id(1)];
        Assert.Equal((DecisionReason.Approved, Now), (resumed.Reason, resumed.Since));
        // Beendet: Die Verteilung steht nicht mehr zur Auswahl, die Freigabe bleibt.
        Assert.Equal((DecisionReason.Approved, Approved), DecisionRules.Decide(facts with { Rollouts = new Dictionary<string, RolloutFact>() }, Now).Updates[Id(1)] is var d ? (d.Reason, d.Since) : default);
    }

    [Fact]
    public void Later_waves_wait_unless_somebody_decided_for_the_group()
    {
        var graph = Graph(3, supersedes: (3, 1));
        var facts = Facts(graph) with { Waiting = new Dictionary<Guid, DateTimeOffset> { [Id(1)] = Approved, [Id(2)] = Approved }, Approvals = Of(2, ApprovalAction.DetectOnly) };
        var updates = DecisionRules.Decide(facts, Now).Updates;
        Assert.Equal((DecisionReason.WaitingForWave, DecisionReason.DetectOnly), (updates[Id(1)].Reason, updates[Id(2)].Reason)); // auch, wenn es inzwischen ersetzt ist
    }

    /// <summary>Ohne diesen Zeitpunkt behielte Windows eine zurückgenommene Freigabe.</summary>
    [Fact]
    public void A_withdrawn_approval_counts_as_a_change()
    {
        var facts = Facts(Graph(1)) with { Withdrawn = new Dictionary<Guid, DateTimeOffset> { [Id(1)] = Now.AddMinutes(-5) } };
        Assert.Equal((DecisionReason.Undecided, Now.AddMinutes(-5)), DecisionRules.Decide(facts, Now).Updates[Id(1)] is var d ? (d.Reason, d.Since) : default);
        var changed = DecisionRules.Decide(Facts(Graph(1)) with { Approvals = Of(1, ApprovalAction.Install), ScheduleChangedAt = Now.AddMinutes(-3) }, Now).Updates[Id(1)];
        Assert.Equal((DecisionReason.Approved, Now.AddMinutes(-3)), (changed.Reason, changed.Since)); // das letzte Fenster wurde gelöscht
    }

    [Fact]
    public void Deciding_for_thousands_of_updates_is_quick()
    {
        var graph = Graph(4000);
        var facts = Facts(graph) with { Approvals = Enumerable.Range(1, 2000).SelectMany(n => Of(n, ApprovalAction.Install)).ToDictionary(), Schedule = new MaintenanceSchedule([.. Enumerable.Range(0, 10).Select(n => new MaintenanceWindow(127, null, n * 60, 90, "Europe/Berlin"))], []) };
        DecisionRules.Decide(facts, Now);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) DecisionRules.Decide(facts, Now.AddHours(i));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}"); // gemessen: wenige Millisekunden je Aufruf
    }

    [Theory]
    [InlineData(8, 0, 2, 47, true, "Wait")] // Wartezeit läuft noch
    [InlineData(8, 0, 2, 48, true, "Advance")] // genau 80 %
    [InlineData(7, 0, 3, 48, true, "StopTooFew")]
    [InlineData(8, 0, 2, 48, false, "Wait")] // wartet auf jemanden
    [InlineData(9, 1, 0, 48, true, "Advance")] // so viele Fehler sind erlaubt
    [InlineData(8, 2, 0, 1, true, "StopFailed")] // Fehler halten sofort an
    [InlineData(8, 2, 0, 1, false, "StopFailed")]
    [InlineData(0, 0, 0, 48, true, "Advance")] // auf keinen Rechner kommt es an
    public void A_rollout_goes_on_when_time_and_computers_allow(int installed, int failed, int open, int hours, bool automatic, string expected) =>
        Assert.Equal(expected, RolloutRules.Next(new RolloutWavePlan(Wave.Test, automatic, 48), false, 80, 1, Now.AddHours(-hours), new WaveStanding(installed, failed, open, 5), Now).ToString());

    [Fact]
    public void The_last_wave_ends_with_its_time_and_nothing_happens_before_the_wait_began()
    {
        var last = new RolloutWavePlan(Wave.Production, false, 24);
        Assert.Equal(RolloutStep.Finish, RolloutRules.Next(last, true, 80, 0, Now.AddDays(-1), new WaveStanding(1, 0, 9, 0), Now));
        Assert.Equal(RolloutStep.Wait, RolloutRules.Next(last, true, 80, 0, null, new WaveStanding(10, 0, 0, 0), Now));
        Assert.Equal(RolloutStep.StopFailed, RolloutRules.Next(last, true, 80, 0, null, new WaveStanding(9, 1, 0, 0), Now));
        Assert.Equal(99, new WaveStanding(1999, 0, 1, 0).Percent); // nie aufgerundet
    }

    [Fact]
    public void Waiting_starts_when_everybody_could_install()
    {
        var always = new MaintenanceSchedule([], []);
        var wednesday = new MaintenanceSchedule([new MaintenanceWindow(4, null, 20 * 60, 60, "UTC")], []);
        var never = new MaintenanceSchedule([new MaintenanceWindow(4, null, 20 * 60, 60, "Mars/Olympus")], []);
        Assert.Equal(Now, RolloutRules.WaitFrom(Now, Now.AddDays(-1), []));
        Assert.Equal(Now.AddHours(1), RolloutRules.WaitFrom(Now, Now.AddHours(1), [always]));
        Assert.Equal(Now.AddHours(8), RolloutRules.WaitFrom(Now, Now.AddHours(1), [always, wednesday]));
        Assert.Equal(Now.AddDays(7).AddHours(8), RolloutRules.WaitFrom(Now, Now.AddHours(9), [wednesday]));
        Assert.Null(RolloutRules.WaitFrom(Now, null, [always]));
        Assert.Null(RolloutRules.WaitFrom(Now, Now, [always, never]));
    }

    private static DecisionFacts Facts(CatalogGraph graph) => new() { GroupId = "g", Stamp = 1, Graph = graph };

    private static Dictionary<Guid, ApprovalFact> Of(int number, ApprovalAction action, DateTimeOffset? deadline = null, string? rollout = null) => new() { [Id(number)] = new ApprovalFact(action, deadline, Approved, rollout) };

    private static Guid Id(int number) => new($"b0000000-0000-4000-8000-{number:d12}");

    private static CatalogGraph Graph(int count, (int Newer, int Older)? supersedes = null, int expired = 0, int[]? beta = null)
    {
        var nodes = Enumerable.Range(1, count).Select(n => new CatalogNode(n - 1, n, new UpdateIdentity(Id(n), 1), UpdateKind.Software) { IsLatest = true, IsDeployable = true, IsExpired = n == expired, IsBeta = beta?.Contains(n) == true, ImportedAt = Imported }).ToList();
        if (supersedes is var (newer, older)) (nodes[newer - 1].Supersedes, nodes[older - 1].SupersededBy) = ([nodes[older - 1]], [nodes[newer - 1]]);
        return new CatalogGraph(1, nodes).Complete();
    }
}
