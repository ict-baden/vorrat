// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Security.Cryptography;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;

namespace Vorrat.Core.Content;

/// <summary>Zeile einer Datei.</summary>
internal sealed class ContentRow
{
    public string Sha256 { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? ReadyAt { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
    public DateTimeOffset? UnusedSince { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? Error { get; set; }

    /// <summary>Adresse bei Microsoft, nur bei Abfragen dazu.</summary>
    public string? Url { get; set; }

    public ContentDescription ToDescription() => new(Sha256, Sha1, Size, Name);
}

/// <summary>Welche Dateien es gibt und in welchem Zustand sie sind.</summary>
internal sealed class ContentFiles(Db db, ICatalog catalog, ContentFolder folder, Outbound outbound, ISettings settings, IStamps stamps, IEventLog log, IEventHub events, ContentSignal signal, Clock clock) : IContentFiles
{
    private const int BufferSize = 256 * 1024;

    /// <summary>Alle Dateien je Update, mit den gebündelten Teilen der gültigen Revision; unbekannte Updates fehlen.</summary>
    public static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<CatalogFile>>> OfAsync(CatalogGraph graph, IEnumerable<Guid> updateIds, Func<IReadOnlyCollection<int>, Task<IReadOnlyList<CatalogFile>>> read)
    {
        var parts = new Dictionary<Guid, IReadOnlyList<int>>();
        foreach (var node in updateIds.Distinct().Select(graph.Find).OfType<CatalogNode>())
        {
            if (!node.IsBundle) parts[node.UpdateId] = [node.RevisionId];
            else
            {
                var closure = graph.Close([node]);
                parts[node.UpdateId] = [.. closure.Nodes.Where(n => n == node || closure.IsBundleMember(n)).Select(n => n.RevisionId)];
            }
        }
        var files = (await read([.. parts.Values.SelectMany(p => p).Distinct()])).Where(IsLoadable).ToLookup(f => f.RevisionId);
        return parts.ToDictionary(p => p.Key, p => (IReadOnlyList<CatalogFile>)[.. p.Value.SelectMany(r => files[r]).DistinctBy(f => f.Sha256)]);
    }

    /// <summary>Verschlüsseltes und Dateien ohne SHA-256 nimmt Windows nicht an.</summary>
    private static bool IsLoadable(CatalogFile file) => !file.IsEncrypted && ContentFolder.IsHash(file.Sha256, 64) && ContentFolder.IsHash(file.Sha1, 40);

    public async Task<ContentRequestResult> RequestAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds)
    {
        var files = (await OfAsync(await catalog.GraphAsync(tx), updateIds, ids => catalog.FilesAsync(tx, ids))).Values.SelectMany(f => f).DistinctBy(f => f.Sha256).ToList();
        if (files.Count == 0) return new ContentRequestResult(0, 0, 0);
        await RequestAsync(tx, files);
        var ready = (await tx.QueryAsync<string>("SELECT sha256 FROM content_files WHERE state = 'ready' AND sha256 {IN ids}", new { ids = Hashes(files) })).ToHashSet(StringComparer.Ordinal);
        return new ContentRequestResult(files.Count, files.Sum(f => f.Size), files.Where(f => !ready.Contains(f.Sha256!)).Sum(f => f.Size));
    }

    /// <summary>Legt fehlende Zeilen an und nimmt vorhandene wieder in Gebrauch.</summary>
    public async Task RequestAsync(DbTx tx, IReadOnlyCollection<CatalogFile> files)
    {
        var online = await outbound.TryGetAsync(tx) is not null;
        var now = clock.UnixMs;
        await tx.ExecuteAsync("UPDATE content_files SET unused_since = NULL, requested_at = @now WHERE unused_since IS NOT NULL AND sha256 {IN ids}", new { now, ids = Hashes(files) });
        var present = (await tx.QueryAsync<string>("SELECT sha256 FROM content_files WHERE sha256 {IN ids}", new { ids = Hashes(files) })).ToHashSet(StringComparer.Ordinal);
        // Eine zweite Datei mit demselben SHA-1 fällt hier heraus und gilt weiter als fehlend.
        await tx.ExecuteAsync("INSERT INTO content_files (sha256, sha1, name, size, state, requested_at) VALUES (@Sha256, @Sha1, @Name, @Size, @state, @now) ON CONFLICT DO NOTHING",
            files.Where(f => !present.Contains(f.Sha256!)).OrderBy(f => f.Sha256, StringComparer.Ordinal).Select(f => new { f.Sha256, f.Sha1, f.Name, f.Size, state = EnumText.Of(online && f.Url is not null ? ContentState.Queued : ContentState.Missing), now }));
        events.PublishAfter(tx, ContentTopics.Content, new { state = "queued" });
        tx.AfterCommit(signal.Work.Set);
    }

    public async Task<IReadOnlyDictionary<Guid, UpdateContentState>> StatesAsync(IReadOnlyCollection<Guid> updateIds, CancellationToken ct = default)
    {
        var files = await OfAsync(await catalog.GraphAsync(ct), updateIds, ids => catalog.FilesAsync(ids, ct));
        var rows = (await db.ReadAsync(r => r.QueryAsync<ContentRow>("SELECT sha256, state, ready_at FROM content_files WHERE sha256 {IN ids}", new { ids = Hashes(files.Values.SelectMany(f => f)) }), ct)).ToDictionary(r => r.Sha256, StringComparer.Ordinal);
        return files.ToDictionary(u => u.Key, u =>
        {
            List<(long Size, ContentState State, DateTimeOffset? ReadyAt)> states = [.. u.Value.Select(f => rows.TryGetValue(f.Sha256!, out var row) ? (f.Size, EnumText.Parse<ContentState>(row.State), row.ReadyAt) : (f.Size, ContentState.Missing, (DateTimeOffset?)null))];
            ContentState[] telling = [ContentState.Failed, ContentState.Missing, ContentState.Loading, ContentState.Queued];
            var state = telling.Cast<ContentState?>().FirstOrDefault(s => states.Any(f => f.State == s)) ?? ContentState.Ready;
            return new UpdateContentState(state, states.Where(f => f.State == ContentState.Ready).Sum(f => f.Size), states.Sum(f => f.Size), state == ContentState.Ready ? states.Max(f => f.ReadyAt) : null);
        });
    }

    public async Task<IReadOnlyDictionary<string, ContentState>> FileStatesAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default) =>
        (await db.ReadAsync(r => r.QueryAsync<ContentRow>("SELECT sha256, state FROM content_files WHERE sha256 {IN ids}", new { ids = JsonList.Of(sha256.Distinct()) }), ct)).ToDictionary(r => r.Sha256, r => EnumText.Parse<ContentState>(r.State), StringComparer.Ordinal);

    public async Task<ReadyFile?> FindAsync(string sha1, CancellationToken ct = default)
    {
        var row = await db.ReadAsync(r => r.FirstAsync<ContentRow>("SELECT * FROM content_files WHERE sha1 = @sha1 AND state = 'ready'", new { sha1 }), ct);
        return row is null ? null : Existing(row);
    }

    public async Task<IReadOnlyList<ReadyFile>> ReadyAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<ContentRow>("SELECT * FROM content_files WHERE state = 'ready' AND sha256 {IN ids} ORDER BY sha256", new { ids = JsonList.Of(sha256.Distinct()) }), ct);
        return [.. rows.Select(Existing).OfType<ReadyFile>()];
    }

    /// <summary>Eine verschwundene Datei gilt als nicht vorhanden, auch bevor die Prüfung es bemerkt.</summary>
    private ReadyFile? Existing(ContentRow row) => folder.PathOf(row.Sha256) is var path && File.Exists(path) ? new ReadyFile(row.ToDescription(), path) : null;

    public async Task AddAsync(ContentDescription file, Stream content, CancellationToken ct = default)
    {
        // Name und Prüfsummen kommen aus einem Paket; der Pfad entsteht nur aus einer geprüften Prüfsumme.
        if (!ContentFolder.IsHash(file.Sha256, 64) || !ContentFolder.IsHash(file.Sha1, 40) || file.Size < 0) throw ContentErrors.Corrupt.Error();
        if ((await ReadyAsync([file.Sha256], ct)).Count > 0) return;
        await folder.EnsureAsync(ct);
        if (folder.FreeBytes - file.Size < await ReserveAsync(ct)) throw ContentErrors.DiskFull.Error();
        var path = folder.PathOf(file.Sha256);
        var temp = $"{path}.{Guid.NewGuid():N}{ContentFolder.TempExtension}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                if (!await CopyAsync(content, target, file, ct)) throw ContentErrors.Corrupt.Error();
                target.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ContentFolder.Unavailable(ex);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        await db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE (sha1 = @Sha1 AND sha256 <> @Sha256) OR (sha256 = @Sha256 AND (sha1 <> @Sha1 OR size <> @Size))", file) > 0) throw ContentErrors.Corrupt.Error();
            await tx.ExecuteAsync("INSERT INTO content_files (sha256, sha1, name, size, state, requested_at) VALUES (@Sha256, @Sha1, @Name, @Size, 'missing', @now) ON CONFLICT (sha256) DO NOTHING", new { file.Sha256, file.Sha1, file.Name, file.Size, now = clock.UnixMs });
            await SetReadyAsync(tx, file.Sha256);
        }, ct);
    }

    /// <summary>Kopiert und vergleicht dabei Größe und beide Prüfsummen.</summary>
    private static async Task<bool> CopyAsync(Stream source, Stream? target, ContentDescription file, CancellationToken ct)
    {
        using IncrementalHash sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1), sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long size = 0;
            for (int read; (read = await source.ReadAsync(buffer, ct)) > 0;)
            {
                if ((size += read) > file.Size) return false;
                sha1.AppendData(buffer, 0, read);
                sha256.AppendData(buffer, 0, read);
                if (target is not null) await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            return size == file.Size && Convert.ToHexStringLower(sha1.GetHashAndReset()) == file.Sha1 && Convert.ToHexStringLower(sha256.GetHashAndReset()) == file.Sha256;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Liest eine vorhandene Datei vollständig und vergleicht sie.</summary>
    public static async Task<bool> IsIntactAsync(string path, ContentDescription file, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return stream.Length == file.Size && await CopyAsync(stream, null, file, ct);
    }

    /// <summary>Trägt eine geprüfte Datei als fertig ein. <c>false</c>, wenn es die Zeile nicht mehr gibt.</summary>
    public async Task<bool> SetReadyAsync(DbTx tx, string sha256)
    {
        var troubled = await IsTroubledAsync(tx);
        if (await tx.ExecuteAsync("UPDATE content_files SET state = 'ready', ready_at = @now, checked_at = @now, attempts = 0, next_attempt_at = NULL, error = NULL WHERE sha256 = @sha256", new { sha256, now = clock.UnixMs }) == 0) return false;
        await stamps.BumpAsync(tx, ContentTopics.Stamp);
        await RecoverAsync(tx, troubled);
        events.PublishAfter(tx, ContentTopics.Content, new { state = "ready", sha256 });
        return true;
    }

    /// <summary>Trägt einen Fehler ein, falls die Datei noch in dem Zustand ist, in dem er auftrat: Inzwischen kann sie mit einem Paket gekommen sein. <paramref name="nextAttempt"/> <c>null</c> heißt, dass es keinen weiteren Versuch gibt, weil die Datei nur mit einem Paket kommen kann.</summary>
    public async Task SetFailedAsync(DbTx tx, string sha256, ContentState from, ErrorInfo error, string? detail, DateTimeOffset? nextAttempt)
    {
        var troubled = await IsTroubledAsync(tx);
        var row = await tx.FirstAsync<ContentRow>("UPDATE content_files SET state = @state, ready_at = NULL, attempts = attempts + 1, next_attempt_at = @nextAttempt, error = @error WHERE sha256 = @sha256 AND state = @from RETURNING *",
            new { sha256, from = EnumText.Of(from), state = EnumText.Of(nextAttempt is null ? ContentState.Missing : ContentState.Failed), nextAttempt, error = VorratJson.Write(error) });
        if (row is null) return;
        if (from == ContentState.Ready) await stamps.BumpAsync(tx, ContentTopics.Stamp);
        events.PublishAfter(tx, ContentTopics.Content, new { state = row.State, sha256 });
        if (troubled) return; // der Zustand ist schon gemeldet
        await log.AppendAsync(tx, new OperationalEvent("content", ContentTopics.Failed, EventSeverity.Warning)
        {
            Args = new Dictionary<string, object?> { ["file"] = row.Name }, Error = error, Detail = detail, ConditionKey = ContentTopics.Failed,
        });
    }

    /// <summary>Eine gebrauchte Datei ist schon einmal gescheitert und seither nicht gelungen.</summary>
    public static async Task<bool> IsTroubledAsync(DbSession session) => await session.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE attempts > 0 AND unused_since IS NULL") > 0;

    /// <summary>Meldet die Entwarnung, wenn mit dieser Änderung der letzte Fehler verschwand.</summary>
    public async Task RecoverAsync(DbTx tx, bool troubledBefore)
    {
        if (troubledBefore && !await IsTroubledAsync(tx)) await log.AppendAsync(tx, new OperationalEvent("content", ContentTopics.Recovered, EventSeverity.Info) { ConditionKey = ContentTopics.Failed, Resolved = true });
    }

    public bool IsReachable => folder.IsPresent;

    public async Task<ContentSpace> SpaceAsync(CancellationToken ct = default)
    {
        var row = await db.ReadAsync(r => r.FirstAsync<SpaceRow>(
            """
            SELECT CAST(COALESCE(SUM(CASE WHEN state = 'ready' THEN size ELSE 0 END), 0) AS BIGINT) AS used, CAST(COALESCE(SUM(CASE WHEN state <> 'ready' AND unused_since IS NULL THEN size ELSE 0 END), 0) AS BIGINT) AS open
            FROM content_files
            """), ct);
        return new ContentSpace(row!.Used, row.Open, folder.FreeBytes, await ReserveAsync(ct));
    }

    /// <summary>So viele Bytes sollen frei bleiben.</summary>
    public async Task<long> ReserveAsync(CancellationToken ct) => (long)(await settings.GetAsync<ContentSettings>(ct)).MinFreeGigabytes << 30;

    private static string Hashes(IEnumerable<CatalogFile> files) => JsonList.Of(files.Select(f => f.Sha256!).Distinct());

    private sealed class SpaceRow
    {
        public long Used { get; set; }
        public long Open { get; set; }
    }
}
