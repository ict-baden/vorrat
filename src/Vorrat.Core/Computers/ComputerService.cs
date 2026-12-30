// SPDX-License-Identifier: MIT
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Reports;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Computers;

/// <summary>Gruppe eines Rechners in Antworten.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="NameKey">Textschlüssel statt des Namens, siehe <see cref="ComputerGroup.NameKey"/>.</param>
public sealed record ComputerGroupRef(string Id, string Name, string? NameKey);

/// <summary>Updates eines Rechners je Zustand. Was nicht zu ihm passt, zählt nicht mit.</summary>
/// <param name="Needed">Benötigt.</param>
/// <param name="Downloaded">Heruntergeladen.</param>
/// <param name="InstalledPendingRestart">Installiert, wartet auf den Neustart.</param>
/// <param name="Installed">Installiert.</param>
/// <param name="Failed">Gescheitert.</param>
public sealed record ComputerUpdateCounts(int Needed, int Downloaded, int InstalledPendingRestart, int Installed, int Failed);

/// <summary>Ein zweiter Rechner mit derselben Kennung.</summary>
/// <param name="OtherName">Name, unter dem sich der andere zuletzt meldete.</param>
/// <param name="At">Letzter Wechsel.</param>
/// <param name="AdviceKey">Textschlüssel: was zu tun ist.</param>
public sealed record ComputerDuplicate(string OtherName, DateTimeOffset At, string AdviceKey = "computers.duplicate.advice");

/// <summary>Fehler von Windows mit Erklärung.</summary>
/// <param name="Code">Nummer, wie Windows sie zeigt, z. B. <c>0x80070070</c>.</param>
/// <param name="Text">Was los ist und was hilft, in der Sprache des Lesers.</param>
public sealed record ComputerErrorInfo(string Code, string Text)
{
    /// <summary>Beschreibt eine Fehlernummer; <c>null</c> ohne Fehler.</summary>
    internal static ComputerErrorInfo? Of(int? hresult, string language) => hresult is { } number && WindowsErrors.Describe(number) is { } error ? new ComputerErrorInfo(error.Hex, WindowsErrorTexts.Text(error, language)) : null;
}

/// <summary>Rechner in der Liste.</summary>
public record ComputerListItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Rechnername.</summary>
    public required string Name { get; init; }

    /// <summary>Gruppe.</summary>
    public required ComputerGroupRef Group { get; init; }

    /// <summary>Netzwerkadresse bei der letzten Meldung.</summary>
    public string? Address { get; init; }

    /// <summary>Bezeichnung von Windows.</summary>
    public string? Os { get; init; }

    /// <summary>Buildnummer.</summary>
    public int? OsBuild { get; init; }

    /// <summary>Genauer Stand, z. B. <c>10.0.26300.1234</c>.</summary>
    public string? WindowsVersion { get; init; }

    /// <summary>Letzte Verbindung.</summary>
    public required DateTimeOffset LastSeenAt { get; init; }

    /// <summary>Letzte vollständige Meldung aller Zustände; <c>null</c>, solange es keine gab.</summary>
    public DateTimeOffset? LastReportAt { get; init; }

    /// <summary>Hat sich länger nicht gemeldet, als die Einstellung erlaubt.</summary>
    public required bool Silent { get; init; }

    /// <summary>Wie aktuell er ist, nach dem Maßstab aller Berichte: Nur freigegebene Updates zählen.</summary>
    public Standing? Standing { get; init; }

    /// <summary>Mehrere Rechner benutzen diese Kennung.</summary>
    public ComputerDuplicate? Duplicate { get; init; }

    /// <summary>Notiz.</summary>
    public string? Note { get; init; }

    /// <summary>Updates je Zustand.</summary>
    public ComputerUpdateCounts Updates { get; init; } = new(0, 0, 0, 0, 0);

    /// <summary>Fassung für Änderungen.</summary>
    public required int Version { get; init; }
}

/// <summary>Einzelansicht eines Rechners.</summary>
public sealed record ComputerDetail : ComputerListItem
{
    /// <summary>Ergänzt einen Eintrag der Liste.</summary>
    [SetsRequiredMembers]
    public ComputerDetail(ComputerListItem item) : base(item) => ClientId = "";

    /// <summary>Kennung des Update-Dienstes auf dem Rechner.</summary>
    public required string ClientId { get; init; }

    /// <summary>Wer die Gruppe bestimmt hat.</summary>
    public required GroupAssignment AssignedBy { get; init; }

    /// <summary>Zielgruppe, die der Rechner laut seiner Richtlinie nennt.</summary>
    public string? RequestedGroup { get; init; }

    /// <summary>Sprache von Windows.</summary>
    public string? Language { get; init; }

    /// <summary>Prozessor.</summary>
    public string? Architecture { get; init; }

    /// <summary>Hersteller.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Modell.</summary>
    public string? Model { get; init; }

    /// <summary>BIOS-Fassung.</summary>
    public string? BiosVersion { get; init; }

    /// <summary>Fassung des Update-Dienstes.</summary>
    public string? ClientVersion { get; init; }

    /// <summary>Erste Meldung.</summary>
    public required DateTimeOffset FirstSeenAt { get; init; }

    /// <summary>Letzte Suche nach Updates.</summary>
    public DateTimeOffset? LastSyncAt { get; init; }

    /// <summary>Letzter gemeldeter Neustart nach einer Installation.</summary>
    public DateTimeOffset? RestartedAt { get; init; }

    /// <summary>Warum die letzte Suche scheiterte; <c>null</c>, wenn sie gelang.</summary>
    public ComputerErrorInfo? SearchError { get; init; }

    /// <summary>Wann sie scheiterte.</summary>
    public DateTimeOffset? SearchErrorAt { get; init; }
}

/// <summary>Zustand eines Updates in der Einzelansicht eines Rechners.</summary>
/// <param name="Id">Update.</param>
/// <param name="Title">Titel; <c>null</c>, wenn es nicht mehr im Katalog ist.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="Severity">Schweregrad.</param>
/// <param name="State">Zustand.</param>
/// <param name="At">Seit wann.</param>
/// <param name="Error">Fehler bei <see cref="UpdateState.Failed"/>.</param>
public sealed record ComputerUpdateItem(Guid Id, string? Title, string? Kb, string? Severity, UpdateState State, DateTimeOffset At, ComputerErrorInfo? Error);

/// <summary>Eintrag im Verlauf eines Rechners. Text: <c>computers.event.&lt;Type&gt;</c>.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="At">Zeitpunkt nach der Uhr des Servers.</param>
/// <param name="Type">Art, z. B. <c>installFailed</c>.</param>
/// <param name="Update">Update, wenn es zu einem gehört.</param>
/// <param name="Error">Fehler.</param>
public sealed record ComputerEventItem(string Id, DateTimeOffset At, string Type, UpdateRef? Update, ComputerErrorInfo? Error);

/// <summary>Änderung an einem Rechner; es gelten nur angegebene Felder.</summary>
public sealed record ComputerInput
{
    /// <summary>Fassung (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Notiz.</summary>
    public Optional<string?> Note { get; init; }

    /// <summary>Gruppe. Von da an ändert die Richtlinie des Rechners sie nicht mehr.</summary>
    public Optional<string> GroupId { get; init; }
}

/// <summary>Welche Ereignisse von Windows in den Verlauf eines Rechners kommen. Beginn, Fortschritt und Messwerte gehören nicht dazu.</summary>
internal static class ComputerEvents
{
    private static readonly FrozenDictionary<int, string> Types = new (string Type, int[] Ids)[]
    {
        ("searchFailed", [WindowsEvents.DetectionFailed, 157, 158]), ("downloaded", [162, 164]), ("downloadFailed", [161]), ("installed", [183, 190, 197]), ("installedPendingRestart", [184, 191, 199]),
        ("installFailed", [182, 187, 192, 195, 198, 200, 203, 204, 522, 525]), ("installCanceled", [186]), ("removed", [222, 224]), ("removeFailed", [221, 225]), ("reverted", [542, 544]), ("revertFailed", [541, 545]),
        ("hidden", [185]), ("unhidden", [196]), ("restarted", [WindowsEvents.RebootCompleted]),
    }.SelectMany(t => t.Ids, (t, id) => KeyValuePair.Create(id, t.Type)).ToFrozenDictionary();

    /// <summary>Art eines Ereignisses; <c>null</c>, wenn es nicht in den Verlauf gehört.</summary>
    public static string? TypeOf(int eventId) => Types.GetValueOrDefault(eventId);

    /// <summary>Alle Arten.</summary>
    public static IEnumerable<string> All => Types.Values.Distinct();
}

/// <summary>Rechner für die Oberfläche und die API.</summary>
internal sealed class ComputerService(Db db, ISettings settings, IStandings standings, IAuditLog audit, ComputerNotifier notifier, Clock clock)
{
    private const string From = "computers c JOIN computer_groups g ON g.id = c.group_id";
    private const string Columns = "c.*, g.name AS group_name, g.text_key AS group_text_key";

    private static readonly ListDefinition Computers = new ListDefinition(Columns, From, "c.id")
        .Token("id", "c.id", sortable: false).Text("name", "c.name", "c.name_key").Token("group", "c.group_id", sortable: false).Number("groupPosition", "g.position").Text("address", "c.address").Text("os", "c.os_name")
        .Number("osBuild", "c.os_build", nullable: true).Token("windowsVersion", "c.windows_version").Token("language", "c.language").Text("requestedGroup", "c.requested_group").Text("model", "c.model")
        .Time("firstSeenAt", "c.first_seen_at").Time("lastSeenAt", "c.last_seen_at").Time("lastReportAt", "c.last_report_at", nullable: true)
        .Flag("silent", "CASE WHEN c.last_seen_at < @silentBefore THEN 1 ELSE 0 END").Flag("duplicate", "CASE WHEN c.duplicate_at IS NULL THEN 0 ELSE 1 END").Flag("searchFailed", "CASE WHEN c.last_error_at IS NULL THEN 0 ELSE 1 END")
        .Related("state", "EXISTS (SELECT 1 FROM computer_updates s WHERE s.computer_id = c.id AND s.state {0})")
        .Related("needs", "EXISTS (SELECT 1 FROM computer_updates s WHERE s.computer_id = c.id AND s.state IN ('needed', 'downloaded') AND s.update_id {0})")
        .Related("restartFor", "EXISTS (SELECT 1 FROM computer_updates s WHERE s.computer_id = c.id AND s.state = 'installedPendingRestart' AND s.update_id {0})")
        .Related("installed", "EXISTS (SELECT 1 FROM computer_updates s WHERE s.computer_id = c.id AND s.state = 'installed' AND s.update_id {0})")
        .Related("failed", "EXISTS (SELECT 1 FROM computer_updates s WHERE s.computer_id = c.id AND s.state = 'failed' AND s.update_id {0})")
        .Search("c.name", "COALESCE(c.address, '')", "COALESCE(c.note, '')", "COALESCE(c.manufacturer, '')", "COALESCE(c.model, '')").DefaultSort("name");

    private static readonly ListDefinition Updates = new ListDefinition(
            "s.update_id, s.state, s.error, s.at, COALESCE(t.title, u.title) AS title, u.kb, u.severity",
            "computer_updates s LEFT JOIN catalog_updates u ON u.update_id = s.update_id AND u.is_latest = 1 LEFT JOIN catalog_texts t ON t.revision_id = u.revision_id AND t.language = @language", "s.update_id")
        .Token("id", "s.update_id", sortable: false).Text("title", "COALESCE(t.title, u.title)").Token("kb", "u.kb").Token("state", "s.state").Token("severity", "u.severity", sortable: false).Time("at", "s.at")
        .Search("COALESCE(t.title, u.title, '')", "'kb' || COALESCE(u.kb, '')").DefaultSort("-at");

    private static readonly ListDefinition Events = new ListDefinition(
            "e.id, e.at, e.event_id, e.update_id, e.error, COALESCE(t.title, u.title) AS title, u.kb, COALESCE(u.is_expired, 0) AS is_expired",
            "computer_events e LEFT JOIN catalog_updates u ON u.update_id = e.update_id AND u.is_latest = 1 LEFT JOIN catalog_texts t ON t.revision_id = u.revision_id AND t.language = @language", "e.id")
        .Time("at", "e.at").Token("update", "e.update_id", sortable: false).DefaultSort("-at").CountUpTo(1000);

    /// <summary>Liste der Rechner; <paramref name="only"/> lässt nur Rechner mit einem dieser Stände übrig, leer alle.</summary>
    public async Task<Page<ComputerListItem>> ListAsync(IAccess access, ListQuery query, IReadOnlyCollection<Standing>? only = null, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        var silentBefore = await SilentBeforeAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var stand = await standings.ComputersAsync(r);
            var (where, ids) = only is { Count: > 0 } ? ("c.id {IN ids}", JsonList.Of(stand.Where(s => only.Contains(s.Value)).Select(s => s.Key))) : ("1 = 1", JsonList.Of([]));
            var page = await Computers.PageAsync<Row>(r, query, where, new { silentBefore, ids });
            var counts = await CountsAsync(r, page.Items.Select(c => c.Id));
            return page.Select(c => Item(c, silentBefore, counts[c.Id]) with { Standing = stand.TryGetValue(c.Id, out var own) ? own : null });
        }, ct);
    }

    public async Task<ComputerDetail> GetAsync(IAccess access, string id, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        var silentBefore = await SilentBeforeAsync(ct);
        return await db.ReadAsync(r => DetailAsync(r, id, silentBefore, language), ct);
    }

    /// <summary>Was der Rechner gemeldet hat, ohne das, was nicht zu ihm passt.</summary>
    public async Task<Page<ComputerUpdateItem>> UpdatesAsync(IAccess access, string id, ListQuery query, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        return await db.ReadAsync(async r =>
        {
            await LoadAsync(r, id, null);
            var page = await Updates.PageAsync<UpdateRow>(r, query, "s.computer_id = @id AND s.state <> 'unknown'", new { id, language });
            return page.Select(u => new ComputerUpdateItem(Guid.Parse(u.UpdateId), u.Title, u.Kb, u.Severity, EnumText.Parse<UpdateState>(u.State), u.At, ComputerErrorInfo.Of(u.Error, language)));
        }, ct);
    }

    public async Task<Page<ComputerEventItem>> EventsAsync(IAccess access, string id, ListQuery query, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        return await db.ReadAsync(async r =>
        {
            await LoadAsync(r, id, null);
            var page = await Events.PageAsync<EventRow>(r, query, "e.computer_id = @id", new { id, language });
            return page.Select(e => new ComputerEventItem(e.Id, e.At, ComputerEvents.TypeOf(e.EventId) ?? "other", e.UpdateId is null ? null : new UpdateRef(Guid.Parse(e.UpdateId), e.Title, e.Kb, e.IsExpired), ComputerErrorInfo.Of(e.Error, language)));
        }, ct);
    }

    public async Task<ComputerDetail> UpdateAsync(IAccess access, string id, ComputerInput input, int version, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        var validation = new Validation();
        var note = validation.Text("note", input.Note.Value, 2000, multiline: true);
        validation.ThrowIfInvalid();
        var silentBefore = await SilentBeforeAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            if (input.Note.HasValue && note != old.Note)
            {
                await tx.ExecuteAsync("UPDATE computers SET note = @note WHERE id = @id", new { note, id });
                var changes = new AuditChanges().Add("note", old.Note, note);
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("computers", "computer.updated") { Target = new AuditTarget("computer", id, old.Name), Changes = changes.Items });
            }
            if (input.GroupId.HasValue) await AssignAsync(tx, access, [old], await ComputerGroupService.RequireAsync(tx, input.GroupId.Value, "groupId"));
            await tx.ExecuteOneAsync("UPDATE computers SET updated_at = @now, version = version + 1 WHERE id = @id", new { id, now = clock.Now });
            notifier.ComputerAfter(tx, id);
            return await DetailAsync(tx, id, silentBefore, language);
        }, ct);
    }

    /// <summary>Ordnet mehrere Rechner auf einmal zu: alle oder keinen. Liefert die Zahl der verschobenen.</summary>
    public async Task<int> AssignAsync(IAccess access, IReadOnlyList<string> ids, string? groupId, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        return await db.WriteAsync(async tx =>
        {
            var group = await ComputerGroupService.RequireAsync(tx, groupId, "groupId");
            var rows = await tx.QueryAsync<Row>($"SELECT {Columns} FROM {From} WHERE c.id {{IN ids}} ORDER BY c.id", new { ids = JsonList.Of(ids) });
            if (rows.Count != ids.Distinct(StringComparer.Ordinal).Count()) throw CommonErrors.NotFound.Error();
            return await AssignAsync(tx, access, rows, group);
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        return db.WriteAsync(async tx => await RemoveAsync(tx, audit, notifier, access.Actor, await LoadAsync(tx, id, null) is var c ? (c.Id, c.Name) : default), ct);
    }

    /// <summary>Löscht einen Rechner mit Zuständen und Verlauf. Meldet er sich wieder, entsteht er neu.</summary>
    internal static async Task RemoveAsync(DbTx tx, IAuditLog audit, ComputerNotifier notifier, Actor actor, (string Id, string Name) computer)
    {
        await tx.ExecuteOneAsync("DELETE FROM computers WHERE id = @Id", new { computer.Id });
        await audit.AppendAsync(tx, actor, new AuditEntry("computers", "computer.deleted") { Target = new AuditTarget("computer", computer.Id, computer.Name) });
        notifier.ComputerAfter(tx, computer.Id);
    }

    private async Task<int> AssignAsync(DbTx tx, IAccess access, IReadOnlyList<Row> computers, GroupRow group)
    {
        // Auch wer schon in der Gruppe ist, gilt nun als von Hand zugeordnet und bestätigt.
        await tx.ExecuteAsync("UPDATE computers SET grouped_at = CASE WHEN group_id = @group THEN grouped_at ELSE @now END, group_id = @group, assigned_by = 'server', updated_at = @now, version = version + 1 WHERE id {IN ids}", new { group = group.Id, now = clock.Now, ids = JsonList.Of(computers.Select(c => c.Id)) });
        var moved = computers.Where(c => c.GroupId != group.Id).ToList();
        foreach (var computer in moved)
        {
            var changes = new AuditChanges().Add("group", computer.GroupName, group.Name);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("computers", "computer.moved") { Target = new AuditTarget("computer", computer.Id, computer.Name), Changes = changes.Items });
            notifier.ComputerAfter(tx, computer.Id);
        }
        return moved.Count;
    }

    private async Task<long> SilentBeforeAsync(CancellationToken ct) => clock.Now.AddDays(-(await settings.GetAsync<ComputerSettings>(ct)).SilentAfterDays).ToUnixTimeMilliseconds();

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<Row>($"SELECT {Columns} FROM {From} WHERE c.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private async Task<ComputerDetail> DetailAsync(DbSession session, string id, long silentBefore, string language)
    {
        var row = await LoadAsync(session, id, null);
        var stand = await standings.ComputersAsync(session, row.GroupId);
        return new ComputerDetail(Item(row, silentBefore, (await CountsAsync(session, [id]))[id]) with { Standing = stand.TryGetValue(id, out var own) ? own : null })
        {
            ClientId = row.ClientId, AssignedBy = EnumText.Parse<GroupAssignment>(row.AssignedBy), RequestedGroup = row.RequestedGroup, Language = row.Language, Architecture = row.Architecture, Manufacturer = row.Manufacturer,
            Model = row.Model, BiosVersion = row.BiosVersion, ClientVersion = row.ClientVersion, FirstSeenAt = row.FirstSeenAt, LastSyncAt = row.LastSyncAt, RestartedAt = row.RestartedAt,
            SearchError = ComputerErrorInfo.Of(row.LastError, language), SearchErrorAt = row.LastErrorAt,
        };
    }

    private static async Task<ILookup<string, StateCount>> CountsAsync(DbSession session, IEnumerable<string> ids) => (await session.QueryAsync<StateCount>(
        "SELECT computer_id, state, COUNT(*) AS number FROM computer_updates WHERE computer_id {IN ids} GROUP BY computer_id, state", new { ids = JsonList.Of(ids) })).ToLookup(c => c.ComputerId, StringComparer.Ordinal);

    private static ComputerListItem Item(Row row, long silentBefore, IEnumerable<StateCount> counts)
    {
        var states = counts.ToDictionary(c => c.State, c => c.Number, StringComparer.Ordinal);
        int Of(UpdateState state) => states.GetValueOrDefault(EnumText.Of(state));
        return new ComputerListItem
        {
            Id = row.Id, Name = row.Name, Group = new ComputerGroupRef(row.GroupId, row.GroupName, row.GroupTextKey), Address = row.Address, Os = row.OsName, OsBuild = row.OsBuild, WindowsVersion = row.WindowsVersion,
            LastSeenAt = row.LastSeenAt, LastReportAt = row.LastReportAt, Silent = row.LastSeenAt.ToUnixTimeMilliseconds() < silentBefore, Note = row.Note, Version = row.Version,
            Duplicate = row.DuplicateAt is { } at ? new ComputerDuplicate(row.OtherName ?? "", at) : null,
            Updates = new ComputerUpdateCounts(Of(UpdateState.Needed), Of(UpdateState.Downloaded), Of(UpdateState.InstalledPendingRestart), Of(UpdateState.Installed), Of(UpdateState.Failed)),
        };
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string Name { get; set; } = "";
        public string GroupId { get; set; } = "";
        public string GroupName { get; set; } = "";
        public string? GroupTextKey { get; set; }
        public string AssignedBy { get; set; } = "";
        public string? RequestedGroup { get; set; }
        public string? Note { get; set; }
        public string? Address { get; set; }
        public string? OsName { get; set; }
        public int? OsBuild { get; set; }
        public string? WindowsVersion { get; set; }
        public string? Language { get; set; }
        public string? Architecture { get; set; }
        public string? Manufacturer { get; set; }
        public string? Model { get; set; }
        public string? BiosVersion { get; set; }
        public string? ClientVersion { get; set; }
        public string? OtherName { get; set; }
        public DateTimeOffset? DuplicateAt { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset? LastSyncAt { get; set; }
        public DateTimeOffset? LastReportAt { get; set; }
        public int? LastError { get; set; }
        public DateTimeOffset? LastErrorAt { get; set; }
        public DateTimeOffset? RestartedAt { get; set; }
        public int Version { get; set; }
    }

    private sealed class StateCount
    {
        public string ComputerId { get; set; } = "";
        public string State { get; set; } = "";
        public int Number { get; set; }
    }

    private sealed class UpdateRow
    {
        public string UpdateId { get; set; } = "";
        public string State { get; set; } = "";
        public int? Error { get; set; }
        public DateTimeOffset At { get; set; }
        public string? Title { get; set; }
        public string? Kb { get; set; }
        public string? Severity { get; set; }
    }

    private sealed class EventRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public int EventId { get; set; }
        public string? UpdateId { get; set; }
        public int? Error { get; set; }
        public string? Title { get; set; }
        public string? Kb { get; set; }
        public bool IsExpired { get; set; }
    }
}
