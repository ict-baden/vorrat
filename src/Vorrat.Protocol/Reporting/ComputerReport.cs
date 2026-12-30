// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Vorrat.Protocol;

/// <summary>
/// Zusatzangaben eines Ereignisses (MS-WUSP 2.2.2.3.1, „MiscData Table“): Texte der Form <c>Kürzel=Wert</c>. Groß- und Kleinschreibung unterscheidet:
/// <c>G</c> ist die Fassung des Update-Dienstes, <c>g</c> die Liste fehlgeschlagener Updates.
/// </summary>
public sealed class MiscData
{
    private const int MaxIds = 20_000;
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    /// <summary>Zerlegt die Angaben. Einträge ohne <c>=</c> fallen weg, bei doppelten gilt der erste.</summary>
    /// <param name="entries">Angaben aus <see cref="ReportingEvent.MiscData"/>.</param>
    public MiscData(IEnumerable<string> entries)
    {
        foreach (var entry in entries)
        {
            var at = entry.IndexOf('=');
            if (at > 0) _values.TryAdd(entry[..at], entry[(at + 1)..]);
        }
    }

    /// <summary>Wert zu einem Kürzel.</summary>
    /// <param name="tag">Kürzel, z. B. <c>G</c>.</param>
    public string? this[string tag] => _values.GetValueOrDefault(tag);

    /// <summary>Fassung des Update-Dienstes.</summary>
    public string? ClientVersion => this["G"];

    /// <summary>Benötigte Updates.</summary>
    public IReadOnlyList<Guid> Needed => Ids("U");

    /// <summary>Installierte Updates.</summary>
    public IReadOnlyList<Guid> Installed => Ids("V");

    /// <summary>Installierte Updates, die auf den Neustart warten.</summary>
    public IReadOnlyList<Guid> InstalledPendingRestart => Ids("W");

    /// <summary>Updates, deren Herunterladen, Installieren oder Entfernen scheiterte.</summary>
    public IReadOnlyList<Guid> Failed => Ids("g");

    /// <summary>Heruntergeladene, noch nicht installierte Updates.</summary>
    public IReadOnlyList<Guid> Downloaded => Ids("h");

    /// <summary>Liste von Kennungen, getrennt durch Strichpunkt. Unlesbare Einträge fallen weg.</summary>
    private List<Guid> Ids(string tag)
    {
        List<Guid> ids = [];
        var text = (this[tag] ?? "").AsSpan();
        foreach (var part in text.Split(';'))
        {
            if (Guid.TryParse(text[part].Trim(), out var id) && ids.Count < MaxIds) ids.Add(id);
        }
        return ids;
    }
}

/// <summary>Zustand eines Updates laut Meldung eines Rechners.</summary>
/// <param name="UpdateId">Update.</param>
/// <param name="State">Zustand.</param>
/// <param name="Time">Zeitpunkt nach der Uhr des Rechners.</param>
/// <param name="RevisionNumber">Revision; die Listen der Zustandsmeldung nennen keine.</param>
/// <param name="HResult">Fehlernummer bei <see cref="UpdateState.Failed"/>, soweit bekannt; siehe <see cref="WindowsErrors"/>.</param>
public sealed record UpdateStateReport(Guid UpdateId, UpdateState State, DateTimeOffset Time, int? RevisionNumber = null, int? HResult = null);

/// <summary>Zahl der Updates je Zustand.</summary>
/// <param name="Needed">Benötigt.</param>
/// <param name="Downloaded">Heruntergeladen.</param>
/// <param name="InstalledPendingRestart">Installiert, wartet auf den Neustart.</param>
/// <param name="Installed">Installiert.</param>
/// <param name="Failed">Fehlgeschlagen.</param>
/// <param name="NotApplicable">Passt nicht.</param>
/// <param name="Unknown">Nicht gemeldet.</param>
public sealed record UpdateStateCounts(int Needed, int Downloaded, int InstalledPendingRestart, int Installed, int Failed, int NotApplicable, int Unknown)
{
    /// <summary>Zählt Zustände.</summary>
    /// <param name="states">Zustände.</param>
    public static UpdateStateCounts Of(IEnumerable<UpdateState> states)
    {
        var count = states.CountBy(state => state).ToDictionary();
        int At(UpdateState state) => count.GetValueOrDefault(state);
        return new UpdateStateCounts(At(UpdateState.Needed), At(UpdateState.Downloaded), At(UpdateState.InstalledPendingRestart), At(UpdateState.Installed), At(UpdateState.Failed), At(UpdateState.NotApplicable), At(UpdateState.Unknown));
    }
}

/// <summary>Was ein Rechner mit einer Sendung Ereignisse mitgeteilt hat.</summary>
public sealed record ComputerReport
{
    /// <summary>Zustände der genannten Updates, je Update der jüngste.</summary>
    public required IReadOnlyList<UpdateStateReport> Updates { get; init; }

    /// <summary>
    /// Zeitpunkt der letzten vollständigen Zustandsmeldung (Ereignis 153 oder 156) in der Sendung. Nur dann darf
    /// <see cref="WithOffered"/> aus dem Fehlen eines Updates etwas schließen.
    /// </summary>
    public DateTimeOffset? FullStatusAt { get; init; }

    /// <summary>Letzte erfolgreiche Suche.</summary>
    public DateTimeOffset? DetectionSucceededAt { get; init; }

    /// <summary>Letzte fehlgeschlagene Suche.</summary>
    public DateTimeOffset? DetectionFailedAt { get; init; }

    /// <summary>Fehlernummer der letzten fehlgeschlagenen Suche.</summary>
    public int? DetectionHResult { get; init; }

    /// <summary>Letzter gemeldeter Neustart nach einer Installation.</summary>
    public DateTimeOffset? RebootCompletedAt { get; init; }

    /// <summary>Fassung des Update-Dienstes.</summary>
    public string? ClientVersion { get; init; }

    /// <summary>Ereignisse mit Nummern, die die Spezifikation nicht nennt.</summary>
    public int UnknownEvents { get; init; }

    /// <summary>
    /// Wertet die Ereignisse einer Sendung in zeitlicher Reihenfolge aus. Alle Ereignisse gelten für den Rechner, von dem die Sendung stammt
    /// (Kennung aus dem Cookie); was sie selbst als Kennung angeben, zählt nicht.
    /// </summary>
    /// <param name="events">Ereignisse.</param>
    public static ComputerReport From(IEnumerable<ReportingEvent> events)
    {
        Dictionary<Guid, UpdateStateReport> updates = [];
        var report = new ComputerReport { Updates = [] };
        foreach (var item in events.OrderBy(e => e.Time)) // stabil: bei gleicher Zeit gilt die Reihenfolge der Sendung
        {
            if (item.NamespaceId != 1 || WindowsEvents.Find(item.EventId) is not { } known)
            {
                report = report with { UnknownEvents = report.UnknownEvents + 1 };
                continue;
            }
            var misc = new MiscData(item.MiscData);
            report = report with { ClientVersion = misc.ClientVersion ?? report.ClientVersion };
            report = known.Id switch
            {
                WindowsEvents.DetectionFinished => report with { DetectionSucceededAt = item.Time },
                WindowsEvents.DetectionFailed => report with { DetectionFailedAt = item.Time, DetectionHResult = item.HResult },
                WindowsEvents.RebootCompleted => report with { RebootCompletedAt = item.Time },
                WindowsEvents.Status or WindowsEvents.Status30 => report with { FullStatusAt = item.Time },
                _ => report,
            };
            if (known.Id is WindowsEvents.Status or WindowsEvents.Status30) AddStatus(updates, misc, item.Time);
            else if (known.State is { } state && item.Update is { } update)
            {
                updates[update.UpdateId] = new UpdateStateReport(update.UpdateId, state, item.Time, update.RevisionNumber, state == UpdateState.Failed ? item.HResult : null);
            }
        }
        return report with { Updates = [.. updates.Values] };
    }

    /// <summary>
    /// Ergänzt die angebotenen, aber nicht genannten Updates. Die Listen der Zustandsmeldung enthalten nach MS-WUSP 2.2.2.3.1 nur benötigte,
    /// geladene, installierte und fehlgeschlagene Updates; „passt nicht“ meldet Windows nicht ausdrücklich. War die Meldung vollständig, heißt
    /// Fehlen deshalb „passt nicht“, sonst „unbekannt“.
    /// </summary>
    /// <param name="offered">Updates, zu denen der Server vor der Meldung einen Zustand verlangt hat: Aktionen <c>Install</c>, <c>Uninstall</c>, <c>PreDeploymentCheck</c>.</param>
    public IReadOnlyList<UpdateStateReport> WithOffered(IEnumerable<Guid> offered)
    {
        var known = Updates.Select(update => update.UpdateId).ToHashSet();
        var state = FullStatusAt is null ? UpdateState.Unknown : UpdateState.NotApplicable;
        return [.. Updates, .. offered.Where(known.Add).Select(id => new UpdateStateReport(id, state, FullStatusAt ?? default))];
    }

    private static void AddStatus(Dictionary<Guid, UpdateStateReport> updates, MiscData misc, DateTimeOffset time)
    {
        HashSet<Guid> seen = [];
        Add(misc.Failed, UpdateState.Failed); // steht ein Update in mehreren Listen, gilt die aussagekräftigste
        Add(misc.InstalledPendingRestart, UpdateState.InstalledPendingRestart);
        Add(misc.Installed, UpdateState.Installed);
        Add(misc.Downloaded, UpdateState.Downloaded);
        Add(misc.Needed, UpdateState.Needed);

        void Add(IReadOnlyList<Guid> ids, UpdateState state)
        {
            foreach (var id in ids)
            {
                if (!seen.Add(id)) continue;
                ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(updates, id, out _);
                var known = entry?.State == state ? entry : null; // die Zustandsmeldung nennt weder Revision noch Fehlernummer: behalten
                entry = new UpdateStateReport(id, state, time, known?.RevisionNumber, known?.HResult);
            }
        }
    }
}
