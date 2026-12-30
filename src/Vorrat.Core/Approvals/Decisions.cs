// SPDX-License-Identifier: MIT
using Vorrat.Core.Catalog;

namespace Vorrat.Core.Approvals;

/// <summary>Eine Freigabe für die Gruppe.</summary>
/// <param name="Action"><see cref="ApprovalAction.Install"/> oder <see cref="ApprovalAction.DetectOnly"/>.</param>
/// <param name="Deadline">Frist.</param>
/// <param name="UpdatedAt">Zuletzt geändert.</param>
/// <param name="RolloutId">Verteilung, aus der sie stammt.</param>
internal sealed record ApprovalFact(ApprovalAction Action, DateTimeOffset? Deadline, DateTimeOffset UpdatedAt, string? RolloutId);

/// <summary>Eine noch nicht beendete Verteilung.</summary>
/// <param name="Stopped">Aus ihr darf gerade niemand installieren.</param>
/// <param name="SwitchedAt">Zuletzt angehalten oder fortgesetzt.</param>
internal sealed record RolloutFact(bool Stopped, DateTimeOffset SwitchedAt);

/// <summary>Alles, wovon die Entscheidungen für eine Gruppe abhängen, außer der Uhrzeit.</summary>
internal sealed record DecisionFacts
{
    public required string GroupId { get; init; }
    public required long Stamp { get; init; }
    public required CatalogGraph Graph { get; init; }
    public IReadOnlySet<Guid> Declined { get; init; } = new HashSet<Guid>();
    public IReadOnlyDictionary<Guid, ApprovalFact> Approvals { get; init; } = new Dictionary<Guid, ApprovalFact>();
    public IReadOnlyDictionary<string, RolloutFact> Rollouts { get; init; } = new Dictionary<string, RolloutFact>();

    /// <summary>Updates offener Verteilungen, deren Welle diese Gruppe noch nicht erreicht hat, mit dem Beginn der Verteilung.</summary>
    public IReadOnlyDictionary<Guid, DateTimeOffset> Waiting { get; init; } = new Dictionary<Guid, DateTimeOffset>();

    /// <summary>Zurückgenommene Entscheidungen und wann.</summary>
    public IReadOnlyDictionary<Guid, DateTimeOffset> Withdrawn { get; init; } = new Dictionary<Guid, DateTimeOffset>();

    public MaintenanceSchedule Schedule { get; init; } = new([], []);

    /// <summary>Wann sich Fenster oder Sperrzeiten zuletzt änderten.</summary>
    public DateTimeOffset? ScheduleChangedAt { get; init; }
}

/// <summary>
/// Welche Updates ersetzt sind. <see cref="CatalogNode.IsSuperseded"/> sagt nur, was Microsoft ersetzt hat. Wer den Nachfolger ablehnt, braucht das alte Update aber weiter, und eine
/// Vorabfassung ersetzt nichts, was fertig ist.
/// </summary>
internal static class Replacements
{
    /// <summary>Alle Updates mit einem anbietbaren Nachfolger, der weder abgelehnt noch eine Vorabfassung ist; eine Vorabfassung ersetzt auch die nächste. Rechenzeit proportional zum Katalog.</summary>
    public static IReadOnlySet<Guid> Of(CatalogGraph graph, IReadOnlySet<Guid> declined)
    {
        var result = new HashSet<Guid>();
        foreach (var beta in new[] { false, true })
        {
            var seen = new HashSet<CatalogNode>();
            var open = new Stack<CatalogNode>(graph.Offerable.Where(n => n.IsBeta == beta && !declined.Contains(n.UpdateId)).SelectMany(n => n.Supersedes));
            while (open.TryPop(out var node))
            {
                if (!seen.Add(node)) continue;
                if (!beta || node.IsBeta) result.Add(node.UpdateId);
                foreach (var older in node.Supersedes) open.Push(older);
            }
        }
        return result;
    }
}

/// <summary>Die Regeln aus <see cref="IApprovals"/> als reine Funktion.</summary>
internal static class DecisionRules
{
    /// <summary>Entscheidungen zu einem Zeitpunkt.</summary>
    public static GroupDecisions Decide(DecisionFacts facts, DateTimeOffset now)
    {
        var schedule = facts.Schedule.At(now);
        var windowSince = Latest(schedule.Since ?? DateTimeOffset.MinValue, facts.ScheduleChangedAt);
        var replaced = Replacements.Of(facts.Graph, facts.Declined);
        var updates = new Dictionary<Guid, UpdateDecision>(facts.Graph.Offerable.Count);
        foreach (var node in facts.Graph.Offerable) // Regel 1
        {
            if (!facts.Declined.Contains(node.UpdateId) && Decide(facts, node, schedule, windowSince, replaced) is { } decision) updates.Add(node.UpdateId, decision); // Regel 2
        }
        return new GroupDecisions
        {
            GroupId = facts.GroupId, Stamp = facts.Stamp, Graph = facts.Graph, ValidUntil = schedule.Until, WindowOpen = schedule.Open, NextWindowAt = schedule.NextOpenAt, Updates = updates,
        };
    }

    private static UpdateDecision? Decide(DecisionFacts facts, CatalogNode node, ScheduleState schedule, DateTimeOffset windowSince, IReadOnlySet<Guid> replaced)
    {
        var withdrawn = facts.Withdrawn.TryGetValue(node.UpdateId, out var at) ? at : (DateTimeOffset?)null;
        if (facts.Approvals.TryGetValue(node.UpdateId, out var approval))
        {
            if (approval.Action == ApprovalAction.DetectOnly) return new UpdateDecision(node, DecisionReason.DetectOnly, null, approval.UpdatedAt); // Regel 4
            var rollout = approval.RolloutId is null ? null : facts.Rollouts.GetValueOrDefault(approval.RolloutId);
            var since = Latest(approval.UpdatedAt, rollout?.SwitchedAt);
            if (rollout is { Stopped: true }) return new UpdateDecision(node, DecisionReason.Paused, null, since); // Regel 3
            since = Latest(since, windowSince);
            return schedule.Open ? new UpdateDecision(node, DecisionReason.Approved, Deadline(approval.Deadline, schedule.Until), since) : new UpdateDecision(node, DecisionReason.WaitingForWindow, null, since);
        }
        if (facts.Waiting.TryGetValue(node.UpdateId, out var started)) return new UpdateDecision(node, DecisionReason.WaitingForWave, null, Latest(started, withdrawn)); // Regel 5
        return replaced.Contains(node.UpdateId) ? null : new UpdateDecision(node, DecisionReason.Undecided, null, Latest(node.ImportedAt, withdrawn)); // Regeln 6 und 7
    }

    /// <summary>
    /// Ist die Frist um, installiert Windows sofort und startet neu, ohne nach seinem Zeitplan oder dem Server zu fragen. Ein Rechner, der sie im Fenster erfährt, täte das also auch mitten in der
    /// Produktion. Deshalb erfährt er sie erst in dem Fenster, in das sie fällt, oder im ersten danach.
    /// </summary>
    private static DateTimeOffset? Deadline(DateTimeOffset? deadline, DateTimeOffset? until) => deadline < (until ?? DateTimeOffset.MaxValue) ? deadline : null;

    private static DateTimeOffset Latest(DateTimeOffset a, DateTimeOffset? b) => b > a ? b.Value : a;
}
