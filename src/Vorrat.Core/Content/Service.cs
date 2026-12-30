// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;

namespace Vorrat.Core.Content;

/// <summary>Was das Laden gerade tut.</summary>
public enum ContentActivity
{
    /// <summary>Alles Angeforderte ist da, oder der Rest kann nur mit einem Paket kommen.</summary>
    Idle,

    /// <summary>Lädt oder beginnt gleich damit.</summary>
    Loading,

    /// <summary>Alles Offene ist gescheitert und wartet auf den nächsten Versuch.</summary>
    WaitingForRetry,

    /// <summary>Wartet auf das Zeitfenster.</summary>
    WaitingForWindow,

    /// <summary>Ruht, weil der Platz nicht reicht.</summary>
    DiskFull,

    /// <summary>Ruht, weil der Ordner für die Dateien nicht erreichbar ist.</summary>
    FolderUnavailable,

    /// <summary>Der Server lädt nichts aus dem Netz.</summary>
    Offline,
}

/// <summary>Überblick über die Update-Dateien.</summary>
/// <param name="Activity">Was gerade geschieht.</param>
/// <param name="Space">Platz.</param>
/// <param name="Files">Zahl der gebrauchten Dateien je Zustand.</param>
/// <param name="UnusedFiles">Dateien ohne Freigabe, die das Aufräumen nach der Schonfrist löscht.</param>
/// <param name="UnusedBytes">Ihre Größe.</param>
public sealed record ContentOverview(ContentActivity Activity, ContentSpace Space, IReadOnlyDictionary<ContentState, int> Files, int UnusedFiles, long UnusedBytes);

/// <summary>Datei in der Liste.</summary>
public sealed record ContentFileItem
{
    /// <summary>SHA-256, zugleich Kennung.</summary>
    public required string Sha256 { get; init; }

    /// <summary>SHA-1.</summary>
    public required string Sha1 { get; init; }

    /// <summary>Dateiname.</summary>
    public required string Name { get; init; }

    /// <summary>Größe.</summary>
    public required long Size { get; init; }

    /// <summary>Schon vorhandene Bytes, auch von unterbrochenen Downloads.</summary>
    public required long ReceivedBytes { get; init; }

    /// <summary>Zustand.</summary>
    public required ContentState State { get; init; }

    /// <summary>Angefordert.</summary>
    public required DateTimeOffset RequestedAt { get; init; }

    /// <summary>Fertig seit.</summary>
    public DateTimeOffset? ReadyAt { get; init; }

    /// <summary>Zuletzt vollständig geprüft.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Seit wann keine Freigabe sie mehr braucht.</summary>
    public DateTimeOffset? UnusedSince { get; init; }

    /// <summary>Fehler hintereinander.</summary>
    public required int Attempts { get; init; }

    /// <summary>Frühester nächster Versuch.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Letzter Fehler.</summary>
    public ErrorInfo? Error { get; init; }
}

/// <summary>Ansicht und Handgriffe für die Oberfläche.</summary>
internal sealed class ContentService(Db db, ContentFiles files, ContentRelease release, ContentFolder folder, ContentSignal signal, ISettings settings, Outbound outbound, IAuditLog audit, IEventHub events, Clock clock)
{
    private static readonly ListDefinition List = new ListDefinition("f.*", "content_files f", "f.sha256")
        .Text("name", "f.name").Token("state", "f.state").Number("size", "f.size").Time("requestedAt", "f.requested_at").Time("readyAt", "f.ready_at", nullable: true).Time("unusedSince", "f.unused_since", nullable: true)
        .Flag("unused", "CASE WHEN f.unused_since IS NULL THEN 0 ELSE 1 END").Search("f.name", "f.sha1", "f.sha256").DefaultSort("-requestedAt");

    public async Task<ContentOverview> OverviewAsync(IAccess access, CancellationToken ct = default)
    {
        RequireView(access);
        var rows = await db.ReadAsync(r => r.QueryAsync<GroupRow>(
            "SELECT state, CASE WHEN unused_since IS NULL THEN 0 ELSE 1 END AS unused, COUNT(*) AS files, CAST(SUM(size) AS BIGINT) AS bytes FROM content_files GROUP BY state, CASE WHEN unused_since IS NULL THEN 0 ELSE 1 END"), ct);
        var counts = Enum.GetValues<ContentState>().ToDictionary(s => s, s => (int)rows.Where(r => !r.Unused && r.State == EnumText.Of(s)).Sum(r => r.Files));
        return new ContentOverview(await ActivityAsync(counts, ct), await files.SpaceAsync(ct), counts, (int)rows.Where(r => r.Unused).Sum(r => r.Files), rows.Where(r => r.Unused).Sum(r => r.Bytes));
    }

    private async Task<ContentActivity> ActivityAsync(Dictionary<ContentState, int> counts, CancellationToken ct)
    {
        var (online, full) = await db.ReadAsync(async r => (await outbound.TryGetAsync(r) is not null, await ServerValues.GetAsync(r, ContentWorker.DiskFull) is not null), ct);
        if (!online) return ContentActivity.Offline;
        if (!folder.IsPresent && counts[ContentState.Ready] > 0) return ContentActivity.FolderUnavailable;
        if (counts[ContentState.Queued] + counts[ContentState.Loading] + counts[ContentState.Failed] == 0) return ContentActivity.Idle;
        if (!LoadWindow.IsOpen(await settings.GetAsync<ContentSettings>(ct), clock.Now, (await settings.GetAsync<GeneralSettings>(ct)).Zone())) return ContentActivity.WaitingForWindow;
        if (full) return ContentActivity.DiskFull;
        return counts[ContentState.Queued] + counts[ContentState.Loading] == 0 ? ContentActivity.WaitingForRetry : ContentActivity.Loading;
    }

    public async Task<Page<ContentFileItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        RequireView(access);
        return (await db.ReadAsync(r => List.PageAsync<ContentRow>(r, query), ct)).Select(Item);
    }

    private ContentFileItem Item(ContentRow row)
    {
        var state = EnumText.Parse<ContentState>(row.State);
        return new ContentFileItem
        {
            Sha256 = row.Sha256, Sha1 = row.Sha1, Name = row.Name, Size = row.Size, State = state, RequestedAt = row.RequestedAt, ReadyAt = row.ReadyAt, CheckedAt = row.CheckedAt, UnusedSince = row.UnusedSince,
            ReceivedBytes = state == ContentState.Ready ? row.Size : new FileInfo(folder.PathOf(row.Sha256) + ContentFolder.PartExtension) is { Exists: true } part ? Math.Min(part.Length, row.Size) : 0,
            Attempts = row.Attempts, NextAttemptAt = row.NextAttemptAt, Error = VorratJson.Read<ErrorInfo>(row.Error),
        };
    }

    /// <summary>Versucht gescheiterte Dateien sofort wieder; ohne Angabe alle.</summary>
    public async Task RetryAsync(IAccess access, string? sha256, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        await db.WriteAsync(async tx =>
        {
            if (sha256 is not null && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE sha256 = @sha256", new { sha256 }) == 0) throw CommonErrors.NotFound.Error();
            var rows = await tx.QueryAsync<ContentRow>("UPDATE content_files SET next_attempt_at = @now WHERE state = 'failed' AND (@sha256 IS NULL OR sha256 = @sha256) RETURNING sha256, name", new { sha256, now = clock.UnixMs });
            if (rows.Count == 0) return;
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("content", "content.retried") { Details = new { count = rows.Count, file = rows.Count == 1 ? rows[0].Name : null } });
            events.PublishAfter(tx, ContentTopics.Content, new { state = "queued" });
            tx.AfterCommit(signal.Work.Set);
        }, ct);
    }

    /// <summary>Was das Aufräumen löschen würde.</summary>
    public Task<ContentCleanup> PreviewAsync(IAccess access, bool all, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        return release.PreviewAsync(all, ct);
    }

    /// <summary>Räumt jetzt auf.</summary>
    public Task<ContentCleanup> CleanupAsync(IAccess access, bool all, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        return release.RunAsync(access.Actor, all, ct);
    }

    /// <summary>Lässt alle Dateien im Hintergrund vollständig gegen ihre Prüfsummen lesen.</summary>
    public async Task CheckAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE content_files SET checked_at = NULL WHERE state = 'ready'");
            await ScheduledTasks.RequestAsync(tx, FileCheckTask.TaskName, clock);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("content", "content.checkRequested"));
        }, ct);
    }

    private static void RequireView(IAccess access)
    {
        if (!access.Has(Permissions.SyncManage)) access.Require(Permissions.UpdatesView);
    }

    private sealed class GroupRow
    {
        public string State { get; set; } = "";
        public bool Unused { get; set; }
        public long Files { get; set; }
        public long Bytes { get; set; }
    }
}

/// <summary>Zustand der Dateien in Liste und Einzelansicht der Updates.</summary>
internal sealed class ContentUpdateExtension(IContentFiles files) : IUpdateExtension
{
    public async Task AddAsync(IAccess access, IReadOnlyList<UpdateListItem> items, CancellationToken ct)
    {
        var states = await files.StatesAsync([.. items.Select(i => i.Id)], ct);
        foreach (var item in items) item.Content = states.TryGetValue(item.Id, out var s) ? new UpdateContent(s.State, s.ReadyBytes, s.TotalBytes) : null;
    }

    public async Task AddAsync(IAccess access, UpdateDetail update, CancellationToken ct)
    {
        var states = await files.FileStatesAsync([.. update.Files.Select(f => f.Sha256).OfType<string>()], ct);
        foreach (var file in update.Files.Where(f => !f.Encrypted)) file.State = file.Sha256 is not null && states.TryGetValue(file.Sha256, out var state) ? state : ContentState.Missing;
    }
}

/// <summary>Hinweise zum Platz und zum Ordner, bevor und wenn das Laden ruht.</summary>
internal sealed class ContentNotices(Db db, IContentFiles files, ContentFolder folder, VorratOptions options) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (options.Demo || !(context.Access.Has(Permissions.SyncManage) || context.Access.Has(Permissions.OperationsSystem))) return [];
        var space = await files.SpaceAsync(ct);
        if (space.UsedBytes > 0 && !folder.IsPresent) return [new Notice("content.folderUnavailable", NoticeSeverity.Critical, "content.notice.folderUnavailable") { Args = new Dictionary<string, object?> { ["folder"] = folder.Root } }];
        if (space.OpenBytes == 0) return [];
        var args = new Dictionary<string, object?> { ["needed"] = ContentWorker.Gigabytes(space.OpenBytes, up: true), ["free"] = ContentWorker.Gigabytes(space.FreeBytes, up: false), ["reserved"] = ContentWorker.Gigabytes(space.ReservedBytes, up: true) };
        if (await db.ReadAsync(r => ServerValues.GetAsync(r, ContentWorker.DiskFull), ct) is not null) return [new Notice("content.diskFull", NoticeSeverity.Critical, "content.notice.diskFull") { Args = args }];
        // Vorher warnen: Das Angeforderte passt nicht mehr ganz auf den Datenträger, auch wenn noch geladen wird.
        return space.OpenBytes > space.FreeBytes - space.ReservedBytes ? [new Notice("content.spaceTight", NoticeSeverity.Warning, "content.notice.spaceTight") { Args = args }] : [];
    }
}
