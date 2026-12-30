// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;

namespace Vorrat.Core.Approvals;

/// <summary>Entscheidungen je Gruppe, im Speicher gehalten, bis sich ein Stand ändert oder ein Wartungsfenster beginnt oder endet.</summary>
internal sealed class ApprovalStore(Db db, ICatalog catalog, IStamps stamps, Clock clock) : IApprovals
{
    private readonly ConcurrentDictionary<string, Entry> _groups = new(StringComparer.Ordinal);

    public async Task<GroupDecisions> DecideAsync(string groupId, CancellationToken ct = default)
    {
        var graph = await catalog.GraphAsync(ct);
        var (approvals, groups) = await db.ReadAsync(async r => (await stamps.GetAsync(r, ApprovalTopics.Stamp), await stamps.GetAsync(r, ComputerTopics.GroupStamp)), ct);
        var now = clock.Now;
        var known = _groups.GetValueOrDefault(groupId);
        if (known is not null && known.Facts.Stamp == approvals && known.GroupStamp == groups && known.Facts.Graph.Stamp == graph.Stamp)
        {
            if (known.Decisions.ValidUntil is null || now < known.Decisions.ValidUntil) return known.Decisions;
        }
        else known = null;
        known ??= await db.SnapshotAsync(async r => new Entry(await LoadAsync(r, groupId), await stamps.GetAsync(r, ComputerTopics.GroupStamp), null!), ct);
        known = known with { Decisions = DecisionRules.Decide(known.Facts, now) };
        _groups[groupId] = known;
        return known.Decisions;
    }

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> ApprovedAsync(DbSession session, string groupId)
    {
        var graph = await catalog.GraphAsync(session);
        var rows = await session.QueryAsync<ApprovalRow>(
            "SELECT a.update_id, a.created_at FROM approvals a WHERE a.group_id = @groupId AND a.action = 'install' AND NOT EXISTS (SELECT 1 FROM approvals d WHERE d.update_id = a.update_id AND d.group_id IS NULL)", new { groupId });
        return rows.Select(a => (Id: Guid.Parse(a.UpdateId), a.CreatedAt)).Where(a => graph.Find(a.Id) is { IsOfferable: true }).ToDictionary(a => a.Id, a => a.CreatedAt);
    }

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> UndecidedAsync(DbSession session, string groupId)
    {
        var known = _groups.GetValueOrDefault(groupId);
        var current = known is not null && known.Facts.Stamp == await stamps.GetAsync(session, ApprovalTopics.Stamp) && known.GroupStamp == await stamps.GetAsync(session, ComputerTopics.GroupStamp)
            && known.Facts.Graph.Stamp == await stamps.GetAsync(session, CatalogTopics.Stamp);
        var decisions = current ? known!.Decisions : DecisionRules.Decide(await LoadAsync(session, groupId), clock.Now); // auf Fenster kommt es hier nicht an
        return decisions.Updates.Values.Where(d => d.Reason == DecisionReason.Undecided).ToDictionary(d => d.Update.UpdateId, d => d.Since);
    }

    /// <summary>Fenster und Sperrzeiten je Gruppe; Gruppen ohne beides fehlen.</summary>
    public static async Task<IReadOnlyDictionary<string, MaintenanceSchedule>> SchedulesAsync(DbSession session, IEnumerable<string> groupIds)
    {
        var windows = (await session.QueryAsync<WindowRow>("SELECT * FROM maintenance_windows")).ToLookup(w => w.GroupId, StringComparer.Ordinal);
        var blackouts = await session.QueryAsync<BlackoutRow>("SELECT * FROM maintenance_blackouts");
        return groupIds.ToDictionary(id => id, id => new MaintenanceSchedule([.. windows[id].Select(w => w.ToWindow())], blackouts.Where(b => b.GroupId is null || b.GroupId == id).Select(b => new TimeSlot(b.StartsAt, b.EndsAt))), StringComparer.Ordinal);
    }

    private async Task<DecisionFacts> LoadAsync(DbSession session, string groupId)
    {
        var args = new { groupId };
        var approvals = await session.QueryAsync<ApprovalRow>("SELECT update_id, action, deadline, updated_at, rollout_id FROM approvals WHERE group_id = @groupId", args);
        var declined = await session.QueryAsync<string>("SELECT update_id FROM approvals WHERE group_id IS NULL");
        var rollouts = await session.QueryAsync<RolloutRow>("SELECT * FROM rollouts WHERE state IN ('running', 'paused')");
        var waiting = await session.QueryAsync<ApprovalRow>(
            """
            SELECT u.update_id, MAX(r.created_at) AS created_at FROM rollouts r JOIN rollout_updates u ON u.rollout_id = r.id JOIN rollout_waves w ON w.rollout_id = r.id JOIN computer_groups g ON g.wave = w.wave
            WHERE r.state IN ('running', 'paused') AND w.started_at IS NULL AND g.id = @groupId GROUP BY u.update_id
            """, args);
        var changes = await session.QueryAsync<ChangeRow>("SELECT update_id, MAX(at) AS at FROM approval_changes WHERE group_id IN (@groupId, '') GROUP BY update_id", args);
        return new DecisionFacts
        {
            GroupId = groupId,
            Stamp = await stamps.GetAsync(session, ApprovalTopics.Stamp),
            Graph = await catalog.GraphAsync(session),
            Declined = declined.Select(Guid.Parse).ToHashSet(),
            Approvals = approvals.ToDictionary(a => Guid.Parse(a.UpdateId), a => new ApprovalFact(EnumText.Parse<ApprovalAction>(a.Action), a.Deadline, a.UpdatedAt, a.RolloutId)),
            Rollouts = rollouts.ToDictionary(r => r.Id, r => new RolloutFact(r.Stopped, r.SwitchedAt), StringComparer.Ordinal),
            Waiting = waiting.ToDictionary(w => Guid.Parse(w.UpdateId), w => w.CreatedAt),
            Withdrawn = changes.Where(c => c.UpdateId.Length > 0).ToDictionary(c => Guid.Parse(c.UpdateId), c => c.At),
            Schedule = (await SchedulesAsync(session, [groupId]))[groupId],
            ScheduleChangedAt = changes.FirstOrDefault(c => c.UpdateId.Length == 0)?.At,
        };
    }

    private sealed record Entry(DecisionFacts Facts, long GroupStamp, GroupDecisions Decisions);

    private sealed class ChangeRow
    {
        public string UpdateId { get; set; } = "";
        public DateTimeOffset At { get; set; }
    }
}

/// <summary>Zeile einer Freigabe.</summary>
internal sealed class ApprovalRow
{
    public string Id { get; set; } = "";
    public string UpdateId { get; set; } = "";
    public string? GroupId { get; set; }
    public string Action { get; set; } = "";
    public DateTimeOffset? Deadline { get; set; }
    public string? RolloutId { get; set; }
    public string? RuleId { get; set; }
    public string? Sender { get; set; }
    public string? Reason { get; set; }
    public string? EulaAcceptedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Was andere Module behalten müssen, weil es freigegeben ist oder verteilt wird.</summary>
internal sealed class ApprovalUsage : IContentUsage, ICatalogUsage, IComputerGroupUsage
{
    private const string Wanted = """
        SELECT a.update_id FROM approvals a WHERE a.action = 'install' AND NOT EXISTS (SELECT 1 FROM approvals d WHERE d.update_id = a.update_id AND d.group_id IS NULL)
        UNION SELECT u.update_id FROM rollout_updates u JOIN rollouts r ON r.id = u.rollout_id WHERE r.state IN ('running', 'paused')
        """;

    public async Task<IReadOnlyCollection<Guid>> WantedAsync(DbSession session) => [.. (await session.QueryAsync<string>(Wanted)).Select(Guid.Parse)];

    public async Task<IReadOnlyCollection<Guid>> InUseAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds) =>
        [.. (await tx.QueryAsync<string>($"SELECT update_id FROM ({Wanted}) wanted WHERE update_id {{IN ids}}", new { ids = UpdateIds.List(updateIds) })).Select(Guid.Parse)];

    public async Task<bool> InRolloutAsync(DbTx tx, ComputerGroup group) => group.Wave is { } wave && await tx.ScalarAsync<long>(
        "SELECT COUNT(*) FROM rollout_waves w JOIN rollouts r ON r.id = w.rollout_id WHERE r.state IN ('running', 'paused') AND w.wave = @wave", new { wave = EnumText.Of(wave) }) > 0;
}
