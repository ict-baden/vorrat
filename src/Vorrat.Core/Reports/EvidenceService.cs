// SPDX-License-Identifier: MIT
using Vorrat.Core.Approvals;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Reports;

/// <summary>Entscheidung im Nachweis.</summary>
/// <param name="At">Zeitpunkt.</param>
/// <param name="Action"><c>install</c>, <c>detectOnly</c>, <c>declined</c> (für alle Gruppen) oder <c>withdrawn</c>. Texte: <c>reports.action.&lt;Wert&gt;</c>.</param>
/// <param name="Update">Update.</param>
/// <param name="Actor">Wer; der Server selbst bei späteren Wellen und Regeln.</param>
/// <param name="Deadline">Frist.</param>
/// <param name="Rollout">Verteilung, aus der sie stammt.</param>
/// <param name="Comment">Bemerkung.</param>
public sealed record EvidenceDecision(DateTimeOffset At, string Action, UpdateRef Update, PrincipalRef? Actor, DateTimeOffset? Deadline, NamedRef? Rollout, string? Comment);

/// <summary>Freigegebenes Update im Nachweis.</summary>
/// <param name="Status">Stand auf den Rechnern der Gruppe.</param>
/// <param name="ApprovedBy">Freigegeben von.</param>
/// <param name="Deadline">Frist.</param>
/// <param name="Comment">Bemerkung zur Freigabe.</param>
/// <param name="InstalledInPeriod">Rechner, die es im Zeitraum als installiert gemeldet haben.</param>
public sealed record EvidenceUpdate(UpdateStatus Status, PrincipalRef? ApprovedBy, DateTimeOffset? Deadline, string? Comment, int InstalledInPeriod);

/// <summary>Rechner im Nachweis.</summary>
/// <param name="Id">Rechner.</param>
/// <param name="Name">Name.</param>
/// <param name="Os">Bezeichnung von Windows.</param>
/// <param name="WindowsVersion">Genauer Stand.</param>
/// <param name="Standing">Stand.</param>
/// <param name="InstalledInPeriod">Im Zeitraum als installiert gemeldete freigegebene Updates.</param>
/// <param name="LastSeenAt">Letzte Verbindung.</param>
/// <param name="LastReportAt">Letzte vollständige Meldung.</param>
public sealed record EvidenceComputer(string Id, string Name, string? Os, string? WindowsVersion, Standing Standing, int InstalledInPeriod, DateTimeOffset LastSeenAt, DateTimeOffset? LastReportAt);

/// <summary>Offener Punkt.</summary>
/// <param name="Computer">Rechner.</param>
/// <param name="Update">Update; <c>null</c>: Der Rechner meldet sich nicht, über ihn lässt sich nichts sagen.</param>
/// <param name="State">Zustand.</param>
/// <param name="Since">Seit wann; bei einem verstummten Rechner die letzte Verbindung.</param>
/// <param name="Error">Fehler mit Erklärung.</param>
/// <param name="Reason">Eingetragener Grund, für dieses Update oder sonst für den ganzen Rechner.</param>
public sealed record EvidenceOpen(NamedRef Computer, UpdateRef? Update, UpdateState State, DateTimeOffset? Since, ComputerErrorInfo? Error, OpenReason? Reason);

/// <summary>Nachweis für eine Gruppe und einen Zeitraum, zum Drucken und Abzeichnen.</summary>
public sealed record Evidence
{
    /// <summary>Ergebnisse gelten zu diesem Zeitpunkt, auch wenn der Zeitraum früher endet: Windows meldet immer nur den jetzigen Zustand.</summary>
    public required DateTimeOffset GeneratedAt { get; init; }

    /// <summary>Erstellt von.</summary>
    public required string GeneratedBy { get; init; }

    /// <summary>Name der Installation.</summary>
    public required string Server { get; init; }

    /// <summary>Zeitzone der Tage.</summary>
    public required string TimeZone { get; init; }

    /// <summary>Gruppe.</summary>
    public required ComputerGroupRef Group { get; init; }

    /// <summary>Beschreibung der Gruppe.</summary>
    public string? Description { get; init; }

    /// <summary>Erster Tag.</summary>
    public required DateOnly From { get; init; }

    /// <summary>Letzter Tag, einschließlich.</summary>
    public required DateOnly To { get; init; }

    /// <summary>Rechner je Stand.</summary>
    public required StandingCounts Counts { get; init; }

    /// <summary>Tagesstände im Zeitraum, der älteste zuerst.</summary>
    public required IReadOnlyList<ReportDay> Days { get; init; }

    /// <summary>Entscheidungen im Zeitraum, die älteste zuerst.</summary>
    public required IReadOnlyList<EvidenceDecision> Decisions { get; init; }

    /// <summary>Updates, die bis zum Ende des Zeitraums freigegeben wurden und es noch sind.</summary>
    public required IReadOnlyList<EvidenceUpdate> Updates { get; init; }

    /// <summary>Rechner der Gruppe.</summary>
    public required IReadOnlyList<EvidenceComputer> Computers { get; init; }

    /// <summary>Offene Punkte, höchstens <see cref="EvidenceService.MaxOpen"/>.</summary>
    public required IReadOnlyList<EvidenceOpen> Open { get; init; }

    /// <summary>Zahl aller offenen Punkte; ist sie größer als die Liste, steht der Rest nur in der Datei.</summary>
    public required int OpenTotal { get; init; }

    /// <summary>Felder für Unterschriften. Texte: <c>reports.signature.&lt;Wert&gt;</c>.</summary>
    public IReadOnlyList<string> Signatures { get; init; } = ["created", "checked"];
}

/// <summary>Zeile der Datei zum Nachweis: ein Rechner und ein Update, das ihn betrifft.</summary>
/// <param name="Computer">Rechner.</param>
/// <param name="Update">Update mit Freigabe; <c>null</c>, wenn der Rechner nichts zu berichten hat.</param>
/// <param name="State">Zustand.</param>
/// <param name="Since">Seit wann.</param>
/// <param name="Error">Fehler.</param>
/// <param name="Reason">Grund.</param>
public sealed record EvidenceRow(EvidenceComputer Computer, EvidenceUpdate? Update, UpdateState State, DateTimeOffset? Since, ComputerErrorInfo? Error, OpenReason? Reason);

/// <summary>Stellt Nachweise zusammen: wer wann was freigegeben hat, was daraus wurde und was offen ist.</summary>
internal sealed class EvidenceService(Db db, IApprovals approvals, IComputers computers, ICatalog catalog, IAuditLog audit, ISettings settings, Clock clock)
{
    /// <summary>So viele offene Punkte passen auf eine Druckansicht.</summary>
    internal const int MaxOpen = 2000;

    /// <summary>Längster Zeitraum in Tagen.</summary>
    internal const int MaxDays = 366;

    private const string InstalledInPeriod = "s.state = 'installed' AND s.at >= @start AND s.at < @end";

    /// <summary>Der Nachweis als Ganzes.</summary>
    public async Task<Evidence> GetAsync(IAccess access, string groupId, DateOnly from, DateOnly to, string language, CancellationToken ct = default)
    {
        var scope = await ScopeAsync(access, groupId, from, to, language, ct);
        var open = new List<EvidenceOpen>();
        var total = 0;
        await RowsAsync(scope, language, row =>
        {
            if (row.State is UpdateState.Installed or UpdateState.NotApplicable) return Task.CompletedTask;
            if (++total <= MaxOpen) open.Add(new EvidenceOpen(new NamedRef(row.Computer.Id, row.Computer.Name), row.Update is { } u ? new UpdateRef(u.Status.Id, u.Status.Title, u.Status.Kb, false) : null, row.State, row.Since, row.Error, row.Reason));
            return Task.CompletedTask;
        }, ct);
        var general = await settings.GetAsync<GeneralSettings>(ct);
        return new Evidence
        {
            GeneratedAt = clock.Now, GeneratedBy = access.Actor.DisplayName, Server = general.InstanceName, TimeZone = general.TimeZone, Group = ReportService.Ref(scope.Group), Description = scope.Description, From = from, To = to,
            Counts = StandingCounts.Of(new GroupStanding(groupId, Count(Standing.Current), Count(Standing.Behind), Count(Standing.Failed), Count(Standing.Silent)) { Approved = scope.Approved, Undecided = scope.Undecided }),
            Days = await db.ReadAsync(r => ReportService.DaysAsync(r, [scope.Group], from, to, groupId), ct), Decisions = await DecisionsAsync(scope, language, ct), Updates = scope.Updates, Computers = scope.Computers, Open = open, OpenTotal = total,
        };

        int Count(Standing standing) => scope.Computers.Count(c => c.Standing == standing);
    }

    /// <summary>Schreibt je Rechner und passendem Update eine Zeile, nach Rechnern sortiert, und vermerkt die Ausgabe im Systemverlauf.</summary>
    public async Task ExportAsync(IAccess access, string groupId, DateOnly from, DateOnly to, string language, string format, Func<ComputerGroupRef, EvidenceRow, Task> write, CancellationToken ct = default)
    {
        var scope = await ScopeAsync(access, groupId, from, to, language, ct);
        var count = 0;
        await RowsAsync(scope, language, async row =>
        {
            count++;
            await write(ReportService.Ref(scope.Group), row);
        }, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("reports", "report.exported") { Target = new AuditTarget("computerGroup", groupId, scope.Group.Name), Details = new { format, count, from, to } }, ct);
    }

    private async Task<Scope> ScopeAsync(IAccess access, string groupId, DateOnly from, DateOnly to, string language, CancellationToken ct)
    {
        access.Require(Permissions.ReportsView);
        if (to < from) throw new Validation().Add("to", "reports.endBeforeStart").ToException();
        if (to.DayNumber - from.DayNumber >= MaxDays) throw new Validation().Add("to", "reports.tooLong", ("max", MaxDays)).ToException();
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).Zone();
        var (start, end) = (ReportDays.Start(from, zone), ReportDays.Start(to.AddDays(1), zone));
        return await db.SnapshotAsync(async r =>
        {
            var group = (await computers.GroupsAsync(r)).FirstOrDefault(g => g.Id == groupId) ?? throw CommonErrors.NotFound.Error();
            var approved = await approvals.ApprovedAsync(r, groupId);
            var inPeriod = approved.Where(a => a.Value < end).Select(a => a.Key).ToList();
            var args = new { groupId, start, end, ids = UpdateIds.List(inPeriod) };
            var given = (await r.QueryAsync<ApprovalRow>("SELECT * FROM approvals WHERE group_id = @groupId AND action = 'install' AND update_id {IN ids}", args)).ToDictionary(a => Guid.Parse(a.UpdateId));
            var counts = (await computers.CountsAsync(r, inPeriod)).Where(c => c.GroupId == groupId).ToDictionary(c => c.UpdateId, c => c.Counts);
            // „Im Zeitraum installiert“ heißt: gemeldet, nachdem es freigegeben war. Was ein neuer Rechner schon mitbrachte, zählt nicht.
            var byUpdate = await CountAsync("s.update_id");
            var byComputer = await CountAsync("s.computer_id");
            var titles = await catalog.SummariesAsync(inPeriod, language, ct);
            var perComputer = await computers.ComputerCountsAsync(r, approved, groupId);
            var limits = await StandingLimits.LoadAsync(r, settings, clock);
            var systems = (await r.QueryAsync<SystemRow>("SELECT id, os_name, windows_version FROM computers WHERE group_id = @groupId", args)).ToDictionary(c => c.Id, StringComparer.Ordinal);
            return new Scope(group, await r.ScalarAsync<string>("SELECT description FROM computer_groups WHERE id = @groupId", args), start, end,
                [
                    .. inPeriod.Select(id => (Row: given[id], Status: UpdateStatus.Of(id, titles.GetValueOrDefault(id), 1, approved[id], counts.GetValueOrDefault(id) ?? new UpdateStateCounts(0, 0, 0, 0, 0, 0, 0))))
                        .OrderBy(u => u.Status.ApprovedAt).ThenBy(u => u.Status.Title, StringComparer.Ordinal)
                        .Select(u => new EvidenceUpdate(u.Status, PrincipalRef.FromColumn(u.Row.CreatedBy), u.Row.Deadline, u.Row.Reason, byUpdate.GetValueOrDefault(u.Row.UpdateId))),
                ],
                [
                    .. (await computers.ListAsync(r, groupId)).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => new EvidenceComputer(
                        c.Id, c.Name, systems.GetValueOrDefault(c.Id)?.OsName, systems.GetValueOrDefault(c.Id)?.WindowsVersion, Standings.Of(c, perComputer.GetValueOrDefault(c.Id), limits), byComputer.GetValueOrDefault(c.Id), c.LastSeenAt, c.LastReportAt)),
                ],
                await ReportService.ReasonsAsync(r, groupId), limits, approved.Count, await Standings.UndecidedAsync(r, approvals, computers, await computers.NeededAsync(r), groupId));

            async Task<Dictionary<string, int>> CountAsync(string by) => (await r.QueryAsync<CountRow>(
                $"""
                SELECT {by} AS name, COUNT(*) AS number FROM computer_updates s JOIN computers c ON c.id = s.computer_id JOIN approvals a ON a.update_id = s.update_id AND a.group_id = c.group_id
                WHERE c.group_id = @groupId AND a.action = 'install' AND s.at >= a.created_at AND {InstalledInPeriod} AND s.update_id {"{IN ids}"} GROUP BY {by}
                """, args)).ToDictionary(c => c.Name, c => c.Number, StringComparer.Ordinal);
        }, ct);
    }

    /// <summary>
    /// Reicht je Rechner die freigegebenen Updates mit ihrem Zustand weiter. Ein verstummter Rechner bekommt eine einzige Zeile ohne Update, einer ohne passende Updates ebenso:
    /// Er soll im Nachweis nicht fehlen.
    /// </summary>
    private Task RowsAsync(Scope scope, string language, Func<EvidenceRow, Task> write, CancellationToken ct) => db.SnapshotAsync(async r =>
    {
        var updates = scope.Updates.ToDictionary(u => u.Status.Id);
        var states = new Dictionary<string, (List<ComputerUpdateState> Told, HashSet<Guid> Open)>(StringComparer.Ordinal);
        await foreach (var state in computers.StatesAsync(r, [.. updates.Keys], scope.Group.Id).WithCancellation(ct))
        {
            // Was übrig bleibt, hat der Rechner nicht geprüft.
            if (!states.TryGetValue(state.ComputerId, out var own)) states[state.ComputerId] = own = ([], [.. updates.Keys]);
            if (state.State == UpdateState.Unknown) continue;
            own.Open.Remove(state.UpdateId);
            if (state.State != UpdateState.NotApplicable) own.Told.Add(state);
        }
        foreach (var computer in scope.Computers)
        {
            var whole = scope.Reasons.GetValueOrDefault((computer.Id, null));
            if (computer.Standing == Standing.Silent)
            {
                await write(new EvidenceRow(computer, null, UpdateState.Unknown, computer.LastSeenAt, null, whole));
                continue;
            }
            var (told, unknown) = states.TryGetValue(computer.Id, out var known) ? known : ([], [.. updates.Keys]);
            // Erst nach der letzten Meldung Freigegebenes ist noch kein offener Punkt, siehe Standing.Current.
            List<Guid> open = [.. unknown.Where(id => !(scope.Limits.IsFresh(computer.LastReportAt) && updates[id].Status.ApprovedAt > computer.LastReportAt))];
            if (told.Count == 0 && open.Count == 0) await write(new EvidenceRow(computer, null, UpdateState.NotApplicable, computer.LastReportAt, null, null));
            var rows = told.Concat(open.Select(id => new ComputerUpdateState(computer.Id, scope.Group.Id, id, UpdateState.Unknown, null, default))).Select(s => (Update: updates[s.UpdateId], State: s));
            foreach (var (update, state) in rows.OrderBy(s => s.Update.Status.ApprovedAt).ThenBy(s => s.Update.Status.Title, StringComparer.Ordinal).ThenBy(s => s.Update.Status.Id))
            {
                var isOpen = state.State != UpdateState.Installed;
                await write(new EvidenceRow(computer, update, state.State, state.State == UpdateState.Unknown ? null : state.At, state.State == UpdateState.Failed ? ComputerErrorInfo.Of(state.HResult, language) : null,
                    isOpen ? scope.Reasons.GetValueOrDefault((computer.Id, update.Status.Id)) ?? whole : null));
            }
        }
        return true;
    }, ct);

    private async Task<IReadOnlyList<EvidenceDecision>> DecisionsAsync(Scope scope, string language, CancellationToken ct)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<HistoryRow>(
            """
            SELECT h.*, r.name AS rollout_name FROM approval_history h LEFT JOIN rollouts r ON r.id = h.rollout_id
            WHERE (h.group_id = @Id OR h.group_id IS NULL) AND h.at >= @Start AND h.at < @End ORDER BY h.at, h.id
            """, new { scope.Group.Id, scope.Start, scope.End }), ct);
        var titles = await catalog.SummariesAsync([.. rows.Select(h => Guid.Parse(h.UpdateId)).Distinct()], language, ct);
        return [.. rows.Select(h =>
        {
            var id = Guid.Parse(h.UpdateId);
            var update = titles.GetValueOrDefault(id);
            return new EvidenceDecision(h.At, h.Action, new UpdateRef(id, update?.Title, update?.Kb, update?.Expired ?? false), PrincipalRef.FromColumn(h.Actor), h.Deadline, h.RolloutId is null ? null : new NamedRef(h.RolloutId, h.RolloutName ?? ""), h.Comment);
        })];
    }

    private sealed record Scope(ComputerGroup Group, string? Description, DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<EvidenceUpdate> Updates, IReadOnlyList<EvidenceComputer> Computers,
        IReadOnlyDictionary<(string ComputerId, Guid? UpdateId), OpenReason> Reasons, StandingLimits Limits, int Approved, int Undecided);

    private sealed class CountRow
    {
        public string Name { get; set; } = "";
        public int Number { get; set; }
    }

    private sealed class SystemRow
    {
        public string Id { get; set; } = "";
        public string? OsName { get; set; }
        public string? WindowsVersion { get; set; }
    }

    private sealed class HistoryRow
    {
        public DateTimeOffset At { get; set; }
        public string UpdateId { get; set; } = "";
        public string Action { get; set; } = "";
        public DateTimeOffset? Deadline { get; set; }
        public string? RolloutId { get; set; }
        public string? RolloutName { get; set; }
        public string? Comment { get; set; }
        public string? Actor { get; set; }
    }
}
