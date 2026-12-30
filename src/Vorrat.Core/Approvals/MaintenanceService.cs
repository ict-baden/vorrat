// SPDX-License-Identifier: MIT
using System.Globalization;
using Vorrat.Core.Audit;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Approvals;

/// <summary>Wartungsfenster in der API.</summary>
public sealed record MaintenanceWindowItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Gruppe.</summary>
    public required string GroupId { get; init; }

    /// <summary>Tage des Beginns.</summary>
    public required IReadOnlyList<DayOfWeek> Days { get; init; }

    /// <summary>Nur in dieser Woche des Monats: 1 bis 4, 5 für die letzte; <c>null</c> jede Woche.</summary>
    public int? WeekOfMonth { get; init; }

    /// <summary>Beginn, z. B. <c>22:00</c>.</summary>
    public required string Start { get; init; }

    /// <summary>Ende nach der Uhr, z. B. <c>06:00</c>.</summary>
    public required string End { get; init; }

    /// <summary>Länge in Minuten.</summary>
    public required int DurationMinutes { get; init; }

    /// <summary>Zeitzone nach IANA.</summary>
    public required string TimeZone { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neues oder geändertes Wartungsfenster; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record MaintenanceWindowInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Gruppe; nur beim Anlegen.</summary>
    public string? GroupId { get; init; }

    /// <summary>Tage des Beginns.</summary>
    public Optional<IReadOnlyList<DayOfWeek>> Days { get; init; }

    /// <summary>Woche des Monats.</summary>
    public Optional<int?> WeekOfMonth { get; init; }

    /// <summary>Beginn, z. B. <c>22:00</c>.</summary>
    public Optional<string> Start { get; init; }

    /// <summary>Länge in Minuten, 15 bis eine Woche.</summary>
    public Optional<int> DurationMinutes { get; init; }

    /// <summary>Zeitzone; ohne Angabe die des Servers.</summary>
    public Optional<string?> TimeZone { get; init; }
}

/// <summary>Einmalige Sperrzeit, z. B. die Inventur.</summary>
public sealed record BlackoutItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Gruppe; <c>null</c>: für alle.</summary>
    public string? GroupId { get; init; }

    /// <summary>Beginn.</summary>
    public required DateTimeOffset StartsAt { get; init; }

    /// <summary>Ende.</summary>
    public required DateTimeOffset EndsAt { get; init; }

    /// <summary>Anlass.</summary>
    public string? Reason { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Sperrzeit; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record BlackoutInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Gruppe; ohne Angabe für alle. Nur beim Anlegen.</summary>
    public string? GroupId { get; init; }

    /// <summary>Beginn.</summary>
    public Optional<DateTimeOffset> StartsAt { get; init; }

    /// <summary>Ende.</summary>
    public Optional<DateTimeOffset> EndsAt { get; init; }

    /// <summary>Anlass.</summary>
    public Optional<string?> Reason { get; init; }
}

/// <summary>Fenster einer Gruppe und was daraus folgt.</summary>
/// <param name="Group">Gruppe.</param>
/// <param name="Open">Jetzt darf installiert werden.</param>
/// <param name="Until">Nächster Wechsel; <c>null</c>, wenn keiner absehbar ist.</param>
/// <param name="NextAt">Beginn des nächsten Fensters.</param>
/// <param name="Windows">Fenster; leer: jederzeit außer in Sperrzeiten.</param>
/// <param name="Openings">Offene Zeiten im gefragten Zeitraum, Sperrzeiten schon abgezogen.</param>
/// <param name="Install">Was die Richtlinie der Rechner dazu enthalten muss; <c>null</c> ohne Fenster. Ändern sich die Fenster, müssen die Rechner sie neu bekommen: Der Server erreicht sie nicht.</param>
/// <param name="Blocked">Regelmäßige Fenster im Zeitraum, die wegen einer Sperrzeit ganz oder zum Teil ausfallen, mit ihren üblichen Zeiten.</param>
public sealed record GroupMaintenance(ComputerGroupRef Group, bool Open, DateTimeOffset? Until, DateTimeOffset? NextAt, IReadOnlyList<MaintenanceWindowItem> Windows, IReadOnlyList<TimeSlot> Openings, InstallPlan? Install, IReadOnlyList<TimeSlot> Blocked);

/// <summary>Alle Wartungsfenster und Sperrzeiten.</summary>
/// <param name="From">Beginn des Zeitraums.</param>
/// <param name="To">Ende des Zeitraums.</param>
/// <param name="Groups">Je Gruppe.</param>
/// <param name="Blackouts">Sperrzeiten, die noch nicht vorbei sind oder in den Zeitraum fallen.</param>
/// <param name="TimeZone">Zeitzone des Servers; sie gilt für neue Fenster ohne eigene Angabe.</param>
public sealed record MaintenanceOverview(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<GroupMaintenance> Groups, IReadOnlyList<BlackoutItem> Blackouts, string TimeZone);

/// <summary>Zeile eines Fensters.</summary>
internal sealed record WindowRow
{
    public string Id { get; set; } = "";
    public string GroupId { get; set; } = "";
    public int Days { get; set; }
    public int? WeekOfMonth { get; set; }
    public int StartMinute { get; set; }
    public int DurationMinutes { get; set; }
    public string TimeZone { get; set; } = "";
    public int Version { get; set; }

    public MaintenanceWindow ToWindow() => new(Days, WeekOfMonth, StartMinute, DurationMinutes, TimeZone);

    public MaintenanceWindowItem ToItem() => new()
    {
        Id = Id, GroupId = GroupId, Days = MaintenanceWindow.DaysOf(Days), WeekOfMonth = WeekOfMonth, Start = Clock(StartMinute), End = Clock(StartMinute + DurationMinutes), DurationMinutes = DurationMinutes, TimeZone = TimeZone, Version = Version,
    };

    private static string Clock(int minute) => TimeOnly.MinValue.AddMinutes(minute).ToString("HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>Zeile einer Sperrzeit.</summary>
internal sealed record BlackoutRow
{
    public string Id { get; set; } = "";
    public string? GroupId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string? Reason { get; set; }
    public int Version { get; set; }

    public BlackoutItem ToItem() => new() { Id = Id, GroupId = GroupId, StartsAt = StartsAt, EndsAt = EndsAt, Reason = Reason, Version = Version };
}

/// <summary>Wartungsfenster und Sperrzeiten verwalten.</summary>
internal sealed class MaintenanceService(Db db, IComputers computers, ApprovalWriter writer, IAuditLog audit, IEventHub events, ISettings settings, Clock clock)
{
    private const int MaxPerGroup = 50;
    private static readonly TimeSpan LongestView = TimeSpan.FromDays(62);

    /// <summary>Fenster aller Gruppen und wann in einem Zeitraum installiert werden darf; ohne Angabe die nächsten sieben Tage.</summary>
    public async Task<MaintenanceOverview> OverviewAsync(IAccess access, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        var now = clock.Now;
        var start = from ?? now;
        var end = to ?? start.AddDays(7);
        if (end <= start || end - start > LongestView || start < now.AddYears(-5) || end > now.AddYears(5)) throw CommonErrors.BadRequest.With(("name", "to"));
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).TimeZone;
        return await db.ReadAsync(async r =>
        {
            var groups = await computers.GroupsAsync(r);
            var schedules = await ApprovalStore.SchedulesAsync(r, groups.Select(g => g.Id));
            var windows = (await r.QueryAsync<WindowRow>("SELECT * FROM maintenance_windows ORDER BY start_minute, id")).ToLookup(w => w.GroupId, StringComparer.Ordinal);
            var blackouts = await r.QueryAsync<BlackoutRow>("SELECT * FROM maintenance_blackouts WHERE ends_at > @now OR (ends_at > @start AND starts_at < @end) ORDER BY starts_at, id", new { now, start, end });
            return new MaintenanceOverview(start, end,
            [
                .. groups.Select(g => (Group: g, Schedule: schedules[g.Id], State: schedules[g.Id].At(now))).Select(g => new GroupMaintenance(
                    new ComputerGroupRef(g.Group.Id, g.Group.Name, g.Group.NameKey), g.State.Open, g.State.Until, g.State.NextOpenAt, [.. windows[g.Group.Id].Select(w => w.ToItem())], g.Schedule.Between(start, end), InstallPlan.For([.. windows[g.Group.Id].Select(w => w.ToWindow())]), g.Schedule.Blocked(start, end))),
            ], [.. blackouts.Select(b => b.ToItem())], zone);
        }, ct);
    }

    /// <summary>Fenster einer Gruppe, für ihre Richtlinie.</summary>
    public async Task<IReadOnlyList<MaintenanceWindow>> WindowsAsync(IAccess access, string groupId, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        return [.. (await db.ReadAsync(r => r.QueryAsync<WindowRow>("SELECT * FROM maintenance_windows WHERE group_id = @groupId ORDER BY start_minute, id", new { groupId }), ct)).Select(w => w.ToWindow())];
    }

    public async Task<MaintenanceWindowItem> CreateWindowAsync(IAccess access, MaintenanceWindowInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).TimeZone;
        var window = Apply(new WindowRow { Id = Ids.New(), GroupId = input.GroupId ?? "", StartMinute = -1, TimeZone = zone }, input, zone);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var group = await GroupAsync(tx, input.GroupId);
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM maintenance_windows WHERE group_id = @GroupId", window) >= MaxPerGroup) throw new Validation().Add("groupId", "common.tooMany", ("max", MaxPerGroup)).ToException();
            await tx.ExecuteAsync(
                """
                INSERT INTO maintenance_windows (id, group_id, days, week_of_month, start_minute, duration_minutes, time_zone, created_at, updated_at, updated_by, version)
                VALUES (@Id, @GroupId, @Days, @WeekOfMonth, @StartMinute, @DurationMinutes, @TimeZone, @now, @now, @by, 1)
                """, new { window.Id, window.GroupId, window.Days, window.WeekOfMonth, window.StartMinute, window.DurationMinutes, window.TimeZone, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "maintenanceWindow.created", window.Id, group.Name, Changes(null, window), window.GroupId, new { window = window.Id });
            return (window with { Version = 1 }).ToItem();
        }, ct);
    }

    public async Task<MaintenanceWindowItem> UpdateWindowAsync(IAccess access, string id, MaintenanceWindowInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).TimeZone;
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var old = await LoadAsync<WindowRow>(tx, "maintenance_windows", id, version, w => w.Version);
            if (input.GroupId is not null && input.GroupId != old.GroupId) throw new Validation().Add("groupId", "common.unknownValue").ToException();
            var window = Apply(old, input, zone);
            if (window == old) return old.ToItem();
            await tx.ExecuteOneAsync(
                """
                UPDATE maintenance_windows SET days = @Days, week_of_month = @WeekOfMonth, start_minute = @StartMinute, duration_minutes = @DurationMinutes, time_zone = @TimeZone, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """, new { window.Id, window.Days, window.WeekOfMonth, window.StartMinute, window.DurationMinutes, window.TimeZone, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
            await RecordAsync(tx, access, "maintenanceWindow.updated", id, (await GroupAsync(tx, old.GroupId)).Name, Changes(old, window), old.GroupId, new { window = id });
            return (window with { Version = old.Version + 1 }).ToItem();
        }, ct);
    }

    public async Task DeleteWindowAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var window = await LoadAsync<WindowRow>(tx, "maintenance_windows", id, null, w => w.Version);
            await tx.ExecuteOneAsync("DELETE FROM maintenance_windows WHERE id = @id", new { id });
            await RecordAsync(tx, access, "maintenanceWindow.deleted", id, (await GroupAsync(tx, window.GroupId)).Name, Changes(window, null), window.GroupId, new { window = id });
        }, ct);
    }

    public async Task<BlackoutItem> CreateBlackoutAsync(IAccess access, BlackoutInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        var blackout = Apply(new BlackoutRow { Id = Ids.New(), GroupId = input.GroupId }, input);
        if (blackout.EndsAt <= clock.Now) throw new Validation().Add("endsAt", "common.notInFuture").ToException();
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var group = input.GroupId is null ? null : await GroupAsync(tx, input.GroupId);
            await tx.ExecuteAsync("INSERT INTO maintenance_blackouts (id, group_id, starts_at, ends_at, reason, created_at, updated_at, updated_by, version) VALUES (@Id, @GroupId, @StartsAt, @EndsAt, @Reason, @now, @now, @by, 1)",
                new { blackout.Id, blackout.GroupId, blackout.StartsAt, blackout.EndsAt, blackout.Reason, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "maintenanceBlackout.created", blackout.Id, blackout.Reason ?? group?.Name, Changes(null, blackout).Add("group", null, group?.Name), blackout.GroupId, new { blackout = blackout.Id });
            return (blackout with { Version = 1 }).ToItem();
        }, ct);
    }

    public async Task<BlackoutItem> UpdateBlackoutAsync(IAccess access, string id, BlackoutInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var old = await LoadAsync<BlackoutRow>(tx, "maintenance_blackouts", id, version, b => b.Version);
            if (input.GroupId is not null && input.GroupId != old.GroupId) throw new Validation().Add("groupId", "common.unknownValue").ToException();
            var blackout = Apply(old, input);
            if (blackout == old) return old.ToItem();
            await tx.ExecuteOneAsync("UPDATE maintenance_blackouts SET starts_at = @StartsAt, ends_at = @EndsAt, reason = @Reason, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version",
                new { blackout.Id, blackout.StartsAt, blackout.EndsAt, blackout.Reason, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
            await RecordAsync(tx, access, "maintenanceBlackout.updated", id, blackout.Reason, Changes(old, blackout), old.GroupId, new { blackout = id });
            return (blackout with { Version = old.Version + 1 }).ToItem();
        }, ct);
    }

    public async Task DeleteBlackoutAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var blackout = await LoadAsync<BlackoutRow>(tx, "maintenance_blackouts", id, null, b => b.Version);
            await tx.ExecuteOneAsync("DELETE FROM maintenance_blackouts WHERE id = @id", new { id });
            await RecordAsync(tx, access, "maintenanceBlackout.deleted", id, blackout.Reason, Changes(blackout, null), blackout.GroupId, new { blackout = id });
        }, ct);
    }

    private async Task<ComputerGroup> GroupAsync(DbTx tx, string? id) =>
        (await computers.GroupsAsync(tx)).FirstOrDefault(g => g.Id == id) ?? throw new Validation().Add("groupId", id is null ? "common.required" : "common.unknownValue").ToException();

    private static async Task<T> LoadAsync<T>(DbTx tx, string table, string id, int? version, Func<T, int> versionOf) where T : class
    {
        var row = await tx.FirstAsync<T>($"SELECT * FROM {table} WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || versionOf(row) == version ? row : throw CommonErrors.Changed.With(("version", versionOf(row)));
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, string id, string? name, AuditChanges changes, string? groupId, object data)
    {
        await writer.ChangedAsync(tx, groupId ?? "", "");
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("approvals", action) { Target = new AuditTarget("maintenanceWindow", id, name), Changes = changes.Items });
        events.PublishAfter(tx, ApprovalTopics.Approvals, data);
    }

    private static AuditChanges Changes(WindowRow? old, WindowRow? window)
    {
        var (a, b) = (old?.ToItem(), window?.ToItem());
        var changes = new AuditChanges().Add("days", a?.Days, b?.Days).Add("weekOfMonth", a?.WeekOfMonth, b?.WeekOfMonth).Add("start", a?.Start, b?.Start).Add("durationMinutes", a?.DurationMinutes, b?.DurationMinutes).Add("timeZone", a?.TimeZone, b?.TimeZone);
        return changes;
    }

    private static AuditChanges Changes(BlackoutRow? old, BlackoutRow? blackout)
    {
        var changes = new AuditChanges().Add("startsAt", old?.StartsAt, blackout?.StartsAt).Add("endsAt", old?.EndsAt, blackout?.EndsAt).Add("reason", old?.Reason, blackout?.Reason);
        return changes;
    }

    private static WindowRow Apply(WindowRow old, MaintenanceWindowInput input, string serverZone)
    {
        var validation = new Validation();
        var window = old with { };
        if (input.Days.HasValue || old.Days == 0)
        {
            if (input.Days.Value is not { Count: > 0 } days) validation.Add("days", "common.required");
            else window.Days = MaintenanceWindow.DaysOf(days);
        }
        if (input.WeekOfMonth.HasValue)
        {
            window.WeekOfMonth = input.WeekOfMonth.Value;
            if (window.WeekOfMonth is { } week) validation.Range("weekOfMonth", week, 1, 5);
        }
        if (input.Start.HasValue || old.StartMinute < 0)
        {
            if (TimeOnly.TryParseExact(input.Start.Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) window.StartMinute = start.Hour * 60 + start.Minute;
            else validation.Add("start", input.Start.HasValue ? "approvals.timeInvalid" : "common.required");
        }
        if (input.DurationMinutes.HasValue || old.DurationMinutes == 0) window.DurationMinutes = (int)validation.Range("durationMinutes", input.DurationMinutes.Value, 15, MaintenanceWindow.MaxDuration);
        if (input.TimeZone.HasValue)
        {
            window.TimeZone = input.TimeZone.Value ?? serverZone;
            if (!TimeZones.IsKnown(window.TimeZone)) validation.Add("timeZone", "common.timeZoneUnknown");
        }
        validation.ThrowIfInvalid();
        return window;
    }

    private static BlackoutRow Apply(BlackoutRow old, BlackoutInput input)
    {
        var validation = new Validation();
        var blackout = old with { };
        if (input.StartsAt.HasValue) blackout.StartsAt = Whole(input.StartsAt.Value);
        else if (old.StartsAt == default) validation.Add("startsAt", "common.required");
        if (input.EndsAt.HasValue) blackout.EndsAt = Whole(input.EndsAt.Value);
        else if (old.EndsAt == default) validation.Add("endsAt", "common.required");
        if (input.Reason.HasValue) blackout.Reason = validation.Text("reason", input.Reason.Value, 200);
        if (validation.Ok && blackout.EndsAt <= blackout.StartsAt) validation.Add("endsAt", "approvals.endBeforeStart");
        validation.ThrowIfInvalid();
        return blackout;

        static DateTimeOffset Whole(DateTimeOffset time) => DateTimeOffset.FromUnixTimeMilliseconds(time.ToUnixTimeMilliseconds());
    }
}
