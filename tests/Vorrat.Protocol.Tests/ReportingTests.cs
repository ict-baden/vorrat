// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol.Tests;

/// <summary>Auswertung der Ereignisse nach MS-WUSP 2.2.2.3.1.</summary>
public sealed class ReportingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static Guid Id(int number) => new(number, 0, 0, new byte[8]);

    private static ReportingEvent Event(int id, int minute, int? update = null, int hresult = 0, params string[] misc) => new()
    {
        Time = Noon.AddMinutes(minute), InstanceId = Guid.NewGuid(), NamespaceId = 1, EventId = id, HResult = hresult, Update = update is { } u ? new UpdateIdentity(Id(u), 200) : null, MiscData = misc,
    };

    [Fact]
    public void The_captured_report_tells_the_installed_update()
    {
        var report = ComputerReport.From(Soap.Capture<ReportEventBatchRequest>(WindowsOperation.ReportEventBatch, "ReportEventBatch-anfrage").Events);
        var update = Assert.Single(report.Updates);
        Assert.Equal((Guid.Parse("a000000e-0000-4000-8000-00000000000f"), UpdateState.Installed), (update.UpdateId, update.State));
        Assert.Equal("1512.2611.3032.0", report.ClientVersion);
        Assert.NotNull(report.FullStatusAt);
        Assert.NotNull(report.DetectionSucceededAt);
        Assert.Equal(0, report.UnknownEvents);
    }

    [Fact]
    public void Every_list_of_a_status_event_is_read()
    {
        var report = ComputerReport.From([Event(156, 0, misc: [$"U={Id(1)};{Id(2)};{Id(5)}", $"V={Id(3)}", $"W={Id(4)};", $"g={Id(5)}", $"h={Id(6)};kaputt;", "G=1.2", "ohne Wert"])]);
        Assert.Equal([(1, UpdateState.Needed), (2, UpdateState.Needed), (3, UpdateState.Installed), (4, UpdateState.InstalledPendingRestart), (5, UpdateState.Failed), (6, UpdateState.Downloaded)],
            report.Updates.OrderBy(u => u.UpdateId).Select(u => (BitConverter.ToInt32(u.UpdateId.ToByteArray()), u.State)));
        var all = report.WithOffered([Id(1), Id(7), Id(8)]);
        Assert.Equal(new UpdateStateCounts(2, 1, 1, 1, 1, 2, 0), UpdateStateCounts.Of(all.Select(u => u.State)));
    }

    [Fact]
    public void Without_a_status_event_missing_updates_stay_unknown()
    {
        var report = ComputerReport.From([Event(183, 0, 1)]);
        Assert.Equal([UpdateState.Installed, UpdateState.Unknown], report.WithOffered([Id(1), Id(2)]).Select(u => u.State));
    }

    [Fact]
    public void Later_events_win_and_the_error_number_stays_known()
    {
        const int disk = unchecked((int)0x80070070);
        var failed = ComputerReport.From([Event(156, 5, misc: $"g={Id(1)}"), Event(182, 3, 1, disk), Event(162, 1, 1)]);
        Assert.Equal(new UpdateStateReport(Id(1), UpdateState.Failed, Noon.AddMinutes(5), 200, disk), Assert.Single(failed.Updates));
        var done = ComputerReport.From([Event(182, 3, 1, disk), Event(184, 6, 1), Event(202, 8)]);
        Assert.Equal((UpdateState.InstalledPendingRestart, null), (done.Updates[0].State, done.Updates[0].HResult));
        Assert.Equal(Noon.AddMinutes(8), done.RebootCompletedAt);
    }

    [Fact]
    public void Detection_errors_and_unknown_events_are_noted()
    {
        var report = ComputerReport.From([Event(148, 0, hresult: unchecked((int)0x80244019)), Event(9999, 1), Event(183, 2, 1) with { NamespaceId = 2 }]);
        Assert.Equal(unchecked((int)0x80244019), report.DetectionHResult);
        Assert.Equal(2, report.UnknownEvents);
        Assert.Empty(report.Updates);
    }

    [Fact]
    public void The_event_table_is_the_one_of_the_specification()
    {
        int[] ids = [141, 145, 146, 147, 148, 149, 150, 153, 154, 156, 157, 158, .. Enumerable.Range(161, 10), .. Enumerable.Range(181, 24), .. Enumerable.Range(221, 5), .. Enumerable.Range(521, 5), .. Enumerable.Range(541, 6)];
        Assert.Equal(ids, WindowsEvents.All.Keys.Order());
        Assert.Null(WindowsEvents.Find(1));
    }
}
