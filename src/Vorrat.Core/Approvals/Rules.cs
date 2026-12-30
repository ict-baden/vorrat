// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Approvals;

/// <summary>Was eine Regel mit passenden Updates macht.</summary>
public enum ApprovalRuleAction
{
    /// <summary>Sofort für Gruppen freigeben.</summary>
    Approve,

    /// <summary>In Wellen verteilen.</summary>
    Rollout,
}

/// <summary>Bedingungen und Folge einer Regel. Alle Bedingungen müssen zutreffen, je Bedingung genügt einer der Werte; eine leere gilt immer.</summary>
public sealed record ApprovalRuleDefinition
{
    /// <summary>Schweregrad für Updates, zu denen Microsoft keinen nennt.</summary>
    public const string NoSeverity = "none";

    /// <summary>Produkte.</summary>
    public IReadOnlyList<Guid> Products { get; init; } = [];

    /// <summary>Klassifikationen.</summary>
    public IReadOnlyList<Guid> Classifications { get; init; } = [];

    /// <summary>Schweregrade: <c>critical</c>, <c>important</c>, <c>moderate</c>, <c>low</c>, <c>none</c>.</summary>
    public IReadOnlyList<string> Severities { get; init; } = [];

    /// <summary>Folge.</summary>
    public ApprovalRuleAction Action { get; init; }

    /// <summary>Beim Freigeben: alle Gruppen, auch später angelegte.</summary>
    public bool AllGroups { get; init; }

    /// <summary>Beim Freigeben: diese Gruppen.</summary>
    public IReadOnlyList<string> GroupIds { get; init; } = [];

    /// <summary>Beim Freigeben: Frist in Tagen.</summary>
    public int? DeadlineDays { get; init; }

    /// <summary>Beim Verteilen: der Plan.</summary>
    public RolloutPlan? Rollout { get; init; }

    /// <summary>Trifft auf ein Update zu. Vorabfassungen gibt keine Regel frei. Ob es ersetzt ist, hängt von den Entscheidungen über den Nachfolger ab, siehe <see cref="RuleEffect.Replaced"/>.</summary>
    internal bool Matches(CatalogNode node) => node is { IsOfferable: true, IsBeta: false }
        && (Products.Count == 0 || node.Products.Any(Products.Contains))
        && (Classifications.Count == 0 || (node.ClassificationId is { } classification && Classifications.Contains(classification)))
        && (Severities.Count == 0 || Severities.Contains(node.Severity ?? NoSeverity));
}

/// <summary>Automatische Regel.</summary>
public sealed record ApprovalRuleItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Bedingungen und Folge.</summary>
    public required ApprovalRuleDefinition Definition { get; init; }

    /// <summary>Von selbst entscheidet sie nur über Updates, die danach zum ersten Mal in den Katalog kamen. Eine neue Revision eines älteren zählt nicht.</summary>
    public required DateTimeOffset AppliesFrom { get; init; }

    /// <summary>So viele Updates hat sie schon entschieden.</summary>
    public required int Decided { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Regel; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record ApprovalRuleInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Eingeschaltet; ohne Angabe ja.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Bedingungen und Folge.</summary>
    public Optional<ApprovalRuleDefinition> Definition { get; init; }
}

/// <summary>Was mit einem passenden Update geschähe.</summary>
public enum RuleEffect
{
    /// <summary>Die Regel gibt es frei oder verteilt es.</summary>
    Applies,

    /// <summary>Bleibt, wie es ist: Es ist schon entschieden oder abgelehnt.</summary>
    AlreadyDecided,

    /// <summary>Bleibt, wie es ist: Eine Verteilung läuft schon.</summary>
    InRollout,

    /// <summary>Bleibt liegen, bis jemand den Lizenzbedingungen zustimmt.</summary>
    EulaRequired,

    /// <summary>
    /// Bleibt liegen, weil ein Nachfolger es in jeder Gruppe der Regel ersetzt: Er ist dort freigegeben, oder dieselbe Regel gibt ihn frei; einer Regel, die verteilt, genügt, dass er gerade verteilt wird. Ein Nachfolger, auf den beides nicht zutrifft, hält
    /// die Regel nicht auf; sonst fehlte ein Sicherheitsupdate, nur weil ein anderes, über das niemand entschieden hat, es mit ablöst.
    /// </summary>
    Replaced,
}

/// <summary>Ein passendes Update in der Vorschau.</summary>
/// <param name="Id">Update.</param>
/// <param name="Title">Titel.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="Severity">Schweregrad.</param>
/// <param name="CreatedAt">Erscheinungsdatum.</param>
/// <param name="Effect">Was geschähe.</param>
/// <param name="ReplacedBy">Bei <see cref="RuleEffect.Replaced"/>: die Nachfolger, die an seine Stelle treten.</param>
public sealed record RuleMatch(Guid Id, string Title, string? Kb, string? Severity, DateTimeOffset? CreatedAt, RuleEffect Effect, IReadOnlyList<UpdateRef>? ReplacedBy);

/// <summary>Vorschau einer Regel auf die vorhandenen Updates.</summary>
/// <param name="Total">Passende Updates ohne die ersetzten.</param>
/// <param name="Applies">Davon entscheidet die Regel über so viele.</param>
/// <param name="Replaced">So viele passen auch, sind aber ersetzt.</param>
/// <param name="Items">Die neuesten, höchstens <see cref="MaxItems"/>; ersetzte zuletzt.</param>
public sealed record RulePreview(int Total, int Applies, int Replaced, IReadOnlyList<RuleMatch> Items)
{
    /// <summary>So viele zeigt die Vorschau.</summary>
    public const int MaxItems = 200;
}

/// <summary>Automatische Regeln: verwalten, ausprobieren, anwenden.</summary>
internal sealed class ApprovalRuleService(
    Db db, ICatalog catalog, IContentFiles files, IComputers computers, ApprovalWriter writer, RolloutService rollouts, IAuditLog audit, IEventHub events, Clock clock, ILogger<ApprovalRuleService> log)
{
    private const string Select = "SELECT r.*, (SELECT COUNT(DISTINCT u.update_id) FROM approval_rule_updates u WHERE u.rule_id = r.id AND u.decided = 1) AS decided FROM approval_rules r";
    private static readonly string[] KnownSeverities = ["critical", "important", "moderate", "low", ApprovalRuleDefinition.NoSeverity];

    public async Task<IReadOnlyList<ApprovalRuleItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        return [.. (await db.ReadAsync(r => r.QueryAsync<Row>($"{Select} ORDER BY r.name_key, r.id"), ct)).Select(Item)];
    }

    public async Task<ApprovalRuleItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        return Item(await db.ReadAsync(r => LoadAsync(r, id, null), ct));
    }

    public async Task<ApprovalRuleItem> CreateAsync(IAccess access, ApprovalRuleInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        var (name, enabled, definition) = Apply(null, input);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            await CheckAsync(tx, definition, name, null);
            var (id, now) = (Ids.New(), clock.UnixMs);
            await tx.ExecuteAsync(
                """
                INSERT INTO approval_rules (id, name, name_key, enabled, definition, applies_from, created_at, created_by, updated_at, updated_by, version)
                VALUES (@id, @name, @key, @enabled, @definition, @now, @now, @by, @now, @by, 1)
                """, new { id, name, key = NameKey.Of(name), enabled, definition = VorratJson.Write(definition), now, by = access.Actor.ToRef().ToColumn() });
            var changes = new AuditChanges().Add("name", null, name).Add("enabled", (bool?)null, enabled).Add("definition", null, definition);
            await RecordAsync(tx, access, "approvalRule.created", id, name, changes);
            return Item(await LoadAsync(tx, id, null));
        }, ct);
    }

    /// <summary>Ändert eine Regel. Eine andere Bedingung und das Einschalten gelten ab jetzt: Was schon im Katalog liegt, entscheidet nur <see cref="RunAsync"/>.</summary>
    public async Task<ApprovalRuleItem> UpdateAsync(IAccess access, string id, ApprovalRuleInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var old = Item(await LoadAsync(tx, id, version));
            var (name, enabled, definition) = Apply(old, input);
            await CheckAsync(tx, definition, name, id);
            var changes = new AuditChanges().Add("name", old.Name, name).Add("enabled", old.Enabled, enabled).Add("definition", old.Definition, definition);
            if (!changes.Any) return old;
            var restarts = changes.Items.Any(c => c.Field == "definition") || (enabled && !old.Enabled);
            await tx.ExecuteOneAsync(
                "UPDATE approval_rules SET name = @name, name_key = @key, enabled = @enabled, definition = @definition, applies_from = @from, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id AND version = @version",
                new { id, version, name, key = NameKey.Of(name), enabled, definition = VorratJson.Write(definition), from = restarts ? clock.Now : old.AppliesFrom, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "approvalRule.updated", id, name, changes);
            return Item(await LoadAsync(tx, id, null));
        }, ct);
    }

    /// <summary>Löscht eine Regel; was sie entschieden hat, bleibt.</summary>
    public async Task DeleteAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var rule = await LoadAsync(tx, id, null);
            await tx.ExecuteOneAsync("DELETE FROM approval_rules WHERE id = @id", new { id });
            await RecordAsync(tx, access, "approvalRule.deleted", id, rule.Name, new AuditChanges());
        }, ct);
    }

    /// <summary>Probelauf auf alle vorhandenen Updates; ändert nichts. Die Regel muss nicht gespeichert sein.</summary>
    public async Task<RulePreview> PreviewAsync(IAccess access, ApprovalRuleDefinition definition, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        definition = Checked(definition);
        var graph = await catalog.GraphAsync(ct);
        var cases = await db.ReadAsync(async r => await ExamineAsync(r, graph, definition, null), ct);
        var shown = cases.OrderBy(m => m.Effect == RuleEffect.Replaced).ThenByDescending(m => m.Node.CreatedAt).ThenBy(m => m.Node.UpdateId).Take(RulePreview.MaxItems).ToList();
        var titles = await catalog.SummariesAsync([.. shown.SelectMany(m => m.ReplacedBy.Append(m.Node)).Select(n => n.UpdateId).Distinct()], language, ct);
        var replaced = cases.Count(m => m.Effect == RuleEffect.Replaced);
        return new RulePreview(cases.Count - replaced, cases.Count(m => m.Effect == RuleEffect.Applies), replaced,
        [
            .. shown.Select(m => new RuleMatch(m.Node.UpdateId, ApprovalWriter.TitleOf(titles, m.Node.UpdateId), titles.GetValueOrDefault(m.Node.UpdateId)?.Kb, m.Node.Severity, m.Node.CreatedAt, m.Effect,
                m.Effect == RuleEffect.Replaced ? [.. m.ReplacedBy.Select(s => new UpdateRef(s.UpdateId, titles.GetValueOrDefault(s.UpdateId)?.Title, titles.GetValueOrDefault(s.UpdateId)?.Kb, s.IsExpired))] : null)),
        ]);
    }

    /// <summary>Wendet eine Regel einmal auf alle vorhandenen Updates an, auch auf ältere und auch, wenn sie ausgeschaltet ist. Liefert die Zahl der Updates.</summary>
    public async Task<int> RunAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        var rule = Item(await db.ReadAsync(r => LoadAsync(r, id, null), ct));
        return await ApplyAsync(rule, access.Actor, everything: true, ct);
    }

    /// <summary>
    /// Wendet alle eingeschalteten Regeln auf neu Hinzugekommenes an und nimmt Freigaben von Regeln zurück, die überall ersetzt sind. Solange der Katalog nur halb aufgenommen ist, ruht beides: Der
    /// Nachfolger eines Updates kann noch fehlen.
    /// </summary>
    public async Task ApplyAllAsync(CancellationToken ct)
    {
        if ((await catalog.GraphAsync(ct)).IsProvisional) return;
        // Ging die Uhr beim Anlegen vor, ruhte die Regel sonst still bis zu jenem Tag.
        const string FromFuture = "applies_from > @ahead";
        var times = new { ahead = clock.Ahead, now = clock.Now };
        if (await db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM approval_rules WHERE {FromFuture}", times), ct) > 0)
        {
            await db.WriteAsync(tx => tx.ExecuteAsync($"UPDATE approval_rules SET applies_from = @now WHERE {FromFuture}", times), ct);
        }
        foreach (var rule in (await db.ReadAsync(r => r.QueryAsync<Row>($"{Select} WHERE r.enabled = 1 ORDER BY r.created_at, r.id"), ct)).Select(Item))
        {
            try
            {
                await ApplyAsync(rule, Actor.System(rule.Name), everything: false, ct);
            }
            catch (ApiException ex) when (ex.Code == ApprovalErrors.NoWaves.Code)
            {
                log.LogWarning("Regel „{Rule}“ verteilt nichts: Keine Gruppe hat eine Welle.", rule.Name); // die Updates bleiben offen und kommen an die Reihe, sobald es eine gibt
            }
        }
        await WithdrawReplacedAsync(ct);
    }

    private async Task<int> ApplyAsync(ApprovalRuleItem rule, Actor actor, bool everything, CancellationToken ct)
    {
        var graph = await catalog.GraphAsync(ct);
        var ids = (await db.ReadAsync(r => CandidatesAsync(r, graph, rule, everything), ct)).Select(c => c.Node.UpdateId).ToList();
        if (ids.Count == 0) return 0;
        var titles = await writer.TitlesAsync(ids, ct);
        var done = 0;
        foreach (var part in ids.Chunk(ApprovalInput.MaxUpdates))
        {
            done += await db.WriteAsync(async tx =>
            {
                await writer.BeginAsync(tx);
                // Noch einmal mit der Sperre: Inzwischen kann jemand entschieden oder die Regel geändert haben.
                if (Item(await LoadAsync(tx, rule.Id, null)).Version != rule.Version) return 0;
                var current = await catalog.GraphAsync(tx);
                if (current.IsProvisional && !everything) return 0;
                var wanted = part.ToHashSet();
                var still = (await CandidatesAsync(tx, current, rule, everything)).Where(c => wanted.Contains(c.Node.UpdateId)).ToList();
                if (still.Count == 0) return 0;
                if (rule.Definition.Action == ApprovalRuleAction.Rollout)
                {
                    var name = still.Count == 1 ? $"{rule.Name}: {ApprovalWriter.TitleOf(titles, still[0].Node.UpdateId)}" : $"{rule.Name} {clock.Now.UtcDateTime:yyyy-MM-dd}";
                    await rollouts.StartAsync(tx, actor, name, [.. still.Select(c => c.Node.UpdateId)], titles, rule.Definition.Rollout ?? new RolloutPlan(), false, rule.Id);
                }
                else
                {
                    var groups = await GroupsAsync(tx, rule.Definition);
                    DateTimeOffset? deadline = rule.Definition.DeadlineDays is { } days ? clock.Now.AddDays(days) : null;
                    // Meist gilt für alle dasselbe; eine neue Gruppe oder ein Nachfolger, der nur in einigen freigegeben ist, macht Unterschiede.
                    foreach (var same in still.GroupBy(c => string.Join(',', c.Groups), StringComparer.Ordinal))
                    {
                        var outcome = await writer.SetAsync(tx, [.. same.Select(c => c.Node.UpdateId)], same.First().Groups, new ApprovalOrder(actor, ApprovalAction.Install, deadline) { RuleId = rule.Id, KeepsExisting = true });
                        foreach (var (id, groupIds) in outcome.Groups)
                        {
                            var changes = new AuditChanges().Add("action", (ApprovalAction?)null, ApprovalAction.Install).Add("groups", null, groups.Where(g => groupIds.Contains(g.Id)).Select(g => g.Name)).Add("deadline", null, deadline);
                            await writer.RecordAsync(tx, actor, "update.approved", id, ApprovalWriter.TitleOf(titles, id), changes, new { rule = rule.Name });
                        }
                    }
                }
                await tx.ExecuteAsync(
                    """
                    INSERT INTO approval_rule_updates (rule_id, update_id, group_id, decided, blocked, at) VALUES (@Id, @update, @group, 1, 1, @now)
                    ON CONFLICT (rule_id, update_id, group_id) DO UPDATE SET decided = 1, blocked = 1, at = excluded.at
                    """, still.SelectMany(c => (rule.Definition.Action == ApprovalRuleAction.Rollout ? [""] : c.Groups).Select(g => new { rule.Id, update = UpdateIds.Text(c.Node.UpdateId), group = g, now = clock.UnixMs })).ToList());
                return still.Count;
            }, ct);
        }
        return done;
    }

    /// <summary>
    /// Freigaben einer Regel, für deren Gruppe auch der Nachfolger freigegeben und geladen ist, braucht niemand mehr. Der Virenschutz bringt jeden Tag mehrere Fassungen; ohne
    /// das trüge jeder Rechner bald tausende mit. Was Menschen freigegeben haben, bleibt; dazu gibt es den Vorschlag <see cref="ApprovalService.ReplacedAsync"/>. Ein Nachfolger aus einer offenen
    /// Verteilung zählt noch nicht. Wird er später abgelehnt oder zurückgenommen, entscheidet die Regel neu über das alte Update.
    /// </summary>
    private async Task WithdrawReplacedAsync(CancellationToken ct)
    {
        var graph = await catalog.GraphAsync(ct);
        var found = await db.ReadAsync(async r => Replaced(graph, await r.QueryAsync<ApprovalRow>("SELECT update_id, group_id FROM approvals WHERE rule_id IS NOT NULL"), await ApprovalService.ApprovedGroupsAsync(r, settled: true)), ct);
        if (found.Count == 0) return;
        var states = await files.StatesAsync([.. found.SelectMany(f => f.Successors).Distinct()], ct);
        var ready = states.Where(s => s.Value.State == ContentState.Ready).Select(s => s.Key).ToHashSet();
        var gone = found.Where(f => f.Successors.Any(ready.Contains)).ToList();
        if (gone.Count == 0) return;
        var titles = await writer.TitlesAsync([.. gone.Select(g => g.UpdateId).Distinct()], ct);
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var approved = await ApprovalService.ApprovedGroupsAsync(tx, settled: true);
            var still = Replaced(await catalog.GraphAsync(tx), await tx.QueryAsync<ApprovalRow>("SELECT update_id, group_id FROM approvals WHERE rule_id IS NOT NULL"), approved)
                .Where(f => f.Successors.Any(ready.Contains)).ToLookup(f => f.UpdateId, f => f.GroupId);
            foreach (var update in still.Where(s => titles.ContainsKey(s.Key)))
            {
                var removed = await writer.RemoveAsync(tx, Actor.System(), [update.Key], [.. update]);
                await tx.ExecuteAsync("UPDATE approval_rule_updates SET blocked = 0 WHERE rule_id = @RuleId AND update_id = @UpdateId AND group_id = @GroupId", removed.Values.SelectMany(r => r).Where(r => r.RuleId is not null).Select(r => new { r.RuleId, r.UpdateId, r.GroupId }).ToList());
                await writer.RecordAsync(tx, Actor.System(), "update.superseded", update.Key, ApprovalWriter.TitleOf(titles, update.Key), new AuditChanges());
            }
        }, ct);
    }

    private static List<(Guid UpdateId, string GroupId, IReadOnlyList<Guid> Successors)> Replaced(CatalogGraph graph, IReadOnlyList<ApprovalRow> byRule, Dictionary<Guid, HashSet<string>> approved)
    {
        var result = new List<(Guid, string, IReadOnlyList<Guid>)>();
        foreach (var update in byRule.GroupBy(a => a.UpdateId, StringComparer.Ordinal))
        {
            if (graph.Find(Guid.Parse(update.Key)) is not { IsSuperseded: true } node) continue;
            var successors = ApprovalService.Successors(node).Select(n => n.UpdateId).Where(approved.ContainsKey).ToList();
            foreach (var groupId in update.Select(a => a.GroupId!))
            {
                List<Guid> own = [.. successors.Where(s => approved[s].Contains(groupId))];
                if (own.Count > 0) result.Add((node.UpdateId, groupId, own));
            }
        }
        return result;
    }

    /// <summary>Updates, über die eine Regel jetzt entscheiden würde, das älteste zuerst.</summary>
    private async Task<IReadOnlyList<RuleCase>> CandidatesAsync(DbSession session, CatalogGraph graph, ApprovalRuleItem rule, bool everything) =>
        [.. (await ExamineAsync(session, graph, rule.Definition, everything ? null : rule)).Where(c => c.Effect == RuleEffect.Applies).OrderBy(c => c.Node.CreatedAt).ThenBy(c => c.Node.UpdateId)];

    /// <summary>
    /// Alle passenden Updates und was mit ihnen geschähe. Mit <paramref name="own"/> nur, worüber diese Regel von selbst entscheiden darf: was seit <see cref="ApprovalRuleItem.AppliesFrom"/> in
    /// den Katalog kam und was sie schon freigegeben hat, für Gruppen, die seither angelegt wurden; nie, was jemand zurückgenommen hat.
    /// </summary>
    private async Task<IReadOnlyList<RuleCase>> ExamineAsync(DbSession session, CatalogGraph graph, ApprovalRuleDefinition definition, ApprovalRuleItem? own)
    {
        var spreads = definition.Action == ApprovalRuleAction.Rollout;
        var groups = (await GroupsAsync(session, definition)).Select(g => g.Id).ToList();
        var marks = own is null ? [] : (await session.QueryAsync<MarkRow>("SELECT update_id, group_id, decided, blocked FROM approval_rule_updates WHERE rule_id = @Id", new { own.Id })).ToDictionary(m => (Guid.Parse(m.UpdateId), m.GroupId));
        var decidedBefore = marks.Where(m => m.Value.Decided).Select(m => m.Key.Item1).ToHashSet();
        var late = own is null || !definition.AllGroups ? [] : (await session.QueryAsync<string>("SELECT id FROM computer_groups WHERE created_at > @AppliesFrom", new { own.AppliesFrom })).ToHashSet(StringComparer.Ordinal);

        var nodes = graph.Offerable.Where(definition.Matches).Where(n => spreads ? May(n, "") : groups.Count == 0 || groups.Any(g => May(n, g))).ToDictionary(n => n.UpdateId);
        if (nodes.Count == 0) return [];
        var ids = new { ids = UpdateIds.List(nodes.Keys) };
        var decided = (await session.QueryAsync<ApprovalRow>("SELECT update_id, group_id FROM approvals WHERE update_id {IN ids}", ids)).GroupBy(a => Guid.Parse(a.UpdateId)).ToDictionary(g => g.Key, g => g.Select(a => a.GroupId ?? "").ToHashSet(StringComparer.Ordinal));
        var spreading = (await session.QueryAsync<string>("SELECT u.update_id FROM rollout_updates u JOIN rollouts r ON r.id = u.rollout_id WHERE r.state IN ('running', 'paused')")).Select(Guid.Parse).ToHashSet();
        var eulas = await ApprovalWriter.OpenEulasAsync(session, graph, nodes.Keys);
        var settled = await ApprovalService.ApprovedGroupsAsync(session, settled: true);
        return [.. nodes.Values.Select(Case)];

        // Zurückgenommenes und schon Entschiedenes nicht noch einmal, Altes nur für neue Gruppen.
        bool May(CatalogNode node, string group) => own is null || (!Blocked(node, "") && (group.Length == 0 || !Blocked(node, group)) && (node.FirstImportedAt > own.AppliesFrom || (late.Contains(group) && decidedBefore.Contains(node.UpdateId))));

        bool Blocked(CatalogNode node, string group) => marks.TryGetValue((node.UpdateId, group), out var mark) && mark.Blocked;

        // Eine Verteilung beginnt nur mit ganz Unentschiedenem; eine Freigabe ergänzt die Gruppen, für die noch niemand entschieden hat.
        bool Undecided(CatalogNode node, string group) => !decided.TryGetValue(node.UpdateId, out var known) || (!spreads && !known.Contains("") && !known.Contains(group));

        // Die Regel gäbe es in dieser Gruppe frei, wenn es nicht ersetzt wäre.
        bool Would(CatalogNode node, string group) => nodes.ContainsKey(node.UpdateId) && !spreading.Contains(node.UpdateId) && !eulas.Contains(node.UpdateId) && Undecided(node, group) && May(node, spreads ? "" : group);

        // Was gerade verteilt wird, ersetzt noch keine Freigabe, aber es begönne auch niemand daneben eine Verteilung des alten.
        CatalogNode? Successor(CatalogNode node, string group) => ApprovalService.Successors(node).FirstOrDefault(s => (spreads && spreading.Contains(s.UpdateId)) || (settled.TryGetValue(s.UpdateId, out var given) && given.Contains(group)) || Would(s, group));

        RuleCase Case(CatalogNode node)
        {
            var successors = node.IsSuperseded ? groups.ToDictionary(g => g, g => Successor(node, g), StringComparer.Ordinal) : [];
            bool Replaced(string group) => successors.GetValueOrDefault(group) is not null;
            if (successors.Count > 0 && groups.All(Replaced)) return new RuleCase(node, RuleEffect.Replaced, [], [.. successors.Values.OfType<CatalogNode>().Distinct()]);
            if (spreading.Contains(node.UpdateId)) return new RuleCase(node, RuleEffect.InRollout, [], []);
            List<string> open = [.. groups.Where(g => Undecided(node, g) && !Replaced(g) && May(node, spreads ? "" : g))];
            if (open.Count == 0 && !(spreads && !decided.ContainsKey(node.UpdateId))) return new RuleCase(node, RuleEffect.AlreadyDecided, [], []); // ohne Wellen scheitert erst der Beginn der Verteilung
            return new RuleCase(node, eulas.Contains(node.UpdateId) ? RuleEffect.EulaRequired : RuleEffect.Applies, open, []);
        }
    }

    /// <summary>Gruppen, um die es geht: bei einer Verteilung alle in ihren Wellen. Gelöschte fehlen einfach.</summary>
    private async Task<IReadOnlyList<ComputerGroup>> GroupsAsync(DbSession session, ApprovalRuleDefinition definition)
    {
        var groups = await computers.GroupsAsync(session);
        if (definition.Action != ApprovalRuleAction.Rollout) return [.. groups.Where(g => definition.AllGroups || definition.GroupIds.Contains(g.Id))];
        var waves = (definition.Rollout ?? new RolloutPlan()).Waves.Select(w => w.Wave).ToHashSet();
        return [.. groups.Where(g => g.Wave is { } wave && waves.Contains(wave))];
    }

    private static (string Name, bool Enabled, ApprovalRuleDefinition Definition) Apply(ApprovalRuleItem? old, ApprovalRuleInput input)
    {
        var validation = new Validation();
        var name = input.Name.HasValue || old is null ? validation.Required("name", input.Name.Value, 100) : old.Name;
        if (!input.Definition.HasValue && old is null) validation.Add("definition", "common.required");
        validation.ThrowIfInvalid();
        return (name, input.Enabled.HasValue ? input.Enabled.Value : old?.Enabled ?? true, input.Definition.HasValue ? Checked(input.Definition.Value) : old!.Definition);
    }

    private static ApprovalRuleDefinition Checked(ApprovalRuleDefinition definition)
    {
        var validation = new Validation();
        definition = definition with { Products = [.. (definition.Products ?? []).Distinct()], Classifications = [.. (definition.Classifications ?? []).Distinct()], Severities = [.. (definition.Severities ?? []).Distinct()], GroupIds = [.. (definition.GroupIds ?? []).Distinct()] };
        if (definition.Products.Count == 0 && definition.Classifications.Count == 0) validation.Add("definition.classifications", "approvals.ruleTooWide");
        foreach (var (field, count) in new[] { ("products", definition.Products.Count), ("classifications", definition.Classifications.Count), ("groupIds", definition.GroupIds.Count) })
        {
            if (count > 500) validation.Add($"definition.{field}", "common.tooMany", ("max", 500));
        }
        if (definition.Severities.Except(KnownSeverities).Any()) validation.Add("definition.severities", "common.unknownValue");
        if (definition.Action == ApprovalRuleAction.Approve)
        {
            if (!definition.AllGroups && definition.GroupIds.Count == 0) validation.Add("definition.groupIds", "common.required");
            if (definition.DeadlineDays is { } days) validation.Range("definition.deadlineDays", days, 0, 365);
            definition = definition with { Rollout = null, GroupIds = definition.AllGroups ? [] : definition.GroupIds };
        }
        else definition = definition with { AllGroups = false, GroupIds = [], DeadlineDays = null, Rollout = (definition.Rollout ?? new RolloutPlan()).Checked(validation, "definition.rollout.") };
        validation.ThrowIfInvalid();
        return definition;
    }

    private async Task CheckAsync(DbTx tx, ApprovalRuleDefinition definition, string name, string? id)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM approval_rules WHERE name_key = @key AND id <> @id", new { key = NameKey.Of(name), id = id ?? "" }) > 0) throw CommonErrors.NameTaken.ForField("name");
        if (definition is { Action: ApprovalRuleAction.Approve, AllGroups: false }) ApprovalService.Select(await computers.GroupsAsync(tx), false, definition.GroupIds, "definition.groupIds");
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, string id, string name, AuditChanges changes)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("approvals", action) { Target = new AuditTarget("approvalRule", id, name), Changes = changes.Items });
        events.PublishAfter(tx, ApprovalTopics.Approvals, new { rule = id });
    }

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<Row>($"{Select} WHERE r.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private static ApprovalRuleItem Item(Row r) => new()
    {
        Id = r.Id, Name = r.Name, Enabled = r.Enabled, Definition = VorratJson.Read<ApprovalRuleDefinition>(r.Definition)!, AppliesFrom = r.AppliesFrom, Decided = r.Decided, UpdatedAt = r.UpdatedAt,
        UpdatedBy = PrincipalRef.FromColumn(r.UpdatedBy), Version = r.Version,
    };

    /// <summary>Ein passendes Update.</summary>
    /// <param name="Node">Update.</param>
    /// <param name="Effect">Was geschähe.</param>
    /// <param name="Groups">Bei <see cref="RuleEffect.Applies"/>: Gruppen, für die noch eine Freigabe fehlt.</param>
    /// <param name="ReplacedBy">Bei <see cref="RuleEffect.Replaced"/>: Nachfolger.</param>
    private sealed record RuleCase(CatalogNode Node, RuleEffect Effect, IReadOnlyList<string> Groups, IReadOnlyList<CatalogNode> ReplacedBy);

    private sealed class MarkRow
    {
        public string UpdateId { get; set; } = "";
        public string GroupId { get; set; } = "";
        public bool Decided { get; set; }
        public bool Blocked { get; set; }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Enabled { get; set; }
        public string Definition { get; set; } = "";
        public DateTimeOffset AppliesFrom { get; set; }
        public int Decided { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public int Version { get; set; }
    }
}
