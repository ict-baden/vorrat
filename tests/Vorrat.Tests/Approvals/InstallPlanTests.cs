// SPDX-License-Identifier: MIT
using Vorrat.Core.Approvals;

namespace Vorrat.Tests.Approvals;

/// <summary>Welche Uhrzeit die Rechner brauchen, damit sie im Fenster installieren.</summary>
public sealed class InstallPlanTests
{
    [Theory]
    [InlineData("sa 20:00 10h", DayOfWeek.Saturday, 23, 2, "")] // Beginn, zwei Stunden suchen, eine laden
    [InlineData("sa 22:00 8h", DayOfWeek.Sunday, 1, 2, "")] // über Mitternacht: Der Tag der Installation ist der Sonntag
    [InlineData("mo,tu,we,th,fr 22:00 8h", null, 1, 2, "")]
    [InlineData("sa 00:00 48h", DayOfWeek.Saturday, 5, 4, "")]
    [InlineData("sa 20:00 3h", DayOfWeek.Saturday, 22, 1, "")]
    [InlineData("sa 20:00 2h", DayOfWeek.Saturday, 21, 1, "tooShort")] // so spät wie möglich, aber noch eine Stunde Luft
    [InlineData("sa 20:15 0.5h", null, 20, 1, "tooShort,outside")] // lieber gar nicht als danach
    [InlineData("sa 20:00 10h; we 08:00 4h", DayOfWeek.Saturday, 22, 1, "unused")]
    [InlineData("sa 20:00 4h; su 20:00 4h", null, 22, 1, "")]
    public void The_hour_leaves_time_to_search_download_and_install(string windows, DayOfWeek? day, int hour, int search, string warnings)
    {
        var plan = InstallPlan.For(Windows(windows))!;
        Assert.Equal((day, hour, search, warnings), (plan.Day, plan.Hour, plan.SearchHours, string.Join(',', plan.Warnings.Select(w => w.Key.Split('.')[^1]))));
    }

    [Theory]
    [InlineData(null, 23, "")]
    [InlineData(DayOfWeek.Saturday, 23, "")]
    [InlineData(null, 3, "")] // Sonntag früh gehört noch zum Fenster von Samstag
    [InlineData(DayOfWeek.Friday, 23, "outside")]
    [InlineData(null, 15, "outside")]
    [InlineData(null, 20, "tooEarly")] // zu Beginn hat noch kein Rechner gesucht
    public void A_time_chosen_by_hand_is_checked(DayOfWeek? day, int hour, string warnings) =>
        Assert.Equal(warnings, string.Join(',', InstallPlan.Check(Windows("sa 20:00 10h"), day, hour, 2).Warnings.Select(w => w.Key.Split('.')[^1])));

    [Fact]
    public void Without_windows_every_time_is_right_and_other_zones_are_named()
    {
        Assert.Null(InstallPlan.For([]));
        var both = InstallPlan.For([new MaintenanceWindow(32, null, 1200, 600, "Europe/Berlin"), new MaintenanceWindow(32, null, 1200, 600, "Asia/Shanghai")])!;
        Assert.Equal("approvals.schedule.zones", Assert.Single(both.Warnings).Key);
    }

    /// <summary>Liest Fenster wie <c>sa 20:00 10h</c>.</summary>
    private static List<MaintenanceWindow> Windows(string text) =>
    [
        .. text.Split("; ").Select(w => w.Split(' ')).Select(w => new MaintenanceWindow(
            MaintenanceWindow.DaysOf(w[0].Split(',').Select(d => (DayOfWeek)Array.IndexOf(["su", "mo", "tu", "we", "th", "fr", "sa"], d))), null, (int)TimeOnly.Parse(w[1]).ToTimeSpan().TotalMinutes, (int)(double.Parse(w[2][..^1], System.Globalization.CultureInfo.InvariantCulture) * 60), "Europe/Berlin")),
    ];
}
