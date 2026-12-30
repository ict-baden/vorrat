// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Protocol;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Serving;

/// <summary>Woher eine Anfrage kommt.</summary>
/// <param name="Address">Netzwerkadresse des Rechners.</param>
/// <param name="BaseUrl">Adresse dieses Servers, wie der Rechner sie benutzt, ohne Schrägstrich am Ende: <c>https://updates.example:8531</c>.</param>
internal sealed record ClientConnection(string? Address, string BaseUrl);

/// <summary>Antwort an einen Rechner.</summary>
/// <param name="Response">Inhalt.</param>
/// <param name="Reservation">Belegter Platz einer großen Antwort; nach dem Senden freigeben.</param>
internal sealed record ServingAnswer(ProtocolResponse Response, IDisposable? Reservation = null);

/// <summary>
/// Beantwortet die Aufrufe der Windows-Rechner nach MS-WUSP 3.1.5. Alles in einer Anfrage ist unbestätigt; Ablehnungen sind <see cref="ProtocolException"/> mit
/// einer Fehlerart, auf die Windows das Richtige tut.
/// </summary>
internal sealed class ServingService(
    Db db, ISettings settings, ICatalog catalog, IServingPlan plans, PlanStates states, IComputers computers, IContentFiles contents, CookieSealer cookies, ComputerThrottle throttle, AnswerBudget budget,
    FailureReporter failures, ServingStatistics statistics, Clock clock)
{
    /// <summary>Grenzen beim Lesen der Anfragen.</summary>
    internal static readonly ProtocolLimits Limits = ProtocolLimits.Default with { MaxFileDigests = 500 }; // je Datei eine Abfrage; Windows fragt nur nach den Dateien weniger Updates

    /// <summary>So lange gilt ein Cookie. Danach holt sich Windows mit zwei Aufrufen ein neues.</summary>
    internal static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(1);

    /// <summary>So lange gilt ein Anmeldecookie. Es belegt nur, unter welcher Kennung sich ein Rechner gemeldet hat.</summary>
    internal static readonly TimeSpan AuthorizationLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Fassung der Zusammenstellung in <see cref="Config"/>. Wer sie ändert, erhöht die Zahl; sonst behalten die Rechner die alte bis zur nächsten geänderten Einstellung.
    /// </summary>
    private const int ConfigRevision = 1;

    private static readonly DateTimeOffset ConfigStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan RecoveryTime = TimeSpan.FromMinutes(10);
    private const int MaxRecovering = 10_000;
    private readonly ConcurrentDictionary<int, int> _sizes = new(); // Kernteile, deren Größe im Graphen noch fehlt
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recovering = new(StringComparer.Ordinal);

    /// <summary>Beantwortet eine Anfrage.</summary>
    public async Task<ServingAnswer> AnswerAsync(ProtocolRequest request, ClientConnection connection, CancellationToken ct)
    {
        statistics.Request(request.Operation);
        return request switch
        {
            GetConfigRequest => new(new GetConfigResponse(Config(await ConfigAsync(ct)))),
            GetConfig2Request => new(new GetConfig2Response(Config(await ConfigAsync(ct)))),
            GetAuthorizationCookieRequest r => new(await AuthorizeAsync(r, connection, ct)),
            GetCookieRequest r => new(await CookieAsync(r, ct)),
            RegisterComputerRequest r => new(await RegisterAsync(r, ct)),
            StartCategoryScanRequest r => new(await StartCategoryScanAsync(r, ct)),
            SyncUpdatesRequest r => await SyncAsync(r, connection, ct),
            RefreshCacheRequest r => new(await RefreshAsync(r, ct)),
            GetExtendedUpdateInfoRequest r => new(await ExtendedAsync(r, connection, ct)),
            GetExtendedUpdateInfo2Request r => new(await Extended2Async(r, ct)),
            GetFileLocationsRequest r => new(await LocationsAsync(r, connection, ct)),
            ReportEventBatchRequest r => new(await ReportAsync(r, ct)),
            ReportEventBatch2Request => new(new ReportEventBatch2Response(false)), // nennt nur eine unbelegte Kennung
            _ => throw new ProtocolException(ClientFaultCode.InvalidParameters, "SOAPAction", request.Operation),
        };
    }

    // ---- Einstellungen und Anmeldung ----

    /// <summary>
    /// Einstellungen und ihr Stand, zusammen aus der Datenbank. Der Stand ist auf ganze Sekunden gerundet und dient nur dem Vergleich: Der Rechner schickt ihn in
    /// <c>GetCookie</c> zurück, und er steht in jedem Cookie.
    /// </summary>
    private Task<(ServingSettings Settings, DateTimeOffset LastChange)> ConfigAsync(CancellationToken ct) => db.ReadAsync(async r =>
    {
        // Erst der Zeitpunkt, dann die Werte: Ändert sie jemand dazwischen, hat der Rechner neue Werte unter altem Stand und holt sie noch einmal.
        var changed = await r.ScalarAsync<long?>("SELECT updated_at FROM settings WHERE key = @key", new { key = ServingModule.SettingsKey });
        var start = changed is { } ms ? DateTimeOffset.FromUnixTimeSeconds(ms / 1000) : ConfigStart;
        return (await settings.GetAsync<ServingSettings>(r), start.AddSeconds(ConfigRevision));
    }, ct);

    private static ServerConfig Config((ServingSettings Settings, DateTimeOffset LastChange) config) => new()
    {
        LastChange = config.LastChange,
        Properties = [.. ServerConfig.DefaultProperties(Limits.MaxExtendedUpdates, 1, Math.Max(1, config.Settings.ReportMinutes)).Select(p => p.Key switch
        {
            // Die Vorlage stammt von einem Server, der weder feststellen lässt noch Fristen setzt; ein WSUS schickt beide Angaben gar nicht. Ihre Bedeutung nennt
            // die Spezifikation nicht. Mit 0 blieben Zustände von „nur feststellen“ womöglich aus, und ihr Fehlen hieße dann fälschlich „passt nicht“.
            "ReportPredeploymentCheck" or "AllowDeadline" => new KeyValuePair<string, string>(p.Key, "1"),
            _ => p,
        })],
    };

    private async Task<GetAuthorizationCookieResponse> AuthorizeAsync(GetAuthorizationCookieRequest request, ClientConnection connection, CancellationToken ct)
    {
        if (await computers.IdentifyAsync(new ComputerHello(request.ClientId.Trim(), request.DnsName.Trim(), request.TargetGroupName?.Trim(), connection.Address), ct) is not { } computer)
        {
            statistics.Refused();
            throw new ProtocolException(ClientFaultCode.ServerBusy, null, request.Operation);
        }
        return new GetAuthorizationCookieResponse(new AuthorizationCookie(AuthPlugIn.SimpleTargeting.PlugInId, cookies.Seal(new ServingCookie(CookieKind.Authorization, computer.Id, clock.Now + AuthorizationLifetime))));
    }

    private async Task<GetCookieResponse> CookieAsync(GetCookieRequest request, CancellationToken ct)
    {
        var config = await ConfigAsync(ct);
        // Zuerst der Stand: Wer von einem anderen Server kommt, hat auch dessen Anmeldeverfahren und braucht erst die neuen Einstellungen.
        if (request.LastChange.ToUnixTimeSeconds() != config.LastChange.ToUnixTimeSeconds()) throw new ProtocolException(ClientFaultCode.ConfigChanged, null, request.Operation);
        if (request.AuthCookies.FirstOrDefault(c => c.PlugInId == AuthPlugIn.SimpleTargeting.PlugInId) is not { } auth
            || cookies.Open(CookieKind.Authorization, auth.Data.Span, out var authorization) != CookieState.Valid || authorization!.Expires <= clock.Now
            || await computers.FindAsync(authorization.ComputerId, ct) is not { } computer)
        {
            throw new ProtocolException(ClientFaultCode.InvalidAuthorizationCookie, null, request.Operation);
        }
        ServingCookie? old = null;
        if (request.OldCookie is { Data.Length: > 0 } sent && cookies.Open(CookieKind.Session, sent.Data.Span, out old) is var state and not CookieState.Valid && !IsRecovering(computer.Id))
        {
            // Der Rechner kennt Nummern eines anderen Servers. Der Fehler bringt ihn dazu, sie mit RefreshCache neu zuzuordnen.
            throw new ProtocolException(state == CookieState.OtherServer ? ClientFaultCode.ServerChanged : ClientFaultCode.InvalidCookie, null, request.Operation);
        }
        if (old?.ComputerId != computer.Id) old = null;
        return new GetCookieResponse(Issue(new ServingCookie(CookieKind.Session, computer.Id, default)
        {
            Config = config.LastChange, Protocol = Version.TryParse(request.ProtocolVersion, out var protocol) ? protocol : new Version(1, 0), Seen = old?.Seen ?? 0, Finished = old?.Finished ?? 0,
        }));
    }

    /// <summary>
    /// Schickt ein Rechner nach dem Fehler das fremde Cookie noch einmal, gilt es als erledigt: Lieber einen Abgleich mehr als ein Rechner, der nie weiterkommt.
    /// </summary>
    private bool IsRecovering(string computerId)
    {
        var now = clock.Now;
        if (_recovering.TryRemove(computerId, out var since) && now - since < RecoveryTime) return true;
        if (_recovering.Count >= MaxRecovering) _recovering.Clear();
        _recovering[computerId] = now;
        return false;
    }

    private ClientCookie Issue(ServingCookie cookie)
    {
        var expires = clock.Now + CookieLifetime;
        return new ClientCookie(expires, cookies.Seal(cookie with { Expires = expires }));
    }

    /// <summary>Prüft das Cookie einer Anfrage und findet den Rechner.</summary>
    private async Task<(ServingCookie Cookie, ComputerIdentity Computer)> CheckAsync(ClientCookie sent, WindowsOperation operation, CancellationToken ct)
    {
        switch (cookies.Open(CookieKind.Session, sent.Data.Span, out var cookie))
        {
            case CookieState.Invalid: throw new ProtocolException(ClientFaultCode.InvalidCookie, null, operation);
            case CookieState.OtherServer: throw new ProtocolException(ClientFaultCode.ServerChanged, null, operation);
        }
        // Ein gelöschter Rechner meldet sich mit einem abgelaufenen Cookie einfach neu an; seine Nummern bleiben gültig.
        if (cookie!.Expires <= clock.Now || await computers.FindAsync(cookie.ComputerId, ct) is not { } computer) throw new ProtocolException(ClientFaultCode.CookieExpired, null, operation);
        return (cookie, computer);
    }

    private IDisposable Enter(ComputerIdentity computer, WindowsOperation operation) => throttle.Enter(computer.Id) ?? throw new ProtocolException(ClientFaultCode.ServerBusy, null, operation);

    private async Task<RegisterComputerResponse> RegisterAsync(RegisterComputerRequest request, CancellationToken ct)
    {
        var (_, computer) = await CheckAsync(request.Cookie, request.Operation, ct);
        using var slot = Enter(computer, request.Operation);
        await computers.RegisterAsync(computer.Id, request.Computer, ct);
        return new RegisterComputerResponse();
    }

    // ---- Abgleich ----

    private async Task<ServingAnswer> SyncAsync(SyncUpdatesRequest request, ClientConnection connection, CancellationToken ct)
    {
        var (cookie, computer) = await CheckAsync(request.Cookie, request.Operation, ct);
        using var slot = Enter(computer, request.Operation);
        var config = await ConfigAsync(ct);
        if (cookie.Config != config.LastChange) throw new ProtocolException(ClientFaultCode.ConfigChanged, null, request.Operation);
        if (!computer.IsRegistered) throw new ProtocolException(ClientFaultCode.RegistrationRequired, null, request.Operation);
        bool? noDrivers = cookie.Protocol >= new Version(1, 7) ? true : null;
        if (request.SkipSoftwareSync)
        {
            return new(new SyncUpdatesResponse(Issue(cookie)) { OutOfScopeRevisionIds = [.. request.CachedDriverIds.Distinct()], DriverSyncNotNeeded = noDrivers });
        }
        await computers.SeenAsync(computer.Id, connection.Address, WindowsOf(request), ct);

        var plan = await plans.PlanAsync(computer.GroupId, ct);
        var known = new Dictionary<int, PlannedRevision>();
        var gone = new HashSet<int>();
        foreach (var id in request.InstalledNonLeafUpdateIds.Concat(request.OtherCachedUpdateIds))
        {
            // Was nicht zum Plan gehört, soll der Rechner vergessen: Zurückgenommenes, Abgelehntes, ältere Revisionen und Nummern, die es hier nie gab.
            if (plan.Find(id) is { } revision) known[id] = revision;
            else gone.Add(id);
        }
        var scope = Scope(plan, request.FilterCategoryIds);
        var outside = scope is null ? [] : known.Keys.Where(id => !scope.Contains(id)).ToList();
        if (!request.NeedTwoGroupOutOfScopeUpdates) gone.UnionWith(outside);

        var changed = states.Changed(cookie.Seen, plan, known.Values);
        var told = scope is null ? changed : [.. changed.Where(r => scope.Contains(r.Node.RevisionId))];
        // Bekanntes, dessen Voraussetzungen nicht mehr zutreffen, bleibt beim Rechner; er rechnet selbst mit und müsste es sonst nach jeder Änderung neu holen.
        var reach = new Reach(plan, request.InstalledNonLeafUpdateIds.Where(known.ContainsKey).Select(id => known[id].Node.UpdateId).ToHashSet());
        var open = plan.Revisions.Where(r => !known.ContainsKey(r.Node.RevisionId) && (scope is null || scope.Contains(r.Node.RevisionId)) && reach.Includes(r)).ToList();
        var (next, size) = await NextAsync(open, config.Settings, ct);
        var truncated = next.Count > 0 && (next[0].Stage is ServingStage.Roots or ServingStage.Intermediate || next.Count < open.Count);

        var state = states.Of(plan).Fingerprint;
        var newCookie = cookie with { Seen = told.Count == changed.Count ? state : cookie.Seen };
        if (!truncated && scope is null)
        {
            newCookie = newCookie with { Finished = state };
            statistics.ScanFinished();
        }
        var reservation = await budget.ReserveAsync(size, computer.Id, connection.Address, ct);
        try
        {
            var cores = await catalog.CoreAsync([.. next.Select(r => r.Node.RevisionId)], ct);
            return new(new SyncUpdatesResponse(Issue(newCookie))
            {
                NewUpdates = [.. next.Where(r => cores.ContainsKey(r.Node.RevisionId)).Select(r => Info(r, cookie.Protocol, cores[r.Node.RevisionId]))],
                ChangedUpdates = [.. told.Select(r => Info(r, cookie.Protocol, null))],
                OutOfScopeRevisionIds = [.. gone.Order()],
                DeployedOutOfScopeRevisionIds = scope is not null && request.NeedTwoGroupOutOfScopeUpdates && noDrivers is true ? outside : null,
                Truncated = truncated,
                DriverSyncNotNeeded = noDrivers,
            }, reservation);
        }
        catch
        {
            reservation?.Dispose();
            throw;
        }
    }

    /// <summary>Die nächste Antwort: aus der ersten Stufe, in der etwas fehlt, begrenzt in Zahl und Größe.</summary>
    private async Task<(IReadOnlyList<PlannedRevision> Next, long Size)> NextAsync(IReadOnlyList<PlannedRevision> open, ServingSettings limits, CancellationToken ct)
    {
        var next = new List<PlannedRevision>();
        long size = 0;
        foreach (var revision in open) // nach Stufe sortiert
        {
            if (revision.Stage != open[0].Stage || next.Count >= limits.MaxRevisions) break;
            var own = await SizeAsync(revision.Node, ct);
            if (next.Count > 0 && size + own > limits.MaxAnswerMegabytes * 1024L * 1024) break;
            next.Add(revision);
            size += own;
        }
        return (next, size);
    }

    private async Task<int> SizeAsync(CatalogNode node, CancellationToken ct)
    {
        if (node.CoreSize > 0) return node.CoreSize;
        if (_sizes.TryGetValue(node.RevisionId, out var known)) return known;
        var core = (await catalog.CoreAsync([node.RevisionId], ct)).GetValueOrDefault(node.RevisionId);
        return core is null ? 0 : _sizes[node.RevisionId] = core.Length;
    }

    /// <summary>Beschränkt einen Abgleich auf Kategorien; <c>null</c> ohne Beschränkung.</summary>
    private static HashSet<int>? Scope(ServingPlan plan, IReadOnlyList<Guid> categories)
    {
        if (categories.Count == 0) return null;
        var wanted = categories.ToHashSet();
        var roots = plan.Offered.Select(plan.Graph.Find).OfType<CatalogNode>().Where(n => wanted.Overlaps(n.Products) || (n.ClassificationId is { } c && wanted.Contains(c)));
        return [.. plan.Graph.Close(roots).Nodes.Select(n => n.RevisionId)];
    }

    private static UpdateInfo Info(PlannedRevision revision, Version protocol, string? core) => new(revision.Node.RevisionId, Deployment(revision, protocol), revision.Node.IsLeaf, core);

    /// <summary>
    /// Freigabe einer Revision. Ihre Nummer folgt aus Revision und Aktion: Sie bleibt bei jeder Antwort und auf jedem Knoten gleich, auch wenn sich nur die Frist
    /// ändert, und eine andere Aktion ist eine andere Freigabe. Ein Rechner hat zu einer Revision nie mehr als eine.
    /// </summary>
    private static Deployment Deployment(PlannedRevision revision, Version protocol) =>
        new((int)((revision.Node.RevisionId * 8L + (int)revision.Action) % int.MaxValue), revision.Action, DateOnly.FromDateTime(revision.ChangedAt.UtcDateTime))
        {
            Deadline = revision.Deadline, Version18 = protocol >= new Version(1, 8),
        };

    /// <summary>Genauer Stand von Windows. Mehr von den Geräteangaben hebt der Server nicht auf.</summary>
    private static WindowsVersions WindowsOf(SyncUpdatesRequest request)
    {
        return new WindowsVersions(Of("OSVersion"), Of("LCUVer"));

        Version? Of(string name) => request.DeviceAttributes.TryGetValue(name, out var text) && Version.TryParse(text, out var version) && version.Revision >= 0 ? version : null;
    }

    /// <summary>Regeln aus MS-WUSP 3.1.5.6.</summary>
    private async Task<StartCategoryScanResponse> StartCategoryScanAsync(StartCategoryScanRequest request, CancellationToken ct)
    {
        var graph = await catalog.GraphAsync(ct);
        var unknown = new List<Guid>();
        var preferred = new List<Guid>();
        foreach (var group in request.Categories.GroupBy(c => c.AndGroup))
        {
            var found = group.Select(c => (c.CategoryId, graph.Find(c.CategoryId)?.Kind)).ToList();
            var missing = found.Where(c => c.Kind is not (UpdateKind.Category or UpdateKind.Product or UpdateKind.Classification)).Select(c => c.CategoryId).ToList();
            if (missing.Count > 0)
            {
                unknown.AddRange(missing);
                continue;
            }
            var products = found.Where(c => c.Kind != UpdateKind.Classification).ToList();
            if (products.Count != 1 || found.Count > 2)
            {
                preferred.Clear();
                break;
            }
            preferred.Add(products[0].CategoryId);
        }
        return new StartCategoryScanResponse([.. preferred.Distinct()], [.. unknown.Distinct()]);
    }

    private async Task<RefreshCacheResponse> RefreshAsync(RefreshCacheRequest request, CancellationToken ct)
    {
        var (cookie, computer) = await CheckAsync(request.Cookie, request.Operation, ct);
        using var slot = Enter(computer, request.Operation);
        var plan = await plans.PlanAsync(computer.GroupId, ct);
        var results = new List<RefreshCacheResult>();
        foreach (var update in request.Updates.Distinct())
        {
            if (plan.Graph.Find(new Upstream.UpdateIdentity(update.UpdateId, update.RevisionNumber)) is not { } node || plan.Find(node.RevisionId) is not { } revision) continue;
            results.Add(new RefreshCacheResult(node.RevisionId, update, node.IsLeaf, Deployment(revision, cookie.Protocol)));
        }
        return new RefreshCacheResponse(results);
    }

    // ---- Einzelheiten und Dateien ----

    private async Task<GetExtendedUpdateInfoResponse> ExtendedAsync(GetExtendedUpdateInfoRequest request, ClientConnection connection, CancellationToken ct)
    {
        var (_, computer) = await CheckAsync(request.Cookie, request.Operation, ct);
        using var slot = Enter(computer, request.Operation);
        var plan = await plans.PlanAsync(computer.GroupId, ct);
        var wanted = request.RevisionIds.Distinct().ToList();
        var parts = await catalog.ExtendedAsync([.. wanted.Where(id => plan.Find(id) is not null)], ct);
        var updates = new List<UpdateData>();
        foreach (var id in wanted)
        {
            if (!parts.TryGetValue(id, out var part)) continue;
            if (request.InfoTypes.Contains(XmlUpdateFragmentType.Extended)) updates.Add(new UpdateData(id, part.Extended));
            if (request.InfoTypes.Contains(XmlUpdateFragmentType.LocalizedProperties) && part.BestLocalized(request.Locales) is { } text) updates.Add(new UpdateData(id, text.Xml));
            if (request.InfoTypes.Contains(XmlUpdateFragmentType.Eula) && Eula(part.Eulas, request) is { } eula) updates.Add(new UpdateData(id, eula.Xml));
        }
        // Auch Dateien, die noch laden: Windows merkt sich die Orte und fragt nach einer späteren Freigabe nicht noch einmal danach.
        var files = await catalog.FilesAsync(parts.Keys.ToList(), ct);
        return new GetExtendedUpdateInfoResponse(updates, [.. files.Where(f => f is { Sha256: not null, IsEncrypted: false }).DistinctBy(f => f.Sha1).Select(f => Location(f.Sha1, f.Name, connection))], [.. wanted.Where(id => !parts.ContainsKey(id))]);
    }

    /// <summary>Lizenzbedingungen in der ersten passenden Sprache des Rechners, bevorzugt für sein Land.</summary>
    private static EulaFragment? Eula(IReadOnlyList<EulaFragment> eulas, GetExtendedUpdateInfoRequest request)
    {
        var fitting = eulas.Where(e => e.GeoId is null || e.GeoId.Equals(request.GeoId, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.GeoId is null).ToList();
        foreach (var language in request.Locales.SelectMany(l => new[] { l, l.Split('-')[0] }).Append("en"))
        {
            if (fitting.FirstOrDefault(e => e.Language.Equals(language, StringComparison.OrdinalIgnoreCase)) is { } match) return match;
        }
        return fitting.FirstOrDefault();
    }

    private async Task<GetExtendedUpdateInfo2Response> Extended2Async(GetExtendedUpdateInfo2Request request, CancellationToken ct)
    {
        await CheckAsync(request.Cookie, request.Operation, ct);
        return new GetExtendedUpdateInfo2Response();
    }

    private async Task<GetFileLocationsResponse> LocationsAsync(GetFileLocationsRequest request, ClientConnection connection, CancellationToken ct)
    {
        var (cookie, computer) = await CheckAsync(request.Cookie, request.Operation, ct);
        using var slot = Enter(computer, request.Operation);
        var found = new List<FileLocation>();
        foreach (var sha1 in request.FileDigests.Select(d => Convert.ToHexStringLower(d.Span)).Distinct())
        {
            if (await contents.FindAsync(sha1, ct) is { } file) found.Add(Location(sha1, file.File.Name, connection));
        }
        return new GetFileLocationsResponse(found, Issue(cookie));
    }

    private static FileLocation Location(string sha1, string name, ClientConnection connection) => new(Convert.FromHexString(sha1), connection.BaseUrl + ContentAddress.PathOf(sha1, name));

    // ---- Meldungen ----

    private async Task<ReportEventBatchResponse> ReportAsync(ReportEventBatchRequest request, CancellationToken ct)
    {
        var (cookie, computer) = await CheckAsync(request.Cookie, request.Operation, ct);
        using var slot = Enter(computer, request.Operation);
        if (request.Events.Count == 0) return new ReportEventBatchResponse(true);
        // Verlangt war ein Zustand nur zu dem, was der Rechner bei seinem letzten vollständigen Abgleich bekam. Nach einem Neustart ist das oft noch der heutige Plan.
        if (cookie.Finished != 0 && states.Find(cookie.Finished) is null) states.Of(await plans.PlanAsync(computer.GroupId, ct));
        await computers.ReportAsync(computer.Id, request.ClientTime, request.Events, states.Find(cookie.Finished)?.Offered ?? [], ct);
        statistics.Reported(request.Events.Count);
        await failures.ReportAsync(computer, request.Events, ct);
        return new ReportEventBatchResponse(true);
    }
}
