// SPDX-License-Identifier: MIT
using Vorrat.Core.Approvals;

namespace Vorrat.Tests.Approvals;

/// <summary>Wartungsfenster: Uhrzeiten, Zeitumstellung, Monatswochen, Sperrzeiten.</summary>
public sealed class ScheduleTests
{
    private const string Berlin = "Europe/Berlin";

    private static readonly int Everyday = MaintenanceWindow.DaysOf(Enum.GetValues<DayOfWeek>());

    [Fact]
    public void Without_windows_a_group_is_always_open()
    {
        var state = new MaintenanceSchedule([], []).At(At("2026-05-01T12:00Z"));
        Assert.Equal(new ScheduleState(true, null, null, null), state);
    }

    [Fact]
    public void A_window_is_open_from_its_start_until_just_before_its_end()
    {
        // Mittwoch, 13. Mai 2026, 22 Uhr bis Donnerstag 6 Uhr, Sommerzeit
        var schedule = Weekly([DayOfWeek.Wednesday], "22:00", 8 * 60);
        Assert.Equal((false, At("2026-05-13T20:00Z")), (schedule.At(At("2026-05-13T19:59:59.999Z")) is var before ? before.Open : default, before.NextOpenAt!.Value));
        Assert.Equal(new ScheduleState(true, At("2026-05-13T20:00Z"), At("2026-05-14T04:00Z"), At("2026-05-20T20:00Z")), schedule.At(At("2026-05-13T20:00Z")));
        Assert.True(schedule.At(At("2026-05-14T03:59:59.999Z")).Open);
        Assert.Equal(new ScheduleState(false, At("2026-05-14T04:00Z"), At("2026-05-20T20:00Z"), At("2026-05-20T20:00Z")), schedule.At(At("2026-05-14T04:00Z")));
    }

    /// <summary>Das Fenster endet, wenn die Frühschicht beginnt, nicht nach einer festen Zahl von Stunden.</summary>
    [Theory]
    [InlineData("2026-03-28T21:00Z", "2026-03-29T04:00Z")] // Frühjahr: 22 Uhr bis 6 Uhr sind sieben Stunden
    [InlineData("2026-10-24T20:00Z", "2026-10-25T05:00Z")] // Herbst: neun Stunden
    [InlineData("2026-06-13T20:00Z", "2026-06-14T04:00Z")] // dazwischen acht
    public void Across_a_clock_change_a_window_keeps_its_times_of_day(string start, string end)
    {
        var schedule = Weekly([DayOfWeek.Saturday], "22:00", 8 * 60);
        Assert.Equal([new TimeSlot(At(start), At(end))], schedule.Between(At(start).AddDays(-2), At(end).AddDays(2)));
    }

    [Theory]
    [InlineData("02:30", 60, "2026-03-29T01:00Z", "2026-03-29T01:30Z")] // Beginn in der ausgelassenen Stunde: ab deren Ende
    [InlineData("01:00", 90, "2026-03-29T00:00Z", "2026-03-29T01:00Z")] // Ende darin
    [InlineData("02:30", 60, "2026-10-25T00:30Z", "2026-10-25T02:30Z")] // Beginn in der doppelten Stunde: beim ersten Mal
    [InlineData("01:00", 90, "2026-10-24T23:00Z", "2026-10-25T00:30Z")] // Ende darin: auch beim ersten Mal, nie später als gedacht
    public void Times_inside_a_clock_change_are_settled(string start, int minutes, string expectedStart, string expectedEnd)
    {
        var schedule = Weekly([DayOfWeek.Sunday], start, minutes);
        Assert.Equal([new TimeSlot(At(expectedStart), At(expectedEnd))], schedule.Between(At(expectedStart).AddDays(-1), At(expectedEnd).AddDays(1)));
    }

    [Fact]
    public void A_window_entirely_inside_the_skipped_hour_is_left_out()
    {
        var schedule = Weekly([DayOfWeek.Sunday], "02:00", 60);
        Assert.Equal(At("2026-04-05T00:00Z"), schedule.At(At("2026-03-28T12:00Z")).NextOpenAt); // eine Woche später
        Assert.False(schedule.At(At("2026-03-29T01:00Z")).Open);
    }

    [Fact]
    public void Clock_changes_follow_the_time_zone_of_the_window()
    {
        // New York stellt drei Wochen vor Europa um; São Paulo gar nicht mehr.
        var window = new MaintenanceWindow(Everyday, null, 3 * 60, 60, "America/New_York");
        Assert.Equal([new TimeSlot(At("2026-03-07T08:00Z"), At("2026-03-07T09:00Z")), new TimeSlot(At("2026-03-08T07:00Z"), At("2026-03-08T08:00Z"))],
            new MaintenanceSchedule([window], []).Between(At("2026-03-07T00:00Z"), At("2026-03-09T00:00Z")));
        Assert.Equal(At("2026-07-01T06:00Z"), new MaintenanceSchedule([window with { TimeZone = "America/Sao_Paulo" }], []).At(At("2026-07-01T00:00Z")).NextOpenAt);
    }

    [Fact]
    public void Windows_can_repeat_monthly_even_across_months()
    {
        var second = new MaintenanceSchedule([new MaintenanceWindow(MaintenanceWindow.DaysOf([DayOfWeek.Tuesday]), 2, 0, 60, "UTC")], []);
        Assert.Equal([At("2026-01-13T00:00Z"), At("2026-02-10T00:00Z"), At("2026-03-10T00:00Z")], second.Between(At("2026-01-01T00:00Z"), At("2026-04-01T00:00Z")).Select(s => s.Start));
        var last = new MaintenanceSchedule([new MaintenanceWindow(MaintenanceWindow.DaysOf([DayOfWeek.Saturday]), 5, 23 * 60, 120, "UTC")], []);
        Assert.Equal([At("2026-01-31T23:00Z"), At("2026-02-28T23:00Z"), At("2026-03-28T23:00Z")], last.Between(At("2026-01-01T00:00Z"), At("2026-04-01T00:00Z")).Select(s => s.Start));
        Assert.True(last.At(At("2026-02-01T00:30Z")).Open); // begann am letzten Tag des Januars
        Assert.Equal(At("2026-02-28T23:00Z"), last.At(At("2026-02-01T01:00Z")).NextOpenAt);
    }

    [Fact]
    public void Overlapping_and_touching_windows_are_one_opening()
    {
        var schedule = new MaintenanceSchedule([Window([DayOfWeek.Friday], "20:00", 240, "UTC"), Window([DayOfWeek.Friday], "22:00", 240, "UTC"), Window([DayOfWeek.Saturday], "02:00", 60, "UTC")], []);
        Assert.Equal([new TimeSlot(At("2026-05-15T20:00Z"), At("2026-05-16T03:00Z"))], schedule.Between(At("2026-05-14T00:00Z"), At("2026-05-18T00:00Z")));
    }

    /// <summary>„Seit wann“ darf bei Fenstern rund um die Uhr nicht jeden Tag neu beginnen, sonst bekäme jeder Rechner täglich alle Freigaben noch einmal.</summary>
    [Fact]
    public void Round_the_clock_windows_never_change()
    {
        var schedule = new MaintenanceSchedule([new MaintenanceWindow(Everyday, null, 0, 24 * 60, Berlin)], []);
        for (var day = 0; day < 400; day += 13)
        {
            var now = At("2026-01-05T09:00Z").AddDays(day);
            var state = schedule.At(now);
            Assert.True(state is { Open: true, Since: null, NextOpenAt: null } && state.Until > now);
        }
    }

    [Fact]
    public void A_window_of_a_whole_week_is_found_from_every_day()
    {
        var schedule = new MaintenanceSchedule([new MaintenanceWindow(MaintenanceWindow.DaysOf([DayOfWeek.Monday]), 1, 0, MaintenanceWindow.MaxDuration, "UTC")], []);
        Assert.True(schedule.At(At("2026-06-07T23:59Z")).Open); // begann am 1. Juni
        Assert.False(schedule.At(At("2026-06-08T00:00Z")).Open);
    }

    [Fact]
    public void Blackouts_cut_windows_and_close_groups_without_any()
    {
        var blackout = new TimeSlot(At("2026-05-13T21:00Z"), At("2026-05-13T22:00Z"));
        var schedule = new MaintenanceSchedule([Window([DayOfWeek.Wednesday], "20:00", 180, "UTC")], [blackout]);
        Assert.Equal([new TimeSlot(At("2026-05-13T20:00Z"), blackout.Start), new TimeSlot(blackout.End, At("2026-05-13T23:00Z"))], schedule.Between(At("2026-05-13T00:00Z"), At("2026-05-14T00:00Z")));
        Assert.Equal(new ScheduleState(false, blackout.Start, blackout.End, blackout.End), schedule.At(At("2026-05-13T21:30Z")));

        var always = new MaintenanceSchedule([], [blackout]);
        Assert.Equal(new ScheduleState(true, null, blackout.Start, blackout.End), always.At(At("2026-05-13T20:30Z")));
        Assert.Equal(new ScheduleState(false, blackout.Start, blackout.End, blackout.End), always.At(blackout.Start));
        Assert.Equal(new ScheduleState(true, blackout.End, null, null), always.At(blackout.End));
    }

    [Fact]
    public void A_long_blackout_postpones_the_next_window()
    {
        var schedule = new MaintenanceSchedule([Window([DayOfWeek.Wednesday], "20:00", 60, "UTC")], [new TimeSlot(At("2026-05-01T00:00Z"), At("2027-01-01T00:00Z"))]);
        var state = schedule.At(At("2026-05-13T20:30Z"));
        Assert.Equal((false, At("2027-01-06T20:00Z")), (state.Open, state.NextOpenAt!.Value));
        Assert.Equal(At("2027-01-06T20:00Z"), schedule.OpenFrom(At("2026-05-13T20:30Z")));
    }

    [Fact]
    public void An_unknown_time_zone_never_opens()
    {
        var state = new MaintenanceSchedule([Window([DayOfWeek.Wednesday], "20:00", 60, "Mars/Olympus")], []).At(At("2026-05-13T20:30Z"));
        Assert.Equal((false, null), (state.Open, state.NextOpenAt));
        Assert.NotNull(state.Until); // wird trotzdem irgendwann neu gerechnet
    }

    /// <summary>Gegenprobe über drei Jahre: <see cref="MaintenanceSchedule.At"/> und <see cref="MaintenanceSchedule.Between"/> sagen dasselbe, und bis <c>Until</c> ändert sich wirklich nichts.</summary>
    [Fact]
    public void State_and_openings_agree_everywhere()
    {
        var random = new Random(7);
        var schedule = new MaintenanceSchedule(
            [Window([DayOfWeek.Saturday, DayOfWeek.Sunday], "01:30", 150, Berlin), Window([DayOfWeek.Thursday], "22:15", 465, "America/New_York"), new MaintenanceWindow(1, 5, 0, 3000, "Australia/Lord_Howe")],
            [new TimeSlot(At("2026-12-20T00:00Z"), At("2027-01-07T00:00Z"))]);
        var openings = schedule.Between(At("2026-01-01T00:00Z"), At("2029-01-01T00:00Z"));
        for (var i = 0; i < 1500; i++)
        {
            var now = At("2026-03-01T00:00Z").AddMinutes(random.Next(60 * 24 * 900));
            var state = schedule.At(now);
            var expected = openings.Any(s => s.Start <= now && now < s.End);
            Assert.Equal(expected, state.Open);
            Assert.Equal(openings.First(s => s.Start > now).Start, state.NextOpenAt);
            var until = state.Until!.Value;
            Assert.True(until > now);
            Assert.All(openings, s => Assert.False((s.Start > now && s.Start < until) || (s.End > now && s.End < until)));
        }
    }

    [Fact]
    public void Days_survive_the_round_trip() => Assert.Equal([DayOfWeek.Monday, DayOfWeek.Saturday, DayOfWeek.Sunday], MaintenanceWindow.DaysOf(MaintenanceWindow.DaysOf([DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Saturday])));

    private static MaintenanceSchedule Weekly(DayOfWeek[] days, string start, int minutes) => new([Window(days, start, minutes, Berlin)], []);

    private static MaintenanceWindow Window(DayOfWeek[] days, string start, int minutes, string zone) => new(MaintenanceWindow.DaysOf(days), null, (int)TimeOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture).ToTimeSpan().TotalMinutes, minutes, zone);

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}
