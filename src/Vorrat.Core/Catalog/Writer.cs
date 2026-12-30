// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Audit;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Protocol;
using Vorrat.Upstream;
using Vorrat.Upstream.Metadata;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Catalog;

/// <summary>Eine Revision, fertig zum Schreiben: gelesen, zerlegt und gepackt.</summary>
internal sealed record PreparedRevision(UpdateMetadata Metadata, PreparedContent Xml, PreparedContent? Core, int CoreSize, PreparedContent? Extended, IReadOnlyList<UpstreamFileUrl> Urls);

/// <summary>Nimmt Revisionen in den Katalog auf.</summary>
internal sealed class CatalogWriter(Db db, IStamps stamps, IAuditLog audit, IEventHub events, IContentStore content, FragmentStore fragments, GraphStore graphs, Clock clock, ILogger<CatalogWriter> log) : ICatalogWriter
{
    /// <summary>So viele Revisionen je Transaktion.</summary>
    internal const int BatchCount = 250;

    /// <summary>So viele Bytes ungepacktes XML je Portion; eine einzelne größere Revision bildet eine eigene.</summary>
    internal const long BatchBytes = 32L * 1024 * 1024;

    /// <summary>Ab hier wird eine Revision allein verarbeitet: Zerlegen braucht ein Mehrfaches ihrer Größe.</summary>
    private const int LargeBytes = 4 * 1024 * 1024;

    private static readonly ParallelOptions Parallelism = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) };

    public async Task<CatalogImportResult> ImportAsync(Actor actor, IAsyncEnumerable<CatalogSource> updates, Func<DbTx, CatalogImportResult, Task>? inTransaction = null, CancellationToken ct = default)
    {
        var total = CatalogImportResult.None;
        var batch = new List<CatalogSource>();
        long bytes = 0;
        await foreach (var update in updates.WithCancellation(ct))
        {
            if (batch.Count > 0 && (batch.Count >= BatchCount || bytes + update.Xml.Length > BatchBytes)) await FlushAsync();
            batch.Add(update);
            bytes += update.Xml.Length;
        }
        if (batch.Count > 0) await FlushAsync();
        return total;

        async Task FlushAsync()
        {
            total += await ImportBatchAsync(actor, batch, inTransaction, ct);
            batch = [];
            // Einzelne Revisionen brauchen beim Zerlegen mehrere hundert MB. Ohne Nachhilfe behielte sie der Prozess und nähme für die nächste neue.
            if (bytes >= BatchBytes) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            bytes = 0;
        }
    }

    private async Task<CatalogImportResult> ImportBatchAsync(Actor actor, List<CatalogSource> batch, Func<DbTx, CatalogImportResult, Task>? inTransaction, CancellationToken ct)
    {
        // Bekanntes gar nicht erst zerlegen. In der Transaktion wird noch einmal nachgesehen.
        var known = await db.ReadAsync(r => PresentAsync(r, batch.Select(b => b.Identity)), ct);
        var rejected = new List<CatalogRejection>();
        var prepared = Prepare([.. batch.Where(b => !known.Contains(b.Identity)).DistinctBy(b => b.Identity)], rejected, ct);
        foreach (var item in rejected) log.LogWarning("Update {Identity} wird nicht aufgenommen: {Reason}", item.Identity, item.Reason);
        var urls = batch.Where(b => known.Contains(b.Identity)).SelectMany(b => b.Urls).Concat(prepared.SelectMany(p => p.Urls)).DistinctBy(u => u.Sha1).ToList();
        return await db.WriteAsync(async tx =>
        {
            var result = await WriteAsync(tx, prepared) with { Rejected = rejected };
            result = result with { Known = batch.Count - result.Added - rejected.Count };
            await UrlsAsync(tx, urls);
            if (result.Added > 0) await ServerValues.SetAsync(tx, CatalogTopics.Unpublished, "1", clock);
            if (result.Added > 0) await audit.AppendAsync(tx, actor, new AuditEntry("catalog", "updates.imported") { Details = new { count = result.Added, expired = result.Expired } });
            if (inTransaction is not null) await inTransaction(tx, result);
            return result;
        }, ct);
    }

    private List<PreparedRevision> Prepare(IReadOnlyList<CatalogSource> sources, List<CatalogRejection> rejected, CancellationToken ct)
    {
        var results = new PreparedRevision?[sources.Count];
        var gate = new Lock();
        Parallel.For(0, sources.Count, Parallelism, i => { if (sources[i].Xml.Length < LargeBytes) One(i); });
        for (var i = 0; i < sources.Count; i++) if (sources[i].Xml.Length >= LargeBytes) One(i);
        return [.. results.OfType<PreparedRevision>()];

        void One(int i)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[i];
            try
            {
                var metadata = UpdateMetadataParser.Parse(source.Xml, ct: ct);
                if (metadata.Identity != source.Identity) throw new UpdateMetadataException($"Das XML nennt eine andere Kennung: {metadata.Identity}.");
                var xml = content.Prepare(FragmentStore.Bytes(source.Xml));
                // Zurückgezogenes braucht seine Teile nur, wenn ein gültiges Bündel es nennt; dann rechnet sie der FragmentStore beim ersten Abruf.
                var parts = metadata is { IsExpired: true, Kind: UpdateKind.Software or UpdateKind.Driver } ? null : fragments.Split(source.Xml, ct);
                results[i] = new PreparedRevision(metadata, xml, parts?.Core, parts?.CoreSize ?? 0, parts?.Extended, source.Urls);
            }
            catch (Exception ex) when (ex is UpdateMetadataException or UpdateFormatException or DecoderFallbackException)
            {
                lock (gate) rejected.Add(new CatalogRejection(source.Identity, ex.Message));
            }
        }
    }

    private static async Task<HashSet<UpdateIdentity>> PresentAsync(DbSession session, IEnumerable<UpdateIdentity> identities)
    {
        var wanted = identities.ToHashSet();
        var rows = await session.QueryAsync<IdentityRow>("SELECT update_id, revision FROM catalog_updates WHERE update_id {IN ids}", new { ids = UpdateIds.List(wanted.Select(w => w.UpdateId).Distinct()) });
        wanted.IntersectWith(rows.Select(r => new UpdateIdentity(Guid.Parse(r.UpdateId), r.Revision)));
        return wanted;
    }

    private async Task<CatalogImportResult> WriteAsync(DbTx tx, List<PreparedRevision> prepared)
    {
        if (prepared.Count == 0) return CatalogImportResult.None;
        // Sperrt den Zähler bis zum Ende der Transaktion; ein zweiter Schreiber wartet hier und sieht danach, was der erste aufgenommen hat.
        await tx.ExecuteAsync("UPDATE catalog_sequence SET next = next WHERE id = 1");
        var ids = UpdateIds.List(prepared.Select(p => p.Metadata.Identity.UpdateId).Distinct());
        var numbers = (await tx.QueryAsync<IdentityRow>("SELECT revision_id, update_id, revision FROM catalog_revisions WHERE update_id {IN ids}", new { ids })).ToDictionary(r => (r.UpdateId, r.Revision), r => r.RevisionId);
        var present = await PresentAsync(tx, prepared.Select(p => p.Metadata.Identity));
        prepared = [.. prepared.Where(p => !present.Contains(p.Metadata.Identity))];

        var now = clock.UnixMs;
        var unnumbered = prepared.Select(p => (UpdateId: UpdateIds.Text(p.Metadata.Identity.UpdateId), p.Metadata.Identity.Revision)).Where(k => !numbers.ContainsKey(k)).ToList();
        if (unnumbered.Count > 0)
        {
            var next = await tx.ScalarAsync<long>("UPDATE catalog_sequence SET next = next + @count WHERE id = 1 RETURNING next", new { count = unnumbered.Count });
            if (next - 1 > int.MaxValue) throw CatalogErrors.NumbersExhausted.Error();
            var first = (int)(next - unnumbered.Count);
            for (var i = 0; i < unnumbered.Count; i++) numbers[unnumbered[i]] = first + i;
            await tx.ExecuteAsync("INSERT INTO catalog_revisions (revision_id, update_id, revision, assigned_at) VALUES (@number, @id, @revision, @now)",
                unnumbered.Select(k => new { number = numbers[k], id = k.UpdateId, revision = k.Revision, now }));
        }
        foreach (var item in prepared) await InsertAsync(tx, numbers[(UpdateIds.Text(item.Metadata.Identity.UpdateId), item.Metadata.Identity.Revision)], item, now);
        await tx.ExecuteAsync("UPDATE catalog_revisions SET removed_at = NULL WHERE removed_at IS NOT NULL AND update_id {IN ids} AND revision_id IN (SELECT u.revision_id FROM catalog_updates u WHERE u.update_id {IN ids})", new { ids });
        await tx.ExecuteAsync("UPDATE catalog_updates SET is_latest = CASE WHEN revision = (SELECT MAX(o.revision) FROM catalog_updates o WHERE o.update_id = catalog_updates.update_id) THEN 1 ELSE 0 END WHERE update_id {IN ids}", new { ids });
        return new CatalogImportResult(prepared.Count, prepared.Count(p => p.Metadata is { Kind: UpdateKind.Software, ExplicitlyDeployable: true, IsExpired: false }), prepared.Count(p => p.Metadata.IsExpired), 0, []);
    }

    private async Task InsertAsync(DbTx tx, int number, PreparedRevision item, long now)
    {
        var m = item.Metadata;
        var id = UpdateIds.Text(m.Identity.UpdateId);
        var main = m.TextFor("en");
        // Dieselbe Datei kann ein Update mehrmals nennen, etwa als Lizenztext für mehrere Regionen.
        var files = m.Files.Select(f => (Kind: CatalogFileKind.Payload, File: f)).Concat(m.EulaFiles.Select(e => (Kind: CatalogFileKind.Eula, e.File))).DistinctBy(f => f.File.Sha1).ToList();
        var size = files.Sum(f => f.File.Size);
        var reboot = EnumText.Of(m.Installation?.Reboot ?? RebootBehavior.NeverReboots);
        await tx.ExecuteAsync(
            """
            INSERT INTO catalog_updates (revision_id, update_id, revision, kind, is_latest, is_deployable, is_expired, is_beta, is_encrypted, has_eula, can_uninstall, category_type, excluded_by_default,
                title, kb, bulletin, severity, classification_id, created_at, imported_at, own_size, own_reboot, own_builds, size, reboot, superseded, core_size)
            VALUES (@number, @id, @revision, @kind, 0, @deployable, @expired, @beta, @encrypted, @eula, @uninstall, @CategoryType, @excluded,
                @title, @kb, @bulletin, @severity, @classification, @created, @now, @size, @reboot, @builds, @size, @reboot, 0, @coreSize)
            """,
            new
            {
                number, id, revision = m.Identity.Revision, kind = EnumText.Of(m.Kind), deployable = m.ExplicitlyDeployable, expired = m.IsExpired, beta = m.IsBeta, encrypted = m.IsEncrypted, eula = m.HasEula, uninstall = m.CanUninstall,
                m.CategoryType, excluded = m.ExcludedByDefault, title = Clean(main.Title, 1000) ?? id, kb = Clean(m.KbArticle, 100), bulletin = Clean(m.SecurityBulletin, 100), severity = Clean(m.Severity, 40)?.ToLowerInvariant(),
                classification = m.ClassificationId is { } c ? UpdateIds.Text(c) : null, created = m.CreationDate, now, size, reboot, builds = m.Builds?.ToString(), coreSize = item.CoreSize,
            });

        await PartAsync(FragmentStore.Metadata, item.Xml);
        if (item.Core is not null) await PartAsync(FragmentStore.Core, item.Core);
        if (item.Extended is not null) await PartAsync(FragmentStore.Extended, item.Extended);

        var texts = ProductInfo.Languages.Select(l => (Language: l, Text: CatalogLanguage.Exact(m, l))).Where(t => t.Text is not null).ToList();
        if (texts.All(t => t.Language != CatalogLanguage.Fallback)) texts.Add((CatalogLanguage.Fallback, main)); // immer eine Fassung für alle übrigen
        await tx.ExecuteAsync("INSERT INTO catalog_texts (revision_id, language, title, description, uninstall_notes, more_info_url, support_url) VALUES (@number, @language, @title, @description, @notes, @info, @support)",
            texts.Select(t => new { number, language = t.Language, title = Clean(t.Text!.Title, 1000) ?? id, description = Clean(t.Text.Description, 20_000), notes = Clean(t.Text.UninstallNotes, 20_000), info = WebAddress(t.Text.MoreInfoUrl), support = WebAddress(t.Text.SupportUrl) }));

        await tx.ExecuteAsync("INSERT INTO catalog_prerequisites (revision_id, group_no, update_id, is_category) VALUES (@number, @group, @id, @category)",
            m.Prerequisites.SelectMany((g, i) => g.AnyOf.Distinct().Select(p => new { number, group = i, id = UpdateIds.Text(p), category = g.IsCategory })));
        await tx.ExecuteAsync("INSERT INTO catalog_bundles (revision_id, group_no, update_id, revision) VALUES (@number, @group, @id, @revision)",
            m.BundledUpdates.SelectMany((g, i) => g.AnyOf.Distinct().Select(b => new { number, group = i, id = UpdateIds.Text(b.UpdateId), revision = b.Revision })));
        await tx.ExecuteAsync("INSERT INTO catalog_supersedes (revision_id, update_id) VALUES (@number, @id)", m.SupersededUpdates.Distinct().Select(s => new { number, id = UpdateIds.Text(s) }));
        await tx.ExecuteAsync(
            "INSERT INTO catalog_files (revision_id, position, kind, name, size, sha1, sha256, patching_type, is_encrypted) VALUES (@number, @position, @kind, @name, @size, @sha1, @sha256, @patching, @encrypted)",
            files.Select((f, i) => new { number, position = i, kind = EnumText.Of(f.Kind), name = f.File.Name, size = f.File.Size, sha1 = f.File.Sha1, sha256 = f.File.Sha256, patching = f.File.PatchingType, encrypted = f.File.IsEncrypted }));

        async Task PartAsync(string part, PreparedContent stored) =>
            await tx.ExecuteAsync("INSERT INTO catalog_contents (revision_id, part, content_sha256) VALUES (@number, @part, @sha)", new { number, part, sha = await content.PutAsync(tx, stored) });
    }

    /// <summary>Microsoft ändert die Adressen von Dateien; es gilt die zuletzt genannte.</summary>
    private async Task UrlsAsync(DbTx tx, List<UpstreamFileUrl> urls)
    {
        if (urls.Count == 0) return;
        await tx.ExecuteAsync(
            """
            INSERT INTO catalog_file_urls (sha1, url, updated_at) VALUES (@sha1, @url, @now)
            ON CONFLICT (sha1) DO UPDATE SET url = excluded.url, updated_at = excluded.updated_at WHERE catalog_file_urls.url <> excluded.url
            """,
            urls.OrderBy(u => u.Sha1, StringComparer.Ordinal).Select(u => new { sha1 = u.Sha1.ToLowerInvariant(), url = u.Url.AbsoluteUri, now = clock.UnixMs })); // feste Reihenfolge: keine gegenseitigen Sperren
    }

    public Task PublishAsync(Actor actor, CancellationToken ct = default) => db.WriteAsync(tx => PublishAsync(tx, actor), ct);

    public async Task PublishAsync(DbTx tx, Actor actor)
    {
        await tx.ExecuteAsync("UPDATE catalog_sequence SET next = next WHERE id = 1"); // zuerst: Bis zum Ende nimmt niemand etwas auf
        await tx.ExecuteAsync("DELETE FROM server_values WHERE name = @name", new { name = CatalogTopics.Unpublished });
        var stamp = await stamps.BumpAsync(tx, CatalogTopics.Stamp);
        var graph = await GraphStore.LoadAsync(tx, stamp);
        var stored = (await tx.QueryAsync<DerivedRow>("SELECT revision_id, size, reboot, superseded FROM catalog_updates WHERE is_deployable = 1 OR superseded = 1")).ToDictionary(r => r.RevisionId);
        var changed = new List<object>();
        foreach (var row in stored.Values)
        {
            var node = graph.Find(row.RevisionId)!;
            var (size, reboot) = Derive(graph, node);
            if (row.Size != size || row.Reboot != reboot || row.Superseded != node.IsSuperseded) changed.Add(new { number = node.RevisionId, size, reboot, superseded = node.IsSuperseded });
        }
        if (changed.Count > 0) await tx.ExecuteAsync("UPDATE catalog_updates SET size = @size, reboot = @reboot, superseded = @superseded WHERE revision_id = @number", changed);
        await audit.AppendAsync(tx, actor, new AuditEntry("catalog", "catalog.published") { Details = new { count = graph.Offerable.Count } });
        tx.AfterCommit(() => graphs.Use(graph));
        events.PublishAfter(tx, CatalogTopics.Catalog, new { stamp });
    }

    private static (long Size, string Reboot) Derive(CatalogGraph graph, CatalogNode node)
    {
        if (!node.IsBundle) return (node.OwnSize, EnumText.Of(node.OwnReboot));
        var closure = graph.Close([node]);
        var parts = closure.Nodes.Where(n => n == node || closure.IsBundleMember(n)).ToList();
        return (parts.Sum(p => p.OwnSize), EnumText.Of(parts.Max(p => p.OwnReboot)));
    }

    public async Task<int> RemoveAsync(DbTx tx, Actor actor, IReadOnlyCollection<Guid> updateIds)
    {
        var ids = UpdateIds.List(updateIds.Distinct());
        await tx.ExecuteAsync("UPDATE catalog_sequence SET next = next WHERE id = 1"); // nicht zugleich mit einer Aufnahme
        await tx.ExecuteAsync("UPDATE catalog_revisions SET removed_at = @now WHERE removed_at IS NULL AND update_id {IN ids}", new { ids, now = clock.UnixMs });
        var removed = await tx.ExecuteAsync("DELETE FROM catalog_updates WHERE update_id {IN ids}", new { ids });
        if (removed == 0) return 0;
        await tx.ExecuteAsync("DELETE FROM catalog_file_urls WHERE NOT EXISTS (SELECT 1 FROM catalog_files f WHERE f.sha1 = catalog_file_urls.sha1)");
        await audit.AppendAsync(tx, actor, new AuditEntry("catalog", "updates.removed") { Details = new { count = removed } });
        await PublishAsync(tx, actor);
        return removed;
    }

    /// <summary>Fremder Text für eine Spalte: ohne Nullzeichen, begrenzt.</summary>
    private static string? Clean(string? text, int max) => string.IsNullOrWhiteSpace(text) ? null : TextLimit.Cut(text.Trim(), max);

    /// <summary>Nur Adressen, die als Verweis ungefährlich sind.</summary>
    private static string? WebAddress(string? text) =>
        text is { Length: <= 2000 } && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    private sealed class IdentityRow
    {
        public int RevisionId { get; set; }
        public string UpdateId { get; set; } = "";
        public int Revision { get; set; }
    }

    private sealed class DerivedRow
    {
        public int RevisionId { get; set; }
        public long Size { get; set; }
        public string Reboot { get; set; } = "";
        public bool Superseded { get; set; }
    }
}

/// <summary>Sprachen der Oberfläche in der Schreibweise von Microsoft.</summary>
internal static class CatalogLanguage
{
    /// <summary>Diese Fassung gibt es zu jeder Revision.</summary>
    public const string Fallback = "en";

    /// <summary>Text genau dieser Sprache der Oberfläche.</summary>
    public static UpdateText? Exact(UpdateMetadata update, string language)
    {
        var name = language == "zh-Hans" ? "zh-cn" : language;
        return update.Texts.FirstOrDefault(t => t.Language.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Unterstützte Sprache zu einer Angabe von außen.</summary>
    public static string Of(string? language) => ProductInfo.MatchLanguage(language) ?? Fallback;
}
