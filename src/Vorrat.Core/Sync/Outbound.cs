// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Sync;

/// <summary>
/// Die einzige Stelle, die eine Verbindung nach außen erlaubt. <c>sync</c> und <c>content</c> fragen hier unmittelbar davor. Gelesen wird immer aus der Datenbank, nie
/// aus dem Zwischenspeicher: Wer auf „nur Pakete“ umstellt, verlässt sich darauf, auch mit mehreren Knoten.
/// </summary>
internal sealed class Outbound(Db db, ISettings settings, VorratOptions options)
{
    /// <summary>Verbindungsangaben; <c>null</c>, wenn der Server keine Verbindung aufbauen darf. Die Demo darf nie.</summary>
    public Task<UpstreamSettings?> TryGetAsync(CancellationToken ct) => db.ReadAsync(TryGetAsync, ct);

    /// <summary>Wie <see cref="TryGetAsync(CancellationToken)"/> in einer laufenden Sitzung.</summary>
    public async Task<UpstreamSettings?> TryGetAsync(DbSession session)
    {
        if (options.Demo) return null;
        var connection = await settings.GetAsync<UpstreamSettings>(session);
        return connection.Mode == OperatingMode.Online ? connection : null;
    }

    /// <summary>Verbindungsangaben oder <see cref="SyncErrors.Offline"/>.</summary>
    public async Task<UpstreamSettings> RequireAsync(CancellationToken ct) => await TryGetAsync(ct) ?? throw SyncErrors.Offline.Error();
}

/// <summary>Weckt einen Dienst im Hintergrund, der sonst nur im Takt nachsieht.</summary>
internal sealed class WorkSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>Weckt; mehrmaliges Wecken zählt einmal.</summary>
    public void Set()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // ist schon geweckt
        }
    }

    /// <summary>Wartet, bis jemand weckt oder die Zeit um ist.</summary>
    public Task WaitAsync(TimeSpan time, CancellationToken ct) => _signal.WaitAsync(time, ct);
}
