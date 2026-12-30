// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;
using Vorrat.Protocol;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Serving;

/// <summary>Rechnet je Gruppe aus, was ihre Rechner bekommen, und behält es, bis sich etwas ändert.</summary>
internal sealed class ServingPlanner(Db db, IStamps stamps, ISettings settings, IApprovals approvals, IContentFiles contents, Clock clock, ILogger<ServingPlanner> log) : IServingPlan
{
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    public async Task<ServingPlan> PlanAsync(string groupId, CancellationToken ct = default)
    {
        var slot = _slots.GetOrAdd(groupId, _ => new Slot());
        var version = await VersionAsync(ct);
        if (Valid(slot, version) is { } cached) return cached;
        await slot.Gate.WaitAsync(ct);
        try
        {
            // Der Stand wird vor dem Rechnen gelesen: Ändert sich dabei etwas, rechnet die nächste Anfrage noch einmal.
            version = await VersionAsync(ct);
            if (Valid(slot, version) is { } done) return done;
            var plan = await BuildAsync(groupId, ct);
            slot.Current = new Entry(version, plan);
            return plan;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private ServingPlan? Valid(Slot slot, PlanVersion version) =>
        slot.Current is { } entry && entry.Version == version && (entry.Plan.ValidUntil is not { } until || clock.Now < until) ? entry.Plan : null;

    private async Task<PlanVersion> VersionAsync(CancellationToken ct)
    {
        var offline = await IsOfflineAsync(ct);
        return await db.ReadAsync(async r => new PlanVersion(await stamps.GetAsync(r, CatalogTopics.Stamp), await stamps.GetAsync(r, ApprovalTopics.Stamp), await stamps.GetAsync(r, ContentTopics.Stamp),
            offline ? null : await stamps.GetAsync(r, SyncTopics.SelectionStamp), contents.IsReachable), ct);
    }

    /// <summary>Ohne Netz bestimmt der Server, von dem die Pakete kommen, was es gibt; eine Auswahl aus früherer Zeit zählt nicht mehr.</summary>
    private async Task<bool> IsOfflineAsync(CancellationToken ct) => (await settings.GetAsync<UpstreamSettings>(ct)).Mode == OperatingMode.Offline;

    private async Task<ServingPlan> BuildAsync(string groupId, CancellationToken ct)
    {
        var decisions = await approvals.DecideAsync(groupId, ct);
        var graph = decisions.Graph;
        var selection = await SelectionAsync(ct);
        var offered = decisions.Updates.Values.Where(d => d.Reason != DecisionReason.Undecided || selection.Includes(graph, d.Update)).ToDictionary(d => d.Update);
        var reachable = contents.IsReachable; // sonst schlüge jeder Download fehl
        var states = await contents.StatesAsync([.. offered.Values.Where(d => d.Install).Select(d => d.Update.UpdateId)], ct);
        var closure = graph.Close(offered.Keys);
        var claims = Settle();
        // Je Update höchstens eine Revision (MS-WUSP 3.1.5.7): die, die ein Bündel nennt, sonst die höchste.
        var nodes = closure.Nodes.GroupBy(n => n.UpdateId).Select(g => claims.GetValueOrDefault(g.Key) is { } claimed && closure.Contains(claimed) ? claimed : g.MaxBy(n => n.Identity.Revision)!);
        return new ServingPlan(groupId, graph, nodes.Select(Plan), decisions.ValidUntil);

        // Nennen Bündel verschiedene Revisionen desselben Teils, kann nur eines davon hinaus: ohne genau sein Teil könnte Windows es nicht beurteilen und meldete nichts, was hier als „passt
        // nicht“ gälte. Freigegebenes geht vor, unter Gleichen das Neuere. Was weichen muss, fehlt im Plan und bleibt damit „unbekannt“.
        Dictionary<Guid, CatalogNode> Settle()
        {
            if (closure.Nodes.Where(n => offered.ContainsKey(n) || closure.IsBundleMember(n)).CountBy(n => n.UpdateId).All(c => c.Value == 1)) return [];
            var result = new Dictionary<Guid, CatalogNode>();
            foreach (var decision in offered.Values.OrderByDescending(Rank).ThenByDescending(d => d.Update.CreatedAt).ThenByDescending(d => d.Update.RevisionId).ToList())
            {
                var parts = Parts(decision.Update);
                if (parts.Find(p => result.TryGetValue(p.UpdateId, out var other) && other != p) is not { } conflict)
                {
                    foreach (var part in parts) result[part.UpdateId] = part;
                    continue;
                }
                offered.Remove(decision.Update);
                if (decision.Install) log.LogWarning("Das freigegebene Update {Update} geht nicht an die Rechner der Gruppe {Group}: Ein anderes freigegebenes nennt eine andere Revision des Teils {Part}.", decision.Update.Identity, groupId, conflict.UpdateId);
            }
            closure = graph.Close(offered.Keys);
            return result;
        }

        int Rank(UpdateDecision decision) => decision.Install ? states.GetValueOrDefault(decision.Update.UpdateId) is { State: ContentState.Ready } ? 3 : 2 : decision.Reason is DecisionReason.WaitingForWindow or DecisionReason.Paused ? 1 : 0;

        PlannedRevision Plan(CatalogNode node)
        {
            if (!offered.TryGetValue(node, out var decision)) return new PlannedRevision(node, StageOf(node), closure.IsBundleMember(node) ? DeploymentAction.Bundle : DeploymentAction.Evaluate, null, node.ImportedAt);
            if (!decision.Install || !reachable || states.GetValueOrDefault(node.UpdateId) is not { State: ContentState.Ready } state) return new PlannedRevision(node, StageOf(node), DeploymentAction.PreDeploymentCheck, null, decision.Since);
            return new PlannedRevision(node, StageOf(node), DeploymentAction.Install, decision.Deadline, state.ReadyAt is { } ready && ready > decision.Since ? ready : decision.Since);
        }
    }

    /// <summary>Das Update und alle Teile, die es genau nennt, auch über mehrere Stufen.</summary>
    private static List<CatalogNode> Parts(CatalogNode update)
    {
        var result = new List<CatalogNode> { update };
        for (var i = 0; i < result.Count; i++)
        {
            foreach (var part in result[i].Bundles.SelectMany(g => g.AnyOf))
            {
                if (!result.Contains(part)) result.Add(part);
            }
        }
        return result;
    }

    private static ServingStage StageOf(CatalogNode node) =>
        !node.IsLeaf ? node.Prerequisites.Count == 0 ? ServingStage.Roots : ServingStage.Intermediate
        : node.IsBundle ? ServingStage.Bundles : ServingStage.Leaves;

    private async Task<Selection> SelectionAsync(CancellationToken ct)
    {
        if (await IsOfflineAsync(ct)) return new Selection([], []);
        var rows = await db.ReadAsync(r => r.QueryAsync<SelectionRow>("SELECT category_id, kind FROM sync_selection"), ct);
        HashSet<Guid> Of(bool classification) => [.. rows.Where(s => s.Kind == "classification" == classification).Select(s => Guid.Parse(s.CategoryId))];
        return new Selection(Of(false), Of(true));
    }

    /// <summary>
    /// Was der Abgleich zurzeit holt. Ohne Auswahl, zum Beispiel auf einem Server ohne Netz, gehört alles dazu. Updates zu abgewählten Produkten bleiben im
    /// Katalog; ohne Freigabe sollen die Rechner sie aber nicht mehr prüfen.
    /// </summary>
    private sealed class Selection(HashSet<Guid> products, HashSet<Guid> classifications)
    {
        private readonly Dictionary<Guid, bool> _known = [];

        public bool Includes(CatalogGraph graph, CatalogNode update) =>
            (classifications.Count == 0 || update.ClassificationId is not { } c || classifications.Contains(c)) && (products.Count == 0 || update.Products.Count == 0 || update.Products.Any(p => Product(graph, p)));

        /// <summary>Das Produkt selbst oder die Produktfamilie darüber ist ausgewählt.</summary>
        private bool Product(CatalogGraph graph, Guid id)
        {
            if (_known.TryGetValue(id, out var known)) return known;
            _known[id] = false; // beendet auch einen Kreis
            return _known[id] = products.Contains(id)
                || graph.Find(id) is { } node && node.Prerequisites.SelectMany(g => g.AnyOf).Any(p => p.Kind is UpdateKind.Category or UpdateKind.Product && Product(graph, p.UpdateId));
        }
    }

    private sealed record PlanVersion(long Catalog, long Approvals, long Content, long? Selection, bool Reachable);

    private sealed record Entry(PlanVersion Version, ServingPlan Plan);

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public volatile Entry? Current;
    }

    private sealed class SelectionRow
    {
        public string CategoryId { get; set; } = "";
        public string Kind { get; set; } = "";
    }
}
