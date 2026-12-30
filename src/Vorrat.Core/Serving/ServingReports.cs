// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Serving;

/// <summary>Zählt, was am Windows-Zugang geschieht, seit dem Start dieses Knotens; liefert Messwerte und den Hinweis auf abgewiesene Rechner.</summary>
internal sealed class ServingStatistics(IEventHub events, Clock clock) : IMetricSource, INoticeSource
{
    private readonly long[] _requests = new long[Enum.GetValues<WindowsOperation>().Length];
    private readonly long[] _faults = new long[Enum.GetValues<ClientFaultCode>().Length];
    private readonly Lock _gate = new();
    private long _scans, _bytes, _reported, _refusedTotal, _refusedHour, _refused;

    public void Request(WindowsOperation operation) => Interlocked.Increment(ref _requests[(int)operation]);

    public void Fault(ClientFaultCode code) => Interlocked.Increment(ref _faults[(int)code]);

    public void Answered(long bytes) => Interlocked.Add(ref _bytes, bytes);

    /// <summary>Ein Rechner hat den Abgleich der Software zu Ende gebracht.</summary>
    public void ScanFinished() => Interlocked.Increment(ref _scans);

    public void Reported(int count) => Interlocked.Add(ref _reported, count);

    /// <summary>Ein neuer Rechner wurde abgewiesen, weil in dieser Stunde schon zu viele kamen.</summary>
    public void Refused()
    {
        bool first;
        lock (_gate)
        {
            var hour = Hour;
            first = hour != _refusedHour;
            if (first) (_refusedHour, _refused) = (hour, 0);
            _refused++;
            _refusedTotal++;
        }
        if (first) events.Publish("notices", new { refresh = true });
    }

    public Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        foreach (var operation in Enum.GetValues<WindowsOperation>()) writer.Counter("vorrat_client_calls_total", "Calls by Windows computers on this node.", Interlocked.Read(ref _requests[(int)operation]), ("operation", operation.ToString()));
        foreach (var code in Enum.GetValues<ClientFaultCode>()) writer.Counter("vorrat_client_faults_total", "SOAP faults sent to Windows computers on this node.", Interlocked.Read(ref _faults[(int)code]), ("code", code.ToString()));
        writer.Counter("vorrat_client_scans_total", "Finished software scans on this node.", Interlocked.Read(ref _scans));
        writer.Counter("vorrat_client_answer_bytes_total", "Uncompressed size of the answers to Windows computers, without files.", Interlocked.Read(ref _bytes));
        writer.Counter("vorrat_client_events_total", "Events reported by Windows computers to this node.", Interlocked.Read(ref _reported));
        lock (_gate) writer.Counter("vorrat_client_computers_refused_total", "New computers refused because too many came within an hour.", _refusedTotal);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        lock (_gate)
        {
            // Die Grenze gilt je Stunde; danach melden sich die Abgewiesenen von selbst wieder.
            if (_refused == 0 || Hour - _refusedHour > 1 || !context.Access.Has(Permissions.ComputersView)) return Task.FromResult<IReadOnlyList<Notice>>([]);
            return Task.FromResult<IReadOnlyList<Notice>>([new Notice($"serving.refused.{_refusedHour}", NoticeSeverity.Warning, "serving.notice.refused") { Args = new Dictionary<string, object?> { ["count"] = _refused } }]);
        }
    }

    private long Hour => clock.UnixMs / 3_600_000;
}

/// <summary>
/// Macht aus gemeldeten Fehlern Betriebsereignisse, auf die Alarmregeln hören können. Scheitert ein Update auf fünfhundert Rechnern, ist das eine Nachricht
/// und nicht fünfhundert; die Zustände der einzelnen Rechner führt das Modul <c>computers</c>.
/// </summary>
internal sealed class FailureReporter(Db db, IEventLog events, ICatalog catalog, IComputers computers, ISettings settings, Clock clock, ILogger<FailureReporter> log)
{
    // Getrennt: Fehler beim Suchen kann ein Rechner beliebig viele erfinden, sie sollen die Fehler an Updates nicht verdrängen.
    private readonly FailureMemory _updates = new(clock);
    private readonly FailureMemory _searches = new(clock);

    /// <summary>Meldet die Fehler einer Sendung, soweit sie heute noch nicht gemeldet sind. Scheitert das Melden, ist die Sendung trotzdem ausgewertet.</summary>
    public async Task ReportAsync(ComputerIdentity computer, IReadOnlyList<ReportingEvent> sent, CancellationToken ct)
    {
        var report = ComputerReport.From(sent);
        var graph = await catalog.GraphAsync(ct);
        // Fremde Updates, etwa aus dem Store, gehen diesen Server nichts an; Zustandsmeldungen ohne Fehlernummer wiederholen nur, was schon gemeldet war.
        var failed = report.Updates.Where(u => u is { State: UpdateState.Failed, HResult: not null } && graph.Find(u.UpdateId) is not null).Where(u => _updates.IsNew(computer.Id, u.UpdateId, u.HResult!.Value)).Take(20).ToList();
        var scan = report is { DetectionFailedAt: { } bad, DetectionHResult: { } code } && !(report.DetectionSucceededAt > bad) && _searches.IsNew(computer.Id, Guid.Empty, code) ? code : (int?)null;
        if (failed.Count == 0 && scan is null) return;
        try
        {
            var name = (await db.ReadAsync(r => computers.ListAsync(r, computer.GroupId), ct)).FirstOrDefault(c => c.Id == computer.Id)?.Name ?? computer.Id;
            var titles = await catalog.SummariesAsync([.. failed.Select(u => u.UpdateId)], (await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage, ct);
            foreach (var update in failed)
            {
                var title = titles.GetValueOrDefault(update.UpdateId)?.Title ?? update.UpdateId.ToString();
                await events.WriteAsync(new OperationalEvent("serving", ServingTopics.UpdateFailed, EventSeverity.Warning)
                {
                    Subject = new EventSubject("update", update.UpdateId.ToString("D"), title), OccurredAt = update.Time,
                    Args = new Dictionary<string, object?> { ["title"] = title, ["computer"] = name, ["error"] = WindowsErrors.Hex(update.HResult!.Value) },
                }, ct);
            }
            if (scan is { } error)
            {
                await events.WriteAsync(new OperationalEvent("serving", ServingTopics.ScanFailed, EventSeverity.Warning)
                {
                    Subject = new EventSubject("computer", computer.Id, name), OccurredAt = report.DetectionFailedAt,
                    Args = new Dictionary<string, object?> { ["computer"] = name, ["error"] = WindowsErrors.Hex(error) },
                }, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Gemeldete Fehler des Rechners {Computer} ließen sich nicht als Ereignis festhalten.", computer.Id);
        }
    }
}

/// <summary>
/// Merkt sich einen Tag lang, welche Fehler schon gemeldet sind. Fehlernummern kommen unbestätigt von den Rechnern: Einer allein bringt deshalb nur wenige neue am Tag unter, und ist das
/// Gedächtnis voll, weicht der älteste Eintrag. Lieber eine Meldung doppelt als eine verschluckt.
/// </summary>
internal sealed class FailureMemory(Clock clock, int max = 10_000)
{
    /// <summary>So viele neue Fehler nimmt der Server einem Rechner am Tag ab.</summary>
    internal const int PerComputer = 20;

    private static readonly TimeSpan Quiet = TimeSpan.FromDays(1);
    private readonly Dictionary<(Guid UpdateId, int HResult), DateTimeOffset> _reported = [];
    private readonly Dictionary<string, (DateTimeOffset Since, int Count)> _computers = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Der Fehler ist heute noch nicht gemeldet und gilt damit als gemeldet.</summary>
    public bool IsNew(string computerId, Guid updateId, int hresult)
    {
        var now = clock.Now;
        lock (_gate)
        {
            if (_reported.TryGetValue((updateId, hresult), out var at) && now - at < Quiet) return false;
            var own = _computers.TryGetValue(computerId, out var known) && now - known.Since < Quiet ? known : (Since: now, Count: 0);
            if (own.Count >= PerComputer) return false;
            Set(_computers, computerId, own with { Count = own.Count + 1 }, c => c.Since);
            Set(_reported, (updateId, hresult), now, t => t);
            return true;
        }
    }

    private void Set<TKey, TValue>(Dictionary<TKey, TValue> entries, TKey key, TValue value, Func<TValue, DateTimeOffset> age) where TKey : notnull
    {
        if (entries.Count >= max && !entries.ContainsKey(key)) entries.Remove(entries.MinBy(e => age(e.Value)).Key);
        entries[key] = value;
    }
}
