// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;
using Vorrat.Upstream.Content;

namespace Vorrat.Core.Content;

/// <summary>Takt des Ladens; Tests verkürzen ihn.</summary>
internal sealed record ContentTimes
{
    /// <summary>So oft wird nachgesehen, ob es etwas zu tun gibt und ob weiter geladen werden darf.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Wartezeit vor dem zweiten Versuch innerhalb eines Downloads, siehe <see cref="ContentDownloadOptions.RetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Pausen nach gescheiterten Downloads; danach gilt die letzte.</summary>
    public IReadOnlyList<TimeSpan> Pauses { get; init; } = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(12), TimeSpan.FromHours(24)];

    /// <summary>Pause nach so vielen Fehlern hintereinander.</summary>
    public TimeSpan Pause(int attempts) => Pauses[Math.Clamp(attempts - 1, 0, Pauses.Count - 1)];
}

/// <summary>Verteilt eine Bandbreite auf alle Downloads zusammen.</summary>
internal sealed class BandwidthLimit
{
    private readonly Lock _gate = new();
    private long _bytesPerSecond;
    private long _next;

    /// <summary>Megabit je Sekunde; 0 = unbegrenzt.</summary>
    public int MegabitsPerSecond { set => Interlocked.Exchange(ref _bytesPerSecond, value * 125_000L); }

    /// <summary>Wartet, bis so viele Bytes erlaubt waren.</summary>
    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        var rate = Interlocked.Read(ref _bytesPerSecond);
        if (rate == 0) return ValueTask.CompletedTask;
        long wait;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            _next = Math.Max(_next, now) + Math.Max(bytes * 1000L / rate, 1);
            wait = _next - now;
        }
        return new ValueTask(Task.Delay(TimeSpan.FromMilliseconds(wait), ct));
    }
}

/// <summary>Zeitfenster zum Laden.</summary>
internal static class LoadWindow
{
    /// <summary>Jetzt darf geladen werden.</summary>
    public static bool IsOpen(ContentSettings plan, DateTimeOffset now, TimeZoneInfo zone)
    {
        var hour = TimeZoneInfo.ConvertTime(now, zone).Hour;
        return plan.FromHour == plan.UntilHour || (plan.FromHour < plan.UntilHour ? hour >= plan.FromHour && hour < plan.UntilHour : hour >= plan.FromHour || hour < plan.UntilHour);
    }
}

/// <summary>
/// Lädt angeforderte Dateien, immer nur auf einem Knoten. Jeder Durchgang prüft von vorn, ob geladen werden darf: Betriebsart, Zeitfenster, Ordner, Platz, Bedarf.
/// Angehaltene Downloads behalten ihren Teil und gehen dort weiter.
/// </summary>
internal sealed class ContentWorker(
    Db db, Outbound outbound, UpstreamEndpoints endpoints, ContentTimes times, ContentFiles files, ContentRelease release, ContentFolder folder, ContentSignal signal, ISettings settings, ILeases leases, IEventLog eventLog,
    IEventHub events, VorratOptions options, Clock clock, ILogger<ContentWorker> log) : BackgroundService
{
    /// <summary>Merker für alle Knoten: Das Laden ruht, weil der Platz nicht reicht. Der Wert nennt benötigte und freie Gigabyte.</summary>
    internal const string DiskFull = "content.diskFull";

    private const int MaxParallel = 16;

    private readonly ConcurrentDictionary<string, Download> _active = new(StringComparer.Ordinal);
    private readonly BandwidthLimit _bandwidth = new();
    private ContentDownloader? _downloader;
    private UpstreamSettings? _connection;
    private ILease? _lease;
    private ContentRelease.Basis? _matched;
    private string? _problem;
    private readonly IEventHub _events = events;
    private long _nextReport;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (options.Demo) return; // die Beispieldaten bleiben, wie sie sind
        using var changed = _events.Listen("settings", _ => signal.Work.Set());
        using var catalog = _events.Listen(Catalog.CatalogTopics.Catalog, _ => signal.Work.Set());
        using var approvals = _events.Listen(Approvals.ApprovalTopics.Approvals, _ => signal.Work.Set());
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CycleAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogWarning("Das Laden der Update-Dateien stockt: {Message}", ex.Message);
                }
                await signal.Work.WaitAsync(times.Poll, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            await PauseAsync();
            await ReleaseLeaseAsync();
            _downloader?.Dispose();
        }
    }

    private async Task CycleAsync(CancellationToken ct)
    {
        var connection = await outbound.TryGetAsync(ct);
        if (connection is null) await PauseAsync(); // vor allem anderen
        var (basis, open) = await db.ReadAsync(async r => (await release.BasisAsync(r), await r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE state <> 'ready' AND state <> 'missing'")), ct);
        var comeback = connection is not null && await db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM content_files WHERE {Loadable}"), ct) > 0;
        if (basis == _matched && open == 0 && !comeback && _active.IsEmpty)
        {
            await ClearDiskFullAsync(ct);
            await ReleaseLeaseAsync();
            return;
        }
        if (!await HoldLeaseAsync(ct)) return;
        if (basis != _matched) _matched = await db.WriteAsync(release.MatchAsync, ct);

        if (connection is null)
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE content_files SET state = 'missing', next_attempt_at = NULL WHERE state IN ('queued', 'loading', 'failed')"), ct);
            return;
        }
        if (comeback) await db.WriteAsync(tx => tx.ExecuteAsync($"UPDATE content_files SET state = 'queued' WHERE {Loadable}"), ct);

        var plan = await db.ReadAsync(r => settings.GetAsync<ContentSettings>(r), ct);
        if (!LoadWindow.IsOpen(plan, clock.Now, (await settings.GetAsync<GeneralSettings>(ct)).Zone()))
        {
            await PauseAsync();
            return;
        }
        if (!await IsFolderReadyAsync(ct))
        {
            await PauseAsync();
            return;
        }
        if (connection != _connection)
        {
            await PauseAsync(); // laufende Verbindungen gingen noch über den alten Proxy
            _downloader?.Dispose();
            _downloader = new ContentDownloader(new ContentDownloadOptions
            {
                AllowedHosts = endpoints.ContentHosts, MaxParallelDownloads = MaxParallel, Proxy = connection.ToProxy(), RetryDelay = times.RetryDelay, MaxDuration = TimeSpan.FromDays(7), Throttle = _bandwidth.WaitAsync,
            });
            _connection = connection;
        }
        _bandwidth.MegabitsPerSecond = plan.MaxMegabitsPerSecond;
        await DropUnusedAsync(ct);
        await StartAsync(plan, ct);
    }

    /// <summary>Bisher fehlende Dateien, für die es eine Adresse gibt: Der Server war offline, oder der Abgleich hat sie nachgeliefert.</summary>
    private const string Loadable = "state = 'missing' AND unused_since IS NULL AND EXISTS (SELECT 1 FROM catalog_file_urls a WHERE a.sha1 = content_files.sha1)";

    /// <summary>Beginnt weitere Downloads, solange Zahl und Platz reichen.</summary>
    private async Task StartAsync(ContentSettings plan, CancellationToken ct)
    {
        var free = plan.ParallelDownloads - _active.Count;
        if (free <= 0) return;
        var next = await db.ReadAsync(r => r.QueryAsync<ContentRow>(
            """
            SELECT f.*, a.url FROM content_files f JOIN catalog_file_urls a ON a.sha1 = f.sha1
            WHERE f.unused_since IS NULL AND (f.state = 'queued' OR (f.state = 'failed' AND (COALESCE(f.next_attempt_at, 0) <= @now OR f.next_attempt_at > @latest))) ORDER BY f.requested_at, f.sha256 LIMIT @free
            """, new { now = clock.UnixMs, latest = clock.Ahead + times.Pauses.Max(), free }), ct); // später setzt niemand einen Versuch an: Dann ging die Uhr vor
        if (next.Count == 0) return;
        var reserve = (long)plan.MinFreeGigabytes << 30;
        // Freier Platz sinkt schon, während geladen wird; deshalb zählt von laufenden Downloads nur, was noch kommt.
        var left = folder.FreeBytes - reserve - _active.Values.Sum(a => a.Row.Size - a.Received);
        foreach (var row in next)
        {
            var needed = row.Size - PartLength(row.Sha256);
            if (needed > left)
            {
                await SetDiskFullAsync(ct);
                return;
            }
            left -= needed;
            var taken = await db.WriteAsync(async tx =>
            {
                await _lease!.AssertHeldAsync(tx);
                return await tx.ExecuteAsync("UPDATE content_files SET state = 'loading' WHERE sha256 = @Sha256 AND unused_since IS NULL AND state IN ('queued', 'failed')", new { row.Sha256 }) == 1;
            }, ct);
            if (!taken) continue;
            await ClearDiskFullAsync(ct);
            var download = new Download(row, CancellationTokenSource.CreateLinkedTokenSource(ct, _lease!.Lost));
            _active[row.Sha256] = download;
            var downloader = _downloader!;
            download.Task = Task.Run(() => LoadAsync(download, downloader), CancellationToken.None);
        }
    }

    private async Task LoadAsync(Download download, ContentDownloader downloader)
    {
        var row = download.Row;
        var ct = download.Stop.Token;
        try
        {
            await outbound.RequireAsync(ct);
            var path = folder.PathOf(row.Sha256);
            _events.Publish(ContentTopics.Content, new { state = "loading", sha256 = row.Sha256 });
            await downloader.DownloadAsync(new ContentRequest(new Uri(row.Url!), row.Size, row.Sha1, row.Sha256, path), new Progress(this, download), ct);
            if (!await db.WriteAsync(tx => files.SetReadyAsync(tx, row.Sha256), CancellationToken.None)) File.Delete(path); // inzwischen aufgeräumt
        }
        catch (Exception ex)
        {
            try
            {
                await FailAsync(row, ex, ct.IsCancellationRequested);
            }
            catch (Exception failure)
            {
                log.LogWarning("Der Zustand von {File} ließ sich nicht speichern: {Message}", row.Name, failure.Message); // beim nächsten Alleinrecht gilt „loading“ wieder als wartend
            }
        }
        finally
        {
            _active.TryRemove(row.Sha256, out _);
            download.Stop.Dispose();
            signal.Work.Set();
        }
    }

    private async Task FailAsync(ContentRow row, Exception ex, bool stopped)
    {
        // Voller Datenträger: kein Fehler der Datei. Der nächste Durchgang misst den Platz und hält an.
        var full = ex is IOException && folder.IsPresent && folder.FreeBytes < await files.ReserveAsync(CancellationToken.None);
        if (stopped || full || (ex is ApiException api && api.Code == SyncErrors.Offline.Code))
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE content_files SET state = 'queued' WHERE sha256 = @Sha256 AND state = 'loading'", new { row.Sha256 }));
            return;
        }
        var code = ex switch
        {
            ContentDownloadException { Error: ContentError.Unreachable or ContentError.Timeout } => ContentErrors.Unreachable,
            ContentDownloadException { Error: ContentError.Corrupt } => ContentErrors.Corrupt,
            ContentDownloadException => ContentErrors.Unavailable,
            IOException or UnauthorizedAccessException => ContentErrors.FolderUnavailable,
            _ => CommonErrors.Internal,
        };
        log.LogWarning("{File} ließ sich nicht laden: {Message}", row.Name, ex.Message);
        await db.WriteAsync(tx => files.SetFailedAsync(tx, row.Sha256, ContentState.Loading, code.Error().ToInfo(), ex.Message, clock.Now + times.Pause(row.Attempts + 1)));
    }

    /// <summary>Hält Downloads an, die niemand mehr braucht.</summary>
    private async Task DropUnusedAsync(CancellationToken ct)
    {
        if (_active.IsEmpty) return;
        var used = (await db.ReadAsync(r => r.QueryAsync<string>("SELECT sha256 FROM content_files WHERE unused_since IS NULL AND sha256 {IN ids}", new { ids = JsonList.Of(_active.Keys) }), ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var download in _active.Values.Where(a => !used.Contains(a.Row.Sha256))) download.Cancel();
    }

    /// <summary>Hält alle Downloads an und wartet, bis sie stehen.</summary>
    private async Task PauseAsync()
    {
        var running = _active.Values.ToList();
        foreach (var download in running) download.Cancel();
        await Task.WhenAll(running.Select(r => r.Task)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<bool> HoldLeaseAsync(CancellationToken ct)
    {
        if (_lease is { Lost.IsCancellationRequested: false }) return true;
        await PauseAsync();
        await ReleaseLeaseAsync();
        _lease = await leases.TryAcquireAsync("content.download", ct);
        if (_lease is null) return false;
        // Hier lädt noch nichts; was so eingetragen ist, gehört einem Knoten, der ausgefallen ist.
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE content_files SET state = 'queued' WHERE state = 'loading'"), ct);
        return true;
    }

    private async Task ReleaseLeaseAsync()
    {
        if (_lease is not null) await _lease.DisposeAsync();
        _lease = null;
    }

    private async Task<bool> IsFolderReadyAsync(CancellationToken ct)
    {
        try
        {
            await folder.EnsureAsync(ct);
            _problem = null;
            return true;
        }
        catch (ApiException ex)
        {
            if (_problem != ex.Code) log.LogError("Der Ordner für die Update-Dateien ist nicht benutzbar: {Folder} ({Message})", folder.Root, ex.InnerException?.Message ?? "Kennzeichnung fehlt"); // nicht bei jedem Durchgang
            if (_problem != ex.Code) _events.Publish("notices", new { refresh = true });
            _problem = ex.Code;
            return false;
        }
    }

    private async Task SetDiskFullAsync(CancellationToken ct)
    {
        var space = await files.SpaceAsync(ct);
        var (needed, free) = (Gigabytes(space.OpenBytes, up: true), Gigabytes(space.FreeBytes, up: false));
        if (await db.ReadAsync(r => ServerValues.GetAsync(r, DiskFull), ct) is not null) return;
        await db.WriteAsync(async tx =>
        {
            await ServerValues.SetAsync(tx, DiskFull, "1", clock);
            await eventLog.AppendAsync(tx, new OperationalEvent("content", ContentTopics.DiskFull, EventSeverity.Error) { Args = new Dictionary<string, object?> { ["needed"] = needed, ["free"] = free }, ConditionKey = ContentTopics.DiskFull });
            _events.PublishAfter(tx, "notices", new { refresh = true });
            _events.PublishAfter(tx, ContentTopics.Content, new { state = "diskFull" });
        }, ct);
        log.LogWarning("Das Laden der Update-Dateien ruht: {Needed} GB fehlen noch, frei sind {Free} GB.", needed, free);
    }

    private async Task ClearDiskFullAsync(CancellationToken ct)
    {
        if (await db.ReadAsync(r => ServerValues.GetAsync(r, DiskFull), ct) is null) return;
        await db.WriteAsync(async tx =>
        {
            if (await tx.ExecuteAsync("DELETE FROM server_values WHERE name = @DiskFull", new { DiskFull }) == 0) return;
            await eventLog.AppendAsync(tx, new OperationalEvent("content", ContentTopics.Recovered, EventSeverity.Info) { ConditionKey = ContentTopics.DiskFull, Resolved = true });
            _events.PublishAfter(tx, "notices", new { refresh = true });
        }, ct);
    }

    /// <summary>Ganze Gigabyte, wie sie auch das Betriebssystem anzeigt.</summary>
    internal static long Gigabytes(long bytes, bool up) => up ? (bytes + (1L << 30) - 1) >> 30 : Math.Max(bytes, 0) >> 30;

    private long PartLength(string sha256) => new FileInfo(folder.PathOf(sha256) + ContentFolder.PartExtension) is { Exists: true } part ? part.Length : 0;

    private sealed class Download(ContentRow row, CancellationTokenSource stop)
    {
        private long _received;

        public ContentRow Row => row;
        public CancellationTokenSource Stop => stop;
        public Task Task { get; set; } = Task.CompletedTask;
        public long Received { get => Interlocked.Read(ref _received); set => Interlocked.Exchange(ref _received, value); }

        public void Cancel()
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // gerade fertig geworden
            }
        }
    }

    /// <summary>Meldet den Fortschritt, höchstens einmal je Sekunde über alle Downloads.</summary>
    private sealed class Progress(ContentWorker owner, Download download) : IProgress<ContentProgress>
    {
        public void Report(ContentProgress value)
        {
            download.Received = value.Received;
            var now = Environment.TickCount64;
            var next = Interlocked.Read(ref owner._nextReport);
            if (now < next || Interlocked.CompareExchange(ref owner._nextReport, now + 1000, next) != next) return;
            owner._events.Publish(ContentTopics.Content, new { state = "loading", sha256 = download.Row.Sha256, receivedBytes = value.Received, totalBytes = value.Total });
        }
    }
}
