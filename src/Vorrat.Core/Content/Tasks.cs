// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;

namespace Vorrat.Core.Content;

/// <summary>Löscht Update-Dateien, die seit Ablauf der Schonfrist keine Freigabe mehr braucht.</summary>
internal sealed class UnusedFilesTask(ContentRelease release, Db db, VorratOptions options) : IScheduledTask
{
    public string Name => "content.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct)
    {
        if (options.Demo || await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files"), ct) == 0) return;
        await release.RunAsync(Actor.System(), all: false, ct);
    }
}

/// <summary>
/// Prüft die vorhandenen Dateien: jeden Tag, ob sie da sind und die richtige Größe haben, und jede einmal im Monat vollständig gegen beide Prüfsummen.
/// Beschädigtes lädt der Server neu. Entfernt außerdem Reste, zu denen es keinen Eintrag gibt.
/// </summary>
internal sealed class FileCheckTask(Db db, ContentFiles files, ContentFolder folder, ContentSignal signal, Outbound outbound, ISettings settings, VorratOptions options, Clock clock, ILogger<FileCheckTask> log) : IScheduledTask
{
    public const string TaskName = "content.check";

    /// <summary>So alt darf die letzte vollständige Prüfung einer Datei werden.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    public string Name => TaskName;

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct)
    {
        if (options.Demo) return;
        var rows = await db.ReadAsync(r => r.QueryAsync<ContentRow>("SELECT * FROM content_files WHERE state = 'ready' ORDER BY COALESCE(checked_at, 0), sha256"), ct);
        if (!folder.IsPresent && (rows.Count > 0 || !Directory.Exists(folder.Root)))
        {
            if (rows.Count > 0) throw ContentErrors.FolderUnavailable.Error();
            return; // noch nie benutzt
        }
        // Erst alle ansehen, dann lesen: Was ganz fehlt, soll nicht warten, bis der Rest geprüft ist.
        foreach (var row in rows) if (new FileInfo(folder.PathOf(row.Sha256)) is not { Exists: true } file || file.Length != row.Size) await ReplaceAsync(row, "Die Datei fehlt oder hat eine falsche Größe.", ct);
        foreach (var row in rows.Where(r => r.CheckedAt is not { } at || at < clock.Now - MaxAge))
        {
            ct.ThrowIfCancellationRequested();
            bool intact;
            try
            {
                intact = await ContentFiles.IsIntactAsync(folder.PathOf(row.Sha256), row.ToDescription(), ct);
            }
            catch (FileNotFoundException)
            {
                continue; // inzwischen aufgeräumt oder oben schon ersetzt
            }
            if (!intact) await ReplaceAsync(row, "Die Prüfsumme stimmt nicht mehr.", ct);
            else await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE content_files SET checked_at = @now WHERE sha256 = @Sha256", new { row.Sha256, now = clock.UnixMs }), ct);
        }
        await RemoveStraysAsync(ct);
    }

    /// <summary>Nimmt eine beschädigte Datei aus dem Verkehr und lässt sie neu laden; ohne Netz fehlt sie bis zum nächsten Paket.</summary>
    private async Task ReplaceAsync(ContentRow row, string reason, CancellationToken ct)
    {
        if (!folder.IsPresent) throw ContentErrors.FolderUnavailable.Error(); // die Platte ist weg, nicht die Datei
        log.LogError("Update-Datei {Name} ({Sha256}) ist beschädigt: {Reason}", row.Name, row.Sha256, reason);
        var online = await outbound.TryGetAsync(ct) is not null;
        // Zuerst löschen: Danach könnte hier schon die neu geladene liegen.
        try
        {
            File.Delete(folder.PathOf(row.Sha256));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug("Die beschädigte Datei bleibt vorerst liegen: {Message}", ex.Message); // das Laden prüft sie und ersetzt sie
        }
        await db.WriteAsync(async tx =>
        {
            await files.SetFailedAsync(tx, row.Sha256, ContentState.Ready, ContentErrors.Corrupt.Error().ToInfo(), reason, online ? clock.Now : null);
            tx.AfterCommit(signal.Work.Set);
        }, ct);
    }

    /// <summary>Löscht Dateien ohne Eintrag, aber nur solche, deren Name und Ort von diesem Modul stammen, und erst nach der Schonfrist für Unbenutztes.</summary>
    private async Task RemoveStraysAsync(CancellationToken ct)
    {
        var days = Math.Max((await settings.GetAsync<ContentSettings>(ct)).KeepUnusedDays, 1);
        var before = DateTime.UtcNow.AddDays(-days);
        var known = (await db.ReadAsync(r => r.QueryAsync<string>("SELECT sha256 FROM content_files"), ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var file in new DirectoryInfo(folder.Root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            ct.ThrowIfCancellationRequested();
            var hash = file.Name.Split('.')[0];
            if (!ContentFolder.IsHash(hash, 64) || Path.GetDirectoryName(folder.PathOf(hash)) != file.DirectoryName || file.LastWriteTimeUtc >= before) continue;
            if (known.Contains(hash) && file.Extension != ContentFolder.TempExtension) continue;
            try
            {
                file.Delete();
                log.LogInformation("Rest entfernt: {Path}", file.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogDebug("Rest {Path} bleibt liegen: {Message}", file.FullName, ex.Message);
            }
        }
    }
}

/// <summary>Nach dem Zurückspielen einer Sicherung passen Einträge und Dateien womöglich nicht mehr zusammen: alles neu prüfen.</summary>
internal sealed class ContentRestoreCleanup(Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("UPDATE content_files SET state = 'queued' WHERE state = 'loading'");
        await tx.ExecuteAsync("UPDATE content_files SET checked_at = NULL");
        await ScheduledTasks.RequestAsync(tx, FileCheckTask.TaskName, clock);
    }
}
