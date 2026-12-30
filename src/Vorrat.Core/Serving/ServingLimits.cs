// SPDX-License-Identifier: MIT
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Serving;

/// <summary>
/// Begrenzt einen einzelnen Rechner, zusätzlich zur Grenze je Adresse: Hinter einer Adresse können viele Rechner stehen, und einer, der in einer Schleife
/// hängt, soll die übrigen nicht aufhalten.
/// </summary>
internal sealed class ComputerThrottle(Clock clock)
{
    /// <summary>Anfragen je Minute. Windows gibt eine Suche nach 200 Antworten auf.</summary>
    internal const int PerMinute = 600;

    /// <summary>Gleichzeitige Anfragen.</summary>
    internal const int AtOnce = 4;

    private readonly Dictionary<string, Entry> _computers = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private long _minute;

    /// <summary>Beginnt eine Anfrage; <c>null</c>, wenn es zu viele sind.</summary>
    public IDisposable? Enter(string computerId)
    {
        lock (_gate)
        {
            if (clock.UnixMs / 60_000 is var minute && minute != _minute)
            {
                _minute = minute;
                foreach (var (id, idle) in _computers.ToList())
                {
                    if (idle.Active == 0) _computers.Remove(id);
                    else idle.Count = 0;
                }
            }
            if (!_computers.TryGetValue(computerId, out var entry)) _computers[computerId] = entry = new Entry();
            if (entry.Count >= PerMinute || entry.Active >= AtOnce) return null;
            entry.Count++;
            entry.Active++;
            return new Release(() => { lock (_gate) entry.Active--; });
        }
    }

    private sealed class Entry
    {
        public int Count;
        public int Active;
    }
}

/// <summary>Geduld mit den Rechnern; Tests verkürzen sie.</summary>
internal sealed record ServingTimes
{
    /// <summary>So lange wartet eine große Antwort auf Platz, dann bekommt der Rechner <see cref="ClientFaultCode.ServerBusy"/>; Windows sucht später von selbst wieder.</summary>
    public TimeSpan Room { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// In dieser Zeit muss ein Rechner das nächste Stück einer Antwort abnehmen (256 KB), sonst endet die Verbindung. Bewusst lang, rund 9 KB je Sekunde: Auch die langsamste Leitung
    /// schafft das, und wer stehen bleibt, belegt den Platz seiner Antwort nur kurz.
    /// </summary>
    public TimeSpan Part { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Teilt den Speicher für große Antworten ein. Einzelne Kernteile haben über 45 Millionen Zeichen; bauten viele Anfragen solche Antworten zugleich, ginge der
/// Speicher aus. Kleine Antworten warten nie.
/// </summary>
/// <remarks>
/// Belegt bleibt der Platz, bis der Rechner alles gelesen hat, und wie schnell das geht, bestimmt er. Deshalb hält keiner die anderen auf: Wer passt, geht an größeren
/// Wartenden vorbei, eine Adresse bekommt höchstens die Hälfte, und auch die größte Antwort zählt nur die Hälfte. So ist neben jeder Adresse noch Platz für die größte einer anderen.
/// </remarks>
internal sealed class AnswerBudget(ServingTimes times)
{
    private const int Unit = 1024 * 1024;
    private const int Units = 64;

    /// <summary>Höchstens so viel belegen die Antworten an eine Adresse zusammen; mehr zählt auch keine einzelne.</summary>
    private const int Share = Units / 2;

    private readonly Lock _gate = new();
    private readonly LinkedList<Request> _waiting = new();
    private readonly HashSet<string> _computers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _addresses = new(StringComparer.Ordinal);
    private int _free = Units;

    /// <summary>Wartet, bis Platz für so viele Zeichen ist; <c>null</c>: braucht keinen. Zurückgeben, wenn die Antwort gesendet ist.</summary>
    /// <param name="characters">Größe der Antwort.</param>
    /// <param name="computerId">Rechner; er bekommt eine große Antwort nach der anderen.</param>
    /// <param name="address">Seine Netzwerkadresse.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<IDisposable?> ReserveAsync(long characters, string computerId, string? address, CancellationToken ct)
    {
        var units = (int)Math.Min(characters / Unit, Share);
        if (units == 0) return null;
        var request = new Request(units, computerId, Networks.CountingKey(address));
        lock (_gate)
        {
            _waiting.AddLast(request);
            Admit();
        }
        try
        {
            await request.Admitted.Task.WaitAsync(times.Room, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_gate)
            {
                if (!_waiting.Remove(request)) Free(request); // kam im selben Augenblick doch noch an die Reihe
            }
            if (ex is TimeoutException) throw new ProtocolException(ClientFaultCode.ServerBusy, null, WindowsOperation.SyncUpdates);
            throw;
        }
        return new Release(() =>
        {
            lock (_gate) Free(request);
        });
    }

    /// <summary>Lässt in der Reihenfolge des Wartens alle vor, die jetzt passen.</summary>
    private void Admit()
    {
        for (var node = _waiting.First; node is not null && _free > 0;)
        {
            var (request, next) = (node.Value, node.Next);
            var held = _addresses.GetValueOrDefault(request.Address);
            if (request.Units <= _free && held + request.Units <= Share && _computers.Add(request.ComputerId))
            {
                _free -= request.Units;
                _addresses[request.Address] = held + request.Units;
                _waiting.Remove(node);
                request.Admitted.SetResult();
            }
            node = next;
        }
    }

    private void Free(Request request)
    {
        _free += request.Units;
        _computers.Remove(request.ComputerId);
        if ((_addresses[request.Address] -= request.Units) == 0) _addresses.Remove(request.Address);
        Admit();
    }

    private sealed class Request(int units, string computerId, string address)
    {
        public int Units { get; } = units;
        public string ComputerId { get; } = computerId;
        public string Address { get; } = address;
        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>Führt beim ersten <c>Dispose</c> etwas aus.</summary>
internal sealed class Release(Action action) : IDisposable
{
    private Action? _action = action;

    public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
}
