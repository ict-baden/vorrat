// SPDX-License-Identifier: MIT
using Vorrat.Core.Approvals;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Content;

/// <summary>Datei, die das Aufräumen löschen würde.</summary>
/// <param name="Sha256">SHA-256.</param>
/// <param name="Name">Dateiname.</param>
/// <param name="Size">Größe.</param>
/// <param name="UnusedSince">Seit wann sie keine Freigabe mehr braucht.</param>
public sealed record UnusedFile(string Sha256, string Name, long Size, DateTimeOffset UnusedSince);

/// <summary>Was das Aufräumen löschen würde.</summary>
/// <param name="Files">Zahl der Dateien.</param>
/// <param name="Bytes">Ihre Größe; so viel Platz wird höchstens frei.</param>
/// <param name="Items">Die größten davon.</param>
public sealed record ContentCleanup(int Files, long Bytes, IReadOnlyList<UnusedFile> Items);

/// <summary>Bringt die Dateien mit den Freigaben in Einklang: fordert Fehlendes an, gibt Unbenutztes frei und löscht es nach der Schonfrist.</summary>
internal sealed class ContentRelease(
    Db db, ICatalog catalog, ContentFiles files, ContentFolder folder, IStamps stamps, IEnumerable<IContentUsage> usages, ISettings settings, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxItems = 200;
    private const int BatchSize = 50;

    /// <summary>Unfertiges braucht keine Schonfrist; was gerade lädt, hält erst der <see cref="ContentWorker"/> an.</summary>
    private const string Removable = "unused_since IS NOT NULL AND state <> 'loading' AND (state <> 'ready' OR unused_since <= @limit)";

    private readonly IReadOnlyList<IContentUsage> _usages = [.. usages];

    /// <summary>Stände, von denen abhängt, was gebraucht wird.</summary>
    internal readonly record struct Basis(long Approvals, long Catalog);

    /// <summary>Jemand sagt, was gebraucht wird. Sonst wird nichts gelöscht und nichts ausgeliefert.</summary>
    public bool IsKnown => _usages.Count > 0;

    public async Task<Basis> BasisAsync(DbSession session) => new(await stamps.GetAsync(session, ApprovalTopics.Stamp), await stamps.GetAsync(session, CatalogTopics.Stamp));

    /// <summary>Dateien aller freigegebenen Updates.</summary>
    public Task<IReadOnlyDictionary<string, CatalogFile>> NeededAsync(DbSession session) => FilesAsync(session, u => u.WantedAsync(session));

    /// <summary>Dateien, die bleiben, obwohl niemand sie freigegeben hat, siehe <see cref="IContentUsage.KeptAsync"/>.</summary>
    public Task<IReadOnlyDictionary<string, CatalogFile>> KeptAsync(DbSession session) => FilesAsync(session, u => u.KeptAsync(session));

    private async Task<IReadOnlyDictionary<string, CatalogFile>> FilesAsync(DbSession session, Func<IContentUsage, Task<IReadOnlyCollection<Guid>>> updates)
    {
        var wanted = new HashSet<Guid>();
        foreach (var usage in _usages) wanted.UnionWith(await updates(usage));
        var found = await ContentFiles.OfAsync(await catalog.GraphAsync(session), wanted, ids => catalog.FilesAsync(session, ids));
        return found.Values.SelectMany(f => f).DistinctBy(f => f.Sha256).ToDictionary(f => f.Sha256!, StringComparer.Ordinal);
    }

    /// <summary>Gleicht ab und liefert den Stand, für den das Ergebnis gilt.</summary>
    public async Task<Basis> MatchAsync(DbTx tx)
    {
        if (!IsKnown) return await BasisAsync(tx);
        // Bis zum Ende ändert niemand eine Freigabe; sonst gälte eine gerade freigegebene Datei als unbenutzt.
        await tx.ScalarAsync<long?>("SELECT value FROM stamps WHERE name = @Stamp {SHARE}", new { ApprovalTopics.Stamp });
        var basis = await BasisAsync(tx);
        var needed = await NeededAsync(tx);
        var kept = await KeptAsync(tx);
        var rows = await tx.QueryAsync<ContentRow>("SELECT sha256, state, unused_since FROM content_files");
        var used = rows.Where(r => r.UnusedSince is null).Select(r => r.Sha256).ToHashSet(StringComparer.Ordinal);
        var request = needed.Values.Where(f => !used.Contains(f.Sha256!)).ToList();
        if (request.Count > 0) await files.RequestAsync(tx, request);
        // Behalten heißt: was da ist, bleibt. Angefordert wird dafür nichts.
        bool Stays(ContentRow row) => row.State == EnumText.Of(ContentState.Ready) && kept.ContainsKey(row.Sha256);
        var back = rows.Where(r => r.UnusedSince is not null && !needed.ContainsKey(r.Sha256) && Stays(r)).Select(r => r.Sha256).ToList();
        if (back.Count > 0) await tx.ExecuteAsync("UPDATE content_files SET unused_since = NULL WHERE sha256 {IN ids}", new { ids = JsonList.Of(back) });
        var released = rows.Where(r => r.UnusedSince is null && !needed.ContainsKey(r.Sha256) && !Stays(r)).Select(r => r.Sha256).ToList();
        if (released.Count == 0) return basis;
        var troubled = await ContentFiles.IsTroubledAsync(tx);
        await tx.ExecuteAsync("UPDATE content_files SET unused_since = @now WHERE sha256 {IN ids}", new { now = clock.UnixMs, ids = JsonList.Of(released) });
        await files.RecoverAsync(tx, troubled);
        events.PublishAfter(tx, ContentTopics.Content, new { state = "released" });
        return basis;
    }

    /// <summary>Was jetzt gelöscht würde. <paramref name="all"/> übergeht die Schonfrist.</summary>
    public async Task<ContentCleanup> PreviewAsync(bool all, CancellationToken ct)
    {
        if (!IsKnown) return new ContentCleanup(0, 0, []);
        var limit = await LimitAsync(all, ct);
        return await db.ReadAsync(async r =>
        {
            var sum = await r.FirstAsync<SumRow>($"SELECT COUNT(*) AS files, CAST(COALESCE(SUM(size), 0) AS BIGINT) AS bytes FROM content_files WHERE {Removable}", new { limit });
            var items = await r.QueryAsync<ContentRow>($"SELECT * FROM content_files WHERE {Removable} ORDER BY size DESC, sha256 LIMIT @MaxItems", new { limit, MaxItems });
            return new ContentCleanup((int)sum!.Files, sum.Bytes, [.. items.Select(i => new UnusedFile(i.Sha256, i.Name, i.Size, i.UnusedSince!.Value))]);
        }, ct);
    }

    /// <summary>Löscht. Dateien, die gerade jemand liest und die das Betriebssystem deshalb nicht hergibt, bleiben bis zum nächsten Mal.</summary>
    public async Task<ContentCleanup> RunAsync(Actor actor, bool all, CancellationToken ct)
    {
        if (!IsKnown) return new ContentCleanup(0, 0, []);
        await folder.EnsureAsync(ct);
        var limit = await LimitAsync(all, ct);
        var (count, bytes) = (0, 0L);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        Basis? matched = null;
        while (true)
        {
            var (found, deleted, basis) = await db.WriteAsync(async tx =>
            {
                var current = matched is { } known && known == await BasisAsync(tx) ? known : await MatchAsync(tx);
                // Das Ändern sperrt die Zeilen: Eine Freigabe, die sie gerade wieder braucht, wartet und findet sie danach nicht mehr vor.
                var rows = await tx.QueryAsync<ContentRow>(
                    $"UPDATE content_files SET unused_since = unused_since WHERE sha256 IN (SELECT sha256 FROM content_files WHERE {Removable} AND NOT (sha256 {{IN skipped}}) ORDER BY sha256 LIMIT @BatchSize) AND {Removable} RETURNING sha256, size, state",
                    new { limit, BatchSize, skipped = JsonList.Of(skipped) });
                var gone = rows.Where(Delete).ToList();
                if (gone.Count > 0)
                {
                    await tx.ExecuteAsync("DELETE FROM content_files WHERE sha256 {IN ids}", new { ids = JsonList.Of(gone.Select(g => g.Sha256)) });
                    if (gone.Any(g => g.State == EnumText.Of(ContentState.Ready))) await stamps.BumpAsync(tx, ContentTopics.Stamp);
                    await audit.AppendAsync(tx, actor, new AuditEntry("content", "content.removed") { Details = new { count = gone.Count, bytes = gone.Sum(g => g.Size) } });
                    events.PublishAfter(tx, ContentTopics.Content, new { state = "removed" });
                }
                skipped.UnionWith(rows.Except(gone).Select(r => r.Sha256));
                return (rows.Count, gone, current);
            }, ct);
            matched = basis;
            if (found == 0) return new ContentCleanup(count, bytes, []);
            count += deleted.Count;
            bytes += deleted.Sum(d => d.Size);
        }
    }

    /// <summary>Löscht Datei und angefangenen Teil; <c>false</c>, wenn das Betriebssystem es nicht zulässt.</summary>
    private bool Delete(ContentRow row)
    {
        var path = folder.PathOf(row.Sha256);
        try
        {
            foreach (var file in new[] { path, path + ContentFolder.PartExtension })
            {
                if (File.Exists(file)) File.Delete(file);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<long> LimitAsync(bool all, CancellationToken ct) => (all ? clock.Now : clock.Now.AddDays(-(await settings.GetAsync<ContentSettings>(ct)).KeepUnusedDays)).ToUnixTimeMilliseconds();

    private sealed class SumRow
    {
        public long Files { get; set; }
        public long Bytes { get; set; }
    }
}
