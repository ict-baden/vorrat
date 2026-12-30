// SPDX-License-Identifier: MIT
using Vorrat.Core.Approvals;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Reports;

/// <summary>Zahl der Rechner je Stand.</summary>
/// <param name="Computers">Alle Rechner.</param>
/// <param name="Current">Aktuell.</param>
/// <param name="Behind">Es fehlt noch etwas.</param>
/// <param name="Failed">Mindestens ein Update ist gescheitert.</param>
/// <param name="Silent">Noch keine Meldung oder verstummt.</param>
public sealed record StandingCounts(int Computers, int Current, int Behind, int Failed, int Silent)
{
    /// <summary>Rechner, die etwas brauchen, worüber für ihre Gruppe niemand entschieden hat; sie zählen daneben bei ihrem Stand.</summary>
    public int Undecided { get; init; }

    /// <summary>Rechner in Gruppen, für die nichts freigegeben ist. Dass sie aktuell sind, hat niemand geprüft; im Anteil zählen sie nicht als aktuell.</summary>
    public int NothingApproved { get; init; }

    /// <summary>Davon solche, die trotzdem bei <see cref="Current"/> stehen, weil nichts verlangt ist.</summary>
    private int Unearned { get; init; }

    /// <summary>
    /// Anteil der aktuellen an allen Rechnern in Prozent, abgerundet: 100 heißt wirklich alle. <c>null</c> ohne Rechner und solange für keinen davon etwas freigegeben ist: Dann gibt es nichts zu messen.
    /// </summary>
    public int? Percent => NothingApproved == Computers ? null : (int)(100L * (Current - Unearned) / Computers);

    internal static StandingCounts Of(GroupStanding group) => new(group.Total, group.Current, group.Behind, group.Failed, group.Silent)
    {
        Undecided = group.Undecided, NothingApproved = group.Approved == 0 ? group.Total : 0, Unearned = group.Approved == 0 ? group.Current : 0,
    };

    internal static StandingCounts Sum(IEnumerable<StandingCounts> counts) => counts.Aggregate(new StandingCounts(0, 0, 0, 0, 0), (a, b) =>
        new StandingCounts(a.Computers + b.Computers, a.Current + b.Current, a.Behind + b.Behind, a.Failed + b.Failed, a.Silent + b.Silent)
        {
            Undecided = a.Undecided + b.Undecided, NothingApproved = a.NothingApproved + b.NothingApproved, Unearned = a.Unearned + b.Unearned,
        });
}

/// <summary>Stand einer Gruppe.</summary>
/// <param name="Group">Gruppe.</param>
/// <param name="Wave">Welle; <c>null</c>: nimmt nicht an Verteilungen teil.</param>
/// <param name="Approved">Freigegebene Updates. Bei 0 heißt „aktuell“ nur, dass nichts verlangt ist.</param>
/// <param name="Counts">Rechner je Stand.</param>
public sealed record GroupStatus(ComputerGroupRef Group, Wave? Wave, int Approved, StandingCounts Counts);

/// <summary>Was jemand ansehen sollte, als Zahlen für die Übersicht.</summary>
/// <param name="UpdatesToDecide">Updates, die mindestens ein Rechner braucht und über die niemand entschieden hat.</param>
/// <param name="RolloutsPaused">Angehaltene Verteilungen.</param>
/// <param name="ComputersUnassigned">Rechner in „Nicht zugeordnet“.</param>
public sealed record ReportAttention(int UpdatesToDecide, int RolloutsPaused, int ComputersUnassigned);

/// <summary>„Sind meine Rechner aktuell?“</summary>
/// <param name="GeneratedAt">Zeitpunkt.</param>
/// <param name="Total">Alle Rechner.</param>
/// <param name="Groups">Je Gruppe in ihrer Reihenfolge, auch solche ohne Rechner.</param>
/// <param name="Attention">Was jemand ansehen sollte.</param>
public sealed record ReportStatus(DateTimeOffset GeneratedAt, StandingCounts Total, IReadOnlyList<GroupStatus> Groups, ReportAttention Attention);

/// <summary>Stand einer Gruppe an einem Tag.</summary>
/// <param name="Id">Kennung der Gruppe; es muss sie nicht mehr geben.</param>
/// <param name="Name">Name an diesem Tag.</param>
/// <param name="Counts">Rechner je Stand.</param>
/// <param name="NameKey">Textschlüssel statt des Namens, siehe <see cref="ComputerGroup.NameKey"/>.</param>
public sealed record DayGroup(string Id, string Name, StandingCounts Counts, string? NameKey);

/// <summary>Stand an einem Tag.</summary>
/// <param name="Day">Tag in der Zeitzone des Servers.</param>
/// <param name="Total">Alle Rechner.</param>
/// <param name="Groups">Je Gruppe.</param>
public sealed record ReportDay(DateOnly Day, StandingCounts Total, IReadOnlyList<DayGroup> Groups);

/// <summary>Stand eines freigegebenen Updates auf den Rechnern der Gruppen, für die es freigegeben ist.</summary>
public sealed record UpdateStatus
{
    /// <summary>Update.</summary>
    public required Guid Id { get; init; }

    /// <summary>Titel in der Sprache des Lesers.</summary>
    public required string Title { get; init; }

    /// <summary>Artikelnummer ohne „KB“.</summary>
    public string? Kb { get; init; }

    /// <summary>Schweregrad.</summary>
    public string? Severity { get; init; }

    /// <summary>Gruppen mit Freigabe.</summary>
    public required int Groups { get; init; }

    /// <summary>Zuerst freigegeben.</summary>
    public required DateTimeOffset ApprovedAt { get; init; }

    /// <summary>Installiert.</summary>
    public required int Installed { get; init; }

    /// <summary>Gescheitert.</summary>
    public required int Failed { get; init; }

    /// <summary>Fehlt noch, ist geladen oder wartet auf den Neustart.</summary>
    public required int Open { get; init; }

    /// <summary>Noch keine Auskunft.</summary>
    public required int Unknown { get; init; }

    /// <summary>Passt nicht; zählt beim Anteil nicht mit.</summary>
    public required int NotApplicable { get; init; }

    /// <summary>Anteil der installierten an den Rechnern, auf die es ankommt, abgerundet; <c>null</c>, wenn es auf keinen ankommt.</summary>
    public int? Percent => Installed + Failed + Open + Unknown is > 0 and var relevant ? (int)(100L * Installed / relevant) : null;

    internal static UpdateStatus Of(Guid id, UpdateSummary? summary, int groups, DateTimeOffset approvedAt, UpdateStateCounts c) => new()
    {
        Id = id, Title = summary?.Title ?? UpdateIds.Text(id), Kb = summary?.Kb, Severity = summary?.Severity, Groups = groups, ApprovedAt = approvedAt,
        Installed = c.Installed, Failed = c.Failed, Open = c.Needed + c.Downloaded + c.InstalledPendingRestart, Unknown = c.Unknown, NotApplicable = c.NotApplicable,
    };

    internal static UpdateStateCounts Sum(IEnumerable<UpdateStateCounts> counts) => counts.Aggregate(new UpdateStateCounts(0, 0, 0, 0, 0, 0, 0), (a, b) => new UpdateStateCounts(
        a.Needed + b.Needed, a.Downloaded + b.Downloaded, a.InstalledPendingRestart + b.InstalledPendingRestart, a.Installed + b.Installed, a.Failed + b.Failed, a.NotApplicable + b.NotApplicable, a.Unknown + b.Unknown));
}

/// <summary>Von Hand eingetragener Grund, warum etwas offen ist.</summary>
/// <param name="Text">Grund.</param>
/// <param name="At">Eingetragen.</param>
/// <param name="By">Von wem.</param>
public sealed record OpenReason(string Text, DateTimeOffset At, PrincipalRef? By);

/// <summary>Stand eines Rechners; gezählt werden nur Updates, die für seine Gruppe freigegeben sind.</summary>
/// <param name="Id">Rechner.</param>
/// <param name="Name">Name.</param>
/// <param name="Group">Gruppe.</param>
/// <param name="Standing">Stand.</param>
/// <param name="Installed">Installiert.</param>
/// <param name="Open">Fehlt noch, ist geladen, wartet auf den Neustart oder ist noch nicht geprüft.</param>
/// <param name="Failed">Gescheitert.</param>
/// <param name="LastSeenAt">Letzte Verbindung.</param>
/// <param name="LastReportAt">Letzte vollständige Meldung.</param>
/// <param name="Reason">Grund für den ganzen Rechner.</param>
public sealed record ComputerStatus(
    string Id, string Name, ComputerGroupRef Group, Standing Standing, int Installed, int Open, int Failed, DateTimeOffset LastSeenAt, DateTimeOffset? LastReportAt, OpenReason? Reason);

/// <summary>Grund eintragen oder entfernen.</summary>
public sealed record ReasonInput
{
    /// <summary>Rechner.</summary>
    public string? ComputerId { get; init; }

    /// <summary>Update; ohne Angabe gilt der Grund für den ganzen Rechner.</summary>
    public Guid? UpdateId { get; init; }

    /// <summary>Grund; leer entfernt ihn.</summary>
    public string? Text { get; init; }
}

/// <summary>Stand je Gruppe, Update und Rechner, Verlauf und Gründe.</summary>
internal sealed class ReportService(Db db, IStandings standings, IApprovals approvals, IComputers computers, ICatalog catalog, IAuditLog audit, ISettings settings, ComputerNotifier notifier, Clock clock)
{
    /// <summary>Stand jetzt.</summary>
    public async Task<ReportStatus> StatusAsync(IAccess access, CancellationToken ct = default)
    {
        RequireAny(access);
        return await db.SnapshotAsync(async r =>
        {
            var groups = await computers.GroupsAsync(r);
            var counts = (await standings.GroupsAsync(r)).ToDictionary(g => g.GroupId, StandingCounts.Of, StringComparer.Ordinal);
            var items = new List<GroupStatus>();
            foreach (var group in groups)
            {
                items.Add(new GroupStatus(Ref(group), group.Wave, (await approvals.ApprovedAsync(r, group.Id)).Count, counts.GetValueOrDefault(group.Id) ?? new StandingCounts(0, 0, 0, 0, 0)));
            }
            return new ReportStatus(clock.Now, StandingCounts.Sum(counts.Values), items, await AttentionAsync(r, groups));
        }, ct);
    }

    private async Task<ReportAttention> AttentionAsync(DbSession session, IReadOnlyList<ComputerGroup> groups)
    {
        var graph = await catalog.GraphAsync(session);
        var decided = (await session.QueryAsync<string>("SELECT DISTINCT update_id FROM approvals UNION SELECT u.update_id FROM rollout_updates u JOIN rollouts r ON r.id = u.rollout_id WHERE r.state IN ('running', 'paused')")).Select(Guid.Parse).ToHashSet();
        var declined = (await session.QueryAsync<string>("SELECT update_id FROM approvals WHERE group_id IS NULL")).Select(Guid.Parse).ToHashSet();
        var replaced = Replacements.Of(graph, declined); // wer den Nachfolger ablehnt, muss über das alte wieder entscheiden
        var open = (await computers.NeededAsync(session)).Count(id => !decided.Contains(id) && !replaced.Contains(id) && graph.Find(id) is { IsOfferable: true });
        return new ReportAttention(open, await session.ScalarAsync<int>("SELECT COUNT(*) FROM rollouts WHERE state = 'paused'"), groups.First(g => g.Id == ComputerGroup.UnassignedId).Computers);
    }

    /// <summary>Tagesstände, der älteste zuerst; der heutige ist der jetzige. Tage, an denen der Server aus war, fehlen.</summary>
    public async Task<IReadOnlyList<ReportDay>> TrendAsync(IAccess access, int days, CancellationToken ct = default)
    {
        RequireAny(access);
        var today = ReportDays.Of(clock.Now, (await settings.GetAsync<GeneralSettings>(ct)).Zone());
        return await db.SnapshotAsync(async r =>
        {
            var groups = await computers.GroupsAsync(r);
            var past = await DaysAsync(r, groups, today.AddDays(1 - days), today.AddDays(-1));
            var known = groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
            return (IReadOnlyList<ReportDay>)[.. past, Day(today, (await standings.GroupsAsync(r)).Select(g => new DayGroup(g.GroupId, known[g.GroupId].Name, StandingCounts.Of(g), known[g.GroupId].NameKey)))];
        }, ct);
    }

    /// <summary>Gespeicherte Tagesstände eines Zeitraums, auf Wunsch nur einer Gruppe.</summary>
    internal static async Task<IReadOnlyList<ReportDay>> DaysAsync(DbSession session, IReadOnlyList<ComputerGroup> groups, DateOnly from, DateOnly to, string? groupId = null)
    {
        var keys = groups.ToDictionary(g => g.Id, g => g.NameKey, StringComparer.Ordinal);
        var rows = await session.QueryAsync<DayRow>($"SELECT * FROM report_standings WHERE day >= @from AND day <= @to{(groupId is null ? "" : " AND group_id = @groupId")} ORDER BY day, group_name, group_id",
            new { from = ReportDays.Text(from), to = ReportDays.Text(to), groupId });
        return [.. rows.GroupBy(d => d.Day).Select(d => Day(DateOnly.ParseExact(d.Key, "yyyy-MM-dd"), d.Select(g => new DayGroup(g.GroupId, g.GroupName, StandingCounts.Of(new GroupStanding(g.GroupId, g.UpToDate, g.Behind, g.Failed, g.Silent) { Approved = g.Approved, Undecided = g.Undecided }), keys.GetValueOrDefault(g.GroupId)))))];
    }

    private static ReportDay Day(DateOnly day, IEnumerable<DayGroup> groups)
    {
        List<DayGroup> list = [.. groups];
        return new ReportDay(day, StandingCounts.Sum(list.Select(g => g.Counts)), list);
    }

    /// <summary>Alle freigegebenen Updates, das mit den meisten offenen Rechnern zuerst.</summary>
    public async Task<IReadOnlyList<UpdateStatus>> UpdatesAsync(IAccess access, string? groupId, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.ReportsView);
        var (approved, counts) = await db.SnapshotAsync(async r =>
        {
            var found = new List<(string GroupId, Guid UpdateId, DateTimeOffset At)>();
            foreach (var group in await GroupsAsync(r, groupId)) found.AddRange((await approvals.ApprovedAsync(r, group.Id)).Select(a => (group.Id, a.Key, a.Value)));
            return (found.ToLookup(a => a.UpdateId), (await computers.CountsAsync(r, [.. found.Select(a => a.UpdateId).Distinct()])).ToDictionary(c => (c.UpdateId, c.GroupId), c => c.Counts));
        }, ct);
        var titles = await catalog.SummariesAsync([.. approved.Select(a => a.Key)], language, ct);
        return
        [
            .. approved.Select(a => UpdateStatus.Of(a.Key, titles.GetValueOrDefault(a.Key), a.Count(), a.Min(g => g.At), UpdateStatus.Sum(a.Select(g => counts.GetValueOrDefault((g.UpdateId, g.GroupId))).OfType<UpdateStateCounts>())))
                .OrderByDescending(u => u.Failed > 0).ThenByDescending(u => u.Failed + u.Open + u.Unknown).ThenByDescending(u => u.ApprovedAt).ThenBy(u => u.Title, StringComparer.Ordinal).ThenBy(u => u.Id),
        ];
    }

    /// <summary>Alle Rechner, die mit Fehlern zuerst.</summary>
    public async Task<IReadOnlyList<ComputerStatus>> ComputersAsync(IAccess access, string? groupId, Standing? standing, CancellationToken ct = default)
    {
        access.Require(Permissions.ReportsView);
        return await db.SnapshotAsync(async r =>
        {
            var result = new List<ComputerStatus>();
            var limits = await StandingLimits.LoadAsync(r, settings, clock);
            var reasons = (await ReasonsAsync(r, groupId)).Where(x => x.Key.UpdateId is null).ToDictionary(x => x.Key.ComputerId, x => x.Value, StringComparer.Ordinal);
            foreach (var group in await GroupsAsync(r, groupId))
            {
                var counts = await computers.ComputerCountsAsync(r, await approvals.ApprovedAsync(r, group.Id), group.Id);
                foreach (var c in await computers.ListAsync(r, group.Id))
                {
                    var all = counts.GetValueOrDefault(c.Id) ?? new ComputerCounts(new UpdateStateCounts(0, 0, 0, 0, 0, 0, 0), 0);
                    var own = all.States;
                    result.Add(new ComputerStatus(c.Id, c.Name, Ref(group), Standings.Of(c, all, limits), own.Installed, own.Needed + own.Downloaded + own.InstalledPendingRestart + own.Unknown, own.Failed, c.LastSeenAt, c.LastReportAt, reasons.GetValueOrDefault(c.Id)));
                }
            }
            return (IReadOnlyList<ComputerStatus>)[.. result.Where(c => standing is null || c.Standing == standing).OrderBy(c => c.Standing switch { Standing.Failed => 0, Standing.Behind => 1, Standing.Silent => 2, _ => 3 }).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id, StringComparer.Ordinal)];
        }, ct);
    }

    /// <summary>Trägt einen Grund ein, ersetzt oder entfernt ihn. Er bleibt, bis ihn jemand entfernt oder der Rechner gelöscht wird; gezeigt wird er nur, solange etwas offen ist.</summary>
    public async Task<OpenReason?> SetReasonAsync(IAccess access, ReasonInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        var validation = new Validation();
        if (string.IsNullOrEmpty(input.ComputerId)) validation.Add("computerId", "common.required");
        var text = validation.Text("text", input.Text, 1000, multiline: true);
        validation.ThrowIfInvalid();
        var title = input.UpdateId is { } id ? (await catalog.SummariesAsync([id], (await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage, ct)).GetValueOrDefault(id)?.Title ?? throw CommonErrors.NotFound.Error() : null;
        var by = access.Actor.ToRef();
        var now = clock.Now;
        return await db.WriteAsync(async tx =>
        {
            var args = new { computer = input.ComputerId, update = input.UpdateId is { } u ? UpdateIds.Text(u) : "", text, now, by = by.ToColumn() };
            var name = await tx.ScalarAsync<string>("SELECT name FROM computers WHERE id = @computer", args) ?? throw CommonErrors.NotFound.Error();
            var old = await tx.ScalarAsync<string>("SELECT reason FROM report_reasons WHERE computer_id = @computer AND update_id = @update", args);
            if (text is null) await tx.ExecuteAsync("DELETE FROM report_reasons WHERE computer_id = @computer AND update_id = @update", args);
            else
            {
                await tx.ExecuteAsync(
                    """
                    INSERT INTO report_reasons (computer_id, update_id, reason, updated_at, updated_by) VALUES (@computer, @update, @text, @now, @by)
                    ON CONFLICT (computer_id, update_id) DO UPDATE SET reason = excluded.reason, updated_at = excluded.updated_at, updated_by = excluded.updated_by
                    """, args);
            }
            var changes = new AuditChanges().Add("reason", old, text);
            if (changes.Any)
            {
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("reports", "report.reasonUpdated") { Target = new AuditTarget("computer", input.ComputerId, name), Changes = changes.Items, Details = title is null ? null : new { update = title } });
                notifier.ComputerAfter(tx, input.ComputerId!);
            }
            return text is null ? null : new OpenReason(text, now, by);
        }, ct);
    }

    /// <summary>Gründe nach Rechner und Update; ohne Update gilt der Grund für den ganzen Rechner.</summary>
    internal static async Task<IReadOnlyDictionary<(string ComputerId, Guid? UpdateId), OpenReason>> ReasonsAsync(DbSession session, string? groupId) => (await session.QueryAsync<ReasonRow>(
            $"SELECT r.* FROM report_reasons r{(groupId is null ? "" : " JOIN computers c ON c.id = r.computer_id AND c.group_id = @groupId")}", new { groupId }))
        .ToDictionary(r => (r.ComputerId, r.UpdateId.Length == 0 ? (Guid?)null : Guid.Parse(r.UpdateId)), r => new OpenReason(r.Reason, r.UpdatedAt, PrincipalRef.FromColumn(r.UpdatedBy)));

    private async Task<IReadOnlyList<ComputerGroup>> GroupsAsync(DbSession session, string? groupId)
    {
        var groups = await computers.GroupsAsync(session);
        if (groupId is null) return groups;
        return groups.FirstOrDefault(g => g.Id == groupId) is { } one ? [one] : throw CommonErrors.NotFound.Error();
    }

    internal static ComputerGroupRef Ref(ComputerGroup group) => new(group.Id, group.Name, group.NameKey);

    private static void RequireAny(IAccess access)
    {
        if (!access.Has(Permissions.ReportsView)) access.Require(Permissions.ComputersView);
    }

    private sealed class DayRow
    {
        public string Day { get; set; } = "";
        public string GroupId { get; set; } = "";
        public string GroupName { get; set; } = "";
        public int UpToDate { get; set; }
        public int Behind { get; set; }
        public int Failed { get; set; }
        public int Silent { get; set; }
        public int Approved { get; set; }
        public int Undecided { get; set; }
    }

    private sealed class ReasonRow
    {
        public string ComputerId { get; set; } = "";
        public string UpdateId { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
