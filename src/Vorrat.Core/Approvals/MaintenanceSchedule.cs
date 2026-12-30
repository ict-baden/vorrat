// SPDX-License-Identifier: MIT
namespace Vorrat.Core.Approvals;

/// <summary>
/// Wiederkehrendes Wartungsfenster. Beginn und Ende sind Uhrzeiten: Ein Fenster von 22 Uhr über acht Stunden endet um 6 Uhr, auch in den Nächten der Zeitumstellung, denn danach
/// läuft wieder die Produktion. In diesen Nächten dauert es also eine Stunde kürzer oder länger.
/// </summary>
/// <param name="Days">Tage des Beginns, siehe <see cref="DaysOf(IEnumerable{DayOfWeek})"/>.</param>
/// <param name="WeekOfMonth">Nur der erste bis vierte solche Tag im Monat; 5 für den letzten; <c>null</c> jede Woche.</param>
/// <param name="StartMinute">Beginn in Minuten nach Mitternacht.</param>
/// <param name="DurationMinutes">Länge nach der Uhr an der Wand.</param>
/// <param name="TimeZone">Zeitzone nach IANA.</param>
public sealed record MaintenanceWindow(int Days, int? WeekOfMonth, int StartMinute, int DurationMinutes, string TimeZone)
{
    /// <summary>Längstes Fenster: eine Woche.</summary>
    public const int MaxDuration = 7 * 24 * 60;

    /// <summary>Tage als Zahl: Montag 1, Dienstag 2, Mittwoch 4 bis Sonntag 64.</summary>
    public static int DaysOf(IEnumerable<DayOfWeek> days) => days.Aggregate(0, (sum, day) => sum | Bit(day));

    /// <summary>Tage zur Zahl, ab Montag.</summary>
    public static IReadOnlyList<DayOfWeek> DaysOf(int days) => [.. Enumerable.Range(1, 7).Select(d => (DayOfWeek)(d % 7)).Where(d => (days & Bit(d)) != 0)];

    /// <summary>Beginnt an diesem Kalendertag.</summary>
    internal bool StartsOn(DateOnly day)
    {
        if ((Days & Bit(day.DayOfWeek)) == 0) return false;
        return WeekOfMonth switch
        {
            null => true,
            5 => day.AddDays(7).Month != day.Month,
            var week => (day.Day - 1) / 7 + 1 == week,
        };
    }

    private static int Bit(DayOfWeek day) => 1 << (((int)day + 6) % 7);
}

/// <summary>Zeitraum; das Ende gehört nicht mehr dazu.</summary>
/// <param name="Start">Beginn.</param>
/// <param name="End">Ende.</param>
public readonly record struct TimeSlot(DateTimeOffset Start, DateTimeOffset End);

/// <summary>Zustand zu einem Zeitpunkt.</summary>
/// <param name="Open">Es darf installiert werden.</param>
/// <param name="Since">Seit wann das so ist; <c>null</c>, wenn es schon lange so ist.</param>
/// <param name="Until">Bis hierhin bleibt es sicher so; <c>null</c>: für immer.</param>
/// <param name="NextOpenAt">Beginn des nächsten Fensters; <c>null</c>, wenn in den nächsten zwei Jahren keines kommt oder nie eines schließt.</param>
public readonly record struct ScheduleState(bool Open, DateTimeOffset? Since, DateTimeOffset? Until, DateTimeOffset? NextOpenAt);

/// <summary>
/// Wartungsfenster und Sperrzeiten einer Gruppe, reine Berechnung ohne Uhr und Datenbank. Ohne Fenster ist immer offen, außer in Sperrzeiten.
/// </summary>
public sealed class MaintenanceSchedule
{
    /// <summary>So weit zurück und voraus wird auf einmal gerechnet: länger als der größte Abstand zweier monatlicher Fenster.</summary>
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(42);

    private static readonly TimeSpan Farthest = TimeSpan.FromDays(731);

    private readonly List<(MaintenanceWindow Window, TimeZoneInfo Zone)> _windows = [];
    private readonly IReadOnlyList<TimeSlot> _blackouts;

    /// <summary>Baut den Plan. Ein Fenster in einer Zeitzone, die dieser Server nicht kennt, öffnet nie: lieber gar nicht installieren als zur falschen Zeit.</summary>
    public MaintenanceSchedule(IReadOnlyCollection<MaintenanceWindow> windows, IEnumerable<TimeSlot> blackouts)
    {
        HasWindows = windows.Count > 0;
        foreach (var window in windows)
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(window.TimeZone, out var zone)) _windows.Add((window, zone));
        }
        _blackouts = Merge(blackouts.Where(b => b.End > b.Start));
    }

    /// <summary>Es gibt Fenster; sonst ist außerhalb der Sperrzeiten immer offen.</summary>
    public bool HasWindows { get; }

    /// <summary>Zustand zu einem Zeitpunkt.</summary>
    public ScheduleState At(DateTimeOffset now)
    {
        var from = now - Horizon;
        var to = now + Horizon;
        var slots = Open(from, to);
        var current = slots.FindIndex(s => s.Start <= now && now < s.End);
        if (current >= 0)
        {
            var slot = slots[current];
            DateTimeOffset? since = slot.Start > from ? slot.Start : null;
            if (slot.End == DateTimeOffset.MaxValue) return new ScheduleState(true, since, null, null);
            // Reicht es über den gerechneten Zeitraum hinaus, wird an dessen Ende neu gerechnet.
            return new ScheduleState(true, since, slot.End < to ? slot.End : to, current + 1 < slots.Count && slot.End < to ? slots[current + 1].Start : slot.End < to ? Next(slot.End) : null);
        }
        var before = slots.FindLastIndex(s => s.End <= now);
        var next = slots.FindIndex(s => s.Start > now);
        var nextAt = next >= 0 ? slots[next].Start : Next(now);
        return new ScheduleState(false, before >= 0 ? slots[before].End : null, nextAt ?? to, nextAt);
    }

    /// <summary>Frühester Zeitpunkt ab <paramref name="from"/>, zu dem offen ist; <c>null</c>, wenn in zwei Jahren keiner kommt.</summary>
    public DateTimeOffset? OpenFrom(DateTimeOffset from) => At(from) is { Open: false, NextOpenAt: var next } ? next : from;

    /// <summary>Offene Zeiten in einem Zeitraum, auf ihn zugeschnitten.</summary>
    public IReadOnlyList<TimeSlot> Between(DateTimeOffset from, DateTimeOffset to) =>
        [.. Open(from, to).Select(s => new TimeSlot(s.Start < from ? from : s.Start, s.End > to ? to : s.End)).Where(s => s.End > s.Start)];

    /// <summary>Regelmäßige Fenster in einem Zeitraum, die eine Sperrzeit ganz oder zum Teil verdeckt, mit ihren üblichen Zeiten.</summary>
    public IReadOnlyList<TimeSlot> Blocked(DateTimeOffset from, DateTimeOffset to) =>
        [.. Merge(Windows(from, to)).Where(s => _blackouts.Any(b => b.Start < s.End && b.End > s.Start))];

    private DateTimeOffset? Next(DateTimeOffset after)
    {
        for (var from = after; from < after + Farthest; from += Horizon)
        {
            var found = Open(from, from + Horizon).FirstOrDefault(s => s.Start > after);
            if (found.End != default) return found.Start;
        }
        return null;
    }

    /// <summary>Offene Zeiten, die den Zeitraum berühren, zusammengefasst und ohne Sperrzeiten; nicht zugeschnitten.</summary>
    private List<TimeSlot> Open(DateTimeOffset from, DateTimeOffset to)
    {
        var result = new List<TimeSlot>();
        foreach (var slot in HasWindows ? Merge(Windows(from, to)) : [new TimeSlot(DateTimeOffset.MinValue, DateTimeOffset.MaxValue)])
        {
            var start = slot.Start;
            foreach (var blackout in _blackouts)
            {
                if (blackout.End <= start) continue;
                if (blackout.Start >= slot.End) break;
                if (blackout.Start > start) result.Add(new TimeSlot(start, blackout.Start));
                start = blackout.End;
            }
            if (start < slot.End) result.Add(new TimeSlot(start, slot.End));
        }
        return result;
    }

    private IEnumerable<TimeSlot> Windows(DateTimeOffset from, DateTimeOffset to)
    {
        foreach (var (window, zone) in _windows)
        {
            // Ein Tag Spielraum für die Zeitzone, dazu alle Fenster, die vorher begannen und noch laufen.
            var last = DateOnly.FromDateTime(to.UtcDateTime).AddDays(1);
            for (var day = DateOnly.FromDateTime(from.UtcDateTime).AddDays(-2 - window.DurationMinutes / (24 * 60)); day <= last; day = day.AddDays(1))
            {
                if (!window.StartsOn(day)) continue;
                var start = day.ToDateTime(TimeOnly.MinValue).AddMinutes(window.StartMinute);
                var slot = new TimeSlot(Instant(start, zone), Instant(start.AddMinutes(window.DurationMinutes), zone));
                if (slot.End > slot.Start && slot.End > from && slot.Start < to) yield return slot; // leer, wenn es ganz in die ausgelassene Stunde fällt
            }
        }
    }

    /// <summary>
    /// Zeitpunkt zu einer Uhrzeit. Fällt sie in die im Frühjahr ausgelassene Stunde, gilt deren Ende. Gibt es sie im Herbst zweimal, gilt die erste: So endet ein
    /// Fenster nie später als gedacht.
    /// </summary>
    private static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private static List<TimeSlot> Merge(IEnumerable<TimeSlot> slots)
    {
        var result = new List<TimeSlot>();
        foreach (var slot in slots.OrderBy(s => s.Start))
        {
            if (result.Count > 0 && slot.Start <= result[^1].End) result[^1] = result[^1] with { End = slot.End > result[^1].End ? slot.End : result[^1].End };
            else result.Add(slot);
        }
        return result;
    }
}
