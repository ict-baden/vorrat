// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Protocol;
using Vorrat.Upstream.Metadata;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Catalog;

/// <summary>Lesender Zugang für die anderen Module.</summary>
internal sealed class CatalogReader(Db db, IStamps stamps, GraphStore graphs, FragmentStore fragments) : ICatalog
{
    private readonly Dictionary<string, (long Stamp, CatalogCategories Categories)> _categories = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public Task<CatalogGraph> GraphAsync(CancellationToken ct = default) => graphs.GetAsync(ct);

    public Task<CatalogGraph> GraphAsync(DbSession session) => graphs.GetAsync(session);

    public async Task<IReadOnlyList<UpdateIdentity>> MissingAsync(IReadOnlyCollection<UpdateIdentity> identities, CancellationToken ct = default)
    {
        var known = new HashSet<UpdateIdentity>();
        foreach (var part in identities.Select(i => i.UpdateId).Distinct().Chunk(5000))
        {
            // Jede vorhandene und jede entfernte Revision steht hier; eine Nummer entsteht nur zusammen mit dem Update.
            var rows = await db.ReadAsync(r => r.QueryAsync<IdentityRow>("SELECT update_id, revision FROM catalog_revisions WHERE update_id {IN ids}", new { ids = UpdateIds.List(part) }), ct);
            known.UnionWith(rows.Select(r => new UpdateIdentity(Guid.Parse(r.UpdateId), r.Revision)));
        }
        return [.. identities.Where(i => !known.Contains(i)).Distinct()];
    }

    public Task<IReadOnlyDictionary<int, string>> CoreAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct = default) => fragments.CoreAsync(revisionIds, ct);

    public Task<IReadOnlyDictionary<int, UpdateFragmentSet>> ExtendedAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct = default) => fragments.ExtendedAsync(revisionIds, ct);

    public Task<byte[]?> MetadataAsync(int revisionId, CancellationToken ct = default) => fragments.MetadataAsync(revisionId, ct);

    public Task<IReadOnlyList<CatalogFile>> FilesAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct = default) => db.ReadAsync(r => FilesAsync(r, revisionIds), ct);

    public async Task<IReadOnlyList<CatalogFile>> FilesAsync(DbSession session, IReadOnlyCollection<int> revisionIds)
    {
        var rows = await session.QueryAsync<FileRow>(
            """
            SELECT f.revision_id, f.kind, f.name, f.size, f.sha1, f.sha256, f.patching_type, f.is_encrypted, a.url
            FROM catalog_files f LEFT JOIN catalog_file_urls a ON a.sha1 = f.sha1 WHERE f.revision_id {INTS ids} ORDER BY f.revision_id, f.position
            """, new { ids = JsonList.OfNumbers(revisionIds) });
        return [.. rows.Select(f => new CatalogFile(f.RevisionId, EnumText.Parse<CatalogFileKind>(f.Kind), f.Name, f.Size, f.Sha1, f.Sha256, f.PatchingType, f.IsEncrypted, f.Url))];
    }

    public async Task<IReadOnlyDictionary<Guid, UpdateSummary>> SummariesAsync(IReadOnlyCollection<Guid> updateIds, string language, CancellationToken ct = default)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<SummaryRow>(
            """
            SELECT u.update_id, COALESCE(t.title, u.title) AS title, u.kb, u.severity, u.classification_id, u.created_at, u.is_expired, u.superseded
            FROM catalog_updates u LEFT JOIN catalog_texts t ON t.revision_id = u.revision_id AND t.language = @language
            WHERE u.is_latest = 1 AND u.update_id {IN ids}
            """, new { language = CatalogLanguage.Of(language), ids = UpdateIds.List(updateIds) }), ct);
        return rows.ToDictionary(r => Guid.Parse(r.UpdateId), r => new UpdateSummary(Guid.Parse(r.UpdateId), r.Title, r.Kb, r.Severity, r.ClassificationId is null ? null : Guid.Parse(r.ClassificationId), r.CreatedAt, r.IsExpired, r.Superseded));
    }

    public async Task<CatalogCategories> CategoriesAsync(string language, CancellationToken ct = default)
    {
        language = CatalogLanguage.Of(language);
        var stamp = await db.ReadAsync(r => stamps.GetAsync(r, CatalogTopics.Stamp), ct);
        lock (_gate)
        {
            if (_categories.TryGetValue(language, out var cached) && cached.Stamp == stamp) return cached.Categories;
        }
        var loaded = await LoadCategoriesAsync(language, ct);
        lock (_gate) _categories[language] = (stamp, loaded);
        return loaded;
    }

    private async Task<CatalogCategories> LoadCategoriesAsync(string language, CancellationToken ct)
    {
        var graph = await GraphAsync(ct);
        var rows = await db.ReadAsync(r => r.QueryAsync<CategoryRow>(
            """
            SELECT u.revision_id, u.excluded_by_default, COALESCE(t.title, u.title) AS title
            FROM catalog_updates u LEFT JOIN catalog_texts t ON t.revision_id = u.revision_id AND t.language = @language
            WHERE u.is_latest = 1 AND u.kind IN ('category', 'classification', 'product')
            """, new { language }), ct);
        var counts = new Dictionary<Guid, int>();
        foreach (var id in graph.Offerable.SelectMany(n => n.ClassificationId is { } c ? n.Products.Append(c) : n.Products)) counts[id] = counts.GetValueOrDefault(id) + 1;
        var all = new List<CatalogCategory>();
        foreach (var row in rows)
        {
            if (graph.Find(row.RevisionId) is not { } node) continue; // eben erst aufgenommen, noch nicht veröffentlicht
            var parent = node.Prerequisites.SelectMany(g => g.AnyOf).FirstOrDefault(n => n.Kind is UpdateKind.Category or UpdateKind.Product);
            all.Add(new CatalogCategory(node.UpdateId, row.Title, node.Kind, parent?.UpdateId, counts.GetValueOrDefault(node.UpdateId), row.ExcludedByDefault));
        }
        var sorted = all.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Id).ToList();
        return new CatalogCategories([.. sorted.Where(c => c.Kind == UpdateKind.Classification)], [.. sorted.Where(c => c.Kind != UpdateKind.Classification)]);
    }

    private sealed class IdentityRow
    {
        public string UpdateId { get; set; } = "";
        public int Revision { get; set; }
    }

    private sealed class FileRow
    {
        public int RevisionId { get; set; }
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string Sha1 { get; set; } = "";
        public string? Sha256 { get; set; }
        public string? PatchingType { get; set; }
        public bool IsEncrypted { get; set; }
        public string? Url { get; set; }
    }

    private sealed class SummaryRow
    {
        public string UpdateId { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Kb { get; set; }
        public string? Severity { get; set; }
        public string? ClassificationId { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public bool IsExpired { get; set; }
        public bool Superseded { get; set; }
    }

    private sealed class CategoryRow
    {
        public int RevisionId { get; set; }
        public bool ExcludedByDefault { get; set; }
        public string Title { get; set; } = "";
    }
}
