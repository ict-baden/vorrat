// SPDX-License-Identifier: MIT
namespace Vorrat.Core.Sync;

/// <summary>Rechnet die Termine des Abgleichs aus.</summary>
internal static class SyncSlots
{
    /// <summary>So lange nach einem gescheiterten Lauf versucht es der Server von selbst wieder, wenn der nächste Termin nicht ohnehin früher ist.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromHours(1);

    /// <summary>Nächster Termin nach einem Zeitpunkt.</summary>
    public static DateTimeOffset Next(DateTimeOffset after, SyncSchedule plan, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(after, zone).Date;
        var next = DateTimeOffset.MaxValue;
        for (var day = -1; day <= 2; day++) // die Läufe eines Tages reichen bis in den nächsten
        {
            for (var run = 0; run < plan.RunsPerDay; run++)
            {
                var local = today.AddDays(day).AddHours(plan.Hour).AddMinutes(run * 1440 / plan.RunsPerDay);
                if (zone.IsInvalidTime(local)) local = local.AddHours(1); // die Stunde fehlt am Tag der Umstellung
                var at = new DateTimeOffset(local, zone.GetUtcOffset(local));
                if (at > after && at < next) next = at;
            }
        }
        return next;
    }

    /// <summary>Nächster Lauf nach dem letzten vollständigen; ohne einen zählt der Zeitpunkt der Auswahl.</summary>
    public static DateTimeOffset Next(SyncRun? last, DateTimeOffset selectedAt, SyncSchedule plan, TimeZoneInfo zone)
    {
        var next = Next(last?.StartedAt ?? selectedAt, plan, zone);
        return last is { State: SyncRunState.Failed, FinishedAt: { } end } && end + Retry < next ? end + Retry : next;
    }
}
