// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Sync;

/// <summary>Zeile eines Laufs.</summary>
internal sealed class SyncRunRow
{
    public string Id { get; set; } = "";
    public string TriggerKind { get; set; } = "";
    public string Scope { get; set; } = "";
    public string State { get; set; } = "";
    public string? RequestedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    public long ReceivedBytes { get; set; }
    public int NewUpdates { get; set; }
    public int Rejected { get; set; }
    public string? Error { get; set; }
    public string? Detail { get; set; }

    public SyncRun ToRun() => new()
    {
        Id = Id, Trigger = EnumText.Parse<SyncTrigger>(TriggerKind), Scope = EnumText.Parse<SyncScope>(Scope), State = EnumText.Parse<SyncRunState>(State), RequestedBy = PrincipalRef.FromColumn(RequestedBy),
        StartedAt = StartedAt, FinishedAt = FinishedAt, Done = Done, Total = Total, ReceivedBytes = ReceivedBytes, NewUpdates = NewUpdates, Rejected = Rejected, Error = VorratJson.Read<ErrorInfo>(Error), Detail = Detail,
    };
}

/// <summary>Läufe verlangen, abbrechen und ansehen. Die Arbeit selbst macht der <see cref="SyncWorker"/>.</summary>
internal sealed class SyncService(Db db, IStamps stamps, IAuditLog audit, IEventHub events, ISettings settings, Outbound outbound, Clock clock) : ISync
{
    /// <summary>Stand, der Anfang und Ende von Läufen hintereinanderreiht: Es läuft immer höchstens einer.</summary>
    internal const string Stamp = "sync.runs";

    private static readonly ListDefinition Runs = new ListDefinition("r.*", "sync_runs r", "r.id")
        .Token("trigger", "r.trigger_kind", sortable: false).Token("scope", "r.scope", sortable: false).Token("state", "r.state", sortable: false)
        .Time("startedAt", "r.started_at").Time("finishedAt", "r.finished_at", nullable: true).Number("newUpdates", "r.new_updates").Number("rejected", "r.rejected").DefaultSort("-startedAt");

    public Task<SyncStatus> StatusAsync(CancellationToken ct = default) => db.ReadAsync(StatusAsync, ct);

    private async Task<SyncStatus> StatusAsync(DbSession session)
    {
        var mode = (await settings.GetAsync<UpstreamSettings>(session)).Mode;
        var current = await session.FirstAsync<SyncRunRow>("SELECT * FROM sync_runs WHERE state = 'running'");
        var last = await session.FirstAsync<SyncRunRow>("SELECT * FROM sync_runs WHERE state <> 'running' ORDER BY started_at DESC, id DESC LIMIT 1");
        var success = await session.ScalarAsync<long?>("SELECT MAX(finished_at) FROM sync_runs WHERE state = 'succeeded' AND scope = 'full'");
        return new SyncStatus(mode, await SelectedAtAsync(session) is not null, current?.ToRun(), last?.ToRun(), success is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null, await NextAsync(session));
    }

    /// <summary>Nächster geplanter Lauf; <c>null</c>, wenn keiner ansteht.</summary>
    private async Task<DateTimeOffset?> NextAsync(DbSession session)
    {
        var plan = await settings.GetAsync<SyncSchedule>(session);
        if (!plan.Enabled || await SelectedAtAsync(session) is not { } selectedAt || await outbound.TryGetAsync(session) is null) return null;
        var last = await session.FirstAsync<SyncRunRow>("SELECT * FROM sync_runs WHERE scope = 'full' ORDER BY started_at DESC, id DESC LIMIT 1");
        return SyncSlots.Next(last?.ToRun(), selectedAt, plan, (await settings.GetAsync<GeneralSettings>(session)).Zone());
    }

    /// <summary>Seit wann mindestens ein Produkt und eine Klassifikation ausgewählt sind; <c>null</c>, wenn etwas fehlt.</summary>
    private static async Task<DateTimeOffset?> SelectedAtAsync(DbSession session)
    {
        var rows = await session.QueryAsync<long>("SELECT MIN(added_at) FROM sync_selection GROUP BY kind");
        return rows.Count == 2 ? DateTimeOffset.FromUnixTimeMilliseconds(rows.Max()) : null;
    }

    public async Task<SyncRun> StartAsync(IAccess access, SyncTrigger trigger, SyncScope scope, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, Stamp);
            return await StartAsync(tx, access.Actor, trigger, scope);
        }, ct);
    }

    private const string FromFuture = """
        SELECT (SELECT COUNT(*) FROM sync_runs WHERE started_at > @ahead OR finished_at > @ahead) + (SELECT COUNT(*) FROM sync_selection WHERE added_at > @ahead)
        """;

    /// <summary>
    /// Zeiten, die nach der jetzigen Uhr in der Zukunft liegen, gelten ab hier als „eben“: Die Uhr ging einmal vor. Sonst wartete der Zeitplan auf den Termin nach dem
    /// falschen Tag, und jener Lauf stünde bis dahin als letzter da.
    /// </summary>
    private async Task CorrectAsync(CancellationToken ct)
    {
        if (await db.ReadAsync(r => r.ScalarAsync<long>(FromFuture, new { ahead = clock.Ahead }), ct) == 0) return;
        await db.WriteAsync(async tx =>
        {
            var args = new { now = clock.Now, ahead = clock.Ahead };
            await stamps.BumpAsync(tx, Stamp);
            await tx.ExecuteAsync("UPDATE sync_runs SET started_at = @now WHERE started_at > @ahead", args);
            await tx.ExecuteAsync("UPDATE sync_runs SET finished_at = @now WHERE finished_at > @ahead", args);
            await tx.ExecuteAsync("UPDATE sync_selection SET added_at = @now WHERE added_at > @ahead", args);
        }, ct);
    }

    /// <summary>Beginnt einen Lauf nach dem Zeitplan, wenn einer ansteht.</summary>
    public async Task<bool> StartDueAsync(CancellationToken ct)
    {
        await CorrectAsync(ct);
        if (!await db.ReadAsync(IsDueAsync, ct)) return false;
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, Stamp);
            if (!await IsDueAsync(tx)) return false; // ein anderer Knoten war schneller
            await StartAsync(tx, Actor.System(), SyncTrigger.Schedule, SyncScope.Full);
            return true;
        }, ct);
    }

    private async Task<bool> IsDueAsync(DbSession session) => await NextAsync(session) is { } next && next <= clock.Now && !await IsRunningAsync(session);

    private static async Task<bool> IsRunningAsync(DbSession session) => await session.ScalarAsync<long>("SELECT COUNT(*) FROM sync_runs WHERE state = 'running'") > 0;

    private async Task<SyncRun> StartAsync(DbTx tx, Actor actor, SyncTrigger trigger, SyncScope scope)
    {
        if (await outbound.TryGetAsync(tx) is null) throw SyncErrors.Offline.Error();
        if (await IsRunningAsync(tx)) throw SyncErrors.Running.Error();
        if (scope == SyncScope.Full && await SelectedAtAsync(tx) is null) throw SyncErrors.NothingSelected.Error();
        var row = new SyncRunRow { Id = Ids.New(clock.Now), TriggerKind = EnumText.Of(trigger), Scope = EnumText.Of(scope), State = EnumText.Of(SyncRunState.Running), RequestedBy = actor.Kind == ActorKind.System ? null : actor.ToRef().ToColumn(), StartedAt = clock.Now };
        await tx.ExecuteAsync("INSERT INTO sync_runs (id, trigger_kind, scope, state, requested_by, started_at) VALUES (@Id, @TriggerKind, @Scope, @State, @RequestedBy, @StartedAt)", row);
        await audit.AppendAsync(tx, actor, new AuditEntry("sync", "sync.started"));
        events.PublishAfter(tx, SyncTopics.Sync, new { run = row.Id, state = row.State });
        return row.ToRun();
    }

    /// <summary>Bricht einen Lauf ab. Was schon aufgenommen ist, bleibt; der nächste Lauf übergeht es.</summary>
    public async Task<SyncRun> CancelAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, Stamp);
            var row = await FindAsync(tx, id);
            if (row.State != EnumText.Of(SyncRunState.Running)) return row.ToRun(); // war schneller fertig
            (row.State, row.FinishedAt) = (EnumText.Of(SyncRunState.Cancelled), clock.Now);
            await tx.ExecuteAsync("UPDATE sync_runs SET state = @State, finished_at = @FinishedAt WHERE id = @Id", row);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("sync", "sync.cancelled"));
            events.PublishAfter(tx, SyncTopics.Sync, new { run = row.Id, state = row.State });
            return row.ToRun();
        }, ct);
    }

    public async Task<Page<SyncRun>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        return (await db.ReadAsync(r => Runs.PageAsync<SyncRunRow>(r, query), ct)).Select(r => r.ToRun());
    }

    public async Task<SyncRun> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        return (await db.ReadAsync(r => FindAsync(r, id), ct)).ToRun();
    }

    private static async Task<SyncRunRow> FindAsync(DbSession session, string id) => await session.FirstAsync<SyncRunRow>("SELECT * FROM sync_runs WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
}

/// <summary>Ein Lauf aus der Sicherung ist lange vorbei. Anker und Auswahl bleiben: Microsoft nennt ab dort alles noch einmal.</summary>
internal sealed class SyncRestoreCleanup(Clock clock) : IRestoreCleanup
{
    public Task RunAsync(DbTx tx, CancellationToken ct) => tx.ExecuteAsync("UPDATE sync_runs SET state = 'cancelled', finished_at = @now WHERE state = 'running'", new { now = clock.UnixMs });
}
