// SPDX-License-Identifier: MIT
using System.Globalization;
using Vorrat.Core.Approvals;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Protocol;

namespace Vorrat.Core.Reports;

/// <summary>Rechnet aus, wie aktuell die Rechner sind.</summary>
internal sealed class Standings(Db db, IApprovals approvals, IComputers computers, ISettings settings, Clock clock) : IStandings
{
    public Task<IReadOnlyList<GroupStanding>> GroupsAsync(CancellationToken ct = default) => db.ReadAsync(GroupsAsync, ct);

    public async Task<IReadOnlyList<GroupStanding>> GroupsAsync(DbSession session)
    {
        var result = new List<GroupStanding>();
        var needed = await computers.NeededAsync(session);
        foreach (var group in (await computers.GroupsAsync(session)).Where(g => g.Computers > 0))
        {
            var approved = await approvals.ApprovedAsync(session, group.Id);
            var count = (await GroupAsync(session, group.Id, approved)).Values.CountBy(s => s).ToDictionary();
            result.Add(new GroupStanding(group.Id, count.GetValueOrDefault(Standing.Current), count.GetValueOrDefault(Standing.Behind), count.GetValueOrDefault(Standing.Failed), count.GetValueOrDefault(Standing.Silent))
            {
                Approved = approved.Count, Undecided = await UndecidedAsync(session, approvals, computers, needed, group.Id),
            });
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<string, Standing>> ComputersAsync(DbSession session, string? groupId = null)
    {
        if (groupId is not null) return await GroupAsync(session, groupId, await approvals.ApprovedAsync(session, groupId));
        var result = new Dictionary<string, Standing>(StringComparer.Ordinal);
        foreach (var group in (await computers.GroupsAsync(session)).Where(g => g.Computers > 0))
        {
            foreach (var (id, standing) in await GroupAsync(session, group.Id, await approvals.ApprovedAsync(session, group.Id))) result[id] = standing;
        }
        return result;
    }

    /// <summary>Rechner einer Gruppe, die etwas brauchen, worüber dort niemand entschieden hat; <paramref name="needed"/> aus <see cref="IComputers.NeededAsync"/>.</summary>
    internal static async Task<int> UndecidedAsync(DbSession session, IApprovals approvals, IComputers computers, IReadOnlySet<Guid> needed, string groupId)
    {
        var open = (await approvals.UndecidedAsync(session, groupId)).Where(u => needed.Contains(u.Key)).ToDictionary();
        if (open.Count == 0) return 0;
        return (await computers.ComputerCountsAsync(session, open, groupId)).Values.Count(c => c.States.Needed + c.States.Downloaded + c.States.InstalledPendingRestart + c.States.Failed > 0);
    }

    private async Task<Dictionary<string, Standing>> GroupAsync(DbSession session, string groupId, IReadOnlyDictionary<Guid, DateTimeOffset> approved)
    {
        var limits = await StandingLimits.LoadAsync(session, settings, clock);
        var members = await computers.ListAsync(session, groupId);
        var counts = await computers.ComputerCountsAsync(session, approved, groupId);
        return members.ToDictionary(c => c.Id, c => Of(c, counts.GetValueOrDefault(c.Id), limits), StringComparer.Ordinal);
    }

    /// <summary>Stand eines Rechners aus den Zuständen der freigegebenen Updates; <paramref name="counts"/> fehlt nur, wenn er gerade erst dazukam.</summary>
    internal static Standing Of(ComputerSummary computer, ComputerCounts? counts, StandingLimits limits) =>
        computer.LastReportAt is null || computer.LastSeenAt < limits.SilentBefore || counts is null ? Standing.Silent
        : counts.States.Failed > 0 ? Standing.Failed
        : counts.States.Needed + counts.States.Downloaded + counts.States.InstalledPendingRestart + Unknown(computer, counts, limits) > 0 ? Standing.Behind
        : Standing.Current;

    private static int Unknown(ComputerSummary computer, ComputerCounts counts, StandingLimits limits) => limits.IsFresh(computer.LastReportAt) ? counts.States.Unknown - counts.NotAskedYet : counts.States.Unknown;
}

/// <summary>Grenzen für <see cref="Standing"/>.</summary>
/// <param name="SilentBefore">Wer sich seither nicht gemeldet hat, ist verstummt.</param>
/// <param name="FreshAfter">Eine Meldung seither entschuldigt, dass später Freigegebenes noch unbekannt ist.</param>
internal sealed record StandingLimits(DateTimeOffset SilentBefore, DateTimeOffset FreshAfter)
{
    /// <summary>So lange: auch über ein Wochenende, an dem Bürorechner aus sind.</summary>
    internal const int FreshDays = 3;

    public bool IsFresh(DateTimeOffset? reportedAt) => reportedAt >= FreshAfter;

    public static async Task<StandingLimits> LoadAsync(DbSession session, ISettings settings, Clock clock) =>
        new(clock.Now.AddDays(-(await settings.GetAsync<ComputerSettings>(session)).SilentAfterDays), clock.Now.AddDays(-FreshDays));
}

/// <summary>Tag eines Tagesstands in der Zeitzone des Servers.</summary>
internal static class ReportDays
{
    /// <summary>So lange bleiben Tagesstände: genug für einen Nachweis über das vergangene Jahr.</summary>
    public const int Keep = 400;

    public static DateOnly Of(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    /// <summary>Beginn eines Tages. Fehlt die Stunde wegen der Zeitumstellung, beginnt er mit der nächsten.</summary>
    public static DateTimeOffset Start(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    public static string Text(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>Hält stündlich den Stand des Tages fest; der letzte Lauf eines Tages bleibt stehen.</summary>
internal sealed class StandingsTask(Db db, IStandings standings, IComputers computers, ISettings settings, Clock clock) : IScheduledTask
{
    public string Name => "reports.standings";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task RunAsync(CancellationToken ct)
    {
        var day = ReportDays.Of(clock.Now, (await settings.GetAsync<GeneralSettings>(ct)).Zone());
        var rows = await db.SnapshotAsync(async r =>
        {
            var names = (await computers.GroupsAsync(r)).ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
            return (await standings.GroupsAsync(r)).Select(g => new { day = ReportDays.Text(day), g.GroupId, name = names[g.GroupId], g.Current, g.Behind, g.Failed, g.Silent, g.Approved, g.Undecided }).ToList();
        }, ct);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM report_standings WHERE day = @day OR day < @old", new { day = ReportDays.Text(day), old = ReportDays.Text(day.AddDays(-ReportDays.Keep)) });
            await tx.ExecuteAsync("INSERT INTO report_standings (day, group_id, group_name, up_to_date, behind, failed, silent, approved, undecided) VALUES (@day, @GroupId, @name, @Current, @Behind, @Failed, @Silent, @Approved, @Undecided)", rows);
        }, ct);
    }
}

/// <summary>Stand der Rechner als Messwerte, ohne Namen.</summary>
internal sealed class StandingMetrics(IStandings standings) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var groups = await standings.GroupsAsync(ct);
        foreach (var (standing, count) in new[]
        {
            (Standing.Current, groups.Sum(g => g.Current)), (Standing.Behind, groups.Sum(g => g.Behind)), (Standing.Failed, groups.Sum(g => g.Failed)), (Standing.Silent, groups.Sum(g => g.Silent)),
        }) writer.Gauge("vorrat_computers", "Computers by standing: whether every approved update they need is installed.", count, ("standing", EnumText.Of(standing)));
        writer.Gauge("vorrat_computers_undecided", "Computers that need an update nobody has decided on for their group.", groups.Sum(g => g.Undecided));
    }
}
