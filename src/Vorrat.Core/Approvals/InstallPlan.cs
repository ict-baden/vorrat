// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Approvals;

/// <summary>
/// Welche Zeit in die Richtlinie der Rechner gehört, damit sie im Wartungsfenster ihrer Gruppe installieren. Der Server bestimmt nur, wann er etwas anbietet. Wann gesucht, geladen und installiert
/// wird, entscheidet Windows nach seiner Richtlinie, und die kennt nur eine Uhrzeit und einen Tag oder jeden.
/// </summary>
/// <param name="Day">Tag der Installation; <c>null</c>: jeden Tag. Auch dann geschieht nur in den Fenstern etwas, denn außerhalb bietet der Server nichts an.</param>
/// <param name="Hour">Stunde der Installation, nach der Uhr des Rechners.</param>
/// <param name="SearchHours">Höchster Abstand zweier Suchen in Stunden. So lange kann es dauern, bis ein Rechner merkt, dass ein Fenster begonnen oder geendet hat.</param>
/// <param name="Warnings">Was dabei nicht zusammenpasst, <c>approvals.schedule.*</c>.</param>
public sealed record InstallPlan(DayOfWeek? Day, int Hour, int SearchHours, IReadOnlyList<LocalizedText> Warnings)
{
    /// <summary>Abstand der Suchen für Gruppen ohne Fenster: Freigegebenes kommt am selben Tag an, nicht erst nach bis zu 22 Stunden wie ohne Richtlinie.</summary>
    public const int UsualSearchHours = 4;

    /// <summary>Zum Laden nach der Suche und zum Installieren samt Neustart gehören je so viele Minuten, damit ein Fenster zuverlässig reicht.</summary>
    private const int LoadMinutes = 60, WorkMinutes = 60;

    /// <summary>Wie gut eine Uhrzeit in ein Fenster passt.</summary>
    private enum Fit
    {
        Outside,
        TooLate,
        TooEarly,
        Good,
    }

    /// <summary>Beste Zeit für die Fenster einer Gruppe; <c>null</c> ohne Fenster: Dann ist jede recht.</summary>
    public static InstallPlan? For(IReadOnlyCollection<MaintenanceWindow> windows)
    {
        if (windows.Count == 0) return null;
        // Vier Suchen je Fenster, damit nach der letzten sicher noch Zeit bleibt; öfter als stündlich lässt Windows nicht zu.
        var search = Math.Clamp(windows.Min(w => w.DurationMinutes) / 60 / 4, 1, UsualSearchHours);
        var best = Enumerable.Range(0, 24).Select(hour => (Hour: hour, Hits: Hits(windows, null, hour, search)))
            .Select(h => (h.Hour, h.Hits, Good: h.Hits.Count(x => x.Fit == Fit.Good), Barely: h.Hits.Count(x => x.Fit == Fit.TooEarly && x.Left >= WorkMinutes && x.After > 0)))
            // Reicht die Zeit, dann früh, damit viel vom Fenster bleibt; reicht sie nicht, dann spät, damit wenigstens ein Teil der Rechner vorher gesucht hat.
            .OrderByDescending(h => h.Good).ThenByDescending(h => h.Barely).ThenBy(h => h.Good > 0 ? h.Hits.Sum(x => x.After) : -h.Hits.Sum(x => x.After)).ThenByDescending(h => h.Hits.Sum(x => x.Left)).First();
        // In ein sehr kurzes Fenster fällt keine brauchbare volle Stunde. Dann die davor: Lieber geschieht nichts als etwas in der Produktion.
        if (best.Good + best.Barely == 0) return Check(windows, null, windows.First().StartMinute / 60, search);
        var days = best.Hits.Where(x => x.Fit is Fit.Good or Fit.TooEarly).Select(x => x.Day).Distinct().ToList();
        return Check(windows, days.Count == 1 ? days[0] : null, best.Hour, search);
    }

    /// <summary>Prüft eine von Hand gewählte Zeit.</summary>
    /// <param name="windows">Fenster der Gruppe.</param>
    /// <param name="day">Tag; <c>null</c>: jeden Tag.</param>
    /// <param name="hour">Stunde.</param>
    /// <param name="searchHours">Abstand der Suchen.</param>
    public static InstallPlan Check(IReadOnlyCollection<MaintenanceWindow> windows, DayOfWeek? day, int hour, int searchHours)
    {
        var hits = Hits(windows, day, hour, searchHours);
        var warnings = new List<LocalizedText>();
        var needed = (searchHours * 60 + LoadMinutes + WorkMinutes) / 60;
        var shortest = windows.Min(w => w.DurationMinutes);
        if (shortest < needed * 60) warnings.Add(Text("tooShort", ("hours", needed)));
        var inside = hits.Where(x => x.Fit != Fit.Outside).ToList();
        if (inside.Count == 0) warnings.Add(Text("outside"));
        else
        {
            if (shortest >= needed * 60 && inside.All(x => x.Fit != Fit.Good)) warnings.Add(inside.Any(x => x.Fit == Fit.TooEarly) ? Text("tooEarly", ("hours", searchHours + LoadMinutes / 60)) : Text("tooLate"));
            var unused = windows.Except(inside.Select(x => x.Window)).Count();
            if (unused > 0) warnings.Add(Text("unused", ("count", unused)));
        }
        if (windows.Select(w => w.TimeZone).Distinct(StringComparer.Ordinal).Count() > 1) warnings.Add(Text("zones"));
        return new InstallPlan(day, hour, searchHours, warnings);
    }

    /// <summary>Die Zeit liegt in mindestens einem Fenster. Nur dann darf Windows gleich danach neu starten, auch wenn jemand angemeldet ist.</summary>
    internal bool IsInside => Warnings.All(w => w.Key != Prefix + "outside");

    private const string Prefix = "approvals.schedule.";

    private static LocalizedText Text(string key, params (string Name, object? Value)[] args) => new(Prefix + key, args.ToDictionary(a => a.Name, a => a.Value));

    /// <summary>Je Fenster und Tag seines Beginns, wie eine Uhrzeit hineinpasst; bei mehrtägigen zählt der beste Treffer.</summary>
    private static List<(MaintenanceWindow Window, DayOfWeek Day, Fit Fit, int After, int Left)> Hits(IReadOnlyCollection<MaintenanceWindow> windows, DayOfWeek? day, int hour, int search)
    {
        var result = new List<(MaintenanceWindow, DayOfWeek, Fit, int, int)>();
        foreach (var window in windows)
        {
            foreach (var start in MaintenanceWindow.DaysOf(window.Days))
            {
                var found = (window, Day: start, Fit: Fit.Outside, After: 0, Left: 0);
                for (var at = hour * 60; at < window.StartMinute + window.DurationMinutes; at += 24 * 60)
                {
                    var weekday = (DayOfWeek)(((int)start + at / (24 * 60)) % 7);
                    if (at < window.StartMinute || (day is not null && weekday != day)) continue;
                    var (after, left) = (at - window.StartMinute, window.StartMinute + window.DurationMinutes - at);
                    var fit = left < WorkMinutes ? Fit.TooLate : after < search * 60 + LoadMinutes ? Fit.TooEarly : Fit.Good;
                    if (fit > found.Fit) found = (window, weekday, fit, after, left);
                }
                result.Add(found);
            }
        }
        return result;
    }
}
