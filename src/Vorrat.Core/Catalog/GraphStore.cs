// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Upstream;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Catalog;

/// <summary>Hält den Graphen des Katalogs im Speicher und lädt ihn neu, sobald sein Stand in der Datenbank gestiegen ist.</summary>
internal sealed class GraphStore(Db db, IStamps stamps)
{
    private readonly SemaphoreSlim _loading = new(1, 1);
    private readonly Lock _gate = new();
    private volatile CatalogGraph? _current;

    /// <summary>Übernimmt einen gerade veröffentlichten Stand, damit ihn nicht die nächste Anfrage noch einmal lädt.</summary>
    public void Use(CatalogGraph graph)
    {
        lock (_gate)
        {
            if (_current is null || _current.Stamp <= graph.Stamp) _current = graph;
        }
    }

    public async Task<CatalogGraph> GetAsync(CancellationToken ct)
    {
        if (await CachedAsync(ct) is { } cached) return cached;
        // Nach einer Änderung lädt einer für alle. Wer wartet, hält dabei keine Verbindung zur Datenbank, sonst fehlte sie womöglich dem, der lädt.
        await _loading.WaitAsync(ct);
        try
        {
            if (await CachedAsync(ct) is { } loaded) return loaded;
            var graph = await db.SnapshotAsync(async r => await LoadAsync(r, await stamps.GetAsync(r, CatalogTopics.Stamp)), ct);
            Use(graph);
            return graph;
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <summary>
    /// Stand einer laufenden Sitzung. Nur wenn er nicht im Speicher liegt, wird er mit dieser Sitzung geladen, für sie allein: In einer Transaktion kann er noch
    /// unbestätigt sein.
    /// </summary>
    public async Task<CatalogGraph> GetAsync(DbSession session)
    {
        while (true)
        {
            var stamp = await stamps.GetAsync(session, CatalogTopics.Stamp);
            if (_current is { } current && current.Stamp == stamp) return current;
            var graph = await LoadAsync(session, stamp);
            if (await stamps.GetAsync(session, CatalogTopics.Stamp) == stamp) return graph; // sonst wurde beim Laden veröffentlicht: noch einmal
        }
    }

    private async Task<CatalogGraph?> CachedAsync(CancellationToken ct)
    {
        var stamp = await db.ReadAsync(r => stamps.GetAsync(r, CatalogTopics.Stamp), ct);
        return _current is { } current && current.Stamp == stamp ? current : null;
    }

    public static async Task<CatalogGraph> LoadAsync(DbSession session, long stamp)
    {
        var rows = await session.QueryAsync<NodeRow>(
            """
            SELECT revision_id, update_id, revision, kind, is_latest, is_deployable, is_expired, is_beta, is_encrypted, severity, classification_id, created_at, imported_at, own_size, own_reboot, own_builds, core_size
            FROM catalog_updates ORDER BY revision_id
            """);
        // Erst nach den Zeilen gelesen: Kam dazwischen eine Portion dazu, ist auch ihr Merker schon da.
        var provisional = await ServerValues.GetAsync(session, CatalogTopics.Unpublished) is not null;
        var first = (await session.QueryAsync<FirstRow>(
            """
            SELECT r.update_id, MIN(r.assigned_at) AS at FROM catalog_revisions r JOIN catalog_updates u ON u.update_id = r.update_id WHERE u.is_latest = 1 AND u.is_deployable = 1
            GROUP BY r.update_id HAVING MIN(r.assigned_at) < MAX(u.imported_at)
            """)).ToDictionary(r => r.UpdateId, r => r.At, StringComparer.Ordinal);
        var nodes = new List<CatalogNode>(rows.Count);
        foreach (var row in rows)
        {
            nodes.Add(new CatalogNode(nodes.Count, row.RevisionId, new UpdateIdentity(Guid.Parse(row.UpdateId), row.Revision), EnumText.Parse<UpdateKind>(row.Kind))
            {
                IsLatest = row.IsLatest, IsDeployable = row.IsDeployable, IsExpired = row.IsExpired, IsBeta = row.IsBeta, IsEncrypted = row.IsEncrypted, Severity = row.Severity,
                ClassificationId = row.ClassificationId is null ? null : Guid.Parse(row.ClassificationId), CreatedAt = row.CreatedAt, ImportedAt = row.ImportedAt, FirstImportedAt = first.GetValueOrDefault(row.UpdateId), OwnSize = row.OwnSize,
                OwnReboot = EnumText.Parse<RebootBehavior>(row.OwnReboot), OwnBuilds = row.OwnBuilds is null ? null : WindowsBuilds.Parse(row.OwnBuilds), CoreSize = row.CoreSize,
            });
        }
        var graph = new CatalogGraph(stamp, nodes) { IsProvisional = provisional };

        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal); // dieselben wenigen Kennungen kommen zehntausendfach vor
        foreach (var (node, edges) in Edges(graph, await session.QueryAsync<EdgeRow>("SELECT revision_id, group_no, update_id, is_category FROM catalog_prerequisites ORDER BY revision_id, group_no, update_id")))
        {
            node.Prerequisites = Groups(edges, e => graph.Find(Id(e.UpdateId)));
            node.Products = [.. edges.Where(e => e.IsCategory).Select(e => Id(e.UpdateId)).Where(id => !KnownClassifications.All.Contains(id)).Distinct()];
        }

        var missing = new HashSet<UpdateIdentity>();
        foreach (var (node, edges) in Edges(graph, await session.QueryAsync<EdgeRow>("SELECT revision_id, group_no, update_id, revision FROM catalog_bundles ORDER BY revision_id, group_no, update_id, revision")))
        {
            node.Bundles = Groups(edges, e =>
            {
                var identity = new UpdateIdentity(Id(e.UpdateId), e.Revision);
                var member = graph.Find(identity);
                if (member is null && node is { IsLatest: true, IsExpired: false }) missing.Add(identity);
                return member;
            });
        }

        var newer = new Dictionary<CatalogNode, List<CatalogNode>>();
        foreach (var (node, edges) in Edges(graph, await session.QueryAsync<EdgeRow>("SELECT s.revision_id, s.update_id FROM catalog_supersedes s ORDER BY s.revision_id, s.update_id")))
        {
            if (!node.IsLatest) continue;
            node.Supersedes = [.. edges.Select(e => graph.Find(Id(e.UpdateId))).OfType<CatalogNode>().Where(n => n != node)];
            foreach (var old in node.Supersedes)
            {
                if (!newer.TryGetValue(old, out var list)) newer[old] = list = [];
                list.Add(node);
            }
        }
        foreach (var (old, list) in newer) old.SupersededBy = list;
        return graph.Complete().WithMissing([.. missing]);

        Guid Id(string text)
        {
            if (!ids.TryGetValue(text, out var id)) ids[text] = id = Guid.Parse(text);
            return id;
        }
    }

    /// <summary>Fasst nach Revision sortierte Zeilen zusammen.</summary>
    private static IEnumerable<(CatalogNode Node, IReadOnlyList<EdgeRow> Edges)> Edges(CatalogGraph graph, IReadOnlyList<EdgeRow> rows)
    {
        for (int start = 0, end = 0; start < rows.Count; start = end)
        {
            var edges = new List<EdgeRow>();
            for (; end < rows.Count && rows[end].RevisionId == rows[start].RevisionId; end++) edges.Add(rows[end]);
            if (graph.Find(rows[start].RevisionId) is { } node) yield return (node, edges);
        }
    }

    private static CatalogGroup[] Groups(IReadOnlyList<EdgeRow> edges, Func<EdgeRow, CatalogNode?> find) =>
        [.. edges.GroupBy(e => e.GroupNo).Select(g =>
        {
            var found = g.Select(find).OfType<CatalogNode>().ToArray();
            return new CatalogGroup(found, g.First().IsCategory, g.Count() - found.Length);
        })];

    private sealed class NodeRow
    {
        public int RevisionId { get; set; }
        public string UpdateId { get; set; } = "";
        public int Revision { get; set; }
        public string Kind { get; set; } = "";
        public bool IsLatest { get; set; }
        public bool IsDeployable { get; set; }
        public bool IsExpired { get; set; }
        public bool IsBeta { get; set; }
        public bool IsEncrypted { get; set; }
        public string? Severity { get; set; }
        public string? ClassificationId { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset ImportedAt { get; set; }
        public long OwnSize { get; set; }
        public string OwnReboot { get; set; } = "";
        public string? OwnBuilds { get; set; }
        public int CoreSize { get; set; }
    }

    private sealed class FirstRow
    {
        public string UpdateId { get; set; } = "";
        public DateTimeOffset At { get; set; }
    }

    private sealed class EdgeRow
    {
        public int RevisionId { get; set; }
        public int GroupNo { get; set; }
        public string UpdateId { get; set; } = "";
        public int Revision { get; set; }
        public bool IsCategory { get; set; }
    }
}
