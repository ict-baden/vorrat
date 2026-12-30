// SPDX-License-Identifier: MIT
using System.Text.Json;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using Vorrat.Core.Transfer;

namespace Vorrat.Core.Approvals;

/// <summary>
/// Gibt Freigaben mit in ein Paket, immer als vollständigen Stand: alle Freigaben der übertragenen Updates und alle Ablehnungen. Auf dem anderen Server gelten sie, wo dort noch
/// niemand entschieden hat, und tragen den Absender (<c>approvals.sender</c>). Was er später ändert, ablehnt oder zurücknimmt, ändert genau diese; was dort jemand selbst
/// entschieden hat, bleibt und wird gemeldet. Gruppen werden nach Namen zugeordnet. Verteilungen, Regeln und Wartungsfenster bleiben, wo sie sind.
/// </summary>
internal sealed class ApprovalTransfer(Db db, ICatalog catalog, IComputers computers, ApprovalWriter writer, IEventLog log, ISettings settings, ITexts texts, Clock clock) : ITransferSource
{
    private const int MaxEntries = 100_000;
    private const int MaxNames = 20;

    /// <summary>
    /// Näher darf eine Frist beim Übernehmen nicht sein. Unterwegs vergehen Tage, und eine abgelaufene Frist hieße für Windows: sofort installieren und neu starten.
    /// </summary>
    internal static readonly TimeSpan MinDeadline = TimeSpan.FromDays(1);

    public string Name => "approvals";

    public bool Optional => true;

    public async Task<byte[]?> ExportAsync(IAccess access, TransferScope scope, CancellationToken ct)
    {
        access.Require(Permissions.UpdatesView);
        var (content, any) = await db.ReadAsync(async r =>
        {
            var graph = await catalog.GraphAsync(r);
            var groups = (await computers.GroupsAsync(r)).ToDictionary(g => g.Id, StringComparer.Ordinal);
            // Was gerade angehalten ist, soll auch drüben niemand installieren. Ablehnungen reisen immer mit, auch wenn das Update selbst nicht dabei ist: Der Empfänger kann es von früher haben.
            var rows = await r.QueryAsync<ApprovalRow>(
                """
                SELECT * FROM approvals WHERE (group_id IS NULL OR update_id {IN ids}) AND (rollout_id IS NULL OR rollout_id NOT IN (SELECT id FROM rollouts WHERE state = 'paused')) ORDER BY update_id, group_id
                """, new { ids = UpdateIds.List(scope.UpdateIds) });
            var entries = rows.Where(a => a.GroupId is null ? graph.Find(Guid.Parse(a.UpdateId)) is { IsDeployable: true, IsExpired: false } : groups.ContainsKey(a.GroupId)).Select(a => new Entry(
                Guid.Parse(a.UpdateId), a.GroupId is null ? null : groups[a.GroupId].Name, a.GroupId is null ? null : groups[a.GroupId].NameKey, EnumText.Parse<ApprovalAction>(a.Action), a.Deadline, a.Reason, a.EulaAcceptedBy is not null));
            return (new Content(1, [.. entries]), await r.ScalarAsync<long>("SELECT COUNT(*) FROM approval_history") > 0);
        }, ct);
        // Auch „nichts mehr“ ist eine Nachricht, sobald es einmal etwas gab.
        return content.Entries.Count == 0 && !any ? null : JsonSerializer.SerializeToUtf8Bytes(content, VorratJson.Column);
    }

    public async Task<IReadOnlyList<LocalizedText>> ImportAsync(DbTx tx, IAccess access, TransferSender sender, byte[] content)
    {
        var read = Read(content);
        if (!access.Has(Permissions.UpdatesDecline)) access.Require(Permissions.UpdatesApprove);
        await writer.BeginAsync(tx);
        var plan = await PlanAsync(tx, sender, read);
        if (plan.Set.Count > 0 || plan.Remove.Any(r => r.GroupId is not null)) access.Require(Permissions.UpdatesApprove);
        if (plan.Declined.Count > 0 || plan.Remove.Any(r => r.GroupId is null)) access.Require(Permissions.UpdatesDecline);

        var replaced = plan.Declined.Select(d => d.UpdateId).ToHashSet();
        foreach (var update in plan.Remove.GroupBy(r => Guid.Parse(r.UpdateId)))
        {
            var groupIds = update.Any(r => r.GroupId is null) ? null : update.Select(r => r.GroupId!).ToList();
            await writer.RemoveAsync(tx, replaced.Contains(update.Key) ? null : access.Actor, [update.Key], groupIds);
            if (replaced.Contains(update.Key)) continue; // die Ablehnung spricht für sich
            await writer.KeepFromRulesAsync(tx, [update.Key], groupIds); // auch eine Regel auf diesem Server soll es nicht gleich wieder freigeben
            var changes = new AuditChanges().Add("action", update.Select(r => r.Action).Distinct(), null).Add("groups", plan.Groups.Where(g => update.Any(r => r.GroupId == g.Id)).Select(g => g.Name), []);
            await writer.RecordAsync(tx, access.Actor, "update.reset", update.Key, plan.TitleOf(update.Key), changes);
        }
        foreach (var refusal in plan.Declined) await writer.DeclineAsync(tx, access.Actor, refusal.UpdateId, plan.TitleOf(refusal.UpdateId), refusal.Comment, sender.Fingerprint);
        var without = new HashSet<Guid>();
        foreach (var one in plan.Set.GroupBy(s => (s.Entry.UpdateId, s.Entry.Action, s.Deadline, s.Entry.Comment, s.Entry.EulaAccepted)))
        {
            var (id, action, deadline, comment, eula) = one.Key;
            var outcome = await writer.SetAsync(tx, [id], [.. one.Select(s => s.Group.Id)], new ApprovalOrder(access.Actor, action, deadline) { Comment = comment, AcceptsEula = eula, Sender = sender.Fingerprint });
            if (outcome.Content is { OpenBytes: > 0 }) without.Add(id);
            var changes = new AuditChanges().Add("action", (ApprovalAction?)null, action).Add("groups", null, one.Select(s => s.Group.Name)).Add("deadline", null, deadline);
            await writer.RecordAsync(tx, access.Actor, "update.approved", id, plan.TitleOf(id), changes);
        }

        var hints = new List<LocalizedText> { new("approvals.transfer.imported", Args(("count", plan.Declined.Count + plan.Set.Count))) };
        var stopped = Installing(plan.Remove).Except(plan.Set.Select(s => s.Entry.UpdateId)).Except(plan.Conflicts).Except(plan.Replaced).ToList();
        if (stopped.Count > 0) hints.Add(new LocalizedText("approvals.transfer.stopped", Args(("count", stopped.Count), ("updates", Names(plan, stopped)))));
        if (plan.Late.Count > 0) hints.Add(new LocalizedText("approvals.transfer.deadlineDropped", Args(("count", plan.Late.Count))));
        if (plan.MissingGroups.Count > 0) hints.Add(new LocalizedText("approvals.transfer.groupsMissing", Args(("groups", string.Join(", ", plan.MissingGroups.Take(MaxNames))))));
        if (plan.OpenEulas > 0) hints.Add(new LocalizedText("approvals.transfer.eulaOpen", Args(("count", plan.OpenEulas))));
        // Mit Netz lädt der Server sie jetzt; ohne kann sie nur ein Paket bringen, und der Absender glaubt, sie seien schon hier.
        if (without.Count > 0 && (await settings.GetAsync<UpstreamSettings>(tx)).Mode == OperatingMode.Offline)
        {
            hints.Add(new LocalizedText("approvals.transfer.filesMissing", Args(("count", without.Count), ("updates", Names(plan, without)))));
        }
        if (await WarnAsync(tx, sender, plan, plan.Conflicts) is { } warning) hints.Add(warning);
        return hints;
    }

    /// <summary>Solange niemand den Vorschlag annimmt, verteilt dieser Server weiter, was der Absender gestoppt hat. Das darf nicht nur im Vorschlag stehen.</summary>
    public async Task<IReadOnlyList<LocalizedText>> CompareAsync(DbTx tx, TransferSender sender, byte[] content)
    {
        var plan = await PlanAsync(tx, sender, Read(content));
        return await WarnAsync(tx, sender, plan, [.. Against(plan)]) is { } warning ? [warning] : [];
    }

    /// <summary>Eine Zeile je Entscheidung und Gruppe mit den Artikelnummern; die sind in jeder Sprache gleich.</summary>
    public async Task<IReadOnlyList<LocalizedText>> DescribeAsync(IAccess access, TransferSender? sender, byte[] content, CancellationToken ct)
    {
        var read = Read(content);
        var titles = await catalog.SummariesAsync([.. read.Entries.Select(e => e.UpdateId).Distinct()], "en", ct);
        var lines = read.Entries.Where(e => e.Action != ApprovalAction.Declined || titles.ContainsKey(e.UpdateId)) // Ablehnungen reisen alle mit; hier zählt, was es hier gibt
            .GroupBy(e => (e.Action, Group: e.Group ?? "", e.GroupKey)).OrderBy(g => g.Key.Action).ThenBy(g => g.Key.Group, StringComparer.Ordinal).Take(200).Select(g =>
            {
                var names = g.Select(e => titles.GetValueOrDefault(e.UpdateId) is { } t ? t.Kb is null ? t.Title : "KB" + t.Kb : UpdateIds.Text(e.UpdateId)).Distinct().Order(StringComparer.Ordinal).ToList();
                return new LocalizedText($"approvals.transfer.{(g.Key.Action == ApprovalAction.Declined ? "decline" : g.Key.Action == ApprovalAction.DetectOnly ? "detectOnly" : "approve")}", Args(
                    ("count", names.Count), ("group", texts.Has(g.Key.GroupKey ?? "") ? new LocalizedText(g.Key.GroupKey!) : g.Key.Group), ("updates", Joined(names))));
            }).ToList();
        if (sender is null) return lines;
        var plan = await db.ReadAsync(r => PlanAsync(r, sender, read), ct);
        var withdrawn = Installing(plan.Remove).Except(plan.Declined.Select(d => d.UpdateId)).Except(plan.Conflicts).Except(plan.Set.Select(s => s.Entry.UpdateId)).ToList();
        if (withdrawn.Count > 0) lines.Add(new LocalizedText("approvals.transfer.withdraw", Args(("count", withdrawn.Count), ("updates", Names(plan, withdrawn)))));
        if (plan.Late.Count > 0) lines.Add(new LocalizedText("approvals.transfer.deadlineDropped", Args(("count", plan.Late.Count))));
        if (plan.Conflicts.Count > 0) lines.Add(Conflict(sender, plan, plan.Conflicts));
        return lines;
    }

    /// <summary>Vergleicht den Stand des Absenders mit dem hiesigen, ohne etwas zu ändern.</summary>
    private async Task<Plan> PlanAsync(DbSession session, TransferSender sender, Content read)
    {
        var graph = await catalog.GraphAsync(session);
        var groups = await computers.GroupsAsync(session);
        var named = read.Entries.Select(e => e.UpdateId).Where(id => graph.Find(id) is { IsDeployable: true }).ToHashSet();
        var rows = (await session.QueryAsync<ApprovalRow>("SELECT * FROM approvals WHERE sender = @Fingerprint OR update_id {IN ids} ORDER BY update_id, group_id", new { sender.Fingerprint, ids = UpdateIds.List(named) })).ToLookup(a => Guid.Parse(a.UpdateId));
        var ids = named.Concat(rows.Select(r => r.Key)).ToHashSet();
        var titles = (await session.QueryAsync<TitleRow>("SELECT update_id, title, kb FROM catalog_updates WHERE is_latest = 1 AND update_id {IN ids}", new { ids = UpdateIds.List(ids) })).ToDictionary(t => Guid.Parse(t.UpdateId));
        var eulas = await ApprovalWriter.OpenEulasAsync(session, graph, [.. named]);
        var distributed = (await session.QueryAsync<string>("SELECT u.update_id FROM rollout_updates u JOIN rollouts r ON r.id = u.rollout_id WHERE r.state IN ('running', 'paused') AND u.update_id {IN ids}", new { ids = UpdateIds.List(ids) })).Select(Guid.Parse).ToHashSet();
        var entries = read.Entries.Where(e => titles.ContainsKey(e.UpdateId)).ToLookup(e => e.UpdateId);
        var plan = new Plan(groups, titles);
        var earliest = clock.Now + MinDeadline;
        foreach (var id in ids.Order())
        {
            var own = rows[id].Where(r => r.Sender == sender.Fingerprint).ToList();
            var others = rows[id].Where(r => r.Sender != sender.Fingerprint).ToList();
            if (entries[id].FirstOrDefault(e => e.Action == ApprovalAction.Declined) is { } refusal)
            {
                if (rows[id].Any(r => r.GroupId is null)) continue; // auch hier schon abgelehnt
                plan.Remove.AddRange(own);
                if (others.Count == 0 && !distributed.Contains(id)) plan.Declined.Add(refusal);
                else if (Installing(others).Any() || distributed.Contains(id)) plan.Conflicts.Add(id);
                continue;
            }
            if (others.Any(r => r.GroupId is null)) continue; // hier hat jemand für alle Gruppen abgelehnt
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries[id])
            {
                var group = GroupOf(entry);
                if (group is null) plan.MissingGroups.Add(entry.Group ?? "");
                if (group is null || !wanted.Add(group.Id) || others.Any(r => r.GroupId == group.Id) || graph.Find(id) is not { IsOfferable: true }) continue;
                var old = own.FirstOrDefault(r => r.GroupId == group.Id);
                var deadline = entry.Action == ApprovalAction.Install ? entry.Deadline : null;
                // Eine Frist, die hier schon galt, bleibt auch dann, wenn sie inzwischen abgelaufen ist.
                var late = deadline is not null && deadline != old?.Deadline && deadline < earliest;
                if (late) deadline = null;
                if (old is not null && old.Action == EnumText.Of(entry.Action) && old.Deadline == deadline && old.Reason == entry.Comment) continue;
                if (entry.Action == ApprovalAction.Install && eulas.Contains(id) && !entry.EulaAccepted)
                {
                    plan.OpenEulas++;
                    continue;
                }
                if (late) plan.Late.Add(id);
                plan.Set.Add((entry, group, deadline));
            }
            var gone = own.Where(r => r.GroupId is null || !wanted.Contains(r.GroupId)).ToList(); // steht nicht mehr im Stand des Absenders
            plan.Remove.AddRange(gone);
            if (gone.Count > 0 && gone.All(r => r.GroupId is { } group && Follows(id, group))) plan.Replaced.Add(id);
        }
        return plan;

        // Der Absender gibt in derselben Gruppe einen Nachfolger frei: Dann hat er das alte nicht gestoppt, sondern abgelöst.
        bool Follows(Guid id, string groupId) => graph.Find(id) is { } node && ApprovalService.Successors(node).Any(s => entries[s.UpdateId].Any(e => e.Action == ApprovalAction.Install && GroupOf(e)?.Id == groupId));

        ComputerGroup? GroupOf(Entry entry) => groups.FirstOrDefault(g => entry.GroupKey is not null && g.NameKey == entry.GroupKey) ?? groups.FirstOrDefault(g => NameKey.Of(g.Name) == NameKey.Of(entry.Group));
    }

    /// <summary>Alles, was hier noch installiert wird und beim Absender nicht mehr. Abgelöstes gehört nicht dazu, sonst käme mit jedem monatlichen Paket ein Alarm.</summary>
    private static IEnumerable<Guid> Against(Plan plan) => Installing(plan.Remove).Except(plan.Set.Select(s => s.Entry.UpdateId)).Except(plan.Replaced).Concat(plan.Conflicts).Distinct();

    private static IEnumerable<Guid> Installing(IEnumerable<ApprovalRow> rows) => rows.Where(r => r.Action == EnumText.Of(ApprovalAction.Install)).Select(r => Guid.Parse(r.UpdateId)).Distinct();

    /// <summary>Meldet Widersprüche als Hinweis zum Paket und als Betriebsereignis, damit sie auch jemanden erreichen, der das Paket nicht selbst eingelegt hat.</summary>
    private async Task<LocalizedText?> WarnAsync(DbTx tx, TransferSender sender, Plan plan, IReadOnlyCollection<Guid> updates)
    {
        if (updates.Count == 0) return null;
        var message = Conflict(sender, plan, updates);
        await log.AppendAsync(tx, new OperationalEvent("approvals", ApprovalTopics.TransferConflict, EventSeverity.Warning) { Args = message.Args! });
        return message;
    }

    private static LocalizedText Conflict(TransferSender sender, Plan plan, IReadOnlyCollection<Guid> updates) => new("approvals.transfer.conflict", Args(("count", updates.Count), ("updates", Names(plan, updates)), ("sender", sender.Name)));

    private static string Names(Plan plan, IEnumerable<Guid> ids) => Joined([.. ids.Select(plan.NameOf).Distinct().Order(StringComparer.Ordinal)]);

    private static string Joined(IReadOnlyList<string> names) => string.Join(", ", names.Take(MaxNames)) + (names.Count > MaxNames ? ", …" : "");

    private static Content Read(byte[] content)
    {
        try
        {
            if (JsonSerializer.Deserialize<Content>(content, VorratJson.Column) is { Format: 1, Entries.Count: <= MaxEntries } read) return read;
        }
        catch (JsonException)
        {
            // wie unbekannt
        }
        throw TransferErrors.Unreadable.Error();
    }

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] values) => values.ToDictionary(v => v.Name, v => v.Value);

    private sealed record Content(int Format, IReadOnlyList<Entry> Entries);

    private sealed record Entry(Guid UpdateId, string? Group, string? GroupKey, ApprovalAction Action, DateTimeOffset? Deadline, string? Comment, bool EulaAccepted);

    /// <summary>Was zu tun ist, damit hier gilt, was beim Absender gilt.</summary>
    private sealed record Plan(IReadOnlyList<ComputerGroup> Groups, IReadOnlyDictionary<Guid, TitleRow> Titles)
    {
        public List<Entry> Declined { get; } = [];
        public List<ApprovalRow> Remove { get; } = [];
        public List<(Entry Entry, ComputerGroup Group, DateTimeOffset? Deadline)> Set { get; } = [];

        /// <summary>Beim Absender abgelehnt, hier von jemandem freigegeben: Das bleibt so.</summary>
        public List<Guid> Conflicts { get; } = [];

        /// <summary>Beim Absender nicht mehr freigegeben, weil dort ein Nachfolger an ihre Stelle trat.</summary>
        public HashSet<Guid> Replaced { get; } = [];

        /// <summary>Updates, deren Frist unterwegs abgelaufen ist oder zu nah wäre.</summary>
        public HashSet<Guid> Late { get; } = [];
        public SortedSet<string> MissingGroups { get; } = new(StringComparer.Ordinal);
        public int OpenEulas { get; set; }

        public string TitleOf(Guid id) => Titles.GetValueOrDefault(id)?.Title ?? UpdateIds.Text(id);

        public string NameOf(Guid id) => Titles.GetValueOrDefault(id) is { Kb: { } kb } ? "KB" + kb : TitleOf(id);
    }

    private sealed class TitleRow
    {
        public string UpdateId { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Kb { get; set; }
    }
}
