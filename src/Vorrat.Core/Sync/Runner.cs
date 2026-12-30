// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Upstream;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Sync;

/// <summary>Takt des Abgleichs; Tests verkürzen ihn.</summary>
internal sealed record SyncTimes
{
    /// <summary>So oft wird nach fälligen und verlangten Läufen gesehen und während eines Laufs, ob er weitergehen darf.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Längste Pause, wenn ein Durchgang nach dem anderen scheitert; sie beginnt bei <see cref="Poll"/> und verdoppelt sich.</summary>
    public TimeSpan LongestPause { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Mindestabstand zwischen zwei Meldungen des Fortschritts.</summary>
    public TimeSpan Progress { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Wartezeit vor dem zweiten Versuch einer Anfrage, siehe <see cref="UpstreamOptions.RetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>Der Lauf ist inzwischen abgebrochen; nichts weiter tun.</summary>
internal sealed class SyncStoppedException() : Exception("Der Abgleich wurde abgebrochen.");

/// <summary>
/// Führt einen Lauf aus: erst Kategorien, dann Updates der Auswahl, zuletzt fehlende Teile. Jeder Schritt speichert seinen Anker zusammen mit der
/// Veröffentlichung des Katalogs. Was vorher abbricht, hinterlässt nur aufgenommene Revisionen, die der nächste Lauf übergeht.
/// </summary>
internal sealed class SyncRunner(
    Db db, Outbound outbound, UpstreamEndpoints endpoints, SyncTimes times, ICatalog catalog, ICatalogWriter writer, IAuditLog audit, IEventLog log, IEventHub events, DataFolder folder, DiskSpace disk, Clock clock,
    ILogger<SyncRunner> logger)
{
    /// <summary>
    /// So viel muss neben einer SQLite-Datenbank frei sein. Ist sie erst voll, lässt sich nicht einmal mehr eintragen, dass der Lauf gescheitert ist, und er begönne bei
    /// Microsoft immer wieder von vorn.
    /// </summary>
    internal const long MinFreeBytes = 256L << 20;

    private const string Categories = "categories", Updates = "updates";

    /// <summary>Zufällige Kennung dieser Installation gegenüber Microsoft.</summary>
    private const string Account = "sync.account";

    /// <summary>Revisionen, die Microsoft genannt, aber nicht geliefert hat; der Anker nennt sie nicht noch einmal.</summary>
    private const string Missed = "sync.missed";

    /// <summary>So oft wird eine nicht gelieferte Revision verlangt.</summary>
    internal const int MaxTries = 5;

    private const int MaxMissed = 2000;
    private const int MaxReasons = 20;
    private const int KeepDays = 180;

    public async Task RunAsync(SyncRun run, ILease lease, CancellationToken ct)
    {
        var work = new Work(run, lease);
        try
        {
            var connection = await outbound.RequireAsync(ct);
            RequireSpace();
            using var client = new UpstreamClient(new UpstreamOptions { AccountId = await AccountAsync(ct), BaseAddress = endpoints.Service, Proxy = connection.ToProxy(), RetryDelay = times.RetryDelay });
            work.Client = client;
            work.Missed = await db.ReadAsync(async r => (VorratJson.Read<List<MissedRevision>>(await ServerValues.GetAsync(r, Missed)) ?? []).ToDictionary(m => new UpdateIdentity(m.Id, m.Revision), m => m.Tries), ct);

            var list = await client.GetCategoryRevisionsAsync(await AnchorAsync(Categories, ct), ct);
            await ImportAsync(work, await catalog.MissingAsync(list.Revisions, ct), ct);
            await CompleteAsync(work, (Categories, list.Anchor), [], ct);
            if (run.Scope == SyncScope.Full)
            {
                var filter = await db.ReadAsync(SyncSelectionService.FilterAsync, ct);
                if (filter.Products.Count == 0 || filter.Classifications.Count == 0) throw SyncErrors.NothingSelected.Error(); // inzwischen abgewählt
                list = await client.GetUpdateRevisionsAsync(filter, await AnchorAsync(Updates, ct), ct);
                await ImportAsync(work, await catalog.MissingAsync(list.Revisions, ct), ct);
                await CompleteAsync(work, (Updates, list.Anchor), [.. filter.Products, .. filter.Classifications], ct);
                await FillGapsAsync(work, ct);
            }
            await FinishAsync(work, SyncRunState.Succeeded, null, null);
        }
        catch (SyncStoppedException)
        {
            logger.LogInformation("Der Abgleich {Run} wurde abgebrochen.", run.Id);
        }
        catch (Exception) when (lease.Lost.IsCancellationRequested)
        {
            logger.LogWarning("Der Abgleich {Run} endet hier; ein anderer Knoten macht weiter.", run.Id);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Endet nur der Server, bleibt der Lauf stehen und geht nach dem Start weiter. Von Hand Abgebrochenes ist schon eingetragen.
            if (await outbound.TryGetAsync(CancellationToken.None) is null) await FinishAsync(work, SyncRunState.Cancelled, SyncErrors.Offline.Error().ToInfo(), null);
        }
        catch (ApiException ex) when (ex.Code == SyncErrors.Offline.Code)
        {
            await FinishAsync(work, SyncRunState.Cancelled, ex.ToInfo(), null);
        }
        catch (UpstreamException ex)
        {
            logger.LogWarning("Der Abgleich mit Microsoft ist gescheitert ({Error}): {Message}", ex.Error, ex.Message);
            await FinishAsync(work, SyncRunState.Failed, SyncErrors.Of(ex.Error).Error().ToInfo(), ex.ServerCode is null ? ex.Message : $"{ex.Message} ({ex.ServerCode})");
        }
        catch (ApiException ex)
        {
            await FinishAsync(work, SyncRunState.Failed, ex.ToInfo(), ex.Message);
        }
        catch (Exception ex) when (!db.IsUnavailable(ex)) // sonst bleibt der Lauf stehen, bis die Datenbank wieder da ist
        {
            logger.LogError(ex, "Der Abgleich {Run} ist gescheitert.", run.Id);
            await FinishAsync(work, SyncRunState.Failed, CommonErrors.Internal.Error().ToInfo(), ex.Message);
        }
    }

    /// <summary>Beendet einen Lauf, der gar nicht erst beginnen darf.</summary>
    public Task RefuseAsync(SyncRun run, ILease lease, ApiException reason) => FinishAsync(new Work(run, lease), SyncRunState.Failed, reason.ToInfo(), null);

    private async Task ImportAsync(Work work, IReadOnlyCollection<UpdateIdentity> identities, CancellationToken ct)
    {
        work.Total += identities.Count;
        await ReportAsync(work, force: true, ct);
        if (identities.Count == 0) return;
        var result = await writer.ImportAsync(Actor.System(), LoadAsync(work, identities, ct), async (tx, part) =>
        {
            await work.Lease.AssertHeldAsync(tx);
            var going = await tx.ExecuteAsync("UPDATE sync_runs SET new_updates = new_updates + @added, rejected = rejected + @rejected WHERE id = @Id AND state = 'running'",
                new { added = part.NewUpdates, rejected = part.Rejected.Count, work.Run.Id });
            if (going == 0) throw new SyncStoppedException();
        }, ct);
        foreach (var rejected in result.Rejected) work.Reject(rejected.Identity, rejected.Reason);
    }

    private async IAsyncEnumerable<CatalogSource> LoadAsync(Work work, IReadOnlyCollection<UpdateIdentity> identities, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var update in work.Client!.GetUpdatesAsync(identities, null, ct))
        {
            work.Done++;
            work.Asked.Add(update.Identity);
            await ReportAsync(work, force: false, ct);
            if (update.Failure == UpstreamUpdateFailure.None)
            {
                work.Missed.Remove(update.Identity);
                yield return new CatalogSource(update.Identity, update.Xml, update.Files);
                continue;
            }
            work.Missed[update.Identity] = work.Missed.GetValueOrDefault(update.Identity) + 1;
            work.Failures++;
            work.Reject(update.Identity, update.FailureDetail ?? "");
            // Einzelne Lücken holt der nächste Lauf nach. So viele sind keine Lücken mehr; dann darf der Anker nicht weiterrücken.
            if (work.Failures > MaxMissed) throw new UpstreamException(UpstreamError.InvalidResponse, "Microsoft liefert zu viele der genannten Updates nicht.");
        }
    }

    /// <summary>Schließt einen Schritt ab: Veröffentlichung, Anker, Lücken und Stand der Auswahl gelten zusammen oder gar nicht.</summary>
    private async Task CompleteAsync(Work work, (string Name, string? Anchor)? reached, IReadOnlyCollection<Guid> selection, CancellationToken ct) => await db.WriteAsync(async tx =>
    {
        await work.Lease.AssertHeldAsync(tx);
        if (await tx.ExecuteAsync("UPDATE sync_runs SET rejected = rejected + @failures WHERE id = @Id AND state = 'running'", new { failures = work.Failures - work.Counted, work.Run.Id }) == 0) throw new SyncStoppedException();
        if (reached is { Anchor: { } anchor, Name: var name })
        {
            await tx.ExecuteAsync("INSERT INTO sync_anchors (name, anchor, updated_at) VALUES (@name, @anchor, @now) ON CONFLICT (name) DO UPDATE SET anchor = excluded.anchor, updated_at = excluded.updated_at", new { name, anchor, now = clock.UnixMs });
        }
        if (selection.Count > 0) await tx.ExecuteAsync("UPDATE sync_selection SET synced_at = @now WHERE category_id {IN ids}", new { now = clock.UnixMs, ids = UpdateIds.List(selection) });
        await ServerValues.SetAsync(tx, Missed, VorratJson.Write(work.Missed.TakeLast(MaxMissed).Select(m => new MissedRevision(m.Key.UpdateId, m.Key.Revision, m.Value))), clock);
        if (await ServerValues.GetAsync(tx, CatalogTopics.Unpublished) is not null) await writer.PublishAsync(tx, Actor.System()); // auch, was ein abgebrochener Lauf hinterließ
        var counted = work.Failures;
        tx.AfterCommit(() => work.Counted = counted);
    }, ct);

    /// <summary>Holt, was Bündel nennen und der Katalog nicht hat, und was Microsoft früher nicht geliefert hat.</summary>
    private async Task FillGapsAsync(Work work, CancellationToken ct)
    {
        var open = await catalog.MissingAsync([.. work.Missed.Keys], ct);
        for (var level = 0; level < 4; level++) // Teile können selbst Bündel sein
        {
            var graph = await catalog.GraphAsync(ct);
            var wanted = graph.MissingMembers.Concat(open).Where(i => work.Missed.GetValueOrDefault(i) < MaxTries && work.Asked.Add(i)).ToList();
            if (wanted.Count == 0) return;
            open = [];
            await ImportAsync(work, wanted, ct);
            await CompleteAsync(work, null, [], ct);
        }
    }

    /// <summary>Hält den Fortschritt fest und prüft dabei, ob der Lauf weitergehen darf.</summary>
    private async Task ReportAsync(Work work, bool force, CancellationToken ct)
    {
        if (!force && Environment.TickCount64 < work.NextReport) return;
        work.NextReport = Environment.TickCount64 + (long)times.Progress.TotalMilliseconds;
        await outbound.RequireAsync(ct);
        RequireSpace();
        var going = await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE sync_runs SET done = @Done, total = @Total, received_bytes = @Received WHERE id = @Id AND state = 'running'", new { work.Done, work.Total, work.Received, work.Run.Id }), ct);
        if (going == 0) throw new SyncStoppedException();
        events.Publish(SyncTopics.Sync, new { run = work.Run.Id, state = "running", done = work.Done, total = work.Total, receivedBytes = work.Received });
    }

    /// <summary>PostgreSQL liegt oft auf einem anderen Rechner; dort misst der Server nichts.</summary>
    private void RequireSpace()
    {
        if (db.Kind == DatabaseKind.Sqlite && disk.Free(folder.Root) is { } free && free < MinFreeBytes) throw SyncErrors.DiskFull.With(("needed", MinFreeBytes >> 20), ("free", free >> 20));
    }

    private Task FinishAsync(Work work, SyncRunState state, ErrorInfo? error, string? detail) => db.WriteAsync(async tx =>
    {
        var row = await tx.FirstAsync<SyncRunRow>("UPDATE sync_runs SET state = @state, finished_at = @now, done = @Done, total = @Total, received_bytes = @received, error = @error, detail = @detail WHERE id = @Id AND state = 'running' RETURNING *", new
        {
            state = EnumText.Of(state), now = clock.UnixMs, work.Done, work.Total, received = work.Received, error = error is null ? null : VorratJson.Write(error), detail = work.Describe(detail), work.Run.Id,
        });
        if (row is null) return; // inzwischen abgebrochen
        await work.Lease.AssertHeldAsync(tx);
        await audit.AppendAsync(tx, Actor.System(), new AuditEntry("sync", "sync.finished") { Success = state == SyncRunState.Succeeded, Details = new { count = row.NewUpdates, error = error?.Code } });
        var failedBefore = await tx.ScalarAsync<string>("SELECT state FROM sync_runs WHERE id <> @Id AND state IN ('succeeded', 'failed') ORDER BY started_at DESC, id DESC LIMIT 1", new { work.Run.Id }) == EnumText.Of(SyncRunState.Failed);
        if (state == SyncRunState.Failed && !failedBefore)
        {
            await log.AppendAsync(tx, new OperationalEvent("sync", SyncTopics.Failed, EventSeverity.Error) { Error = error, Detail = detail, ConditionKey = SyncTopics.Failed });
        }
        if (state == SyncRunState.Succeeded)
        {
            if (failedBefore) await log.AppendAsync(tx, new OperationalEvent("sync", SyncTopics.Recovered, EventSeverity.Info) { ConditionKey = SyncTopics.Failed, Resolved = true });
            if (row.NewUpdates > 0) await log.AppendAsync(tx, new OperationalEvent("sync", SyncTopics.NewUpdates, EventSeverity.Info) { Args = new Dictionary<string, object?> { ["count"] = row.NewUpdates } });
        }
        // Der letzte gelungene Lauf bleibt, damit seine Zeit bekannt ist.
        await tx.ExecuteAsync("DELETE FROM sync_runs WHERE started_at < @old AND state <> 'running' AND id <> @Id AND id <> COALESCE((SELECT s.id FROM sync_runs s WHERE s.state = 'succeeded' AND s.scope = 'full' ORDER BY s.finished_at DESC LIMIT 1), '')", new { work.Run.Id, old = clock.Now.AddDays(-KeepDays) });
        events.PublishAfter(tx, SyncTopics.Sync, new { run = row.Id, state = row.State });
    }, CancellationToken.None);

    private Task<string?> AnchorAsync(string name, CancellationToken ct) => db.ReadAsync(r => r.ScalarAsync<string>("SELECT anchor FROM sync_anchors WHERE name = @name", new { name }), ct);

    private Task<Guid> AccountAsync(CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("INSERT INTO server_values (name, value, updated_at) VALUES (@Account, @value, @now) ON CONFLICT (name) DO NOTHING", new { Account, value = Guid.NewGuid().ToString("D"), now = clock.UnixMs });
        return Guid.Parse((await ServerValues.GetAsync(tx, Account))!);
    }, ct);

    private sealed record MissedRevision(Guid Id, int Revision, int Tries);

    /// <summary>Zwischenstand eines Laufs.</summary>
    private sealed class Work(SyncRun run, ILease lease)
    {
        private readonly List<string> _reasons = [];

        public SyncRun Run => run;
        public ILease Lease => lease;
        public UpstreamClient? Client { get; set; }
        public Dictionary<UpdateIdentity, int> Missed { get; set; } = [];
        public int Done { get; set; }
        public int Total { get; set; }
        public long NextReport { get; set; }

        /// <summary>In diesem Lauf schon verlangt; ein zweites Mal hilft erst später.</summary>
        public HashSet<UpdateIdentity> Asked { get; } = [];

        /// <summary>Nicht gelieferte Revisionen und wie viele davon schon beim Lauf vermerkt sind.</summary>
        public int Failures { get; set; }
        public int Counted { get; set; }
        public long Received => Client?.ReceivedBytes ?? 0;

        public void Reject(UpdateIdentity identity, string reason)
        {
            if (_reasons.Count < MaxReasons) _reasons.Add($"{identity}: {TextLimit.Cut(reason, 300)}");
        }

        public string? Describe(string? detail)
        {
            var lines = detail is null ? _reasons : _reasons.Prepend(detail);
            var text = string.Join('\n', lines);
            return text.Length == 0 ? null : text;
        }
    }
}

/// <summary>Beginnt fällige Läufe und führt den verlangten aus, immer nur auf einem Knoten.</summary>
internal sealed class SyncWorker(Db db, SyncService service, SyncRunner runner, Outbound outbound, ILeases leases, WorkAttempts attempts, IEventHub events, SyncTimes times, ILogger<SyncWorker> log) : BackgroundService
{
    private const string Work = "sync.run";
    private readonly WorkSignal _signal = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var own = events.Listen(SyncTopics.Sync, m => { if (!m.Data.TryGetProperty("done", out _)) _signal.Set(); }); // Fortschritt weckt niemanden
        using var settings = events.Listen("settings", _ => _signal.Set());
        var pause = times.Poll;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await StepAsync(stoppingToken);
                pause = times.Poll;
                await _signal.WaitAsync(times.Poll, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Ein stehengebliebener Lauf beginnt von vorn und fragt Microsoft noch einmal nach allem. Deshalb immer seltener; wer etwas verlangt oder abbricht, weckt sofort.
                log.LogWarning("Der Abgleich konnte nicht beginnen oder enden, nächster Versuch in {Pause}: {Message}", pause, ex.Message);
                await _signal.WaitAsync(TimeSpan.Zero, CancellationToken.None); // was bis hierher weckte, gehört zu dem gescheiterten Durchgang
                await _signal.WaitAsync(pause, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                pause = pause * 2 < times.LongestPause ? pause * 2 : times.LongestPause;
            }
        }
    }

    private async Task StepAsync(CancellationToken stopping)
    {
        await service.StartDueAsync(stopping);
        if (await CurrentAsync(stopping) is null) return;
        await using var lease = await leases.TryAcquireAsync(Work, stopping);
        if (lease is null || await CurrentAsync(stopping) is not { } run) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping, lease.Lost);
        try
        {
            await attempts.RunAsync(Work, async () =>
            {
                var running = runner.RunAsync(run, lease, stop.Token);
                try
                {
                    await WatchAsync(run, running, stop);
                }
                catch
                {
                    await stop.CancelAsync();
                    await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    throw;
                }
                await running;
            }, stopping);
        }
        catch (ApiException ex) when (ex.Code == OperationsErrors.WorkCrashed.Code)
        {
            await runner.RefuseAsync(run, lease, ex);
            await attempts.ForgetAsync(Work, stopping); // der nächste Lauf darf es wieder versuchen
        }
    }

    /// <summary>Hält einen Lauf sofort an, wenn ihn jemand abbricht oder der Server keine Verbindung mehr aufbauen darf, auch wenn Microsoft gerade schweigt.</summary>
    private async Task WatchAsync(SyncRun run, Task running, CancellationTokenSource stop)
    {
        while (!running.IsCompleted && !stop.IsCancellationRequested)
        {
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                await Task.WhenAny(running, _signal.WaitAsync(times.Poll, idle.Token));
                await idle.CancelAsync();
            }
            if (running.IsCompleted || stop.IsCancellationRequested) break;
            if ((await CurrentAsync(CancellationToken.None))?.Id != run.Id || await outbound.TryGetAsync(CancellationToken.None) is null) await stop.CancelAsync();
        }
        _signal.Set(); // ein Wecken kann in der letzten Wartezeit untergegangen sein
    }

    private async Task<SyncRun?> CurrentAsync(CancellationToken ct) => (await db.ReadAsync(r => r.FirstAsync<SyncRunRow>("SELECT * FROM sync_runs WHERE state = 'running'"), ct))?.ToRun();
}
