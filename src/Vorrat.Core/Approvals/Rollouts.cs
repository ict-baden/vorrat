// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Approvals;

/// <summary>Neue Verteilung.</summary>
public sealed record RolloutInput
{
    /// <summary>Name; ohne Angabe der Titel des Updates. Bei mehreren Updates nötig.</summary>
    public string? Name { get; init; }

    /// <summary>Updates.</summary>
    public IReadOnlyList<Guid>? UpdateIds { get; init; }

    /// <summary>Plan; ohne Angabe die Vorgaben.</summary>
    public RolloutPlan? Plan { get; init; }

    /// <summary>Stimmt den Lizenzbedingungen zu.</summary>
    public bool AcceptEula { get; init; }
}

/// <summary>Welle einer Verteilung.</summary>
public sealed record RolloutWaveItem
{
    /// <summary>Welle.</summary>
    public required Wave Wave { get; init; }

    /// <summary>Danach geht es von selbst weiter.</summary>
    public required bool Automatic { get; init; }

    /// <summary>Wartezeit in Stunden.</summary>
    public required int WaitHours { get; init; }

    /// <summary>Begonnen.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Beendet, also die nächste begonnen.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Nur bei der jetzigen Welle in der Einzelansicht: Ende der Wartezeit; <c>null</c>, solange Dateien fehlen oder ein Wartungsfenster noch nicht begonnen hat.</summary>
    public DateTimeOffset? WaitUntil { get; init; }

    /// <summary>Gruppen dieser Welle; nur in der Einzelansicht.</summary>
    public IReadOnlyList<ComputerGroupRef>? Groups { get; init; }

    /// <summary>Stand der Rechner; nur in der Einzelansicht und mit dem Recht, Rechner zu sehen.</summary>
    public WaveStanding? Computers { get; init; }
}

/// <summary>Verteilung in der Liste.</summary>
public record RolloutListItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Zustand.</summary>
    public required RolloutState State { get; init; }

    /// <summary>Warum sie angehalten ist.</summary>
    public RolloutPause? PausedReason { get; init; }

    /// <summary>Jetzige Welle.</summary>
    public required Wave Wave { get; init; }

    /// <summary>Wellen in ihrer Reihenfolge.</summary>
    public required IReadOnlyList<RolloutWaveItem> Waves { get; init; }

    /// <summary>Zahl der Updates.</summary>
    public required int Updates { get; init; }

    /// <summary>Regel, die sie begonnen hat.</summary>
    public string? RuleId { get; init; }

    /// <summary>Begonnen.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Begonnen von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Beendet oder abgebrochen.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Update einer Verteilung.</summary>
/// <param name="Id">Update.</param>
/// <param name="Title">Titel; <c>null</c>, wenn es nicht mehr im Katalog ist.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="Content">Zustand der Dateien.</param>
public sealed record RolloutUpdate(Guid Id, string? Title, string? Kb, ContentState? Content);

/// <summary>Eintrag im Verlauf einer Verteilung. Text: <c>approvals.rollout.event.&lt;Type&gt;</c> mit <paramref name="Args"/>.</summary>
/// <param name="At">Zeitpunkt.</param>
/// <param name="Type">Art.</param>
/// <param name="Wave">Welle.</param>
/// <param name="Actor">Wer; der Server selbst, wenn es von allein geschah.</param>
/// <param name="Args">Werte für den Text.</param>
public sealed record RolloutEventItem(DateTimeOffset At, string Type, Wave? Wave, PrincipalRef? Actor, IReadOnlyDictionary<string, object?> Args);

/// <summary>Einzelansicht einer Verteilung.</summary>
public sealed record RolloutDetail : RolloutListItem
{
    /// <summary>Ergänzt einen Eintrag der Liste.</summary>
    [SetsRequiredMembers]
    public RolloutDetail(RolloutListItem item) : base(item)
    {
        UpdateList = [];
        Events = [];
    }

    /// <summary>Nötiger Anteil fertiger Rechner.</summary>
    public required int MinInstalledPercent { get; init; }

    /// <summary>Erlaubte Rechner mit Fehlern.</summary>
    public required int MaxFailed { get; init; }

    /// <summary>Frist je Welle in Tagen.</summary>
    public int? DeadlineDays { get; init; }

    /// <summary>Updates.</summary>
    public required IReadOnlyList<RolloutUpdate> UpdateList { get; init; }

    /// <summary>Verlauf, das Neueste zuerst.</summary>
    public required IReadOnlyList<RolloutEventItem> Events { get; init; }
}

/// <summary>Zeile einer Verteilung.</summary>
internal sealed class RolloutRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    public string Wave { get; set; } = "";
    public string? RuleId { get; set; }
    public int MinPercent { get; set; }
    public int MaxFailed { get; set; }
    public int? DeadlineDays { get; set; }
    public string? PausedReason { get; set; }
    public DateTimeOffset SwitchedAt { get; set; }
    public DateTimeOffset FailuresFrom { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Version { get; set; }
    public int Updates { get; set; }

    public RolloutState StateValue => EnumText.Parse<RolloutState>(State);
    public RolloutPause? Pause => PausedReason is null ? null : EnumText.Parse<RolloutPause>(PausedReason);
    public Wave WaveValue => EnumText.Parse<Wave>(Wave);
    public bool IsOpen => StateValue is RolloutState.Running or RolloutState.Paused;

    /// <summary>Aus ihr installiert gerade niemand.</summary>
    public bool Stopped => StateValue == RolloutState.Paused && Pause != RolloutPause.TooFewInstalled;
}

/// <summary>Zeile einer Welle.</summary>
internal sealed class RolloutWaveRow
{
    public string RolloutId { get; set; } = "";
    public string Wave { get; set; } = "";
    public bool Automatic { get; set; }
    public int WaitHours { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? WaitFrom { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    public Wave WaveValue => EnumText.Parse<Wave>(Wave);
    public RolloutWavePlan Plan => new(WaveValue, Automatic, WaitHours);
}

/// <summary>Verteilungen in Wellen.</summary>
internal sealed class RolloutService(
    Db db, ICatalog catalog, IContentFiles files, IComputers computers, ApprovalWriter writer, IAuditLog audit, IEventLog log, IEventHub events, Clock clock)
{
    private const int MaxName = 200;
    private const string Select = "SELECT r.*, (SELECT COUNT(*) FROM rollout_updates u WHERE u.rollout_id = r.id) AS updates FROM rollouts r";

    private static readonly ListDefinition List = new ListDefinition("r.*, (SELECT COUNT(*) FROM rollout_updates u WHERE u.rollout_id = r.id) AS updates", "rollouts r", "r.id")
        .Text("name", "r.name").Token("state", "r.state").Token("wave", "r.wave", sortable: false).Token("rule", "r.rule_id", sortable: false).Time("createdAt", "r.created_at").Time("finishedAt", "r.finished_at", nullable: true)
        .Related("update", "EXISTS (SELECT 1 FROM rollout_updates u WHERE u.rollout_id = r.id AND u.update_id {0})").Search("r.name").DefaultSort("-createdAt");

    public async Task<Page<RolloutListItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        return await db.ReadAsync(async r =>
        {
            var page = await List.PageAsync<RolloutRow>(r, query);
            var waves = await WavesAsync(r, page.Items.Select(i => i.Id));
            return page.Select(i => Item(i, waves[i.Id]));
        }, ct);
    }

    public async Task<RolloutDetail> GetAsync(IAccess access, string id, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesView);
        var (row, waves, ids, history) = await db.ReadAsync(async r =>
        {
            var found = await LoadAsync(r, id, null);
            return (found, (await WavesAsync(r, [id]))[id].ToList(), await UpdateIdsAsync(r, id), await r.QueryAsync<EventRow>("SELECT * FROM rollout_events WHERE rollout_id = @id ORDER BY at DESC, id DESC LIMIT 200", new { id }));
        }, ct);
        var titles = await catalog.SummariesAsync(ids, language, ct);
        var states = await files.StatesAsync(ids, ct);
        var active = row.IsOpen ? await ActiveAsync(ids, ct) : ids;
        var progress = await ProgressAsync(row, waves, active, ReadyAt(active.Where(states.ContainsKey).ToDictionary(u => u, u => states[u])), ct);
        return new RolloutDetail(Item(row, waves))
        {
            Waves = [.. waves.Select(w => Item(w) with
            {
                Groups = [.. progress.Groups.Where(g => g.Wave == w.WaveValue).Select(g => new ComputerGroupRef(g.Id, g.Name, g.NameKey))],
                Computers = access.Has(Permissions.ComputersView) ? progress.Standings.GetValueOrDefault(w.WaveValue) : null,
                WaitUntil = row.IsOpen && w.Wave == row.Wave ? progress.WaitFrom?.AddHours(w.WaitHours) : null,
            })],
            MinInstalledPercent = row.MinPercent, MaxFailed = row.MaxFailed, DeadlineDays = row.DeadlineDays,
            UpdateList = [.. ids.Select(u => new RolloutUpdate(u, titles.GetValueOrDefault(u)?.Title, titles.GetValueOrDefault(u)?.Kb, states.GetValueOrDefault(u)?.State)).OrderBy(u => u.Title, StringComparer.Ordinal).ThenBy(u => u.Id)],
            Events = [.. history.Select(e => new RolloutEventItem(e.At, e.Type, e.Wave is null ? null : EnumText.Parse<Wave>(e.Wave), PrincipalRef.FromColumn(e.Actor), VorratJson.Read<Dictionary<string, object?>>(e.Args) ?? []))],
        };
    }

    /// <summary>Beginnt eine Verteilung mit der ersten Welle. Die Dateien werden gleich für alle Wellen geholt.</summary>
    public async Task<string> StartAsync(IAccess access, RolloutInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UpdatesApprove);
        var validation = new Validation();
        IReadOnlyList<Guid> ids = [.. (input.UpdateIds ?? []).Distinct()];
        if (ids.Count == 0) validation.Add("updateIds", "common.required");
        if (ids.Count > ApprovalInput.MaxUpdates) validation.Add("updateIds", "common.tooMany", ("max", ApprovalInput.MaxUpdates));
        var name = validation.Text("name", input.Name, MaxName);
        if (name is null && ids.Count > 1) validation.Add("name", "common.required");
        var plan = (input.Plan ?? new RolloutPlan()).Checked(validation, "plan.");
        validation.ThrowIfInvalid();
        var titles = await writer.TitlesAsync(ids, ct);
        return await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            return await StartAsync(tx, access.Actor, name ?? ApprovalWriter.TitleOf(titles, ids[0]), ids, titles, plan, input.AcceptEula, null);
        }, ct);
    }

    /// <summary>Beginnt eine Verteilung in einer laufenden Transaktion; der Stand ist schon erhöht.</summary>
    public async Task<string> StartAsync(DbTx tx, Actor actor, string name, IReadOnlyList<Guid> ids, IReadOnlyDictionary<Guid, UpdateSummary> titles, RolloutPlan plan, bool acceptEula, string? ruleId)
    {
        await writer.RequireApprovableAsync(tx, ids, titles, acceptEula);
        await RequireNotInRolloutAsync(tx, ids, titles);
        var used = (await computers.GroupsAsync(tx)).Select(g => g.Wave).OfType<Wave>().ToHashSet();
        var waves = plan.Waves.Where(w => used.Contains(w.Wave)).ToList();
        if (waves.Count == 0) throw ApprovalErrors.NoWaves.Error();
        var (id, now) = (Ids.New(), clock.UnixMs);
        if (name.Length > MaxName) name = name[..MaxName]; // aus einem Titel gebildet
        await tx.ExecuteAsync(
            """
            INSERT INTO rollouts (id, name, state, wave, rule_id, min_percent, max_failed, deadline_days, switched_at, failures_from, created_at, created_by, updated_at, version)
            VALUES (@id, @name, 'running', @wave, @ruleId, @MinInstalledPercent, @MaxFailed, @DeadlineDays, @now, @now, @now, @by, @now, 1)
            """, new { id, name, wave = EnumText.Of(waves[0].Wave), ruleId, plan.MinInstalledPercent, plan.MaxFailed, plan.DeadlineDays, now, by = actor.ToRef().ToColumn() });
        await tx.ExecuteAsync("INSERT INTO rollout_updates (rollout_id, update_id) VALUES (@id, @update)", ids.Select(u => new { id, update = UpdateIds.Text(u) }));
        await tx.ExecuteAsync("INSERT INTO rollout_waves (rollout_id, wave, position, automatic, wait_hours) VALUES (@id, @wave, @position, @Automatic, @WaitHours)",
            waves.Select((w, position) => new { id, wave = EnumText.Of(w.Wave), position, w.Automatic, w.WaitHours }));
        await files.RequestAsync(tx, ids);
        var row = await LoadAsync(tx, id, null);
        await NoteAsync(tx, row, "started", actor, new Dictionary<string, object?> { ["count"] = ids.Count });
        await StartWaveAsync(tx, row, waves[0].Wave, actor, acceptEula);
        var changes = new AuditChanges().Add("updates", null, ids.Select(u => ApprovalWriter.TitleOf(titles, u)));
        await audit.AppendAsync(tx, actor, new AuditEntry("approvals", "rollout.started") { Target = new AuditTarget("rollout", id, name), Changes = changes.Items });
        return id;
    }

    /// <summary>Hält an: Rechner, die noch nicht begonnen haben, installieren vorerst nicht.</summary>
    public Task PauseAsync(IAccess access, string id, int version, CancellationToken ct = default) => ChangeAsync(access, id, version, async (tx, row) =>
    {
        if (row.StateValue != RolloutState.Running && row.Pause != RolloutPause.TooFewInstalled) throw ApprovalErrors.RolloutState.Error();
        await StopAsync(tx, row, RolloutPause.Manual, access.Actor, []);
    }, ct);

    /// <summary>Setzt fort. Bisherige Fehler gelten als angesehen, und die Wartezeit der jetzigen Welle beginnt neu.</summary>
    public Task ResumeAsync(IAccess access, string id, int version, CancellationToken ct = default) => ChangeAsync(access, id, version, async (tx, row) =>
    {
        if (row.StateValue != RolloutState.Paused) throw ApprovalErrors.RolloutState.Error();
        await ContinueAsync(tx, row, access.Actor);
        await tx.ExecuteAsync("UPDATE rollout_waves SET wait_from = @now WHERE rollout_id = @Id AND wave = @Wave", new { row.Id, row.Wave, now = clock.UnixMs });
        await NoteAsync(tx, row, "resumed", access.Actor);
        await RecordAsync(tx, row, "rollout.resumed", access.Actor);
    }, ct);

    /// <summary>Beginnt die nächste Welle sofort, ohne auf Zeit oder Rechner zu warten; nach der letzten ist die Verteilung fertig.</summary>
    public Task SkipAsync(IAccess access, string id, int version, CancellationToken ct = default) => ChangeAsync(access, id, version, async (tx, row) =>
    {
        if (!row.IsOpen) throw ApprovalErrors.RolloutState.Error();
        if (row.StateValue == RolloutState.Paused) await ContinueAsync(tx, row, access.Actor);
        await AdvanceAsync(tx, row, access.Actor);
    }, ct);

    /// <summary>Bricht ab und nimmt alle Freigaben zurück, die aus der Verteilung stammen. Schon Installiertes bleibt installiert.</summary>
    public Task CancelAsync(IAccess access, string id, int version, CancellationToken ct = default) => ChangeAsync(access, id, version, async (tx, row) =>
    {
        if (!row.IsOpen) throw ApprovalErrors.RolloutState.Error();
        await CancelAsync(tx, row, access.Actor);
    }, ct);

    /// <summary>
    /// Ein Blick auf eine laufende oder angehaltene Verteilung: gibt Gruppen frei, die seither in eine begonnene Welle kamen, und geht weiter oder hält an. Liest vorher ohne
    /// Transaktion; hat inzwischen jemand eingegriffen, geschieht nichts.
    /// </summary>
    public async Task StepAsync(string id, CancellationToken ct)
    {
        await CorrectAsync(id, ct);
        var (row, waves, ids, joined) = await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<RolloutRow>($"{Select} WHERE r.id = @id", new { id });
            return found is not { IsOpen: true } ? default : (found, (await WavesAsync(r, [id]))[id].ToList(), await UpdateIdsAsync(r, id), await JoinedAsync(r, id));
        }, ct);
        if (row is null) return;
        // Mitten in einem Abgleich neu gestartet: Welche Updates es noch gibt, steht erst mit der Veröffentlichung fest. Bis dahin beginnt keine Welle, Fehler halten aber weiter an.
        var provisional = (await catalog.GraphAsync(ct)).IsProvisional;
        if (joined.Count > 0 && !provisional)
        {
            await db.WriteAsync(async tx =>
            {
                await writer.BeginAsync(tx);
                var current = await LoadAsync(tx, id, null);
                if (!current.IsOpen) return;
                foreach (var group in (await JoinedAsync(tx, id)).GroupBy(j => (j.GroupId, j.Wave))) await ApproveAsync(tx, current, [.. group.Select(g => Guid.Parse(g.UpdateId))], [group.Key.GroupId], Actor.System());
            }, ct);
        }
        if (row.StateValue != RolloutState.Running) return;

        // Was Microsoft inzwischen zurückgezogen hat, bekommt kein Rechner mehr; darauf zu warten wäre vergebens.
        var active = await ActiveAsync(ids, ct);
        var step = RolloutStep.Finish;
        var standing = new WaveStanding(0, 0, 0, 0);
        if (active.Count > 0)
        {
            var progress = await ProgressAsync(row, waves, active, ReadyAt(await files.StatesAsync(active, ct)), ct, onlyCurrent: true);
            standing = progress.Standings[row.WaveValue];
            step = RolloutRules.Next(waves.Single(w => w.Wave == row.Wave).Plan, waves[^1].Wave == row.Wave, row.MinPercent, row.MaxFailed, progress.WaitFrom, standing, clock.Now);
        }
        if (step == RolloutStep.Wait || (provisional && step != RolloutStep.StopFailed)) return;
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            var current = await LoadAsync(tx, id, null);
            if (current.Version != row.Version || current.StateValue != RolloutState.Running) return; // beim nächsten Mal mit dem neuen Stand
            if (active.Count == 0) await CancelAsync(tx, current, Actor.System()); // nichts mehr zu verteilen: abgelehnt, zurückgenommen oder zurückgezogen
            else if (step is RolloutStep.Advance or RolloutStep.Finish) await AdvanceAsync(tx, current, Actor.System());
            else if (step == RolloutStep.StopFailed) await StopAsync(tx, current, RolloutPause.TooManyFailed, Actor.System(), new Dictionary<string, object?> { ["failed"] = standing.Failed, ["max"] = row.MaxFailed });
            else await StopAsync(tx, current, RolloutPause.TooFewInstalled, Actor.System(), new Dictionary<string, object?> { ["installed"] = standing.Installed, ["computers"] = standing.Relevant, ["percent"] = row.MinPercent, ["unconfirmed"] = standing.Unconfirmed });
        }, ct);
    }

    /// <summary>
    /// Zeiten in der Zukunft gelten ab hier als „eben“: Die Uhr ging einmal vor. Sonst wartete die Welle bis zu jenem Tag, und bis dahin zählte kein Fehler.
    /// </summary>
    private async Task CorrectAsync(string id, CancellationToken ct)
    {
        var args = new { id, now = clock.Now, ahead = clock.Ahead };
        if (await db.ReadAsync(r => r.ScalarAsync<long>(
            "SELECT (SELECT COUNT(*) FROM rollout_waves WHERE rollout_id = @id AND (started_at > @ahead OR wait_from > @ahead)) + (SELECT COUNT(*) FROM rollouts WHERE id = @id AND failures_from > @ahead)", args), ct) == 0) return;
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            await tx.ExecuteAsync("UPDATE rollout_waves SET started_at = @now WHERE rollout_id = @id AND started_at > @ahead", args);
            await tx.ExecuteAsync("UPDATE rollout_waves SET wait_from = @now WHERE rollout_id = @id AND wait_from > @ahead", args);
            await tx.ExecuteAsync("UPDATE rollouts SET failures_from = @now WHERE id = @id AND failures_from > @ahead", args);
        }, ct);
    }

    /// <summary>Kennungen aller laufenden und angehaltenen Verteilungen.</summary>
    public Task<IReadOnlyList<string>> OpenAsync(CancellationToken ct) => db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM rollouts WHERE state IN ('running', 'paused') ORDER BY created_at, id"), ct);

    /// <summary>Nimmt Updates aus laufenden Verteilungen; ihre Freigaben nimmt der Aufrufer zurück. Liefert die Zahl der betroffenen Verteilungen.</summary>
    public static async Task<int> WithdrawAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds, Actor actor, DateTimeOffset now)
    {
        var affected = await tx.QueryAsync<CountRow>(
            "SELECT r.id, r.wave, COUNT(*) AS number FROM rollout_updates u JOIN rollouts r ON r.id = u.rollout_id WHERE r.state IN ('running', 'paused') AND u.update_id {IN ids} GROUP BY r.id, r.wave ORDER BY r.id", new { ids = UpdateIds.List(updateIds) });
        foreach (var rollout in affected)
        {
            await tx.ExecuteAsync("DELETE FROM rollout_updates WHERE rollout_id = @Id AND update_id {IN ids}", new { rollout.Id, ids = UpdateIds.List(updateIds) });
            await tx.ExecuteAsync("UPDATE rollouts SET updated_at = @now, version = version + 1 WHERE id = @Id", new { rollout.Id, now });
            await NoteAsync(tx, rollout.Id, "updatesRemoved", null, actor, new Dictionary<string, object?> { ["count"] = rollout.Number }, now);
        }
        return affected.Count;
    }

    /// <summary>409, wenn eines der Updates gerade verteilt wird.</summary>
    public static async Task RequireNotInRolloutAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds, IReadOnlyDictionary<Guid, UpdateSummary> titles)
    {
        var known = await tx.FirstAsync<InRolloutRow>(
            "SELECT u.update_id, r.name FROM rollout_updates u JOIN rollouts r ON r.id = u.rollout_id WHERE r.state IN ('running', 'paused') AND u.update_id {IN ids} ORDER BY u.update_id", new { ids = UpdateIds.List(updateIds) });
        if (known is not null) throw ApprovalErrors.AlreadyInRollout.With(("title", ApprovalWriter.TitleOf(titles, Guid.Parse(known.UpdateId))), ("rollout", known.Name));
    }

    private async Task ChangeAsync(IAccess access, string id, int version, Func<DbTx, RolloutRow, Task> change, CancellationToken ct)
    {
        access.Require(Permissions.UpdatesApprove);
        await db.WriteAsync(async tx =>
        {
            await writer.BeginAsync(tx);
            await change(tx, await LoadAsync(tx, id, version));
        }, ct);
    }

    private async Task StopAsync(DbTx tx, RolloutRow row, RolloutPause reason, Actor actor, Dictionary<string, object?> args)
    {
        if (row.Pause is not null) await HandledAsync(tx, row, actor);
        await tx.ExecuteAsync("UPDATE rollouts SET state = 'paused', paused_reason = @reason, switched_at = @now, updated_at = @now, version = version + 1 WHERE id = @Id", new { row.Id, reason = EnumText.Of(reason), now = clock.UnixMs });
        await NoteAsync(tx, row, reason switch { RolloutPause.TooManyFailed => "pausedFailed", RolloutPause.TooFewInstalled => "stalled", _ => "paused" }, actor, args);
        await RecordAsync(tx, row, "rollout.paused", actor);
        if (reason is RolloutPause.TooManyFailed or RolloutPause.TooFewInstalled)
        {
            await log.AppendAsync(tx, new OperationalEvent("approvals", reason == RolloutPause.TooManyFailed ? ApprovalTopics.RolloutPaused : ApprovalTopics.RolloutStalled, EventSeverity.Warning)
            {
                Args = new Dictionary<string, object?>(args) { ["name"] = row.Name }, Subject = new EventSubject("rollout", row.Id, row.Name), ConditionKey = Condition(row.Id),
            });
        }
    }

    /// <summary>Hebt das Anhalten auf; Fehler bis hierhin zählen nicht mehr.</summary>
    private async Task ContinueAsync(DbTx tx, RolloutRow row, Actor actor)
    {
        await HandledAsync(tx, row, actor);
        await tx.ExecuteAsync("UPDATE rollouts SET state = 'running', paused_reason = NULL, switched_at = @now, failures_from = @now, updated_at = @now, version = version + 1 WHERE id = @Id", new { row.Id, now = clock.UnixMs });
    }

    /// <summary>Entwarnung für Alarme, wenn sie von selbst angehalten hatte.</summary>
    private async Task HandledAsync(DbTx tx, RolloutRow row, Actor actor)
    {
        if (row.Pause is not (RolloutPause.TooManyFailed or RolloutPause.TooFewInstalled)) return;
        await log.AppendAsync(tx, new OperationalEvent("approvals", ApprovalTopics.RolloutHandled, EventSeverity.Info)
        {
            Args = new Dictionary<string, object?> { ["name"] = row.Name }, Subject = new EventSubject("rollout", row.Id, row.Name), ConditionKey = Condition(row.Id), Resolved = true, Actor = actor.ToRef(),
        });
    }

    private async Task AdvanceAsync(DbTx tx, RolloutRow row, Actor actor)
    {
        var waves = (await WavesAsync(tx, [row.Id]))[row.Id].ToList();
        var next = waves.SkipWhile(w => w.Wave != row.Wave).Skip(1).FirstOrDefault();
        await tx.ExecuteAsync("UPDATE rollout_waves SET finished_at = @now WHERE rollout_id = @Id AND wave = @Wave", new { row.Id, row.Wave, now = clock.UnixMs });
        if (next is not null)
        {
            await StartWaveAsync(tx, row, next.WaveValue, actor, false);
            await RecordAsync(tx, row, "rollout.advanced", actor);
            return;
        }
        await tx.ExecuteAsync("UPDATE rollouts SET state = 'finished', finished_at = @now, updated_at = @now, version = version + 1 WHERE id = @Id", new { row.Id, now = clock.UnixMs });
        await NoteAsync(tx, row, "finished", actor);
        await RecordAsync(tx, row, "rollout.finished", actor);
        await log.AppendAsync(tx, new OperationalEvent("approvals", ApprovalTopics.RolloutFinished, EventSeverity.Info) { Args = new Dictionary<string, object?> { ["name"] = row.Name }, Subject = new EventSubject("rollout", row.Id, row.Name) });
    }

    private async Task StartWaveAsync(DbTx tx, RolloutRow row, Wave wave, Actor actor, bool acceptEula)
    {
        var now = clock.UnixMs;
        await tx.ExecuteAsync("UPDATE rollout_waves SET started_at = @now, wait_from = @now WHERE rollout_id = @Id AND wave = @wave", new { row.Id, wave = EnumText.Of(wave), now });
        await tx.ExecuteAsync("UPDATE rollouts SET wave = @wave, updated_at = @now, version = version + 1 WHERE id = @Id", new { row.Id, wave = EnumText.Of(wave), now });
        row.Wave = EnumText.Of(wave);
        var groups = (await computers.GroupsAsync(tx)).Where(g => g.Wave == wave).Select(g => g.Id).ToList();
        await ApproveAsync(tx, row, await UpdateIdsAsync(tx, row.Id), groups, actor, acceptEula);
        await NoteAsync(tx, row, "waveStarted", actor);
    }

    private async Task ApproveAsync(DbTx tx, RolloutRow row, IReadOnlyList<Guid> updateIds, IReadOnlyList<string> groupIds, Actor actor, bool acceptEula = false)
    {
        DateTimeOffset? deadline = row.DeadlineDays is { } days ? clock.Now.AddDays(days) : null;
        await writer.SetAsync(tx, updateIds, groupIds, new ApprovalOrder(actor, ApprovalAction.Install, deadline) { RolloutId = row.Id, KeepsExisting = true, AcceptsEula = acceptEula });
    }

    private async Task CancelAsync(DbTx tx, RolloutRow row, Actor actor)
    {
        await HandledAsync(tx, row, actor);
        var given = await tx.QueryAsync<ApprovalRow>("SELECT * FROM approvals WHERE rollout_id = @Id", new { row.Id });
        await tx.ExecuteAsync("DELETE FROM approvals WHERE rollout_id = @Id", new { row.Id });
        await writer.WithdrawnAsync(tx, actor, given);
        await writer.KeepFromRulesAsync(tx, await UpdateIdsAsync(tx, row.Id)); // sonst gäbe eine passende Regel es gleich wieder frei
        await tx.ExecuteAsync("UPDATE rollouts SET state = 'cancelled', paused_reason = NULL, finished_at = @now, updated_at = @now, version = version + 1 WHERE id = @Id", new { row.Id, now = clock.UnixMs });
        await NoteAsync(tx, row, "cancelled", actor);
        await RecordAsync(tx, row, "rollout.cancelled", actor);
        writer.Announce(tx, [.. given.Select(a => Guid.Parse(a.UpdateId)).Distinct()]);
    }

    private async Task<IReadOnlyList<Guid>> ActiveAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var graph = await catalog.GraphAsync(ct);
        return [.. ids.Where(id => graph.Find(id) is { IsOfferable: true })];
    }

    /// <summary>Stand je begonnener Welle und Beginn der Wartezeit der jetzigen.</summary>
    private async Task<Progress> ProgressAsync(RolloutRow row, IReadOnlyList<RolloutWaveRow> waves, IReadOnlyList<Guid> ids, DateTimeOffset? filesReady, CancellationToken ct, bool onlyCurrent = false) => await db.ReadAsync(async r =>
    {
        var groups = await computers.GroupsAsync(r);
        var standings = new Dictionary<Wave, WaveStanding>();
        foreach (var wave in waves.Where(w => w.StartedAt is not null && (!onlyCurrent || w.Wave == row.Wave)))
        {
            var members = groups.Where(g => g.Wave == wave.WaveValue).ToList();
            var total = new WaveStanding(0, 0, 0, 0);
            foreach (var group in members.Where(g => g.Computers > 0))
            {
                var standing = await StandingAsync(r, group.Id, ids, wave.StartedAt!.Value, wave.Wave == row.Wave ? row.FailuresFrom : null);
                total = new WaveStanding(total.Installed + standing.Installed, total.Failed + standing.Failed, total.Open + standing.Open, total.NotApplicable + standing.NotApplicable) { Unconfirmed = total.Unconfirmed + standing.Unconfirmed };
            }
            standings[wave.WaveValue] = total;
        }
        var current = waves.FirstOrDefault(w => w.Wave == row.Wave);
        var schedules = await ApprovalStore.SchedulesAsync(r, groups.Where(g => g.Wave == row.WaveValue && g.Computers > 0).Select(g => g.Id));
        return new Progress(groups, standings, current?.WaitFrom is { } started ? RolloutRules.WaitFrom(started, filesReady, schedules.Values) : null);
    }, ct);

    /// <summary>
    /// Stand einer Gruppe. Was Rechner melden, ist unbestätigt, und mit der Zuordnung durch die Richtlinie nennt jeder seine Gruppe selbst: Es zählen nur die, die jemand zugeordnet hat oder die vor
    /// dem Beginn der Welle schon da waren. Sonst triebe ein einziges Gerät mit erfundenen Rechnern eine Verteilung in die Produktion oder hielte sie an.
    /// </summary>
    private async Task<WaveStanding> StandingAsync(DbSession session, string groupId, IReadOnlyList<Guid> ids, DateTimeOffset waveStarted, DateTimeOffset? failuresFrom)
    {
        var members = await computers.ListAsync(session, groupId);
        var states = new Dictionary<string, (int Installed, int NotApplicable, bool Failed)>(StringComparer.Ordinal);
        await foreach (var state in computers.StatesAsync(session, ids, groupId))
        {
            var so = states.GetValueOrDefault(state.ComputerId);
            states[state.ComputerId] = state.State switch
            {
                UpdateState.Installed => so with { Installed = so.Installed + 1 },
                UpdateState.NotApplicable => so with { NotApplicable = so.NotApplicable + 1 },
                UpdateState.Failed when failuresFrom is null || state.At > failuresFrom => so with { Failed = true }, // ältere hat jemand angesehen und trotzdem fortgesetzt
                _ => so,
            };
        }
        var (installed, failed, open, none, unconfirmed) = (0, 0, 0, 0, 0);
        foreach (var computer in members)
        {
            if (!computer.IsConfirmed && computer.GroupedAt >= waveStarted)
            {
                unconfirmed++;
                continue;
            }
            var state = states.GetValueOrDefault(computer.Id);
            if (state.Failed) failed++;
            else if (state.NotApplicable == ids.Count) none++;
            else if (state.Installed + state.NotApplicable == ids.Count) installed++;
            else open++;
        }
        return new WaveStanding(installed, failed, open, none) { Unconfirmed = unconfirmed };
    }

    /// <summary>Seit wann alle Dateien da sind; <c>null</c>, solange eine fehlt. Eine Zeit in der Zukunft sagt nur, dass die Uhr einmal vorging: Da sind sie.</summary>
    private DateTimeOffset? ReadyAt(IReadOnlyDictionary<Guid, UpdateContentState> states) =>
        states.Values.All(s => s.State == ContentState.Ready) ? states.Values.Select(s => s.ReadyAt is { } at && at <= clock.Ahead ? at : DateTimeOffset.MinValue).DefaultIfEmpty(DateTimeOffset.MinValue).Max() : null;

    /// <summary>Gruppen in begonnenen Wellen, denen die Freigabe fehlt: Sie kamen später in die Welle.</summary>
    private static Task<IReadOnlyList<JoinedRow>> JoinedAsync(DbSession session, string id) => session.QueryAsync<JoinedRow>(
        """
        SELECT g.id AS group_id, w.wave, u.update_id FROM rollout_waves w JOIN computer_groups g ON g.wave = w.wave JOIN rollout_updates u ON u.rollout_id = w.rollout_id
        WHERE w.rollout_id = @id AND w.started_at IS NOT NULL AND NOT EXISTS (SELECT 1 FROM approvals a WHERE a.update_id = u.update_id AND (a.group_id = g.id OR a.group_id IS NULL))
        ORDER BY g.id, u.update_id
        """, new { id });

    private static async Task<IReadOnlyList<Guid>> UpdateIdsAsync(DbSession session, string id) => [.. (await session.QueryAsync<string>("SELECT update_id FROM rollout_updates WHERE rollout_id = @id ORDER BY update_id", new { id })).Select(Guid.Parse)];

    private static async Task<ILookup<string, RolloutWaveRow>> WavesAsync(DbSession session, IEnumerable<string> ids) =>
        (await session.QueryAsync<RolloutWaveRow>("SELECT * FROM rollout_waves WHERE rollout_id {IN ids} ORDER BY rollout_id, position", new { ids = JsonList.Of(ids) })).ToLookup(w => w.RolloutId, StringComparer.Ordinal);

    private static async Task<RolloutRow> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<RolloutRow>($"{Select} WHERE r.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private static string Condition(string id) => $"{ApprovalTopics.RolloutPaused}:{id}";

    private Task NoteAsync(DbTx tx, RolloutRow row, string type, Actor actor, Dictionary<string, object?>? args = null)
    {
        events.PublishAfter(tx, ApprovalTopics.Approvals, new { rollout = row.Id });
        return NoteAsync(tx, row.Id, type, row.Wave, actor, args ?? [], clock.Now);
    }

    private static Task NoteAsync(DbTx tx, string id, string type, string? wave, Actor actor, Dictionary<string, object?> args, DateTimeOffset now) => tx.ExecuteAsync(
        "INSERT INTO rollout_events (id, rollout_id, at, type, wave, actor, args) VALUES (@entry, @id, @now, @type, @wave, @by, @args)", new { entry = Ids.New(now), id, now, type, wave, by = actor.ToRef().ToColumn(), args = VorratJson.Write(args) });

    private Task RecordAsync(DbTx tx, RolloutRow row, string action, Actor actor)
    {
        var changes = new AuditChanges().Add("wave", null, row.Wave);
        return audit.AppendAsync(tx, actor, new AuditEntry("approvals", action) { Target = new AuditTarget("rollout", row.Id, row.Name), Changes = changes.Items });
    }

    private static RolloutListItem Item(RolloutRow r, IEnumerable<RolloutWaveRow> waves) => new()
    {
        Id = r.Id, Name = r.Name, State = r.StateValue, PausedReason = r.Pause, Wave = r.WaveValue, Waves = [.. waves.Select(Item)], Updates = r.Updates, RuleId = r.RuleId, CreatedAt = r.CreatedAt,
        CreatedBy = PrincipalRef.FromColumn(r.CreatedBy), FinishedAt = r.FinishedAt, Version = r.Version,
    };

    private static RolloutWaveItem Item(RolloutWaveRow w) => new() { Wave = w.WaveValue, Automatic = w.Automatic, WaitHours = w.WaitHours, StartedAt = w.StartedAt, FinishedAt = w.FinishedAt };

    private sealed record Progress(IReadOnlyList<ComputerGroup> Groups, IReadOnlyDictionary<Wave, WaveStanding> Standings, DateTimeOffset? WaitFrom);

    private sealed class CountRow
    {
        public string Id { get; set; } = "";
        public string Wave { get; set; } = "";
        public int Number { get; set; }
    }

    private sealed class InRolloutRow
    {
        public string UpdateId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class JoinedRow
    {
        public string GroupId { get; set; } = "";
        public string Wave { get; set; } = "";
        public string UpdateId { get; set; } = "";
    }

    private sealed class EventRow
    {
        public DateTimeOffset At { get; set; }
        public string Type { get; set; } = "";
        public string? Wave { get; set; }
        public string? Actor { get; set; }
        public string Args { get; set; } = "";
    }
}
