// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Approvals;

/// <summary>Eine Entscheidung, die eingetragen werden soll.</summary>
/// <param name="Actor">Wer entscheidet.</param>
/// <param name="Action"><see cref="ApprovalAction.Install"/> oder <see cref="ApprovalAction.DetectOnly"/>.</param>
/// <param name="Deadline">Frist.</param>
internal sealed record ApprovalOrder(Actor Actor, ApprovalAction Action, DateTimeOffset? Deadline)
{
    /// <summary>Bemerkung.</summary>
    public string? Comment { get; init; }

    /// <summary>Stimmt den Lizenzbedingungen zu.</summary>
    public bool AcceptsEula { get; init; }

    /// <summary>Aus dieser Verteilung.</summary>
    public string? RolloutId { get; init; }

    /// <summary>Von dieser Regel.</summary>
    public string? RuleId { get; init; }

    /// <summary>Aus einem Paket dieses Absenders (Fingerabdruck).</summary>
    public string? Sender { get; init; }

    /// <summary>Lässt Gruppen aus, für die schon jemand entschieden hat: Automatik überstimmt niemanden.</summary>
    public bool KeepsExisting { get; init; }
}

/// <summary>Was eingetragen wurde.</summary>
/// <param name="Groups">Je Update die Gruppen, für die sich etwas geändert hat.</param>
/// <param name="Content">Angeforderte Dateien; <c>null</c> bei <see cref="ApprovalAction.DetectOnly"/>.</param>
internal sealed record ApprovalOutcome(IReadOnlyDictionary<Guid, IReadOnlyList<string>> Groups, ContentRequestResult? Content);

/// <summary>
/// Schreibt Freigaben, für alle Wege gemeinsam: von Hand, aus Verteilungen, durch Regeln und aus Paketen. Jede Änderung beginnt mit <see cref="BeginAsync"/>.
/// </summary>
internal sealed class ApprovalWriter(ICatalog catalog, IContentFiles files, IStamps stamps, IAuditLog audit, IEventHub events, ISettings settings, Clock clock)
{
    /// <summary>Erhöht den Stand; das reiht zugleich alle Änderungen an Freigaben hintereinander.</summary>
    public Task BeginAsync(DbTx tx) => stamps.BumpAsync(tx, ApprovalTopics.Stamp);

    /// <summary>Titel für Verlauf und Fehler, in der Sprache des Servers. Vor der Transaktion holen.</summary>
    public async Task<IReadOnlyDictionary<Guid, UpdateSummary>> TitlesAsync(IReadOnlyCollection<Guid> updateIds, CancellationToken ct) =>
        await catalog.SummariesAsync(updateIds, (await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage, ct);

    /// <summary>Name eines Updates für Verlauf und Fehler.</summary>
    public static string TitleOf(IReadOnlyDictionary<Guid, UpdateSummary> titles, Guid id) => titles.TryGetValue(id, out var summary) ? summary.Title : UpdateIds.Text(id);

    /// <summary>
    /// Prüft, ob sich diese Updates freigeben lassen: im Katalog, anbietbar, nicht abgelehnt, Lizenz angenommen. Der erste Fehler wird geworfen.
    /// </summary>
    public async Task RequireApprovableAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds, IReadOnlyDictionary<Guid, UpdateSummary> titles, bool acceptsEula)
    {
        var graph = await catalog.GraphAsync(tx);
        foreach (var id in updateIds)
        {
            if (graph.Find(id) is not { IsDeployable: true } node) throw CommonErrors.NotFound.Error();
            if (!node.IsOfferable) throw ApprovalErrors.NotOfferable.With(("title", TitleOf(titles, id)));
        }
        var declined = await tx.FirstAsync<string>("SELECT update_id FROM approvals WHERE group_id IS NULL AND update_id {IN ids}", new { ids = UpdateIds.List(updateIds) });
        if (declined is not null) throw ApprovalErrors.Declined.With(("title", TitleOf(titles, Guid.Parse(declined))));
        if (!acceptsEula && (await OpenEulasAsync(tx, graph, updateIds)).Order().FirstOrDefault() is var open && open != default) throw ApprovalErrors.EulaRequired.With(("title", TitleOf(titles, open)));
    }

    /// <summary>Updates, deren Lizenzbedingungen noch niemand zugestimmt hat, auch wenn nur ein gebündelter Teil welche hat.</summary>
    public static async Task<IReadOnlySet<Guid>> OpenEulasAsync(DbSession session, CatalogGraph graph, IReadOnlyCollection<Guid> updateIds)
    {
        var owners = new Dictionary<int, List<Guid>>();
        foreach (var node in updateIds.Select(graph.Find).OfType<CatalogNode>())
        {
            var closure = graph.Close([node]);
            foreach (var part in closure.Nodes.Where(n => n == node || closure.IsBundleMember(n)))
            {
                if (!owners.TryGetValue(part.RevisionId, out var list)) owners[part.RevisionId] = list = [];
                list.Add(node.UpdateId);
            }
        }
        var result = (await session.QueryAsync<int>("SELECT revision_id FROM catalog_updates WHERE has_eula = 1 AND revision_id {INTS ids}", new { ids = JsonList.OfNumbers(owners.Keys) })).SelectMany(r => owners[r]).ToHashSet();
        if (result.Count > 0)
        {
            var accepted = await session.QueryAsync<string>("SELECT DISTINCT update_id FROM approvals WHERE eula_accepted_by IS NOT NULL AND update_id {IN ids}", new { ids = UpdateIds.List(result) });
            result.ExceptWith(accepted.Select(Guid.Parse));
        }
        return result;
    }

    /// <summary>
    /// Trägt eine Entscheidung für Gruppen ein und fordert die Dateien an. Der Aufrufer schreibt den Systemverlauf.
    /// </summary>
    public async Task<ApprovalOutcome> SetAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds, IReadOnlyCollection<string> groupIds, ApprovalOrder order)
    {
        var now = clock.Now;
        var by = order.Actor.ToRef().ToColumn();
        var existing = (await tx.QueryAsync<ApprovalRow>("SELECT * FROM approvals WHERE group_id IS NOT NULL AND update_id {IN ids}", new { ids = UpdateIds.List(updateIds) })).ToDictionary(a => (Guid.Parse(a.UpdateId), a.GroupId!));
        var changed = new Dictionary<Guid, IReadOnlyList<string>>();
        var action = EnumText.Of(order.Action);
        foreach (var updateId in updateIds.Distinct())
        {
            var groups = new List<string>();
            var accepted = order.AcceptsEula ? by : existing.Where(e => e.Key.Item1 == updateId).Select(e => e.Value.EulaAcceptedBy).FirstOrDefault(e => e is not null);
            foreach (var groupId in groupIds)
            {
                var row = new
                {
                    id = Ids.New(now), update = UpdateIds.Text(updateId), groupId, action, deadline = order.Action == ApprovalAction.Install ? order.Deadline?.ToUnixTimeMilliseconds() : null, order.RolloutId, order.RuleId, order.Sender, comment = order.Comment, accepted, now, by,
                };
                if (!existing.TryGetValue((updateId, groupId), out var old))
                {
                    await tx.ExecuteAsync(
                        """
                        INSERT INTO approvals (id, update_id, group_id, action, deadline, rollout_id, rule_id, sender, reason, eula_accepted_by, created_at, created_by, updated_at, updated_by)
                        VALUES (@id, @update, @groupId, @action, @deadline, @RolloutId, @RuleId, @Sender, @comment, @accepted, @now, @by, @now, @by)
                        """, row);
                }
                else if (order.KeepsExisting || (old.Action == action && old.Deadline?.ToUnixTimeMilliseconds() == row.deadline && old.Reason == order.Comment && old.RolloutId is null && old.RuleId is null && old.Sender == order.Sender)) continue;
                else
                {
                    // Von Hand bestätigt gehört sie nicht mehr zur Verteilung, zur Regel oder zum Absender eines Pakets. „Freigegeben seit“ beginnt nur mit einer anderen Entscheidung neu.
                    await tx.ExecuteAsync(
                        """
                        UPDATE approvals SET action = @action, deadline = @deadline, rollout_id = @RolloutId, rule_id = @RuleId, sender = @Sender, reason = @comment, eula_accepted_by = COALESCE(@accepted, eula_accepted_by),
                            created_at = CASE WHEN action = @action THEN created_at ELSE @now END, updated_at = @now, updated_by = @by
                        WHERE update_id = @update AND group_id = @groupId
                        """, row);
                }
                groups.Add(groupId);
            }
            if (groups.Count > 0) changed[updateId] = groups;
        }
        await RememberAsync(tx, order.Actor, action, changed.SelectMany(c => c.Value.Select(g => (UpdateIds.Text(c.Key), (string?)g))), order.Comment, order);
        Announce(tx, [.. changed.Keys]);
        return new ApprovalOutcome(changed, order.Action == ApprovalAction.Install ? await files.RequestAsync(tx, updateIds) : null);
    }

    /// <summary>Trägt eine Ablehnung für alle Gruppen ein; Freigaben hat der Aufrufer schon entfernt. <paramref name="sender"/>: aus einem Paket dieses Absenders.</summary>
    public async Task DeclineAsync(DbTx tx, Actor actor, Guid updateId, string title, string? comment, string? sender = null)
    {
        await tx.ExecuteAsync("INSERT INTO approvals (id, update_id, action, sender, reason, created_at, created_by, updated_at, updated_by) VALUES (@id, @update, 'declined', @sender, @comment, @now, @by, @now, @by)",
            new { id = Ids.New(), update = UpdateIds.Text(updateId), sender, comment, now = clock.UnixMs, by = actor.ToRef().ToColumn() });
        await RememberAsync(tx, actor, EnumText.Of(ApprovalAction.Declined), [(UpdateIds.Text(updateId), null)], comment);
        await RecordAsync(tx, actor, "update.declined", updateId, title, new AuditChanges(), comment is null ? null : new { comment });
    }

    /// <summary>
    /// Nimmt Freigaben zurück und merkt sich, wann: Ohne Zeile wüsste sonst niemand, dass Rechner davon erfahren müssen. <paramref name="groupIds"/> leer: für alle Gruppen, auch
    /// eine Ablehnung. <paramref name="actor"/> leer: Es folgt gleich eine Ablehnung, die im Nachweis für sich spricht.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ApprovalRow>>> RemoveAsync(DbTx tx, Actor? actor, IReadOnlyCollection<Guid> updateIds, IReadOnlyCollection<string>? groupIds = null, string? comment = null)
    {
        var args = new { ids = UpdateIds.List(updateIds), groups = JsonList.Of(groupIds ?? []) };
        var where = $"update_id {{IN ids}}{(groupIds is null ? "" : " AND group_id {IN groups}")}";
        var rows = await tx.QueryAsync<ApprovalRow>($"SELECT * FROM approvals WHERE {where}", args);
        await tx.ExecuteAsync($"DELETE FROM approvals WHERE {where}", args);
        await WithdrawnAsync(tx, actor, rows, comment);
        Announce(tx, updateIds);
        return rows.GroupBy(r => Guid.Parse(r.UpdateId)).ToDictionary(g => g.Key, g => (IReadOnlyList<ApprovalRow>)[.. g]);
    }

    /// <summary>Vermerkt gelöschte Freigaben für Windows und für den Nachweis.</summary>
    public async Task WithdrawnAsync(DbTx tx, Actor? actor, IReadOnlyCollection<ApprovalRow> rows, string? comment = null)
    {
        foreach (var row in rows) await ChangedAsync(tx, row.GroupId ?? "", row.UpdateId);
        if (actor is not null) await RememberAsync(tx, actor, Withdrawn, rows.Select(r => (r.UpdateId, r.GroupId)), comment);
    }

    /// <summary>
    /// Hält alle Regeln davon ab, über diese Updates noch einmal von selbst zu entscheiden: Was jemand zurücknimmt, soll auch keine andere passende Regel eine Minute später wieder freigeben.
    /// </summary>
    /// <param name="tx">Transaktion.</param>
    /// <param name="updateIds">Updates.</param>
    /// <param name="groupIds">Gruppen; leer: alle, auch später angelegte.</param>
    public Task KeepFromRulesAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds, IReadOnlyCollection<string>? groupIds = null) => tx.ExecuteAsync(
        """
        INSERT INTO approval_rule_updates (rule_id, update_id, group_id, decided, blocked, at) SELECT r.id, @update, @group, 0, 1, @now FROM approval_rules r WHERE 1 = 1
        ON CONFLICT (rule_id, update_id, group_id) DO UPDATE SET blocked = 1, at = excluded.at
        """, updateIds.SelectMany(u => (groupIds ?? [""]).Select(g => new { update = UpdateIds.Text(u), group = g, now = clock.UnixMs })).ToList());

    /// <summary>Wert von <c>approval_history.action</c> für zurückgenommene Entscheidungen.</summary>
    public const string Withdrawn = "withdrawn";

    private Task RememberAsync(DbTx tx, Actor actor, string action, IEnumerable<(string UpdateId, string? GroupId)> decisions, string? comment, ApprovalOrder? order = null) => tx.ExecuteAsync(
        """
        INSERT INTO approval_history (id, at, update_id, group_id, action, deadline, rollout_id, rule_id, comment, actor)
        VALUES (@id, @now, @UpdateId, @GroupId, @action, @deadline, @RolloutId, @RuleId, @comment, @by)
        """, decisions.Select(d => new { id = Ids.New(clock.Now), now = clock.UnixMs, d.UpdateId, d.GroupId, action, deadline = order?.Deadline?.ToUnixTimeMilliseconds(), order?.RolloutId, order?.RuleId, comment, by = actor.ToRef().ToColumn() }).ToList());

    /// <summary>Vermerkt eine Änderung, siehe Tabelle <c>approval_changes</c>.</summary>
    public Task ChangedAsync(DbTx tx, string groupId, string updateId) => tx.ExecuteAsync(
        "INSERT INTO approval_changes (group_id, update_id, at) VALUES (@groupId, @updateId, @now) ON CONFLICT (group_id, update_id) DO UPDATE SET at = excluded.at", new { groupId, updateId, now = clock.UnixMs });

    /// <summary>Meldet geänderte Freigaben an die Oberfläche; bei vielen nur, dass es viele sind.</summary>
    public void Announce(DbTx tx, IReadOnlyCollection<Guid> updateIds)
    {
        if (updateIds.Count == 1) events.PublishAfter(tx, ApprovalTopics.Approvals, new { update = updateIds.First() });
        else if (updateIds.Count > 1) events.PublishAfter(tx, ApprovalTopics.Approvals, new { updates = updateIds.Count });
    }

    /// <summary>Eintrag im Systemverlauf zu einem Update.</summary>
    public Task RecordAsync(DbTx tx, Actor actor, string action, Guid updateId, string title, AuditChanges changes, object? details = null) =>
        audit.AppendAsync(tx, actor, new AuditEntry("approvals", action) { Target = new AuditTarget("update", UpdateIds.Text(updateId), title), Changes = changes.Items, Details = details });
}
