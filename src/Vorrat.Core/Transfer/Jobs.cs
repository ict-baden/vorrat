// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Transfer;

/// <summary>Womit ein Vorgang gerade beschäftigt ist. Texte: <c>transfer.phase.&lt;Wert&gt;</c>.</summary>
public enum TransferPhase
{
    /// <summary>Schreibt das Paket in den Ordner.</summary>
    Writing,

    /// <summary>Prüft das Paket; noch ist nichts übernommen.</summary>
    Verifying,

    /// <summary>Übernimmt die Update-Dateien. Abbrechen lässt den Stand der Updates unverändert.</summary>
    Copying,

    /// <summary>Nimmt die Updates auf und macht sie gültig. Lässt sich nicht mehr abbrechen.</summary>
    Finishing,
}

/// <summary>Jemand hat den Vorgang abgebrochen; der Zustand steht schon in der Datenbank.</summary>
internal sealed class TransferCancelledException() : Exception("Abgebrochen.");

/// <summary>
/// Führt das Ausgeben in einen Ordner und das Einlesen im Hintergrund aus, im ganzen Verbund eines zur Zeit. Abgebrochen wird über die Datenbank: Der Vorgang merkt es beim
/// nächsten Fortschritt, gleich auf welchem Knoten er läuft.
/// </summary>
internal sealed class TransferJobs(Db db, ILeases leases, IEventHub events, Clock clock, ILogger<TransferJobs> log) : IHostedService
{
    private const string LeaseName = "transfer.job";
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);

    /// <summary>Beginnt einen Vorgang. <paramref name="prepare"/> legt die Zeile an und liefert ihre Kennung und die Arbeit.</summary>
    public async Task<string> StartAsync(Func<ILease, Task<(string Id, Func<TransferJob, Task> Work)>> prepare, CancellationToken ct)
    {
        var lease = await leases.TryAcquireAsync(LeaseName, ct) ?? throw TransferErrors.Running.Error();
        try
        {
            await InterruptedAsync(lease, ct);
            var (id, work) = await prepare(lease);
            _running[id] = Task.Run(() => RunAsync(id, lease, work), CancellationToken.None);
            return id;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    /// <summary>Wartet auf einen Vorgang dieses Knotens.</summary>
    public Task WaitAsync(string id) => _running.GetValueOrDefault(id) ?? Task.CompletedTask;

    /// <summary>
    /// Räumt nach einem Absturz auf. Das Alleinrecht des alten Prozesses läuft erst nach einer halben Minute ab, deshalb im Hintergrund und mit Geduld.
    /// </summary>
    public void BeginRecovery() => _running["recovery"] = Task.Run(async () =>
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                if (await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM transfer_packages WHERE state = 'running'"), _stopping.Token) == 0) return;
                if (await leases.TryAcquireAsync(LeaseName, _stopping.Token) is { } lease)
                {
                    await using (lease) await InterruptedAsync(lease, _stopping.Token);
                    return;
                }
            }
            catch (Exception ex) when (!_stopping.IsCancellationRequested)
            {
                log.LogWarning("Unterbrochene Übergaben konnten nicht gelesen werden: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(10), _stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    });

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await Task.WhenAll(_running.Values).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Wer das Alleinrecht hat, weiß: Was noch als laufend gilt, läuft nicht mehr.</summary>
    private Task InterruptedAsync(ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        await tx.ExecuteAsync("UPDATE transfer_packages SET state = 'failed', phase = NULL, finished_at = @now, error = @error WHERE state = 'running'", new { now = clock.Now, error = VorratJson.Write(TransferErrors.Interrupted.Error().ToInfo()) });
    }, ct);

    private async Task RunAsync(string id, ILease lease, Func<TransferJob, Task> work)
    {
        await using var held = lease;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, lease.Lost);
        try
        {
            await work(new TransferJob(id, db, events, lease, stop.Token));
        }
        catch (TransferCancelledException)
        {
            log.LogInformation("Übergabe {Id} wurde abgebrochen.", id);
        }
        catch (Exception ex)
        {
            var error = ex switch
            {
                _ when stop.IsCancellationRequested => TransferErrors.Interrupted.Error(),
                ApiException api => api,
                IOException or UnauthorizedAccessException => TransferErrors.FolderUnavailable.Error(),
                _ => CommonErrors.Internal.Error(),
            };
            if (error.Status >= 500) log.LogError(ex, "Übergabe {Id} ist gescheitert.", id);
            else log.LogWarning("Übergabe {Id} ist gescheitert: {Message}", id, ex.Message);
            await FailAsync(id, error);
        }
        finally
        {
            _running.TryRemove(id, out _);
            events.Publish(TransferTopics.Transfer, new { package = id });
        }
    }

    private async Task FailAsync(string id, ApiException error)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // auch beim Beenden des Servers noch festhalten
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE transfer_packages SET state = 'failed', phase = NULL, finished_at = @now, error = @error WHERE id = @id AND state = 'running'",
                new { id, now = clock.Now, error = VorratJson.Write(error.ToInfo()) }), limit.Token);
        }
        catch (Exception ex)
        {
            log.LogWarning("Das Ende der Übergabe {Id} ließ sich nicht speichern: {Message}", id, ex.Message);
        }
    }
}

/// <summary>Ein laufender Vorgang.</summary>
internal sealed class TransferJob(string id, Db db, IEventHub events, ILease lease, CancellationToken ct)
{
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(1);
    private long _last = Stopwatch.GetTimestamp();

    public string Id => id;

    public ILease Lease => lease;

    /// <summary>Endet beim Beenden des Servers und beim Verlust des Alleinrechts.</summary>
    public CancellationToken Ct => ct;

    /// <summary>Es ist wieder Zeit für eine Meldung.</summary>
    public bool IsDue => Stopwatch.GetElapsedTime(_last) >= Pace;

    /// <summary>Speichert den Fortschritt, wenn die letzte Meldung eine Sekunde her ist, und merkt dabei einen Abbruch.</summary>
    public Task ProgressAsync(long done) => IsDue ? SaveAsync(done, null) : Task.CompletedTask;

    /// <summary>Speichert Fortschritt und auf Wunsch einen neuen Abschnitt sofort.</summary>
    public async Task SaveAsync(long done, TransferPhase? phase)
    {
        _last = Stopwatch.GetTimestamp();
        var changed = await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE transfer_packages SET done_bytes = @done, phase = COALESCE(@phase, phase) WHERE id = @id AND state = 'running'",
            new { id, done, phase = phase is { } p ? EnumText.Of(p) : null }), ct);
        if (changed == 0) throw new TransferCancelledException();
        events.Publish(TransferTopics.Transfer, new { package = id });
    }
}

/// <summary>Beim Start: Was ein abgestürzter Server angefangen hat, gilt als unterbrochen.</summary>
internal sealed class TransferStartup(TransferJobs jobs) : IStartupStep
{
    public Task RunAsync(CancellationToken ct)
    {
        jobs.BeginRecovery();
        return Task.CompletedTask;
    }
}

/// <summary>Entfernt liegengebliebene Uploads.</summary>
internal sealed class TransferCleanupTask(TransferUploads uploads) : IScheduledTask
{
    public string Name => "transfer.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public Task RunAsync(CancellationToken ct) => Task.Run(uploads.Clean, ct);
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung: Nummern, die seither vergeben wurden, kennen nur noch die Empfänger. Neue beginnen weit dahinter, sonst wiesen
/// diese die nächsten Pakete als veraltet ab.
/// </summary>
internal sealed class TransferRestoreCleanup(Clock clock) : IRestoreCleanup
{
    /// <summary>Mehr Pakete gibt niemand zwischen zwei Sicherungen aus.</summary>
    internal const int Gap = 1000;

    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("UPDATE transfer_identity SET counter = counter + @gap", new { gap = Gap });
        await tx.ExecuteAsync("UPDATE transfer_packages SET state = 'cancelled', phase = NULL, finished_at = @now WHERE state = 'running'", new { now = clock.Now });
    }
}
