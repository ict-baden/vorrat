// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Vorrat.Protocol;

namespace Vorrat.Core.Serving;

/// <summary>Was ein Rechner nach einem vollständigen Abgleich mit einem Plan über die Freigaben weiß, in knapper Form.</summary>
/// <param name="Fingerprint">Kennung dieses Stands; steht im Cookie. Gleicher Inhalt ergibt auf jedem Knoten dieselbe, nie 0.</param>
/// <param name="Deployments">Aktion, Frist und <c>IsLeaf</c> je Revision, zusammengefasst zu einer Zahl.</param>
/// <param name="Offered">Updates, zu denen der Rechner einen Zustand melden soll.</param>
internal sealed record PlanState(ulong Fingerprint, IReadOnlyDictionary<int, long> Deployments, IReadOnlyList<Guid> Offered);

/// <summary>
/// Was von einem Plan ein bestimmter Rechner braucht: alles, dessen Voraussetzungen auf ihm zutreffen (MS-WUSP 3.1.5.7, NeededRevisions). Teile von Bündeln
/// zusätzlich nur, wenn auch eines der Bündel für ihn in Frage kommt. Sie setzen oft bloß „x64“ voraus und wären sonst mit allen Regeln, einzelne über 45 Millionen
/// Zeichen, auch bei den Rechnern, zu deren Windows das Bündel gar nicht gehört.
/// </summary>
/// <param name="plan">Plan.</param>
/// <param name="installed">Updates, die der Rechner als installiert gemeldet hat und von denen andere abhängen.</param>
internal sealed class Reach(ServingPlan plan, IReadOnlySet<Guid> installed)
{
    private static readonly ConditionalWeakTable<ServingPlan, ILookup<int, PlannedRevision>> Containers = [];
    private readonly Dictionary<int, bool> _wanted = [];

    /// <summary>Der Rechner braucht diese Revision.</summary>
    public bool Includes(PlannedRevision revision)
    {
        var node = revision.Node;
        if (_wanted.TryGetValue(node.RevisionId, out var known)) return known;
        _wanted[node.RevisionId] = false; // beendet auch einen Kreis
        return _wanted[node.RevisionId] = node.Prerequisites.All(g => g.AnyOf.Any(n => installed.Contains(n.UpdateId)))
            && (revision.Action != DeploymentAction.Bundle || !node.IsLeaf || Containers.GetValue(plan, Index)[node.RevisionId].Any(Includes));
    }

    private static ILookup<int, PlannedRevision> Index(ServingPlan plan) =>
        plan.Revisions.SelectMany(r => r.Node.Bundles.SelectMany(g => g.AnyOf), (bundle, member) => (bundle, member)).ToLookup(p => p.member.RevisionId, p => p.bundle);
}

/// <summary>
/// Stellt fest, welche Freigaben sich für einen Rechner geändert haben. Sein Cookie nennt den Stand, den er zuletzt bekam. Ist der Stand noch bekannt, gehen
/// genau die Unterschiede hinaus, sonst (nach einem Neustart, nach langer Pause) alle Freigaben, die er kennt; doppelt Gesagtes schadet nicht. Am Datum
/// der Änderung ließe es sich nicht erkennen: Ein Rechner, der die Gruppe wechselt, bekommt andere Freigaben, die alle älter sind als sein letzter Abgleich.
/// </summary>
internal sealed class PlanStates
{
    private const int Kept = 128;
    private readonly ConditionalWeakTable<ServingPlan, PlanState> _plans = [];
    private readonly Dictionary<ulong, PlanState> _known = [];
    private readonly Queue<ulong> _order = new();
    private readonly Lock _gate = new();

    /// <summary>Stand zu einem Plan.</summary>
    public PlanState Of(ServingPlan plan)
    {
        if (_plans.TryGetValue(plan, out var state)) return state;
        state = Compute(plan);
        lock (_gate)
        {
            if (_known.TryAdd(state.Fingerprint, state))
            {
                _order.Enqueue(state.Fingerprint);
                if (_order.Count > Kept) _known.Remove(_order.Dequeue());
            }
        }
        _plans.AddOrUpdate(plan, state);
        return state;
    }

    /// <summary>Früherer Stand; <c>null</c>, wenn er nicht mehr bekannt ist.</summary>
    public PlanState? Find(ulong fingerprint)
    {
        lock (_gate) return _known.GetValueOrDefault(fingerprint);
    }

    /// <summary>Welche der Revisionen, die der Rechner schon kennt, er mit neuer Freigabe braucht.</summary>
    /// <param name="seen">Stand aus seinem Cookie; 0 ohne.</param>
    /// <param name="plan">Heutiger Plan.</param>
    /// <param name="cached">Revisionen, die er kennt und die zum Plan gehören.</param>
    public IReadOnlyList<PlannedRevision> Changed(ulong seen, ServingPlan plan, IEnumerable<PlannedRevision> cached)
    {
        var now = Of(plan);
        if (seen == now.Fingerprint) return [];
        var before = Find(seen)?.Deployments;
        return [.. cached.Where(r => before is null || !before.TryGetValue(r.Node.RevisionId, out var known) || known != now.Deployments[r.Node.RevisionId])];
    }

    private static PlanState Compute(ServingPlan plan)
    {
        var deployments = new Dictionary<int, long>(plan.Revisions.Count);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> entry = stackalloc byte[12];
        foreach (var revision in plan.Revisions.OrderBy(r => r.Node.RevisionId))
        {
            var code = (revision.Deadline?.ToUnixTimeSeconds() ?? 0) << 4 | (long)revision.Action << 1 | (revision.Node.IsLeaf ? 1L : 0);
            deployments.Add(revision.Node.RevisionId, code);
            BinaryPrimitives.WriteInt32LittleEndian(entry, revision.Node.RevisionId);
            BinaryPrimitives.WriteInt64LittleEndian(entry[4..], code);
            hash.AppendData(entry);
        }
        return new PlanState(Math.Max(1, BinaryPrimitives.ReadUInt64LittleEndian(hash.GetHashAndReset())), deployments, plan.Offered);
    }
}
