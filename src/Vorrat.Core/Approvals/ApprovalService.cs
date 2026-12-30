// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Security;

namespace Vorrat.Core.Approvals;

/// <summary>Freigabe für Gruppen.</summary>
public sealed record ApprovalInput
{
    /// <summary>Größte Zahl von Updates je Aufruf.</summary>
    public const int MaxUpdates = 500;

    /// <summary>Updates.</summary>
    public IReadOnlyList<Guid>? UpdateIds { get; init; }

    /// <summary>Gruppen; nicht zusammen mit <see cref="AllGroups"/>.</summary>
    public IReadOnlyList<string>? GroupIds { get; init; }

    /// <summary>Für alle Gruppen, die es jetzt gibt, auch „Nicht zugeordnet“.</summary>
    public bool AllGroups { get; init; }

    /// <summary><c>install</c> oder <c>detectOnly</c>.</summary>
    public ApprovalAction Action { get; init; } = ApprovalAction.Install;

    /// <summary>Frist: Danach installiert Windows, ohne den Benutzer zu fragen.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Comment { get; init; }

    /// <summary>Stimmt den Lizenzbedingungen aller genannten Updates zu.</summary>
    public bool AcceptEula { get; init; }
}

/// <summary>Updates für Ablehnen und Zurücknehmen.</summary>
public sealed record DecisionInput
{
    /// <summary>Updates.</summary>
    public IReadOnlyList<Guid>? UpdateIds { get; init; }

    /// <summary>Beim Zurücknehmen: nur für diese Gruppen; ohne Angabe für alle, auch eine Ablehnung.</summary>
    public IReadOnlyList<string>? GroupIds { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Comment { get; init; }
}

/// <summary>Freigaben einer Gruppe für eine andere übernehmen.</summary>
public sealed record CopyInput
{
    /// <summary>Gruppe, die sie schon hat.</summary>
    public string? FromGroupId { get; init; }

    /// <summary>Gruppe, die sie bekommen soll.</summary>
    public string? ToGroupId { get; init; }
}

/// <summary>Was eine Freigabe bewirkt hat.</summary>
/// <param name="Changed">Geänderte Entscheidungen, je Update und Gruppe eine.</param>
/// <param name="Content">Dateien, die dafür nötig sind; <c>null</c>, wenn keine angefordert wurden.</param>
public sealed record ApprovalResult(int Changed, ContentRequestResult? Content);

/// <summary>Ein Update, das abgelehnt werden kann, weil überall schon sein Nachfolger freigegeben ist.</summary>
/// <param name="Id">Update.</param>
/// <param name="Title">Titel.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="ReplacedBy">Freigegebene Nachfolger.</param>
/// <param name="Groups">Gruppen, für die es selbst freigegeben ist.</param>
public sealed record ReplacedUpdate(Guid Id, string Title, string? Kb, IReadOnlyList<UpdateRef> ReplacedBy, int Groups);

/// <summary>Eine frühere Entscheidung über ein Update; was zugleich für mehrere Gruppen galt, steht zusammen.</summary>
/// <param name="At">Zeit.</param>
/// <param name="Action"><c>install</c>, <c>detectOnly</c>, <c>declined</c> oder <c>withdrawn</c>.</param>
/// <param name="Groups">Gruppen, die es noch gibt; <c>null</c>: für alle.</param>
/// <param name="Actor">Wer entschieden hat; bei einer Regel ihr Name.</param>
/// <param name="Deadline">Frist.</param>
/// <param name="Rollout">Verteilung, aus der sie stammt.</param>
/// <param name="Comment">Bemerkung.</param>
public sealed record PastDecision(DateTimeOffset At, string Action, IReadOnlyList<ComputerGroupRef>? Groups, PrincipalRef? Actor, DateTimeOffset? Deadline, NamedRef? Rollout, string? Comment);

/// <summary>Entscheidung für eine Gruppe in der API.</summary>
/// <param name="Id">Update.</param>
/// <param name="Title">Titel.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="Reason">Begründung.</param>
/// <param name="Deadline">Frist.</param>
/// <param name="Since">Seit wann.</param>
/// <param name="Content">Zustand der Dateien. Installiert wird erst, wenn sie da sind.</param>
public sealed record GroupDecisionItem(Guid Id, string Title, string? Kb, DecisionReason Reason, DateTimeOffset? Deadline, DateTimeOffset Since, ContentState? Content);

/// <summary>Was für eine Gruppe gerade gilt.</summary>
/// <param name="WindowOpen">Jetzt darf installiert werden.</param>
/// <param name="NextWindowAt">Nächstes Wartungsfenster.</param>
/// <param name="Items">Freigegebene, wartende und angehaltene Updates; Unentschiedenes nur als Zahl.</param>
/// <param name="Undecided">Updates ohne Entscheidung.</param>
public sealed record GroupDecisionList(bool WindowOpen, DateTimeOffset? NextWindowAt, IReadOnlyList<GroupDecisionItem> Items, int Undecided);

/// <summary>Freigeben, ablehnen, zurücknehmen.</summary>
internal sealed class ApprovalService(Db db, ICatalog catalog, IContentFiles files, IComputers computers, IApprovals approvals, ApprovalWriter writer, Clock clock)
{
    public async Task<ApprovalResult> ApproveAsync(IAccess access, ApprovalInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        var validation = new Validation();
        var ids = Checked(validation, input.UpdateIds);
        var comment = validation.Text("comment", input.Comment, 1000, multiline: true);
        if (input.Action == ApprovalAction.Declined) validation.Add("action", "common.unknownValue");
        if (input.Deadline <= clock.Now) validation.Add("deadline", "common.notInFuture");
        if (!input.AllGroups && input.GroupIds is null or { Count: 0 }) validation.Add("groupIds", "common.required");
        if (input is { AllGroups: true, GroupIds.Count: > 0 }) validation.Add("groupIds", "common.unknownValue");
        validation.ThrowIfInvalid();
        var titles = await writer.TitlesAsync(ids, ct);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var groups = Select(await computers.GroupsAsync(tx), input.AllGroups, input.GroupIds, "groupIds");
            await writer.RequireApprovableAsync(tx, ids, titles, input.AcceptEula || input.Action == ApprovalAction.DetectOnly);
            var outcome = await writer.SetAsync(tx, ids, [.. groups.Select(g => g.Id)], new ApprovalOrder(access.Actor, input.Action, input.Deadline) { Comment = comment, AcceptsEula = input.AcceptEula && input.Action == ApprovalAction.Install });
            foreach (var (id, groupIds) in outcome.Groups)
            {
                var changes = new AuditChanges().Add("action", (ApprovalAction?)null, input.Action).Add("groups", null, groups.Where(g => groupIds.Contains(g.Id)).Select(g => g.Name)).Add("deadline", null, input.Deadline);
                await writer.RecordAsync(tx, access.Actor, "update.approved", id, ApprovalWriter.TitleOf(titles, id), changes, comment is null ? null : new { comment });
            }
            return new ApprovalResult(outcome.Groups.Values.Sum(g => g.Count), outcome.Content);
        }, ct);
    }

    /// <summary>Lehnt Updates für alle Gruppen ab. Ihre Freigaben entfallen, und laufende Verteilungen gehen ohne sie weiter.</summary>
    public async Task<ApprovalResult> DeclineAsync(IAccess access, DecisionInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesDecline);
        var validation = new Validation();
        var ids = Checked(validation, input.UpdateIds);
        var comment = validation.Text("comment", input.Comment, 1000, multiline: true);
        if (input.GroupIds is not null) validation.Add("groupIds", "common.unknownValue"); // eine Ablehnung gilt immer für alle
        validation.ThrowIfInvalid();
        var titles = await writer.TitlesAsync(ids, ct);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var graph = await catalog.GraphAsync(tx);
            if (ids.Any(id => graph.Find(id) is not { IsDeployable: true })) throw CommonErrors.NotFound.Error();
            var already = (await tx.QueryAsync<string>("SELECT update_id FROM approvals WHERE group_id IS NULL AND update_id {IN ids}", new { ids = UpdateIds.List(ids) })).Select(Guid.Parse).ToHashSet();
            var added = ids.Where(id => !already.Contains(id)).ToList();
            await writer.RemoveAsync(tx, null, added);
            await RolloutService.WithdrawAsync(tx, added, access.Actor, clock.Now);
            foreach (var id in added) await writer.DeclineAsync(tx, access.Actor, id, ApprovalWriter.TitleOf(titles, id), comment);
            return new ApprovalResult(added.Count, null);
        }, ct);
    }

    /// <summary>
    /// Nimmt Entscheidungen zurück; danach ist es, als hätte niemand entschieden. Für einzelne Gruppen geht das nicht, solange eine Verteilung das Update gerade verteilt:
    /// Sie trüge die Freigabe gleich wieder ein.
    /// </summary>
    public async Task<ApprovalResult> ResetAsync(IAccess access, DecisionInput input, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.UpdatesDecline)) access.Require(Permissions.UpdatesApprove);
        var validation = new Validation();
        var ids = Checked(validation, input.UpdateIds);
        var comment = validation.Text("comment", input.Comment, 1000, multiline: true);
        if (input.GroupIds is { Count: 0 }) validation.Add("groupIds", "common.required");
        validation.ThrowIfInvalid();
        var titles = await writer.TitlesAsync(ids, ct);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var groups = await computers.GroupsAsync(tx);
            if (input.GroupIds is not null)
            {
                Select(groups, false, input.GroupIds, "groupIds");
                await RolloutService.RequireNotInRolloutAsync(tx, ids, titles);
            }
            else if (await RolloutService.WithdrawAsync(tx, ids, access.Actor, clock.Now) > 0) access.Require(Permissions.UpdatesApprove);
            var removed = await writer.RemoveAsync(tx, access.Actor, ids, input.GroupIds, comment);
            await writer.KeepFromRulesAsync(tx, ids, input.GroupIds);
            if (input.GroupIds is not null)
            {
                // Hat es danach keine Gruppe mehr, soll es auch eine neue nicht von einer Regel bekommen.
                var left = (await tx.QueryAsync<string>("SELECT DISTINCT update_id FROM approvals WHERE action = 'install' AND update_id {IN ids}", new { ids = UpdateIds.List(ids) })).Select(Guid.Parse).ToHashSet();
                await writer.KeepFromRulesAsync(tx, [.. ids.Where(id => !left.Contains(id))]);
            }
            foreach (var (id, rows) in removed)
            {
                access.Require(rows.Any(r => r.GroupId is null) ? Permissions.UpdatesDecline : Permissions.UpdatesApprove);
                var changes = new AuditChanges().Add("action", rows.Select(r => r.Action).Distinct(), null).Add("groups", groups.Where(g => rows.Any(r => r.GroupId == g.Id)).Select(g => g.Name), []);
                await writer.RecordAsync(tx, access.Actor, "update.reset", id, ApprovalWriter.TitleOf(titles, id), changes, comment is null ? null : new { comment });
            }
            return new ApprovalResult(removed.Values.Sum(r => r.Count), null);
        }, ct);
    }

    /// <summary>
    /// Übernimmt die Freigaben einer Gruppe für eine andere, vor allem für eine neue: Regeln ergänzen neue Gruppen nur, wenn sie für alle gelten, und beendete Verteilungen gar nicht. Was für die
    /// zweite schon entschieden ist, bleibt; Freigaben aus offenen Verteilungen kommen mit ihrer Welle. Eine Frist, die in weniger als einem Tag um wäre, entfällt, sonst installierte Windows sofort.
    /// </summary>
    public async Task<ApprovalResult> CopyAsync(IAccess access, CopyInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        var validation = new Validation();
        if (string.IsNullOrEmpty(input.FromGroupId)) validation.Add("fromGroupId", "common.required");
        if (string.IsNullOrEmpty(input.ToGroupId)) validation.Add("toGroupId", "common.required");
        else if (input.ToGroupId == input.FromGroupId) validation.Add("toGroupId", "common.unknownValue");
        validation.ThrowIfInvalid();
        const string Source = "SELECT * FROM approvals WHERE group_id = @FromGroupId AND (rollout_id IS NULL OR rollout_id NOT IN (SELECT id FROM rollouts WHERE state IN ('running', 'paused')))";
        var titles = await writer.TitlesAsync([.. (await db.ReadAsync(r => r.QueryAsync<ApprovalRow>(Source, input), ct)).Select(a => Guid.Parse(a.UpdateId))], ct);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var groups = await computers.GroupsAsync(tx);
            var from = Select(groups, false, [input.FromGroupId!], "fromGroupId")[0];
            var to = Select(groups, false, [input.ToGroupId!], "toGroupId")[0];
            var graph = await catalog.GraphAsync(tx);
            var soon = clock.Now.AddDays(1);
            var changed = new List<Guid>();
            // Freigaben einer Regel bleiben ihre: Nur dann nimmt sie sie wieder zurück, wenn der Nachfolger da ist.
            foreach (var part in (await tx.QueryAsync<ApprovalRow>(Source, input)).Where(a => graph.Find(Guid.Parse(a.UpdateId)) is { IsOfferable: true }).GroupBy(a => (a.Action, Deadline: a.Deadline > soon ? a.Deadline : null, a.RuleId, a.Reason)))
            {
                var order = new ApprovalOrder(access.Actor, EnumText.Parse<ApprovalAction>(part.Key.Action), part.Key.Deadline) { RuleId = part.Key.RuleId, Comment = part.Key.Reason, KeepsExisting = true };
                changed.AddRange((await writer.SetAsync(tx, [.. part.Select(a => Guid.Parse(a.UpdateId))], [to.Id], order)).Groups.Keys);
            }
            foreach (var id in changed)
            {
                await writer.RecordAsync(tx, access.Actor, "update.approved", id, ApprovalWriter.TitleOf(titles, id), new AuditChanges().Add("groups", null, new[] { to.Name }), new { source = from.Name });
            }
            return new ApprovalResult(changed.Count, null);
        }, ct);
    }

    /// <summary>
    /// Vorschlag zum Ablehnen: ersetzte Updates, für die in jeder Gruppe mit eigener Freigabe auch ein Nachfolger freigegeben ist. Bis dahin lädt jeder Rechner beides.
    /// </summary>
    public async Task<IReadOnlyList<ReplacedUpdate>> ReplacedAsync(IAccess access, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        var graph = await catalog.GraphAsync(ct);
        var (approved, settled) = await db.ReadAsync(async r => (await ApprovedGroupsAsync(r, settled: false), await ApprovedGroupsAsync(r, settled: true)), ct);
        var found = approved.Keys.Select(graph.Find).OfType<CatalogNode>().Where(n => n is { IsSuperseded: true })
            .Select(n => (Node: n, Successors: Successors(n).Where(s => settled.ContainsKey(s.UpdateId)).ToList()))
            .Where(f => approved[f.Node.UpdateId].All(g => f.Successors.Any(s => settled[s.UpdateId].Contains(g)))).ToList();
        var titles = await catalog.SummariesAsync([.. found.SelectMany(f => f.Successors.Append(f.Node)).Select(n => n.UpdateId).Distinct()], language, ct);
        return
        [
            .. found.OrderByDescending(f => f.Node.CreatedAt).ThenBy(f => f.Node.UpdateId).Select(f => new ReplacedUpdate(f.Node.UpdateId, ApprovalWriter.TitleOf(titles, f.Node.UpdateId), titles.GetValueOrDefault(f.Node.UpdateId)?.Kb,
                [.. f.Successors.OrderByDescending(s => s.CreatedAt).Select(s => new UpdateRef(s.UpdateId, titles.GetValueOrDefault(s.UpdateId)?.Title, titles.GetValueOrDefault(s.UpdateId)?.Kb, s.IsExpired))], approved[f.Node.UpdateId].Count)),
        ];
    }

    /// <summary>Alle Entscheidungen über ein Update, neueste zuerst, auch zurückgenommene; höchstens die letzten 500 Zeilen des Verlaufs.</summary>
    public async Task<IReadOnlyList<PastDecision>> HistoryAsync(IAccess access, Guid updateId, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        var (groups, rows) = await db.ReadAsync(async r => (await computers.GroupsAsync(r), await r.QueryAsync<HistoryRow>(
            """
            SELECT h.at, h.group_id, h.action, h.deadline, h.rollout_id, r.name AS rollout_name, h.comment, h.actor FROM approval_history h LEFT JOIN rollouts r ON r.id = h.rollout_id
            WHERE h.update_id = @id ORDER BY h.at DESC, h.id DESC LIMIT 500
            """, new { id = UpdateIds.Text(updateId) })), ct);
        return
        [
            .. rows.GroupBy(h => (h.At, h.Action, h.Deadline, h.RolloutId, h.Comment, h.Actor)).Select(g => new PastDecision(g.Key.At, g.Key.Action,
                g.Any(h => h.GroupId is null) ? null : [.. groups.Where(x => g.Any(h => h.GroupId == x.Id)).Select(x => new ComputerGroupRef(x.Id, x.Name, x.NameKey))],
                PrincipalRef.FromColumn(g.Key.Actor), g.Key.Deadline, g.Key.RolloutId is null ? null : new NamedRef(g.Key.RolloutId, g.First().RolloutName ?? ""), g.Key.Comment)),
        ];
    }

    private sealed class HistoryRow
    {
        public DateTimeOffset At { get; set; }
        public string? GroupId { get; set; }
        public string Action { get; set; } = "";
        public DateTimeOffset? Deadline { get; set; }
        public string? RolloutId { get; set; }
        public string? RolloutName { get; set; }
        public string? Comment { get; set; }
        public string? Actor { get; set; }
    }

    /// <summary>Was für eine Gruppe jetzt gilt und warum.</summary>
    public async Task<GroupDecisionList> DecisionsAsync(IAccess access, string groupId, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        if ((await computers.GroupsAsync(ct)).All(g => g.Id != groupId)) throw CommonErrors.NotFound.Error();
        var decisions = await approvals.DecideAsync(groupId, ct);
        var shown = decisions.Updates.Values.Where(d => d.Reason != DecisionReason.Undecided).OrderBy(d => d.Reason).ThenByDescending(d => d.Update.CreatedAt).ThenBy(d => d.Update.UpdateId).ToList();
        IReadOnlyCollection<Guid> ids = [.. shown.Select(d => d.Update.UpdateId)];
        var titles = await catalog.SummariesAsync(ids, language, ct);
        var states = await files.StatesAsync(ids, ct);
        return new GroupDecisionList(decisions.WindowOpen, decisions.NextWindowAt,
            [.. shown.Select(d => new GroupDecisionItem(d.Update.UpdateId, ApprovalWriter.TitleOf(titles, d.Update.UpdateId), titles.GetValueOrDefault(d.Update.UpdateId)?.Kb, d.Reason, d.Deadline, d.Since, states.GetValueOrDefault(d.Update.UpdateId)?.State))],
            decisions.Updates.Count - shown.Count);
    }

    /// <summary>
    /// Freigegebene Gruppen je Update. <paramref name="settled"/> lässt Freigaben aus offenen Verteilungen weg: Die können noch angehalten oder abgebrochen werden, und bis dahin ersetzt ein
    /// Nachfolger daraus nichts.
    /// </summary>
    internal static async Task<Dictionary<Guid, HashSet<string>>> ApprovedGroupsAsync(DbSession session, bool settled) => (await session.QueryAsync<ApprovalRow>(
            $"SELECT update_id, group_id FROM approvals WHERE action = 'install'{(settled ? " AND (rollout_id IS NULL OR rollout_id NOT IN (SELECT id FROM rollouts WHERE state IN ('running', 'paused')))" : "")}"))
        .GroupBy(a => a.UpdateId, StringComparer.Ordinal).ToDictionary(g => Guid.Parse(g.Key), g => g.Select(a => a.GroupId!).ToHashSet(StringComparer.Ordinal));

    /// <summary>Alles Anbietbare, das ein Update unmittelbar oder über Zwischenstufen ersetzt, das Nächste zuerst.</summary>
    internal static IEnumerable<CatalogNode> Successors(CatalogNode node)
    {
        var seen = new HashSet<CatalogNode> { node };
        var open = new Queue<CatalogNode>(node.SupersededBy);
        while (open.TryDequeue(out var next))
        {
            if (!seen.Add(next)) continue;
            foreach (var newer in next.SupersededBy) open.Enqueue(newer);
            if (next.IsOfferable) yield return next;
        }
    }

    /// <summary>Gruppen zu einer Anfrage; unbekannte sind ein Fehler am Feld.</summary>
    internal static IReadOnlyList<ComputerGroup> Select(IReadOnlyList<ComputerGroup> groups, bool all, IReadOnlyList<string>? ids, string field)
    {
        if (all) return groups;
        var wanted = (ids ?? []).ToHashSet(StringComparer.Ordinal);
        var found = groups.Where(g => wanted.Contains(g.Id)).ToList();
        return found.Count == wanted.Count ? found : throw new Validation().Add(field, "common.unknownValue").ToException();
    }

    private static List<Guid> Checked(Validation validation, IReadOnlyList<Guid>? ids)
    {
        if (ids is null or { Count: 0 }) validation.Add("updateIds", "common.required");
        else if (ids.Count > ApprovalInput.MaxUpdates) validation.Add("updateIds", "common.tooMany", ("max", ApprovalInput.MaxUpdates));
        return [.. (ids ?? []).Distinct()];
    }
}

/// <summary>Freigaben in Liste und Einzelansicht der Updates.</summary>
internal sealed class ApprovalUpdateExtension(Db db, IComputers computers) : IUpdateExtension
{
    public IReadOnlyList<UpdateFilter> Filters { get; } =
    [
        new("decision", """
            (CASE WHEN EXISTS (SELECT 1 FROM approvals a WHERE a.update_id = u.update_id AND a.action = 'declined') THEN 'declined'
                  WHEN EXISTS (SELECT 1 FROM approvals a WHERE a.update_id = u.update_id AND a.action = 'install') THEN 'approved'
                  WHEN EXISTS (SELECT 1 FROM approvals a WHERE a.update_id = u.update_id AND a.action = 'detectOnly') THEN 'detectOnly' ELSE 'undecided' END) {0}
            """),
        new("approvedFor", "EXISTS (SELECT 1 FROM approvals a WHERE a.update_id = u.update_id AND a.action = 'install' AND a.group_id {0})"),
        new("rollout", "EXISTS (SELECT 1 FROM rollout_updates r WHERE r.update_id = u.update_id AND r.rollout_id {0})"),
    ];

    public async Task AddAsync(IAccess access, IReadOnlyList<UpdateListItem> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var (groups, rows) = await LoadAsync(items.Select(i => i.Id), ct);
        foreach (var item in items) item.Approvals = Summary(groups, rows[UpdateIds.Text(item.Id)]);
    }

    public async Task AddAsync(IAccess access, UpdateDetail update, CancellationToken ct)
    {
        var (groups, rows) = await LoadAsync([update.Id], ct);
        var own = rows[UpdateIds.Text(update.Id)].Where(a => a.GroupId is not null).ToDictionary(a => a.GroupId!, StringComparer.Ordinal);
        update.Approvals = Summary(groups, rows[UpdateIds.Text(update.Id)]) with
        {
            Groups = [.. groups.Select(g => own.TryGetValue(g.Id, out var a) ? new UpdateGroupApproval(g.Id, g.Name, a.Action, a.Deadline, a.CreatedAt, g.NameKey) : new UpdateGroupApproval(g.Id, g.Name, null, null, null, g.NameKey))],
        };
    }

    private Task<(IReadOnlyList<ComputerGroup> Groups, ILookup<string, ApprovalRow> Rows)> LoadAsync(IEnumerable<Guid> ids, CancellationToken ct) => db.ReadAsync(async r =>
        (await computers.GroupsAsync(r), (await r.QueryAsync<ApprovalRow>("SELECT * FROM approvals WHERE update_id {IN ids}", new { ids = UpdateIds.List(ids) })).ToLookup(a => a.UpdateId, StringComparer.Ordinal)), ct);

    private static UpdateApprovals Summary(IReadOnlyList<ComputerGroup> groups, IEnumerable<ApprovalRow> rows)
    {
        var decided = rows.ToList();
        if (decided.Any(a => a.GroupId is null)) return new UpdateApprovals(ApprovalSummary.Declined, 0);
        var approved = decided.Where(a => a.Action == "install").Select(a => a.GroupId).ToHashSet();
        if (approved.Count == 0) return new UpdateApprovals(ApprovalSummary.Undecided, 0);
        // „Nicht zugeordnet“ und andere Gruppen ohne Welle zählen erst mit, wenn dort Rechner sind.
        return new UpdateApprovals(groups.Where(g => g.Wave is not null || g.Computers > 0).All(g => approved.Contains(g.Id)) ? ApprovalSummary.Approved : ApprovalSummary.PartlyApproved, approved.Count);
    }
}
