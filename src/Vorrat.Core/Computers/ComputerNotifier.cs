// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Computers;

/// <summary>
/// Meldet geänderte Rechner an die Oberflächen, höchstens einmal je Sekunde: Melden sich tausende Rechner, lädt sonst jede offene Seite ununterbrochen neu.
/// Betrifft eine Meldung mehrere, nennt sie keinen.
/// </summary>
internal sealed class ComputerNotifier(IEventHub events) : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);
    private readonly Lock _gate = new();
    private Timer? _timer;
    private bool _pausing;
    private bool _pending;
    private string? _computer;

    /// <summary>Meldet nach dem Commit.</summary>
    public void ComputerAfter(DbTx tx, string? computerId) => tx.AfterCommit(() => Changed(computerId));

    /// <summary>Meldet eine geänderte Gruppe nach dem Commit; das kommt selten vor und geht gleich hinaus.</summary>
    public void GroupAfter(DbTx tx, string groupId) => events.PublishAfter(tx, ComputerTopics.Computers, new { group = groupId });

    public void Dispose()
    {
        lock (_gate)
        {
            _pausing = true; // danach meldet niemand mehr
            _timer?.Dispose();
        }
    }

    private void Changed(string? computerId)
    {
        lock (_gate)
        {
            if (_pausing)
            {
                _computer = _pending && _computer != computerId ? null : computerId;
                _pending = true;
                return;
            }
            Start();
        }
        events.Publish(ComputerTopics.Computers, new { computer = computerId });
    }

    private void Start()
    {
        _pausing = true;
        _timer ??= new Timer(_ => Elapsed());
        _timer.Change(Pause, Timeout.InfiniteTimeSpan);
    }

    private void Elapsed()
    {
        string? computer;
        lock (_gate)
        {
            _pausing = false;
            if (!_pending) return;
            (computer, _pending, _computer) = (_computer, false, null);
            Start();
        }
        events.Publish(ComputerTopics.Computers, new { computer });
    }
}
