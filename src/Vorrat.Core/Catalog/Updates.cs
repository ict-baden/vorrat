// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Catalog;

/// <summary>Liste und Einzelansicht der Updates für die Oberfläche und die API.</summary>
internal sealed class UpdateService(Db db, ICatalog catalog, IEnumerable<IUpdateExtension> extensions)
{
    private const string Listed = "u.is_latest = 1 AND u.is_deployable = 1 AND u.kind = 'software'";

    private readonly IReadOnlyList<IUpdateExtension> _extensions = [.. extensions];
    private readonly ListDefinition _list = extensions.SelectMany(e => e.Filters).Aggregate(
        new ListDefinition("u.*, COALESCE(t.title, u.title) AS shown_title", "catalog_updates u LEFT JOIN catalog_texts t ON t.revision_id = u.revision_id AND t.language = @language", "u.update_id")
            .Token("id", "u.update_id", sortable: false).Text("title", "COALESCE(t.title, u.title)").Token("kb", "u.kb").Token("classification", "u.classification_id", sortable: false)
            .Related("product", "EXISTS (SELECT 1 FROM catalog_prerequisites p WHERE p.revision_id = u.revision_id AND p.is_category = 1 AND p.update_id {0})")
            .Token("severity", "u.severity", sortable: false).Number("urgency", "CASE u.severity WHEN 'critical' THEN 4 WHEN 'important' THEN 3 WHEN 'moderate' THEN 2 WHEN 'low' THEN 1 ELSE 0 END")
            .Time("createdAt", "u.created_at", nullable: true).Time("importedAt", "u.imported_at").Number("size", "u.size").Token("reboot", "u.reboot", sortable: false)
            .Flag("superseded", "u.superseded").Flag("expired", "u.is_expired").Flag("beta", "u.is_beta")
            .Search("COALESCE(t.title, u.title)", "u.title", "'kb' || COALESCE(u.kb, '')", "u.update_id").DefaultSort("-createdAt"),
        (list, filter) => list.Related(filter.Name, filter.Condition));

    public async Task<Page<UpdateListItem>> ListAsync(IAccess access, ListQuery query, string? language, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        language = CatalogLanguage.Of(language);
        var page = await db.ReadAsync(r => _list.PageAsync<Row>(r, query, Listed, new { language }), ct);
        var names = await NamesAsync(language, ct);
        var graph = await catalog.GraphAsync(ct);
        var result = page.Select(row => Item(row, graph, names));
        foreach (var extension in _extensions) await extension.AddAsync(access, result.Items, ct);
        return result;
    }

    /// <summary>Einzelansicht; ohne Angabe die gültige Revision.</summary>
    public async Task<UpdateDetail> GetAsync(IAccess access, string id, int? revision, string? language, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        if (!Guid.TryParse(id, out var updateId)) throw CommonErrors.NotFound.Error();
        language = CatalogLanguage.Of(language);
        var (row, text, revisions) = await db.ReadAsync(async r =>
        {
            var args = new { id = UpdateIds.Text(updateId), language };
            var all = await r.QueryAsync<Row>($"SELECT u.*, COALESCE(t.title, u.title) AS shown_title FROM catalog_updates u LEFT JOIN catalog_texts t ON t.revision_id = u.revision_id AND t.language = @language WHERE u.update_id = @id ORDER BY u.revision DESC", args);
            var shown = all.FirstOrDefault(u => revision is null ? u.IsLatest : u.Revision == revision) ?? throw CommonErrors.NotFound.Error();
            var texts = await r.QueryAsync<TextRow>("SELECT * FROM catalog_texts WHERE revision_id = @number", new { number = shown.RevisionId });
            return (shown, texts.FirstOrDefault(t => t.Language == language) ?? texts.First(t => t.Language == CatalogLanguage.Fallback), all);
        }, ct);

        var graph = await catalog.GraphAsync(ct);
        var node = graph.Find(row.RevisionId);
        IReadOnlyList<int> parts = [row.RevisionId];
        if (node is { IsBundle: true })
        {
            var closure = graph.Close([node]);
            parts = [row.RevisionId, .. closure.Nodes.Where(closure.IsBundleMember).Select(n => n.RevisionId)];
        }
        var files = (await catalog.FilesAsync(parts, ct)).DistinctBy(f => f.Sha1).OrderBy(f => f.Kind).ThenByDescending(f => f.Size).ThenBy(f => f.Name, StringComparer.Ordinal);
        var related = await catalog.SummariesAsync([.. (node?.Supersedes ?? []).Concat(node?.SupersededBy ?? []).Select(n => n.UpdateId).Distinct()], language, ct);
        var detail = new UpdateDetail(Item(row, graph, await NamesAsync(language, ct)))
        {
            RevisionId = row.RevisionId, Description = text.Description, UninstallNotes = text.UninstallNotes, MoreInfoUrl = text.MoreInfoUrl, SupportUrl = text.SupportUrl, Bulletin = row.Bulletin,
            CanUninstall = row.CanUninstall, HasEula = row.HasEula, Beta = row.IsBeta,
            Files = [.. files.Select(f => new UpdateFileItem { Name = f.Name, Size = f.Size, Sha1 = f.Sha1, Sha256 = f.Sha256, Kind = f.Kind, Encrypted = f.IsEncrypted })],
            Supersedes = Refs(node?.Supersedes), SupersededBy = Refs(node?.SupersededBy),
            Revisions = [.. revisions.Select(r => new UpdateRevisionItem(r.Revision, r.RevisionId, r.IsExpired, r.ImportedAt))],
        };
        foreach (var extension in _extensions)
        {
            await extension.AddAsync(access, (IReadOnlyList<UpdateListItem>)[detail], ct);
            await extension.AddAsync(access, detail, ct);
        }
        return detail;

        IReadOnlyList<UpdateRef> Refs(IReadOnlyList<CatalogNode>? nodes) =>
            [.. (nodes ?? []).OrderByDescending(n => n.CreatedAt).Select(n => related.TryGetValue(n.UpdateId, out var s) ? new UpdateRef(n.UpdateId, s.Title, s.Kb, s.Expired) : new UpdateRef(n.UpdateId, null, null, n.IsExpired))];
    }

    /// <summary>Kategorien für Filter und für die Auswahl beim Abgleich.</summary>
    public Task<CatalogCategories> CategoriesAsync(IAccess access, string? language, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.SyncManage)) access.Require(Permissions.UpdatesView);
        return catalog.CategoriesAsync(CatalogLanguage.Of(language), ct);
    }

    public async Task<CatalogOverview> OverviewAsync(IAccess access, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.SyncManage)) access.Require(Permissions.UpdatesView);
        var graph = await catalog.GraphAsync(ct);
        return new CatalogOverview(graph.Offerable.Count, graph.Offerable.Count(n => n.IsSuperseded), graph.Nodes.Count, graph.Offerable.SelectMany(n => n.Products).Distinct().Count(), graph.Nodes.Count == 0 ? null : graph.Nodes.Max(n => n.ImportedAt));
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(string language, CancellationToken ct)
    {
        var categories = await catalog.CategoriesAsync(language, ct);
        return categories.Classifications.Concat(categories.Products).ToDictionary(c => c.Id, c => c.Name);
    }

    private static UpdateListItem Item(Row row, CatalogGraph graph, Dictionary<Guid, string> names)
    {
        var node = graph.Find(row.RevisionId);
        return new UpdateListItem
        {
            Id = Guid.Parse(row.UpdateId), Revision = row.Revision, Title = row.ShownTitle, Kb = row.Kb, Severity = row.Severity, Classification = row.ClassificationId is null ? null : Ref(Guid.Parse(row.ClassificationId)),
            Products = [.. (node?.Products ?? []).Select(Ref)], CreatedAt = row.CreatedAt, ImportedAt = row.ImportedAt, Size = row.Size, Reboot = EnumText.Parse<RebootBehavior>(row.Reboot), Superseded = row.Superseded, Expired = row.IsExpired,
            Deployable = node?.IsOfferable ?? false,
        };

        // Ein Produkt, das nicht im Katalog steht, behält seine Kennung als Namen: sichtbar statt verschwiegen.
        NamedRef Ref(Guid id) => new(UpdateIds.Text(id), names.GetValueOrDefault(id) ?? UpdateIds.Text(id));
    }

    private sealed class Row
    {
        public int RevisionId { get; set; }
        public string UpdateId { get; set; } = "";
        public int Revision { get; set; }
        public string ShownTitle { get; set; } = "";
        public bool IsLatest { get; set; }
        public bool IsExpired { get; set; }
        public bool IsBeta { get; set; }
        public bool HasEula { get; set; }
        public bool CanUninstall { get; set; }
        public string? Kb { get; set; }
        public string? Bulletin { get; set; }
        public string? Severity { get; set; }
        public string? ClassificationId { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset ImportedAt { get; set; }
        public long Size { get; set; }
        public string Reboot { get; set; } = "";
        public bool Superseded { get; set; }
    }

    private sealed class TextRow
    {
        public string Language { get; set; } = "";
        public string? Description { get; set; }
        public string? UninstallNotes { get; set; }
        public string? MoreInfoUrl { get; set; }
        public string? SupportUrl { get; set; }
    }
}
