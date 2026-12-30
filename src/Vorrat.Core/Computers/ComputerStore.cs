// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Computers;

/// <summary>Rechner aus Sicht des Windows-Zugangs und der anderen Module.</summary>
internal sealed class ComputerStore(
    Db db, ICatalog catalog, ISettings settings, IStamps stamps, IAuditLog audit, IEventLog log, ITexts texts, OfferCache offers, ComputerNotifier notifier, Clock clock) : IComputers
{
    /// <summary>So viele Ereignisse bleiben je Rechner höchstens; Windows meldet wenige am Tag, ein erfundener Rechner beliebig viele.</summary>
    internal const int MaxEvents = 5000;

    /// <summary>Kommt der vorige Name so schnell zurück, ist es kein Umbenennen, sondern ein zweiter Rechner.</summary>
    internal static readonly TimeSpan RenameMemory = TimeSpan.FromDays(30);

    private const int MaxClientId = 100;
    private const string TooManyReported = "computers.tooManyNew", TooManyFromReported = "computers.tooManyNewFrom";

    /// <summary>So lange bleibt ein Rechner mindestens in der Gruppe, die seine Richtlinie nannte. Jeder Wechsel steht für immer im Systemverlauf, und die Angabe ist unbestätigt.</summary>
    internal static readonly TimeSpan PolicyInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan SeenInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OldestEvent = TimeSpan.FromDays(365);

    public async Task<ComputerIdentity?> IdentifyAsync(ComputerHello hello, CancellationToken ct = default)
    {
        var clientId = Clean(hello.ClientId, MaxClientId + 1);
        if (clientId is null || clientId.Length > MaxClientId) return null; // nicht kürzen: Zwei Rechner fielen zusammen
        clientId = clientId.ToLowerInvariant();
        var (name, requested, address) = (CleanName(hello.Name) ?? clientId, Clean(hello.TargetGroup, 500), Clean(hello.Address, 100));
        var from = Networks.CountingKey(address);
        var options = await settings.GetAsync<ComputerSettings>(ct);
        var now = clock.Now;

        // Meist gibt es nichts zu ändern; dann bleibt es beim Lesen.
        var (seen, full) = await db.ReadAsync(async r =>
        {
            var row = await ByClientAsync(r, clientId);
            if (row is null) return (null, await FullAsync(r, options, from, now) is { } limit && await WasReportedAsync(r, limit.Reported, now));
            var target = await TargetAsync(r, options, row, requested, now);
            return (row.NameKey == NameKey.Of(name) && row.RequestedGroup == requested && row.Address == address && target is null && row.LastSeenAt > now - SeenInterval && row.LastSeenAt <= clock.Ahead ? row : null, false);
        }, ct);
        if (full) return null;
        if (seen is not null) return seen.ToIdentity();

        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, "computers.identify"); // reiht hintereinander, sonst entstünde derselbe Rechner zweimal
            var row = await ByClientAsync(tx, clientId);
            if (row is null)
            {
                if (await FullAsync(tx, options, from, now) is not { } limit) return await CreateAsync(tx, options, clientId, name, requested, address, from, now);
                if (await WasReportedAsync(tx, limit.Reported, now)) return null;
                await ServerValues.SetAsync(tx, limit.Reported, now.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture), clock);
                await log.AppendAsync(tx, new OperationalEvent("computers", limit.Type, EventSeverity.Warning) { Args = new Dictionary<string, object?> { ["max"] = limit.Max, ["address"] = from } });
                return null;
            }
            if (row.NameKey != NameKey.Of(name)) await RenameAsync(tx, row, name, now);
            await tx.ExecuteAsync("UPDATE computers SET requested_group = @requested, address = @address, last_seen_at = @now WHERE id = @Id", new { requested, address, now, row.Id });
            if (await TargetAsync(tx, options, row, requested, now) is { } target)
            {
                await tx.ExecuteAsync("UPDATE computers SET group_id = @Id, assigned_by = 'policy', grouped_at = @now, updated_at = @now, version = version + 1 WHERE id = @computer", new { target.Id, now, computer = row.Id });
                var changes = new AuditChanges().Add("group", row.GroupName, target.Name);
                await audit.AppendAsync(tx, Actor.System(), new AuditEntry("computers", "computer.moved") { Target = new AuditTarget("computer", row.Id, name), Changes = changes.Items });
                row.GroupId = target.Id;
            }
            notifier.ComputerAfter(tx, row.Id);
            return row.ToIdentity();
        }, ct);
    }

    public async Task<ComputerIdentity?> FindAsync(string computerId, CancellationToken ct = default) =>
        (await db.ReadAsync(r => r.FirstAsync<Row>("SELECT id, group_id, registered_at FROM computers WHERE id = @computerId", new { computerId }), ct))?.ToIdentity();

    public Task RegisterAsync(string computerId, ComputerInfo info, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync(
            """
            UPDATE computers SET registered_at = @now, os_name = @name, os_version = @version, os_build = @OsBuildNumber, os_product_type = @OldProductType, language = @language, architecture = @architecture,
                manufacturer = @manufacturer, model = @model, bios_version = @bios, client_version = @client, last_seen_at = @now
            WHERE id = @computerId
            """, new
            {
                computerId, now = clock.Now, name = WindowsName(info), version = $"{info.OsMajorVersion}.{info.OsMinorVersion}.{info.OsBuildNumber}", info.OsBuildNumber, info.OldProductType,
                language = Clean(info.OsLocale, 50), architecture = Clean(info.ProcessorArchitecture, 50), manufacturer = Clean(info.Manufacturer, 200), model = Clean(info.Model, 200), bios = Clean(info.BiosVersion, 200),
                client = info.ClientVersion.ToString(),
            });
        notifier.ComputerAfter(tx, computerId);
    }, ct);

    public async Task SeenAsync(string computerId, string? address, WindowsVersions? windows, CancellationToken ct = default)
    {
        var now = clock.Now;
        address = Clean(address, 100);
        // Nach einer neuen Fassung von Windows zählt nicht mehr, was der Rechner bei der Vorstellung nannte, und die Zustände, die er gleich meldet, sind schon nach der neuen zu beurteilen.
        const string Due = "id = @computerId AND (last_sync_at IS NULL OR last_sync_at < @before OR last_sync_at > @ahead OR COALESCE(@osVersion, os_version, '') <> COALESCE(os_version, ''))";
        var args = new { computerId, now, before = now - SeenInterval, ahead = clock.Ahead, address, windowsVersion = (windows?.System ?? windows?.Servicing)?.ToString(), osVersion = windows?.System?.ToString(3), osBuild = windows?.System?.Build };
        if (await db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM computers WHERE {Due}", args), ct) == 0) return;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(
                $"""
                UPDATE computers SET last_sync_at = @now, last_seen_at = @now, address = COALESCE(@address, address), windows_version = COALESCE(@windowsVersion, windows_version),
                    os_version = COALESCE(@osVersion, os_version), os_build = COALESCE(@osBuild, os_build)
                WHERE {Due}
                """, args);
            notifier.ComputerAfter(tx, computerId);
        }, ct);
    }

    public async Task ReportAsync(string computerId, DateTimeOffset clientTime, IReadOnlyList<ReportingEvent> events, IReadOnlyCollection<Guid> offered, CancellationToken ct = default)
    {
        if (events.Count == 0) return;
        var graph = await catalog.GraphAsync(ct);
        var offer = Offer.Of(offered);
        var now = clock.Now;
        await db.WriteAsync(async tx =>
        {
            // Zuerst die eigene Zeile: Zwei Sendungen desselben Rechners laufen damit hintereinander.
            if (await tx.ExecuteAsync("UPDATE computers SET last_seen_at = @now WHERE id = @computerId", new { now, computerId }) == 0) return;
            var known = (await tx.QueryAsync<string>("SELECT id FROM computer_events WHERE computer_id = @computerId AND id {IN ids}", new { computerId, ids = JsonList.Of(events.Select(e => EventId(e))) })).ToHashSet(StringComparer.Ordinal);
            var fresh = events.DistinctBy(e => e.InstanceId).Where(e => !known.Contains(EventId(e))).ToList();
            var report = ComputerReport.From(fresh);
            var build = BuildOf(await tx.ScalarAsync<string>("SELECT os_version FROM computers WHERE id = @computerId", new { computerId }));
            await WriteStatesAsync(tx, computerId, build, report, graph, At);
            // Ohne Auswahl weiß der Windows-Zugang nicht mehr, wonach er gefragt hat, etwa nach einem Neustart; dann gilt die vorige weiter.
            if (report.FullStatusAt is not null && offered.Count > 0) await WriteOfferAsync(tx, computerId, offer, now);
            var searchFailed = report.DetectionFailedAt is { } failed && !(report.DetectionSucceededAt >= failed);
            await tx.ExecuteAsync(
                """
                UPDATE computers SET client_version = COALESCE(@client, client_version), restarted_at = COALESCE(@restarted, restarted_at), last_report_at = CASE WHEN @full = 1 THEN @now ELSE last_report_at END,
                    last_error = CASE WHEN @failed = 1 THEN @error WHEN @succeeded = 1 THEN NULL ELSE last_error END, last_error_at = CASE WHEN @failed = 1 THEN @errorAt WHEN @succeeded = 1 THEN NULL ELSE last_error_at END
                WHERE id = @computerId
                """, new
                {
                    computerId, now, client = Clean(report.ClientVersion, 50), restarted = report.RebootCompletedAt is { } restart ? At(restart).ToUnixTimeMilliseconds() : (long?)null, full = report.FullStatusAt is not null, failed = searchFailed,
                    succeeded = report.DetectionSucceededAt is not null, error = searchFailed ? report.DetectionHResult : null, errorAt = searchFailed ? At(report.DetectionFailedAt!.Value).ToUnixTimeMilliseconds() : (long?)null,
                });
            await WriteEventsAsync(tx, computerId, fresh, now, At);
            notifier.ComputerAfter(tx, computerId);
        }, ct);

        // Die Uhr des Rechners geht vielleicht falsch: Zählt, wie lange vor dem Senden etwas geschah. In Ticks, damit auch erfundene Zeiten nicht überlaufen.
        DateTimeOffset At(DateTimeOffset time) => new(Math.Clamp(time.UtcTicks + (now.UtcTicks - clientTime.UtcTicks), (now - OldestEvent).UtcTicks, now.UtcTicks), TimeSpan.Zero);
    }

    public async Task<IReadOnlyList<ComputerGroup>> GroupsAsync(DbSession session)
    {
        var rows = await session.QueryAsync<GroupRow>(
            """
            SELECT g.id, g.name, g.text_key, g.wave, g.position, COALESCE(n.computers, 0) AS computers
            FROM computer_groups g LEFT JOIN (SELECT group_id, COUNT(*) AS computers FROM computers GROUP BY group_id) n ON n.group_id = g.id ORDER BY g.position, g.name_key, g.id
            """);
        return [.. rows.Select(g => g.ToGroup())];
    }

    public Task<IReadOnlyList<ComputerGroup>> GroupsAsync(CancellationToken ct = default) => db.ReadAsync(GroupsAsync, ct);

    public async Task<IReadOnlyList<UpdateGroupCounts>> CountsAsync(DbSession session, IReadOnlyCollection<Guid> updateIds)
    {
        if (updateIds.Count == 0) return [];
        // Gespeichert ist nur, was ein Rechner ausdrücklich gemeldet hat. „Passt nicht“ sind alle, die das Update geprüft und nichts dazu gemeldet haben.
        var computers = await session.QueryAsync<CountRow>("SELECT group_id, offer_id, COUNT(*) AS number FROM computers GROUP BY group_id, offer_id");
        var stated = await session.QueryAsync<CountRow>(
            """
            SELECT s.update_id, c.group_id, c.offer_id, s.state, COUNT(*) AS number FROM computer_updates s JOIN computers c ON c.id = s.computer_id
            WHERE s.update_id {IN ids} GROUP BY s.update_id, c.group_id, c.offer_id, s.state
            """, new { ids = UpdateIds.List(updateIds) });
        var known = await offers.GetAsync(session, computers.Select(c => c.OfferId).OfType<string>());
        var byUpdate = stated.ToLookup(s => (Guid.Parse(s.UpdateId), s.GroupId));
        var groups = computers.GroupBy(c => c.GroupId).ToList();
        var result = new List<UpdateGroupCounts>(updateIds.Count * groups.Count);
        foreach (var updateId in updateIds.Distinct())
        {
            foreach (var group in groups)
            {
                var rows = byUpdate[(updateId, group.Key)].ToList();
                var checkedWithout = group.Where(c => Checked(c.OfferId, updateId)).Sum(c => c.Number) - rows.Where(s => Checked(s.OfferId, updateId)).Sum(s => s.Number);
                int Of(UpdateState state) => rows.Where(s => s.State == EnumText.Of(state)).Sum(s => s.Number);
                var (needed, downloaded, pending, installed, failed) = (Of(UpdateState.Needed), Of(UpdateState.Downloaded), Of(UpdateState.InstalledPendingRestart), Of(UpdateState.Installed), Of(UpdateState.Failed));
                var notApplicable = Math.Max(0, checkedWithout);
                var unknown = Math.Max(0, group.Sum(c => c.Number) - needed - downloaded - pending - installed - failed - notApplicable); // zwischen den Abfragen kann sich etwas ändern
                result.Add(new UpdateGroupCounts(updateId, group.Key, new UpdateStateCounts(needed, downloaded, pending, installed, failed, notApplicable, unknown)));
            }
        }
        return result;

        bool Checked(string? offerId, Guid updateId) => offerId is not null && known.TryGetValue(offerId, out var offer) && offer.Updates.Contains(updateId);
    }

    public async Task<IReadOnlyDictionary<string, ComputerCounts>> ComputerCountsAsync(DbSession session, IReadOnlyDictionary<Guid, DateTimeOffset> updates, string? groupId = null)
    {
        var of = groupId is null ? "" : " AND c.group_id = @groupId";
        var computers = await session.QueryAsync<Row>($"SELECT c.id, c.offer_id, c.last_report_at FROM computers c WHERE 1 = 1{of}", new { groupId });
        var stated = updates.Count == 0 ? [] : await session.QueryAsync<ComputerCountRow>(
            $"SELECT s.computer_id, s.state, COUNT(*) AS number FROM computer_updates s JOIN computers c ON c.id = s.computer_id WHERE s.update_id {{IN ids}}{of} GROUP BY s.computer_id, s.state", new { groupId, ids = UpdateIds.List(updates.Keys) });
        var known = await offers.GetAsync(session, computers.Select(c => c.OfferId).OfType<string>());
        // Was ein Rechner gar nicht geprüft hat, ist unbekannt statt unpassend. Meist hat eine ganze Gruppe dasselbe geprüft, und zwar alles.
        var open = known.ToDictionary(o => o.Key, o => updates.Keys.Where(id => !o.Value.Updates.Contains(id)).ToList(), StringComparer.Ordinal);
        List<Guid> all = [.. updates.Keys];
        // Zu einzelnen davon kann er trotzdem etwas gesagt haben: Einzelne Ereignisse kommen vor der nächsten vollständigen Meldung.
        var told = new HashSet<(string, Guid)>();
        foreach (var (offerId, ids) in open.Where(u => u.Value.Count > 0))
        {
            foreach (var row in await session.QueryAsync<StateRow>(
                $"SELECT s.computer_id, s.update_id FROM computer_updates s JOIN computers c ON c.id = s.computer_id WHERE c.offer_id = @offerId AND s.update_id {{IN ids}}{of}", new { groupId, offerId, ids = UpdateIds.List(ids) })) told.Add((row.ComputerId, Guid.Parse(row.UpdateId)));
        }
        if (updates.Count > 0 && computers.Any(c => c.OfferId is null))
        {
            foreach (var row in await session.QueryAsync<StateRow>(
                $"SELECT s.computer_id, s.update_id FROM computer_updates s JOIN computers c ON c.id = s.computer_id WHERE c.offer_id IS NULL AND s.update_id {{IN ids}}{of}", new { groupId, ids = UpdateIds.List(updates.Keys) })) told.Add((row.ComputerId, Guid.Parse(row.UpdateId)));
        }
        var states = stated.ToLookup(s => s.ComputerId, StringComparer.Ordinal);
        return computers.ToDictionary(c => c.Id, c =>
        {
            var own = states[c.Id].ToDictionary(s => EnumText.Parse<UpdateState>(s.State), s => s.Number);
            int Of(UpdateState state) => own.GetValueOrDefault(state);
            var unasked = c.OfferId is not null && open.TryGetValue(c.OfferId, out var list) ? list : all;
            var (named, unknown, later) = (0, 0, 0);
            foreach (var id in unasked)
            {
                if (told.Contains((c.Id, id))) named++;
                else
                {
                    unknown++;
                    if (updates[id] > c.LastReportAt) later++;
                }
            }
            var counts = new UpdateStateCounts(Of(UpdateState.Needed), Of(UpdateState.Downloaded), Of(UpdateState.InstalledPendingRestart), Of(UpdateState.Installed), Of(UpdateState.Failed),
                Math.Max(0, updates.Count - unasked.Count - (own.Values.Sum() - named)), Of(UpdateState.Unknown) + unknown); // zwischen den Abfragen kann sich etwas ändern
            return new ComputerCounts(counts, later);
        }, StringComparer.Ordinal);
    }

    public async Task<IReadOnlySet<Guid>> NeededAsync(DbSession session) => (await session.QueryAsync<string>(
        "SELECT DISTINCT update_id FROM computer_updates WHERE state IN ('needed', 'downloaded', 'installedPendingRestart', 'failed')")).Select(Guid.Parse).ToHashSet();

    public async Task<IReadOnlyList<ComputerSummary>> ListAsync(DbSession session, string? groupId = null) =>
    [
        .. (await session.QueryAsync<Row>($"SELECT id, name, group_id, assigned_by, grouped_at, first_seen_at, last_seen_at, last_report_at FROM computers{(groupId is null ? "" : " WHERE group_id = @groupId")} ORDER BY id", new { groupId }))
            .Select(c => new ComputerSummary(c.Id, c.Name, c.GroupId, c.FirstSeenAt, c.LastSeenAt, c.LastReportAt)
            {
                GroupedAt = c.GroupedAt, IsConfirmed = c.AssignedBy == EnumText.Of(GroupAssignment.Server),
            }),
    ];

    public async IAsyncEnumerable<ComputerUpdateState> StatesAsync(DbSession session, IReadOnlyCollection<Guid> updateIds, string? groupId = null)
    {
        if (updateIds.Count == 0) yield break;
        var wanted = updateIds.Distinct().ToList();
        var args = new { groupId, ids = UpdateIds.List(wanted) };
        var computers = await session.QueryAsync<Row>($"SELECT id, group_id, offer_id, last_report_at FROM computers{(groupId is null ? "" : " WHERE group_id = @groupId")} ORDER BY id", args);
        var known = await offers.GetAsync(session, computers.Select(c => c.OfferId).OfType<string>());
        // „Passt nicht“ ist für alle Rechner mit derselben Auswahl dasselbe, bis auf das ausdrücklich Gemeldete.
        var possible = known.ToDictionary(o => o.Key, o => wanted.Where(o.Value.Updates.Contains).ToList(), StringComparer.Ordinal);
        var places = new Dictionary<string, int>(computers.Count, StringComparer.Ordinal);
        for (var i = 0; i < computers.Count; i++) places[computers[i].Id] = i;

        var next = 0;
        var stated = new List<StateRow>();
        var order = $"SELECT s.computer_id, s.update_id, s.state, s.error, s.at FROM computer_updates s{(groupId is null ? "" : " JOIN computers c ON c.id = s.computer_id AND c.group_id = @groupId")} WHERE s.update_id {{IN ids}} ORDER BY s.computer_id";
        await foreach (var row in session.StreamAsync<StateRow>(order, args))
        {
            if (!places.TryGetValue(row.ComputerId, out var place) || place < next) continue; // kam zwischen den beiden Abfragen dazu
            for (; next < place; next++)
            {
                foreach (var state in Of(computers[next])) yield return state;
                stated.Clear();
            }
            stated.Add(row);
        }
        for (; next < computers.Count; next++)
        {
            foreach (var state in Of(computers[next])) yield return state;
            stated.Clear();
        }

        IEnumerable<ComputerUpdateState> Of(Row computer)
        {
            var named = new HashSet<Guid>();
            foreach (var row in stated)
            {
                var id = Guid.Parse(row.UpdateId);
                named.Add(id);
                yield return new ComputerUpdateState(computer.Id, computer.GroupId, id, EnumText.Parse<UpdateState>(row.State), row.Error, row.At);
            }
            if (computer.OfferId is null || !possible.TryGetValue(computer.OfferId, out var checkedUpdates)) yield break;
            foreach (var id in checkedUpdates)
            {
                if (!named.Contains(id)) yield return new ComputerUpdateState(computer.Id, computer.GroupId, id, UpdateState.NotApplicable, null, computer.LastReportAt ?? default);
            }
        }
    }

    /// <summary>Text von einem Rechner: ohne Steuerzeichen, ohne halbe Zeichen, gekürzt; leer wird <c>null</c>.</summary>
    internal static string? Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var result = new System.Text.StringBuilder(Math.Min(text.Length, max));
        foreach (var rune in text.EnumerateRunes()) // ersetzt halbe Zeichen
        {
            if (System.Text.Rune.IsControl(rune)) continue;
            if (result.Length + rune.Utf16SequenceLength > max) break;
            result.Append(rune);
        }
        return result.ToString().Trim() is { Length: > 0 } clean ? clean : null;
    }

    /// <summary>
    /// Rechnername: Was darin nicht vorkommen kann, wird zum Unterstrich. Trenn- und Rechenzeichen gelten in Tabellenprogrammen etwas, und der Name steht in vielen Listen.
    /// </summary>
    internal static string? CleanName(string? name)
    {
        if (Clean(name, 255) is not { } clean) return null;
        return string.Create(clean.Length, clean, static (result, text) =>
        {
            for (var i = 0; i < text.Length; i++) result[i] = char.IsWhiteSpace(text[i]) || "\\/:*?\"<>|,;=+@".Contains(text[i], StringComparison.Ordinal) ? '_' : text[i];
        });
    }

    /// <summary>Windows 11 nennt sich gegenüber dem Server „Windows 10“; maßgeblich ist die Buildnummer.</summary>
    internal static string? WindowsName(ComputerInfo info)
    {
        var name = Clean(info.OsDescription, 200);
        return info.OsBuildNumber >= 22000 && info.OldProductType == 1 ? name?.Replace("Windows 10", "Windows 11", StringComparison.Ordinal) : name;
    }

    private static string EventId(ReportingEvent item) => item.InstanceId.ToString("N");

    private static Task<Row?> ByClientAsync(DbSession session, string clientId) =>
        session.FirstAsync<Row>("SELECT c.*, g.name AS group_name FROM computers c JOIN computer_groups g ON g.id = c.group_id WHERE c.client_id = @clientId", new { clientId });

    /// <summary>
    /// Die Grenze, an der ein neuer Rechner scheitert; <c>null</c>, wenn noch Platz ist. Eine Adresse bekommt nur einen Teil der Stunde: Sonst nähme ein einziges Gerät mit erfundenen
    /// Kennungen allen anderen den Platz.
    /// </summary>
    private async Task<(string Type, string Reported, int Max)?> FullAsync(DbSession session, ComputerSettings options, string from, DateTimeOffset now)
    {
        var count = (await session.FirstAsync<NewRow>("SELECT COUNT(*) AS number, COALESCE(SUM(CASE WHEN first_from = @from THEN 1 ELSE 0 END), 0) AS same FROM computers WHERE first_seen_at > @since AND first_seen_at <= @ahead", new { from, since = now.AddHours(-1), ahead = clock.Ahead }))!; // ging die Uhr einmal vor, zählten jene sonst bis dahin mit
        if (count.Number >= options.NewPerHour) return (ComputerTopics.TooManyNew, TooManyReported, options.NewPerHour);
        return from.Length > 0 && count.Same >= options.NewPerHourAndAddress ? (ComputerTopics.TooManyNewFrom, TooManyFromReported, options.NewPerHourAndAddress) : null;
    }

    private async Task<bool> WasReportedAsync(DbSession session, string key, DateTimeOffset now) =>
        long.TryParse(await ServerValues.GetAsync(session, key), out var at) && at > now.AddHours(-1).ToUnixTimeMilliseconds() && at <= clock.Ahead.ToUnixTimeMilliseconds();

    /// <summary>
    /// Gruppe, in die der Rechner nach seiner Richtlinie gehört, wenn er noch nicht darin ist. Windows erlaubt mehrere Namen, durch Strichpunkt getrennt; der erste
    /// passende gilt. Mitgelieferte Gruppen heißen in jeder Sprache anders und passen mit jedem dieser Namen.
    /// </summary>
    private async Task<GroupRow?> TargetAsync(DbSession session, ComputerSettings options, Row? row, string? requested, DateTimeOffset now)
    {
        if (options.Assignment != GroupAssignment.Policy || requested is null) return null;
        if (row?.AssignedBy == EnumText.Of(GroupAssignment.Policy) && row.GroupedAt > now - PolicyInterval && row.GroupedAt <= clock.Ahead) return null;
        if (row is not null && row.AssignedBy != EnumText.Of(GroupAssignment.Policy) && row.GroupId != ComputerGroup.UnassignedId) return null; // von Hand zugeordnet
        var groups = await session.QueryAsync<GroupRow>("SELECT id, name, name_key, text_key FROM computer_groups");
        var wanted = requested.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(20).Select(NameKey.Of)
            .Select(key => groups.FirstOrDefault(g => g.NameKey == key) ?? groups.FirstOrDefault(g => g.TextKey is not null && ProductInfo.Languages.Any(l => NameKey.Of(texts.Get(l, g.TextKey)) == key)))
            .FirstOrDefault(g => g is not null);
        return wanted?.Id == (row?.GroupId ?? ComputerGroup.UnassignedId) ? null : wanted;
    }

    private async Task<ComputerIdentity> CreateAsync(DbTx tx, ComputerSettings options, string clientId, string name, string? requested, string? address, string from, DateTimeOffset now)
    {
        var id = Ids.New(now);
        var target = await TargetAsync(tx, options, null, requested, now);
        var groupId = target?.Id ?? ComputerGroup.UnassignedId;
        await tx.ExecuteAsync(
            """
            INSERT INTO computers (id, client_id, name, name_key, group_id, assigned_by, grouped_at, requested_group, address, first_seen_at, first_from, last_seen_at, updated_at, version)
            VALUES (@id, @clientId, @name, @nameKey, @groupId, @assignedBy, @now, @requested, @address, @now, @from, @now, @now, 1)
            """, new { id, clientId, name, nameKey = NameKey.Of(name), groupId, assignedBy = EnumText.Of(target is null ? GroupAssignment.Server : GroupAssignment.Policy), requested, address, from, now });
        var changes = new AuditChanges().Add("group", null, target?.Name);
        await audit.AppendAsync(tx, Actor.System(), new AuditEntry("computers", "computer.created") { Target = new AuditTarget("computer", id, name), Changes = changes.Items });
        notifier.ComputerAfter(tx, id);
        return new ComputerIdentity(id, groupId, false);
    }

    /// <summary>Einmal ist es ein neuer Name. Kommt der alte bald zurück, benutzen zwei Rechner dieselbe Kennung.</summary>
    private async Task RenameAsync(DbTx tx, Row row, string name, DateTimeOffset now)
    {
        var back = NameKey.Of(row.OtherName) == NameKey.Of(name) && row.OtherNameAt > now - RenameMemory;
        await tx.ExecuteAsync("UPDATE computers SET name = @name, name_key = @nameKey, other_name = @other, other_name_at = @now, duplicate_at = @duplicateAt WHERE id = @Id",
            new { name, nameKey = NameKey.Of(name), other = row.Name, now, duplicateAt = (back ? now : row.DuplicateAt)?.ToUnixTimeMilliseconds(), row.Id });
        if (!back || row.DuplicateAt is not null) return;
        await log.AppendAsync(tx, new OperationalEvent("computers", ComputerTopics.Duplicate, EventSeverity.Warning)
        {
            Args = new Dictionary<string, object?> { ["name"] = name, ["other"] = row.Name }, Subject = new EventSubject("computer", row.Id, name), ConditionKey = DuplicateCondition(row.ClientId),
        });
    }

    internal static string DuplicateCondition(string clientId) => $"{ComputerTopics.Duplicate}:{clientId}";

    /// <summary>Buildnummer von Windows 10.0; <c>null</c>, wenn die Fassung unbekannt ist oder eine andere. Dann gilt, was der Rechner meldet.</summary>
    internal static int? BuildOf(string? osVersion) => Version.TryParse(osVersion, out var version) && version is { Major: 10, Minor: 0, Build: > 0 } ? version.Build : null;

    private static async Task WriteStatesAsync(DbTx tx, string computerId, int? build, ComputerReport report, CatalogGraph graph, Func<DateTimeOffset, DateTimeOffset> at)
    {
        var old = (await tx.QueryAsync<StateRow>("SELECT * FROM computer_updates WHERE computer_id = @computerId", new { computerId })).ToDictionary(s => s.UpdateId, StringComparer.Ordinal);
        var full = report.FullStatusAt is not null;
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var update in report.Updates)
        {
            // Nur Freigebbares aus dem Katalog: Teile von Bündeln zählen nicht für sich, und erfundene Kennungen sollen die Tabelle nicht füllen.
            if (graph.Find(update.UpdateId) is not { IsDeployable: true } node) continue;
            if (full && update.State is UpdateState.Unknown && update.Time <= report.FullStatusAt) continue; // entfernt, und die Suche danach nennt es nicht mehr
            var id = UpdateIds.Text(update.UpdateId);
            if (update.State == UpdateState.Installed && build is { } running && !node.CanApplyTo(running))
            {
                // Windows vergleicht nur, ob sein Stand höher ist, und nennt deshalb auch Updates für andere Fassungen installiert. „Passt nicht“ heißt: keine Zeile.
                if (!full && old.ContainsKey(id)) await tx.ExecuteAsync("DELETE FROM computer_updates WHERE computer_id = @computerId AND update_id = @id", new { computerId, id });
                continue;
            }
            named.Add(id);
            var state = EnumText.Of(update.State);
            var error = update.State == UpdateState.Failed ? update.HResult : null;
            if (!old.TryGetValue(id, out var row))
            {
                await tx.ExecuteAsync("INSERT INTO computer_updates (computer_id, update_id, revision, state, error, at) VALUES (@computerId, @id, @RevisionNumber, @state, @error, @at)",
                    new { computerId, id, update.RevisionNumber, state, error, at = at(update.Time) });
            }
            else if (row.State != state)
            {
                await tx.ExecuteAsync("UPDATE computer_updates SET revision = @RevisionNumber, state = @state, error = @error, at = @at WHERE computer_id = @computerId AND update_id = @id",
                    new { computerId, id, update.RevisionNumber, state, error, at = at(update.Time) });
            }
            else if (error is not null && at(update.Time) is var again && again > row.At)
            {
                // Mit Fehlernummer ist es ein neuer Fehlschlag, kein erneutes Aufzählen des alten: Eine fortgesetzte Verteilung muss ihn sehen.
                await tx.ExecuteAsync("UPDATE computer_updates SET revision = COALESCE(@RevisionNumber, revision), error = @error, at = @again WHERE computer_id = @computerId AND update_id = @id", new { computerId, id, update.RevisionNumber, error, again });
            }
            else if ((error is not null && error != row.Error) || (update.RevisionNumber is not null && update.RevisionNumber != row.Revision))
            {
                // Die Zustandsmeldung nennt weder Fehlernummer noch Revision: Was schon bekannt ist, bleibt.
                await tx.ExecuteAsync("UPDATE computer_updates SET revision = COALESCE(@RevisionNumber, revision), error = COALESCE(@error, error) WHERE computer_id = @computerId AND update_id = @id", new { computerId, id, update.RevisionNumber, error });
            }
        }
        if (!full) return;
        var gone = old.Keys.Where(id => !named.Contains(id)).ToList(); // passt nicht mehr oder wird nicht mehr geprüft
        if (gone.Count > 0) await tx.ExecuteAsync("DELETE FROM computer_updates WHERE computer_id = @computerId AND update_id {IN gone}", new { computerId, gone = JsonList.Of(gone) });
    }

    private static async Task WriteOfferAsync(DbTx tx, string computerId, Offer offer, DateTimeOffset now)
    {
        if (await tx.ScalarAsync<string>("SELECT offer_id FROM computers WHERE id = @computerId", new { computerId }) == offer.Id) return;
        // DO UPDATE statt NOTHING: Das hält die Zeile fest, und das Aufräumen sieht, dass sie wieder gebraucht wird.
        await tx.ExecuteAsync("INSERT INTO computer_offers (id, updates, used_at) VALUES (@Id, @updates, @now) ON CONFLICT (id) DO UPDATE SET used_at = excluded.used_at", new { offer.Id, updates = offer.ToColumn(), now });
        await tx.ExecuteAsync("UPDATE computers SET offer_id = @Id WHERE id = @computerId", new { offer.Id, computerId });
    }

    private static async Task WriteEventsAsync(DbTx tx, string computerId, IReadOnlyList<ReportingEvent> events, DateTimeOffset now, Func<DateTimeOffset, DateTimeOffset> at)
    {
        var kept = events.Where(e => e.NamespaceId == 1 && ComputerEvents.TypeOf(e.EventId) is not null).OrderByDescending(e => e.Time).Take(MaxEvents).ToList();
        if (kept.Count == 0) return;
        await tx.ExecuteAsync("INSERT INTO computer_events (computer_id, id, at, received_at, event_id, update_id, revision, error) VALUES (@computerId, @Id, @At, @now, @EventId, @UpdateId, @Revision, @Error) ON CONFLICT DO NOTHING",
            kept.Select(e => new
            {
                computerId, Id = EventId(e), At = at(e.Time), now, e.EventId, UpdateId = e.Update is { } u ? UpdateIds.Text(u.UpdateId) : null, Revision = e.Update?.RevisionNumber, Error = e.HResult == 0 ? (int?)null : e.HResult,
            }));
        var count = await tx.ScalarAsync<int>("SELECT COUNT(*) FROM computer_events WHERE computer_id = @computerId", new { computerId });
        if (count > MaxEvents)
        {
            await tx.ExecuteAsync("DELETE FROM computer_events WHERE computer_id = @computerId AND id IN (SELECT id FROM computer_events WHERE computer_id = @computerId ORDER BY at, id LIMIT @more)", new { computerId, more = count - MaxEvents });
        }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string Name { get; set; } = "";
        public string NameKey { get; set; } = "";
        public string GroupId { get; set; } = "";
        public string GroupName { get; set; } = "";
        public string AssignedBy { get; set; } = "";
        public DateTimeOffset GroupedAt { get; set; }
        public string? RequestedGroup { get; set; }
        public string? Address { get; set; }
        public string? OtherName { get; set; }
        public DateTimeOffset? OtherNameAt { get; set; }
        public DateTimeOffset? DuplicateAt { get; set; }
        public string? OfferId { get; set; }
        public DateTimeOffset? RegisteredAt { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset? LastReportAt { get; set; }

        public ComputerIdentity ToIdentity() => new(Id, GroupId, RegisteredAt is not null);
    }

    private sealed class NewRow
    {
        public int Number { get; set; }
        public int Same { get; set; }
    }

    private sealed class CountRow
    {
        public string UpdateId { get; set; } = "";
        public string GroupId { get; set; } = "";
        public string? OfferId { get; set; }
        public string State { get; set; } = "";
        public int Number { get; set; }
    }

    private sealed class ComputerCountRow
    {
        public string ComputerId { get; set; } = "";
        public string State { get; set; } = "";
        public int Number { get; set; }
    }

    private sealed class StateRow
    {
        public string ComputerId { get; set; } = "";
        public string UpdateId { get; set; } = "";
        public int? Revision { get; set; }
        public string State { get; set; } = "";
        public int? Error { get; set; }
        public DateTimeOffset At { get; set; }
    }
}

/// <summary>Zeile einer Gruppe.</summary>
internal sealed class GroupRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string NameKey { get; set; } = "";
    public string? TextKey { get; set; }
    public string? Description { get; set; }
    public string? Wave { get; set; }
    public int Position { get; set; }
    public bool BuiltIn { get; set; }
    public int Computers { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    public Wave? WaveValue => Wave is null ? null : EnumText.Parse<Wave>(Wave);

    public ComputerGroup ToGroup() => new(Id, Name, TextKey, WaveValue, Position, Computers);
}
