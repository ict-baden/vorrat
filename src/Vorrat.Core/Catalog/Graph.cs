// SPDX-License-Identifier: MIT
using System.Collections;
using Vorrat.Upstream;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Catalog;

/// <summary>Eine Gruppe von Voraussetzungen oder gebündelten Teilen: Eines davon genügt; mehrere Gruppen gelten alle.</summary>
/// <param name="AnyOf">Die vorhandenen Einträge. Bei Voraussetzungen die gültige Revision, bei Bündeln genau die genannte.</param>
/// <param name="IsCategory">Die Gruppe ordnet das Update einem Produkt oder einer Klassifikation zu.</param>
/// <param name="Unknown">So viele genannte Einträge fehlen im Katalog.</param>
public sealed record CatalogGroup(IReadOnlyList<CatalogNode> AnyOf, bool IsCategory, int Unknown);

/// <summary>Eine Revision im <see cref="CatalogGraph"/>. Unveränderlich; gilt nur zusammen mit ihrem Graphen.</summary>
public sealed class CatalogNode
{
    internal CatalogNode(int index, int revisionId, UpdateIdentity identity, UpdateKind kind)
    {
        Index = index;
        RevisionId = revisionId;
        Identity = identity;
        Kind = kind;
    }

    /// <summary>Platz in <see cref="CatalogGraph.Nodes"/>, für Bitfelder und Felder je Revision.</summary>
    public int Index { get; }

    /// <summary>Nummer auf diesem Server, die Windows bekommt.</summary>
    public int RevisionId { get; }

    /// <summary>Weltweite Kennung.</summary>
    public UpdateIdentity Identity { get; }

    /// <summary>Kennung des Updates.</summary>
    public Guid UpdateId => Identity.UpdateId;

    /// <summary>Art.</summary>
    public UpdateKind Kind { get; }

    /// <summary>Gültige Revision. Ältere sind nur dabei, weil Bündel genau sie nennen können.</summary>
    public bool IsLatest { get; internal init; }

    /// <summary>Laut Microsoft eigenständig verteilbar. Ob es auch angeboten werden darf, sagt <see cref="IsOfferable"/>.</summary>
    public bool IsDeployable { get; internal init; }

    /// <summary>Von Microsoft zurückgezogen. Als Teil eines gültigen Bündels wird die Revision trotzdem gebraucht.</summary>
    public bool IsExpired { get; internal init; }

    /// <summary>Vorabfassung.</summary>
    public bool IsBeta { get; internal init; }

    /// <summary>Mindestens eine eigene Datei ist verschlüsselt.</summary>
    public bool IsEncrypted { get; internal init; }

    /// <summary>Erscheinungsdatum.</summary>
    public DateTimeOffset? CreatedAt { get; internal init; }

    /// <summary>Diese Revision wurde in diesen Katalog aufgenommen.</summary>
    public DateTimeOffset ImportedAt { get; internal init; }

    /// <summary>Die erste Revision dieses Updates wurde aufgenommen, auch wenn es sie nicht mehr gibt: Eine neue Revision macht ein altes Update nicht neu.</summary>
    public DateTimeOffset FirstImportedAt { get => field == default ? ImportedAt : field; internal init; }

    /// <summary>Schweregrad wie in <see cref="UpdateSummary.Severity"/>.</summary>
    public string? Severity { get; internal init; }

    /// <summary>Klassifikation.</summary>
    public Guid? ClassificationId { get; internal init; }

    /// <summary>Bytes der eigenen Dateien, ohne gebündelte Teile.</summary>
    public long OwnSize { get; internal init; }

    /// <summary>Eigenes Neustartverhalten, ohne gebündelte Teile.</summary>
    public RebootBehavior OwnReboot { get; internal init; }

    /// <summary>Fassungen von Windows nach der eigenen Regel, ohne gebündelte Teile; siehe <see cref="UpdateMetadata.Builds"/>.</summary>
    public WindowsBuilds? OwnBuilds { get; internal init; }

    /// <summary>
    /// Fassungen von Windows 10.0, auf die das Update passen kann; bei einem Bündel, was einer seiner Teile erlaubt. <c>null</c>, wenn die Regeln keine ausschließen. Nie eingeschränkt sind neue
    /// Fassungen von Windows (Klassifikation „Upgrades“): Nach ihrer Installation läuft der Rechner mit einer, auf die sie sich nicht mehr installieren ließen.
    /// </summary>
    public WindowsBuilds? Builds { get; internal set; }

    /// <summary>
    /// Das Update kann auf einen Rechner mit dieser Buildnummer passen. Nein heißt: mit Sicherheit nicht, gleich was der Rechner meldet. Windows nennt kumulative Updates für andere Fassungen
    /// „installiert“, sobald sein eigener Stand höher ist.
    /// </summary>
    public bool CanApplyTo(int build) => Builds?.Contains(build) ?? true;

    /// <summary>Zeichen des Kernteils; für die Größenbegrenzung von <c>SyncUpdates</c>. 0, solange er noch nicht berechnet ist (abgelaufene Revisionen).</summary>
    public int CoreSize { get; internal init; }

    /// <summary>Voraussetzungen: UND über die Gruppen, ODER innerhalb.</summary>
    public IReadOnlyList<CatalogGroup> Prerequisites { get; internal set; } = [];

    /// <summary>Gebündelte Teile: UND über die Gruppen, ODER innerhalb. Leer, wenn es kein Bündel ist.</summary>
    public IReadOnlyList<CatalogGroup> Bundles { get; internal set; } = [];

    /// <summary>Zugeordnete Kategorien ohne die Klassifikation, in der Regel Produkte, auch wenn sie nicht im Katalog stehen.</summary>
    public IReadOnlyList<Guid> Products { get; internal set; } = [];

    /// <summary>Ein Bündel.</summary>
    public bool IsBundle => Bundles.Count != 0;

    /// <summary>Was diese Revision unmittelbar ersetzt, soweit im Katalog.</summary>
    public IReadOnlyList<CatalogNode> Supersedes { get; internal set; } = [];

    /// <summary>Was diese Revision unmittelbar ersetzt: gültige Revisionen, auch zurückgezogene.</summary>
    public IReadOnlyList<CatalogNode> SupersededBy { get; internal set; } = [];

    /// <summary>Durch ein anbietbares Update ersetzt, auch über zurückgezogene Zwischenstufen hinweg.</summary>
    public bool IsSuperseded { get; internal set; }

    /// <summary>Keine andere Revision nennt diese als Voraussetzung (<c>IsLeaf</c> in MS-WUSP).</summary>
    public bool IsLeaf { get; internal set; } = true;

    /// <summary>
    /// Der Katalog enthält alles Nötige: zu jeder Gruppe von Voraussetzungen mindestens einen vollständigen Eintrag und alle gebündelten Teile. Fehlt etwas, würde
    /// Windows das Update stillschweigend übergehen.
    /// </summary>
    public bool IsComplete { get; internal set; }

    /// <summary>
    /// Darf Rechnern angeboten werden: gültige, eigenständig verteilbare Software, nicht zurückgezogen, vollständig, nichts darin verschlüsselt. Nur
    /// solche Updates lassen sich freigeben.
    /// </summary>
    public bool IsOfferable { get; internal set; }

    /// <inheritdoc/>
    public override string ToString() => $"{RevisionId} {Kind} {Identity}";
}

/// <summary>Eine Auswahl von Updates samt allem, was ein Rechner dafür wissen muss.</summary>
public sealed class CatalogClosure
{
    private readonly BitArray _all, _members;

    internal CatalogClosure(IReadOnlyList<CatalogNode> nodes, BitArray all, BitArray members)
    {
        Nodes = nodes;
        _all = all;
        _members = members;
    }

    /// <summary>Alle Revisionen, jede einmal; Voraussetzungen und Teile stehen vor dem, was sie braucht.</summary>
    public IReadOnlyList<CatalogNode> Nodes { get; }

    /// <summary>Gehört dazu.</summary>
    public bool Contains(CatalogNode node) => _all[node.Index];

    /// <summary>Ist Teil eines der Bündel, auch über mehrere Stufen. Alles Übrige außer der Auswahl selbst ist nur Voraussetzung.</summary>
    public bool IsBundleMember(CatalogNode node) => _members[node.Index];
}

/// <summary>
/// Beziehungen aller Revisionen im Speicher: Voraussetzungen, Bündel, Ersetzungen. Ein unveränderlicher Stand, den beliebig viele Anfragen
/// zugleich benutzen dürfen. Zwischenergebnisse, die daraus entstehen, gelten für diesen <see cref="Stamp"/>.
/// </summary>
public sealed class CatalogGraph
{
    private readonly Dictionary<Guid, CatalogNode> _latest = [];
    private readonly Dictionary<int, CatalogNode> _numbers = [];
    private readonly Dictionary<UpdateIdentity, CatalogNode> _identities = [];

    internal CatalogGraph(long stamp, IReadOnlyList<CatalogNode> nodes)
    {
        Stamp = stamp;
        Nodes = nodes;
        foreach (var node in nodes)
        {
            _numbers.Add(node.RevisionId, node);
            _identities.Add(node.Identity, node);
            if (node.IsLatest) _latest.Add(node.UpdateId, node);
        }
    }

    /// <summary>Stand des Katalogs, siehe <see cref="CatalogTopics.Stamp"/>.</summary>
    public long Stamp { get; }

    /// <summary>
    /// Enthält schon Revisionen, die noch niemand veröffentlicht hat: Der Server wurde mitten in einem Abgleich oder beim Einlesen eines Pakets neu gestartet. Bis zum nächsten
    /// Veröffentlichen kann der Nachfolger eines Updates noch fehlen; deshalb entscheidet nichts von selbst darüber.
    /// </summary>
    public bool IsProvisional { get; internal init; }

    /// <summary>Alle vorhandenen Revisionen.</summary>
    public IReadOnlyList<CatalogNode> Nodes { get; }

    /// <summary>Alle Updates, die angeboten werden dürfen (<see cref="CatalogNode.IsOfferable"/>), auch ersetzte.</summary>
    public IReadOnlyList<CatalogNode> Offerable { get; private set; } = [];

    /// <summary>
    /// Von gültigen, nicht zurückgezogenen Bündeln genannte Teile, die im Katalog fehlen. Der Abgleich holt sie nach.
    /// </summary>
    public IReadOnlyList<UpdateIdentity> MissingMembers { get; private set; } = [];

    /// <summary>Die gültige Revision eines Updates.</summary>
    public CatalogNode? Find(Guid updateId) => _latest.GetValueOrDefault(updateId);

    /// <summary>Revision zu einer Nummer; <c>null</c> auch bei erfundenen Nummern von Rechnern.</summary>
    public CatalogNode? Find(int revisionId) => _numbers.GetValueOrDefault(revisionId);

    /// <summary>Genau diese Revision.</summary>
    public CatalogNode? Find(UpdateIdentity identity) => _identities.GetValueOrDefault(identity);

    /// <summary>
    /// Sammelt zu den Updates alle Teile und alle Voraussetzungen, auch die der Teile, über alle Stufen und alle Möglichkeiten. Rechenzeit
    /// proportional zum Ergebnis.
    /// </summary>
    public CatalogClosure Close(IEnumerable<CatalogNode> roots)
    {
        BitArray all = new(Nodes.Count), members = new(Nodes.Count);
        var order = new List<CatalogNode>();
        var open = new Stack<(CatalogNode Node, bool Done)>();
        foreach (var root in roots)
        {
            open.Push((root, false));
            while (open.TryPop(out var next))
            {
                if (next.Done)
                {
                    order.Add(next.Node);
                    continue;
                }
                if (all[next.Node.Index]) continue;
                all[next.Node.Index] = true;
                open.Push((next.Node, true));
                foreach (var group in next.Node.Prerequisites)
                {
                    foreach (var node in group.AnyOf) open.Push((node, false));
                }
                foreach (var group in next.Node.Bundles)
                {
                    foreach (var node in group.AnyOf)
                    {
                        members[node.Index] = true;
                        open.Push((node, false));
                    }
                }
            }
        }
        return new CatalogClosure(order, all, members);
    }

    /// <summary>Rechnet aus, was sich erst aus dem ganzen Bestand ergibt.</summary>
    internal CatalogGraph Complete()
    {
        // Voraussetzungen und Bündel: Vollständig ist eine Revision, wenn es ihre Teile sind. Kreise gelten als unvollständig; Microsoft liefert keine.
        var state = new byte[Nodes.Count]; // 0 offen, 1 in Arbeit, 2 fertig
        var open = new Stack<(CatalogNode Node, bool Done)>();
        var encrypted = new BitArray(Nodes.Count);
        foreach (var start in Nodes)
        {
            open.Push((start, false));
            while (open.TryPop(out var next))
            {
                var node = next.Node;
                if (next.Done)
                {
                    node.IsComplete = node.Prerequisites.All(g => g.AnyOf.Any(n => n.IsComplete)) && node.Bundles.All(g => g.Unknown == 0 && g.AnyOf.All(n => n.IsComplete));
                    node.Builds = BuildsOf(node);
                    encrypted[node.Index] = node.IsEncrypted || node.Bundles.Any(g => g.AnyOf.Any(n => encrypted[n.Index]));
                    state[node.Index] = 2;
                    continue;
                }
                if (state[node.Index] != 0) continue;
                state[node.Index] = 1;
                open.Push((node, true));
                foreach (var group in node.Prerequisites.Concat(node.Bundles))
                {
                    foreach (var other in group.AnyOf)
                    {
                        if (state[other.Index] == 0) open.Push((other, false));
                    }
                }
            }
        }
        foreach (var node in Nodes)
        {
            node.IsOfferable = node is { Kind: UpdateKind.Software, IsLatest: true, IsDeployable: true, IsExpired: false, IsComplete: true } && !encrypted[node.Index];
            foreach (var other in node.Prerequisites.SelectMany(g => g.AnyOf)) other.IsLeaf = false;
        }

        // Ersetzt ist alles, was ein anbietbares Update nennt, und alles, was dieses wiederum ersetzt hat.
        var chain = new Stack<CatalogNode>(Nodes.Where(n => n.IsOfferable).SelectMany(n => n.Supersedes));
        while (chain.TryPop(out var node))
        {
            if (node.IsSuperseded) continue;
            node.IsSuperseded = true;
            foreach (var older in node.Supersedes) chain.Push(older);
        }
        Offerable = [.. Nodes.Where(n => n.IsOfferable)];
        return this;
    }

    /// <summary>Verlangt die Fassungen der Teile. Fehlt einer, oder sagt einer nichts dazu, ist für das Bündel nichts ausgeschlossen.</summary>
    private static WindowsBuilds? BuildsOf(CatalogNode node)
    {
        if (node.ClassificationId == KnownClassifications.Upgrades) return null;
        if (!node.IsBundle) return node.OwnBuilds;
        var parts = WindowsBuilds.None;
        foreach (var group in node.Bundles)
        {
            if (group.Unknown > 0) return node.OwnBuilds;
            foreach (var part in group.AnyOf)
            {
                if (part.Builds is not { } builds) return node.OwnBuilds;
                parts = parts.Union(builds);
            }
        }
        return node.OwnBuilds is { } own ? own.Intersect(parts) : parts;
    }

    internal CatalogGraph WithMissing(IReadOnlyList<UpdateIdentity> missing)
    {
        MissingMembers = missing;
        return this;
    }
}
