// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Vorrat.Protocol;

namespace Vorrat.Tests.Serving;

/// <summary>Ein Fehler, mit dem Windows Update aufgibt.</summary>
public sealed class WindowsUpdateException(uint code, string message) : Exception($"0x{code:X8}: {message}")
{
    /// <summary>Fehlernummer.</summary>
    public uint Code { get; } = code;
}

/// <summary>Was sich ein Rechner zu einer Revision merkt.</summary>
public sealed record CachedRevision(int RevisionId, UpdateIdentity Identity, bool IsLeaf, int DeploymentId, DeploymentAction Action, DateTimeOffset? Deadline, string LastChange)
{
    /// <summary>Voraussetzungen: UND über die Gruppen, ODER innerhalb.</summary>
    public required IReadOnlyList<IReadOnlyList<Guid>> Prerequisites { get; init; }

    /// <summary>Teile des Bündels.</summary>
    public required IReadOnlyList<IReadOnlyList<UpdateIdentity>> Bundled { get; init; }

    /// <summary>Ersetzte Updates.</summary>
    public required IReadOnlyList<Guid> Supersedes { get; init; }

    /// <summary>Regel, nach der Windows das Update für installiert hält; <c>null</c> ohne.</summary>
    public XElement? InstalledRule { get; init; }

    /// <summary>Regel, nach der es sich installieren lässt; <c>null</c> ohne.</summary>
    public XElement? InstallableRule { get; init; }

    /// <summary>Titel aus <c>GetExtendedUpdateInfo</c>.</summary>
    public string? Title { get; init; }

    /// <summary>SHA-1 der Dateien aus <c>GetExtendedUpdateInfo</c>, in Kleinbuchstaben; <c>null</c>, solange nicht abgerufen.</summary>
    public IReadOnlyList<string>? Files { get; init; }
}

/// <summary>Ergebnis einer Suche.</summary>
/// <param name="Install">Angebotene Updates, die dieser Rechner braucht.</param>
/// <param name="DetectOnly">Updates, die er braucht, aber nicht anbietet.</param>
/// <param name="SoftwareRounds">Aufrufe von <c>SyncUpdates</c> für Software.</param>
/// <param name="NewRevisions">Neu bekommene Revisionen.</param>
/// <param name="ChangedRevisions">Geänderte Freigaben.</param>
/// <param name="ForgottenRevisions">Vergessene Revisionen.</param>
public sealed record ScanResult(IReadOnlyList<Guid> Install, IReadOnlyList<Guid> DetectOnly, int SoftwareRounds, IReadOnlyList<int> NewRevisions, IReadOnlyList<int> ChangedRevisions, IReadOnlyList<int> ForgottenRevisions);

/// <summary>
/// Ein Windows-Rechner aus Sicht des Servers. Aufrufe, Reihenfolge und Form folgen dem Mitschnitt eines Windows 11 26H2 und MS-WUSP 3.1.5 und 3.2; was er mit Voraussetzungen, Bündeln und
/// Ersetzungen anfängt, rechnet er selbst aus. Welche Regeln zutreffen und was installiert ist, sagt der Test über <see cref="Installed"/>. Nur Regeln zur Fassung von Windows wertet der Nachbau
/// selbst aus, und zwar wie das echte: Ein kumulatives Update gilt als installiert, sobald der eigene Stand mindestens so hoch ist, auch wenn es für eine ganz andere Fassung gemacht ist.
/// </summary>
public sealed class WindowsClientSimulator(HttpClient http, string name, string? clientId = null)
{
    private const int MaxRoundTrips = 200; // danach meldet Windows 0x80244010
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/", Client = WindowsOperations.ClientNamespace, Simple = WindowsOperations.SimpleAuthNamespace, Reporting = WindowsOperations.ReportingNamespace;
    private readonly Dictionary<string, string> _urls = new(StringComparer.Ordinal);
    private (string LastChange, bool Registration, Dictionary<string, string> Properties)? _config;
    private (string PlugIn, string Data)? _authorization;
    private bool _registered;

    /// <summary>Kennung des Update-Dienstes.</summary>
    public string ClientId { get; } = clientId ?? Guid.NewGuid().ToString("D");

    /// <summary>Rechnername.</summary>
    public string Name { get; } = name;

    /// <summary>Genaue Fassung von Windows.</summary>
    public Version Windows { get; set; } = new(10, 0, 26300, 1234);

    /// <summary>Fassung des letzten kumulativen Updates, wie Windows sie nennt: 24H2, 25H2 und 26H2 teilen sich eines.</summary>
    public Version Servicing => Windows.Build is 26200 or 26300 ? new Version(10, 0, 26100, Windows.Revision) : Windows;

    /// <summary>Schickt <c>OSVersion</c> mit, wie Windows 11.</summary>
    public bool TellsVersion { get; set; } = true;

    /// <summary>Was auf dem Rechner zutrifft oder installiert ist: Produkte, Klassifikationen, Regeln, Updates.</summary>
    public HashSet<Guid> Installed { get; } = [];

    /// <summary>Heruntergeladene Updates.</summary>
    public HashSet<Guid> Downloaded { get; } = [];

    /// <summary>Gescheiterte Updates.</summary>
    public HashSet<Guid> Failed { get; } = [];

    /// <summary>Bekannte Revisionen nach Nummer.</summary>
    public Dictionary<int, CachedRevision> Cache { get; } = [];

    /// <summary>Sprachen in der Reihenfolge der Anfrage.</summary>
    public IReadOnlyList<string> Locales { get; set; } = ["de-DE", "de", "en-US", "en"];

    /// <summary>Protokollfassung.</summary>
    public string ProtocolVersion { get; set; } = "2.90";

    /// <summary>Zielgruppe aus der Richtlinie.</summary>
    public string? TargetGroup { get; set; }

    /// <summary>Schickt nach <c>InvalidCookie</c> und <c>ServerChanged</c> das alte Cookie trotzdem noch einmal mit.</summary>
    public bool KeepsRejectedCookie { get; set; }

    /// <summary>Beschränkt die Suche auf Kategorien.</summary>
    public IReadOnlyList<Guid> Categories { get; set; } = [];

    /// <summary>Alle Aufrufe in ihrer Reihenfolge; abgelehnte mit der Fehlerart dahinter: <c>SyncUpdates!CookieExpired</c>.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Cookie: Ablauf und Inhalt.</summary>
    public (DateTimeOffset Expiration, string Data)? Cookie { get; set; }

    /// <summary>Einstellungen des Servers.</summary>
    public IReadOnlyDictionary<string, string> Properties => _config?.Properties ?? [];

    /// <summary>Orte der Dateien nach SHA-1.</summary>
    public IReadOnlyDictionary<string, string> FileUrls => _urls;

    /// <summary>Bekannte Revision eines Updates.</summary>
    public CachedRevision? Find(Guid updateId) => Cache.Values.SingleOrDefault(r => r.Identity.UpdateId == updateId);

    /// <summary>Derselbe Rechner mit allem, was er weiß, an einem anderen oder neu gestarteten Server.</summary>
    public WindowsClientSimulator MoveTo(HttpClient server)
    {
        var moved = new WindowsClientSimulator(server, Name, ClientId) { Cookie = Cookie, Locales = Locales, ProtocolVersion = ProtocolVersion, KeepsRejectedCookie = KeepsRejectedCookie, Windows = Windows, TellsVersion = TellsVersion };
        (moved._config, moved._authorization, moved._registered) = (_config, _authorization, _registered);
        moved.Installed.UnionWith(Installed);
        foreach (var (id, revision) in Cache) moved.Cache.Add(id, revision);
        foreach (var (sha1, url) in _urls) moved._urls.Add(sha1, url);
        return moved;
    }

    // ---- Suche ----

    /// <summary>Eine vollständige Suche: Software in Stufen, Treiberdurchlauf, Einzelheiten.</summary>
    public async Task<ScanResult> ScanAsync(CancellationToken ct = default)
    {
        var categories = Categories.Count == 0 ? [] : await StartCategoryScanAsync(ct);
        List<int> added = [], changed = [], gone = [];
        var rounds = 0;
        while (true)
        {
            if (++rounds > MaxRoundTrips) throw new WindowsUpdateException(0x80244010, "Zu viele Antworten des Servers.");
            var answer = await SyncAsync(skipSoftware: false, categories, ct);
            foreach (var id in Ints(answer, "OutOfScopeRevisionIDs"))
            {
                if (Cache.Remove(id)) gone.Add(id);
            }
            foreach (var update in answer.Element(Client + "ChangedUpdates")?.Elements() ?? [])
            {
                var id = Int(update, "ID");
                if (!Cache.TryGetValue(id, out var known)) throw new InvalidOperationException($"Geänderte Freigabe zu {id}, das der Rechner nicht kennt.");
                Cache[id] = WithDeployment(known, update);
                changed.Add(id);
            }
            var fresh = answer.Element(Client + "NewUpdates")!.Elements().ToList();
            foreach (var update in fresh)
            {
                var revision = Read(update);
                if (!Cache.TryAdd(revision.RevisionId, revision)) throw new InvalidOperationException($"{revision.RevisionId} kam noch einmal.");
                if (Cache.Values.Count(r => r.Identity.UpdateId == revision.Identity.UpdateId) > 1) throw new InvalidOperationException($"Zwei Revisionen von {revision.Identity.UpdateId}.");
                added.Add(revision.RevisionId);
            }
            var truncated = Bool(answer, "Truncated");
            if (truncated && fresh.Count == 0) throw new InvalidOperationException("Abgeschnitten, aber nichts Neues: Der Rechner fragte endlos weiter.");
            if (!truncated && fresh.All(u => Bool(u, "IsLeaf"))) break;
        }
        var drivers = await SyncAsync(skipSoftware: true, categories, ct);
        if (drivers.Element(Client + "NewUpdates")!.HasElements) throw new InvalidOperationException("Treiber sind nicht vorgesehen.");
        await ExtendAsync(ct);
        return new ScanResult(Needed(DeploymentAction.Install), Needed(DeploymentAction.PreDeploymentCheck), rounds, added, changed, gone);
    }

    /// <summary>Updates mit dieser Aktion, die auf diesen Rechner passen, ihm fehlen und nicht durch ein anderes solches ersetzt sind.</summary>
    public IReadOnlyList<Guid> Needed(DeploymentAction action)
    {
        var fitting = Cache.Values.Where(r => r.Action == action && !IsInstalled(r) && Applies(r)).ToList();
        var replaced = fitting.SelectMany(r => r.Supersedes).ToHashSet();
        return [.. fitting.Select(r => r.Identity.UpdateId).Where(id => !replaced.Contains(id)).Order()];
    }

    /// <summary>Windows hält die Revision für installiert; ein Bündel, wenn es alle seine Teile dafür hält.</summary>
    private bool IsInstalled(CachedRevision revision) => Installed.Contains(revision.Identity.UpdateId) || (revision.InstalledRule is { } rule && Holds(rule))
        || (revision.Bundled.Count > 0 && revision.Bundled.All(group => group.Any(id => Cache.Values.Any(r => r.Identity == id && r.InstalledRule is not null && IsInstalled(r)))));

    /// <summary>Wertet eine Regel aus. Kennt nur, was in den Tests vorkommt.</summary>
    private bool Holds(XElement rule) => rule.Name.LocalName switch
    {
        "IsInstalled" or "IsInstallable" or "And" => rule.Elements().All(Holds),
        "Or" => rule.Elements().Any(Holds),
        "Not" => !Holds(rule.Elements().Single()),
        "ProductReleaseInstalled" => Windows >= Version.Parse(rule.Attribute("Version")!.Value),
        "DeviceAttribute" when rule.Attribute("Name")!.Value == "OSVersion" => Compare(Windows.CompareTo(Version.Parse(rule.Attribute("Value")!.Value)), rule.Attribute("Comparison")!.Value),
        "DeviceAttribute" => rule.Attribute("Value")!.Value == (rule.Attribute("Name")!.Value == "OSSkuId" ? "48" : ""),
        _ => throw new NotSupportedException($"Diese Regel kennt der Nachbau nicht: {rule}"),
    };

    private static bool Compare(int sign, string comparison) => comparison switch
    {
        "LessThan" => sign < 0,
        "GreaterThanOrEqualTo" => sign >= 0,
        _ => throw new NotSupportedException(comparison),
    };

    private bool Applies(CachedRevision revision) => (revision.InstallableRule is null || Holds(revision.InstallableRule))
        && revision.Prerequisites.All(group => group.Any(id => Installed.Contains(id) && Find(id) is not null))
        && revision.Bundled.All(group => group.Any(id => Cache.Values.Any(r => r.Identity == id && Applies(r))));

    private Task<XElement> SyncAsync(bool skipSoftware, IReadOnlyList<Guid> categories, CancellationToken ct) => WithCookieAsync(WindowsOperation.SyncUpdates, () =>
    {
        var installed = Cache.Values.Where(r => !r.IsLeaf && Installed.Contains(r.Identity.UpdateId)).Select(r => r.RevisionId).Order().ToList();
        var other = Cache.Keys.Except(installed).Order().ToList();
        var body = new StringBuilder("<parameters><ExpressQuery>false</ExpressQuery>");
        if (installed.Count > 0) body.Append(List("InstalledNonLeafUpdateIDs", "int", installed));
        if (!skipSoftware && other.Count > 0) body.Append(List("OtherCachedUpdateIDs", "int", other));
        if (skipSoftware) body.Append("<SystemSpec><Device><HardwareIDs><string>pci\\ven_0000</string></HardwareIDs></Device></SystemSpec>");
        body.Append(CultureInfo.InvariantCulture, $"<SkipSoftwareSync>{(skipSoftware ? "true" : "false")}</SkipSoftwareSync>");
        if (categories.Count > 0) body.Append("<FilterCategoryIds>").AppendJoin("", categories.Select(c => $"<CategoryIdentifier><Id>{c}</Id></CategoryIdentifier>")).Append("</FilterCategoryIds>");
        body.Append("<NeedTwoGroupOutOfScopeUpdates>true</NeedTwoGroupOutOfScopeUpdates><AlsoPerformRegularSync>true</AlsoPerformRegularSync><ComputerSpec/>");
        if (skipSoftware) body.Append("<FeatureScoreMatchingKey>AMD64.10.0</FeatureScoreMatchingKey>");
        return body.Append("<ProductsParameters><SyncCurrentVersionOnly>false</SyncCurrentVersionOnly><DeviceAttributes>").Append(CultureInfo.InvariantCulture, $"App=WU_OS;LCUVer={Servicing};{(TellsVersion ? $"OSVersion={Windows};" : "")}TenantId=00000000-0000-4000-8000-000000000000;</DeviceAttributes></ProductsParameters></parameters>").ToString();
    }, ct);

    private async Task<IReadOnlyList<Guid>> StartCategoryScanAsync(CancellationToken ct)
    {
        await CookieAsync(ct);
        var answer = await SendAsync(WindowsOperation.StartCategoryScan, "<requestedCategories>" + string.Concat(Categories.Select((c, i) => $"<CategoryRelationship><IndexOfAndGroup>{i}</IndexOfAndGroup><CategoryId>{c}</CategoryId></CategoryRelationship>")) + "</requestedCategories>", ct);
        return [.. answer.Element(Client + "preferredCategoryIds")!.Elements().Select(e => Guid.Parse(e.Value))];
    }

    private async Task ExtendAsync(CancellationToken ct)
    {
        foreach (var part in Cache.Values.Where(r => r.Files is null && Applies(r)).Select(r => r.RevisionId).Order().Chunk(int.Parse(Properties["MaxExtendedUpdatesPerRequest"], CultureInfo.InvariantCulture)))
        {
            var answer = await WithCookieAsync(WindowsOperation.GetExtendedUpdateInfo, () =>
                List("revisionIDs", "int", part) + "<infoTypes><XmlUpdateFragmentType>Extended</XmlUpdateFragmentType><XmlUpdateFragmentType>LocalizedProperties</XmlUpdateFragmentType></infoTypes>" + List("locales", "string", Locales) + "<GeoId>DEU</GeoId>", ct);
            foreach (var location in answer.Element(Client + "FileLocations")!.Elements()) _urls[Convert.ToHexStringLower(Convert.FromBase64String(location.Element(Client + "FileDigest")!.Value))] = location.Element(Client + "Url")!.Value;
            foreach (var id in Ints(answer, "OutOfScopeRevisionIDs")) Cache.Remove(id);
            foreach (var update in answer.Element(Client + "Updates")!.Elements())
            {
                var id = Int(update, "ID");
                var xml = Fragment(update.Element(Client + "Xml")!.Value);
                if (xml.Element("LocalizedProperties") is { } text) Cache[id] = Cache[id] with { Title = text.Element("Title")!.Value };
                else Cache[id] = Cache[id] with { Files = [.. xml.Descendants("File").Select(f => Convert.ToHexStringLower(Convert.FromBase64String(f.Attribute("Digest")!.Value)))] };
            }
        }
    }

    private static CachedRevision Read(XElement update)
    {
        var core = Fragment(update.Element(Client + "Xml")!.Value);
        var identity = core.Element("UpdateIdentity")!;
        var relations = core.Element("Relationships");
        return WithDeployment(new CachedRevision(Int(update, "ID"), Identity(identity), false, 0, default, null, "")
        {
            InstalledRule = Rule("IsInstalled"), InstallableRule = Rule("IsInstallable"),
            Prerequisites = [.. (relations?.Element("Prerequisites")?.Elements() ?? []).Select(e => (IReadOnlyList<Guid>)[.. e.DescendantsAndSelf("UpdateIdentity").Select(i => Guid.Parse(i.Attribute("UpdateID")!.Value))])],
            Bundled = [.. (relations?.Element("BundledUpdates")?.Elements() ?? []).Select(e => (IReadOnlyList<UpdateIdentity>)[.. e.DescendantsAndSelf("UpdateIdentity").Select(Identity)])],
            Supersedes = [.. (relations?.Element("SupersededUpdates")?.Elements("UpdateIdentity") ?? []).Select(i => Guid.Parse(i.Attribute("UpdateID")!.Value))],
        }, update);

        // Andere Regeln, etwa die sehr großen der Tests, wertet der Nachbau nicht aus.
        XElement? Rule(string name) => core.Element("ApplicabilityRules")?.Element(name) is { } rule && rule.Descendants().Any(e => e.Name.LocalName is "ProductReleaseInstalled" or "DeviceAttribute") ? rule : null;
    }

    private static CachedRevision WithDeployment(CachedRevision revision, XElement update)
    {
        var deployment = update.Element(Client + "Deployment")!;
        return revision with
        {
            IsLeaf = Bool(update, "IsLeaf"), DeploymentId = Int(deployment, "ID"), Action = Enum.Parse<DeploymentAction>(deployment.Element(Client + "Action")!.Value), LastChange = deployment.Element(Client + "LastChangeTime")!.Value,
            Deadline = deployment.Element(Client + "Deadline") is { } deadline ? DateTimeOffset.Parse(deadline.Value, CultureInfo.InvariantCulture) : null,
        };
    }

    // ---- Herunterladen, Installieren, Melden ----

    /// <summary>Lädt alle Dateien eines Updates und seiner Teile in Stücken von einem Megabyte und prüft sie.</summary>
    public async Task<long> DownloadAsync(Guid updateId, CancellationToken ct = default)
    {
        long total = 0;
        foreach (var sha1 in Parts(Find(updateId) ?? throw new WindowsUpdateException(0x80240007, "Das Update ist nicht bekannt.")).SelectMany(r => r.Files ?? []).Distinct())
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            for (long from = 0, length = 1; from < length;)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, _urls[sha1]);
                request.Headers.Range = new RangeHeaderValue(from, from + 1024 * 1024 - 1);
                using var answer = await http.SendAsync(request, ct);
                if (answer.StatusCode != HttpStatusCode.PartialContent) throw new WindowsUpdateException(0x80244019, $"{_urls[sha1]}: {(int)answer.StatusCode}");
                var bytes = await answer.Content.ReadAsByteArrayAsync(ct);
                hash.AppendData(bytes);
                length = answer.Content.Headers.ContentRange!.Length!.Value;
                from += bytes.Length;
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha1) throw new WindowsUpdateException(0x80246002, "Die Prüfsumme stimmt nicht.");
            total++;
        }
        Downloaded.Add(updateId);
        return total;
    }

    /// <summary>Installiert ein Update mit seinen Teilen; ein kumulatives hebt den Stand von Windows.</summary>
    public void Install(Guid updateId)
    {
        foreach (var part in Parts(Find(updateId)!).Reverse().ToList()) // Teile vor dem Bündel
        {
            if (part.InstalledRule?.Elements().SingleOrDefault(e => e.Name.LocalName == "ProductReleaseInstalled") is { } release) Windows = Version.Parse(release.Attribute("Version")!.Value);
            else if (!IsInstalled(part)) Installed.Add(part.Identity.UpdateId);
        }
        Downloaded.Remove(updateId);
        Failed.Remove(updateId);
    }

    /// <summary>
    /// Zustandsmeldung wie nach einer Suche: Ereignisse 147 und 156 mit den Listen benötigter, installierter, geladener und gescheiterter Updates, danach <paramref name="more"/>. Ob Windows Updates,
    /// die es nur feststellen soll, ohne die Einstellung <c>ReportPredeploymentCheck</c> meldet, ist unbekannt; der Nachbau nimmt das Ungünstige an.
    /// </summary>
    public Task ReportAsync(IReadOnlyList<ReportingEvent>? more = null, CancellationToken ct = default)
    {
        var all = Properties.GetValueOrDefault("ReportPredeploymentCheck") == "1";
        var asked = Cache.Values.Where(r => r.Action == DeploymentAction.Install || (all && r.Action == DeploymentAction.PreDeploymentCheck)).ToList();
        var installed = asked.Where(IsInstalled).Select(r => r.Identity.UpdateId).ToList();
        var needed = Needed(DeploymentAction.Install).Concat(all ? Needed(DeploymentAction.PreDeploymentCheck) : []).ToList();
        List<string> misc = ["G=1512.2611.3032.0", "J=944", "c=48"];
        void Add(string tag, IEnumerable<Guid> ids) { if (ids.ToList() is { Count: > 0 } list) misc.Add($"{tag}={string.Join(';', list.Select(id => id.ToString("D").ToUpperInvariant()))}"); }
        Add("U", needed.Where(id => !Downloaded.Contains(id) && !Failed.Contains(id)));
        Add("V", installed);
        Add("h", needed.Where(Downloaded.Contains));
        Add("g", needed.Where(Failed.Contains));
        return SendEventsAsync([Event(WindowsEvents.DetectionFinished), Event(WindowsEvents.Status30) with { MiscData = misc }, .. more ?? []], ct);
    }

    /// <summary>Ein Ereignis dieses Rechners.</summary>
    public ReportingEvent Event(int eventId, Guid? updateId = null, int hresult = 0) => new()
    {
        ClientId = ClientId, EventId = eventId, InstanceId = Guid.NewGuid(), Time = DateTimeOffset.UtcNow, NamespaceId = 1, SourceId = 101, HResult = hresult, AppName = "Test",
        Update = updateId is { } id ? Find(id)?.Identity ?? new UpdateIdentity(id, 1) : null,
    };

    /// <summary>Schickt Ereignisse.</summary>
    public async Task SendEventsAsync(IReadOnlyList<ReportingEvent> events, CancellationToken ct = default)
    {
        var body = new StringBuilder($"<clientTime>{Time(DateTimeOffset.UtcNow)}</clientTime><eventBatch>");
        foreach (var e in events)
        {
            var update = e.Update ?? default;
            body.Append(CultureInfo.InvariantCulture, $"<ReportingEvent><BasicData><TargetID><Sid>{e.ClientId}</Sid></TargetID><SequenceNumber>0</SequenceNumber><TimeAtTarget>{Time(e.Time)}</TimeAtTarget><EventInstanceID>{e.InstanceId}</EventInstanceID>")
                .Append(CultureInfo.InvariantCulture, $"<NamespaceID>1</NamespaceID><EventID>{e.EventId}</EventID><SourceID>{e.SourceId}</SourceID><UpdateID><UpdateID>{update.UpdateId}</UpdateID><RevisionNumber>{update.RevisionNumber}</RevisionNumber></UpdateID>")
                .Append(CultureInfo.InvariantCulture, $"<Win32HResult>{e.HResult}</Win32HResult><AppName>{e.AppName}</AppName></BasicData><ExtendedData>{List("MiscData", "string", e.MiscData)}</ExtendedData><PrivateData/></ReportingEvent>");
        }
        var answer = await WithCookieAsync(WindowsOperation.ReportEventBatch, () => body + "</eventBatch>", ct);
        if (answer.Value != "true") throw new WindowsUpdateException(0x80244FFF, "Die Meldung wurde nicht angenommen.");
    }

    private IEnumerable<CachedRevision> Parts(CachedRevision revision) => revision.Bundled.SelectMany(g => g).SelectMany(id => Cache.Values.Where(r => r.Identity == id)).Where(Applies).SelectMany(Parts).Prepend(revision);

    // ---- Anmeldung und Fehler ----

    /// <summary>Schickt eine Anfrage mit Cookie und tut bei einem Fehler, was MS-WUSP 2.2.2.4 verlangt.</summary>
    private async Task<XElement> WithCookieAsync(WindowsOperation operation, Func<string> body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await CookieAsync(ct);
            try
            {
                var answer = await SendAsync(operation, CookieXml("cookie") + body(), ct);
                var result = operation == WindowsOperation.ReportEventBatch ? answer : answer.Elements().Single();
                if (result.Element(Client + "NewCookie") is { } next) Take(next);
                return result;
            }
            catch (SoapFaultException fault) when (attempt < 5) { await RecoverAsync(fault, ct); }
            catch (SoapFaultException fault) { throw new WindowsUpdateException(0x80244FFF, $"Der Server lehnt immer wieder ab: {fault.Message}"); }
        }
    }

    private async Task CookieAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _config ??= await ConfigAsync(ct);
                if (Cookie is not { Data.Length: > 0 } current || current.Expiration <= DateTimeOffset.UtcNow)
                {
                    if (_authorization is null)
                    {
                        var auth = (await SendAsync(WindowsOperation.GetAuthorizationCookie, $"<clientId>{ClientId}</clientId>{(TargetGroup is null ? "" : $"<targetGroupName>{TargetGroup}</targetGroupName>")}<dnsName>{Name}</dnsName>", ct)).Elements().Single();
                        _authorization = (auth.Element(Simple + "PlugInId")!.Value, auth.Element(Simple + "CookieData")!.Value);
                    }
                    var old = Cookie is { } expired ? CookieXml("oldCookie") : $"<oldCookie><Expiration>{Time(DateTimeOffset.UtcNow)}</Expiration></oldCookie>";
                    var answer = await SendAsync(WindowsOperation.GetCookie, $"<authCookies><AuthorizationCookie><PlugInId>{_authorization.Value.PlugIn}</PlugInId><CookieData>{_authorization.Value.Data}</CookieData></AuthorizationCookie></authCookies>{old}<lastChange>{_config.Value.LastChange}</lastChange><currentTime>{Time(DateTimeOffset.UtcNow)}</currentTime><protocolVersion>{ProtocolVersion}</protocolVersion>", ct);
                    Take(answer.Elements().Single());
                }
                if (_config.Value.Registration && !_registered) await RegisterAsync(ct);
                return;
            }
            catch (SoapFaultException fault) when (attempt < 5) { await RecoverAsync(fault, ct); }
            catch (SoapFaultException fault) { throw new WindowsUpdateException(0x80244FFF, $"Der Server lehnt immer wieder ab: {fault.Message}"); }
        }
    }

    private async Task RecoverAsync(SoapFaultException fault, CancellationToken ct)
    {
        switch (fault.Code)
        {
            case ClientFaultCode.ConfigChanged:
                _config = null;
                Expire();
                break;
            case ClientFaultCode.CookieExpired or ClientFaultCode.InvalidAuthorizationCookie:
                Expire();
                break;
            case ClientFaultCode.RegistrationRequired:
                _registered = false;
                break;
            case ClientFaultCode.InvalidCookie or ClientFaultCode.ServerChanged:
                _config = null;
                if (KeepsRejectedCookie) Expire();
                else (Cookie, _authorization) = (null, null);
                await CookieAsync(ct);
                await RefreshCacheAsync(ct);
                break;
            case ClientFaultCode.ServerBusy: throw new WindowsUpdateException(0x80244016, fault.Message);
            default: throw new WindowsUpdateException(0x80244007, fault.Message);
        }

        void Expire()
        {
            _authorization = null;
            if (Cookie is { } cookie) Cookie = cookie with { Expiration = default };
        }
    }

    private async Task RefreshCacheAsync(CancellationToken ct)
    {
        if (Cache.Count == 0) return;
        var body = "<globalIDs>" + string.Concat(Cache.Values.Select(r => $"<UpdateIdentity><UpdateID>{r.Identity.UpdateId}</UpdateID><RevisionNumber>{r.Identity.RevisionNumber}</RevisionNumber></UpdateIdentity>")) + "</globalIDs>";
        var answer = await SendAsync(WindowsOperation.RefreshCache, CookieXml("cookie") + body, ct);
        var known = Cache.Values.ToDictionary(r => r.Identity);
        Cache.Clear();
        foreach (var result in answer.Elements().Single().Elements())
        {
            var global = result.Element(Client + "GlobalID")!;
            var revision = known[new UpdateIdentity(Guid.Parse(global.Element(Client + "UpdateID")!.Value), Int(global, "RevisionNumber"))] with { RevisionId = Int(result, "RevisionID") };
            Cache.Add(revision.RevisionId, WithDeployment(revision, result));
        }
    }

    private async Task<(string, bool, Dictionary<string, string>)> ConfigAsync(CancellationToken ct)
    {
        var config = (await SendAsync(WindowsOperation.GetConfig, $"<protocolVersion>{ProtocolVersion}</protocolVersion>", ct)).Elements().Single();
        var plugIn = config.Element(Client + "AuthInfo")!.Elements().Single();
        if (plugIn.Element(Client + "PlugInID")!.Value != "SimpleTargeting" || plugIn.Element(Client + "ServiceUrl")!.Value != "SimpleAuthWebService/SimpleAuth.asmx") throw new WindowsUpdateException(0x80244011, "Unbekanntes Anmeldeverfahren.");
        return (config.Element(Client + "LastChange")!.Value, Bool(config, "IsRegistrationRequired"), config.Element(Client + "Properties")!.Elements().ToDictionary(p => p.Element(Client + "Name")!.Value, p => p.Element(Client + "Value")!.Value));
    }

    private async Task RegisterAsync(CancellationToken ct)
    {
        await SendAsync(WindowsOperation.RegisterComputer, CookieXml("cookie") + $"<computerInfo><DnsName>{Name}</DnsName><OSMajorVersion>10</OSMajorVersion><OSMinorVersion>0</OSMinorVersion><OSBuildNumber>{Windows.Build}</OSBuildNumber><OSLocale>de-DE</OSLocale><ComputerManufacturer>Example</ComputerManufacturer><ComputerModel>Panel PC</ComputerModel><ProcessorArchitecture>AMD64</ProcessorArchitecture><OldProductType>1</OldProductType><NewProductType>48</NewProductType><ClientVersionMajorNumber>1512</ClientVersionMajorNumber><ClientVersionMinorNumber>2611</ClientVersionMinorNumber><ClientVersionBuildNumber>3032</ClientVersionBuildNumber><ClientVersionQfeNumber>0</ClientVersionQfeNumber><OSDescription>Windows 10 Pro</OSDescription></computerInfo>", ct);
        _registered = true;
    }

    private async Task<XElement> SendAsync(WindowsOperation operation, string body, CancellationToken ct)
    {
        Calls.Add(operation.ToString());
        using var request = Request(operation, body);
        using var answer = await http.SendAsync(request, ct);
        var text = await answer.Content.ReadAsStringAsync(ct);
        if (answer.StatusCode == HttpStatusCode.OK) return XDocument.Parse(text).Root!.Element(Soap + "Body")!.Elements().Single();
        if (answer.StatusCode != HttpStatusCode.InternalServerError || text.Length == 0) throw new WindowsUpdateException(0x8024402B, $"{operation}: Status {(int)answer.StatusCode}");
        var fault = XDocument.Parse(text).Root!.Element(Soap + "Body")!.Element(Soap + "Fault");
        if (!Enum.TryParse<ClientFaultCode>(fault?.Element("detail")?.Element("ErrorCode")?.Value, out var code)) throw new WindowsUpdateException(0x80244008, "Der Fehler des Servers ist nicht lesbar.");
        Calls[^1] += "!" + code;
        throw new SoapFaultException(code, $"{operation}: {code} {fault!.Element("detail")!.Element("Message")?.Value}");
    }

    /// <summary>Eine Anfrage, wie Windows sie schickt.</summary>
    public static HttpRequestMessage Request(WindowsOperation operation, string body)
    {
        var path = operation.Service() switch { WindowsService.SimpleAuth => "SimpleAuthWebService/SimpleAuth.asmx", WindowsService.Reporting => "ReportingWebService/ReportingWebService.asmx", _ => "ClientWebService/client.asmx" };
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent($"<s:Envelope xmlns:s=\"{Soap}\"><s:Body><{operation} xmlns=\"{operation.Namespace()}\">{body}</{operation}></s:Body></s:Envelope>", Encoding.UTF8, "text/xml") };
        request.Headers.Add("SOAPAction", $"\"{operation.Action()}\"");
        return request;
    }

    private void Take(XElement cookie) => Cookie = (DateTimeOffset.Parse(cookie.Element(Client + "Expiration")!.Value, CultureInfo.InvariantCulture), cookie.Element(Client + "EncryptedData")!.Value);

    private string CookieXml(string element) => $"<{element}><Expiration>{Time(Cookie!.Value.Expiration)}</Expiration><EncryptedData>{Cookie.Value.Data}</EncryptedData></{element}>";

    private static XElement Fragment(string xml) => XElement.Parse($"<x xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">{xml}</x>");

    private static UpdateIdentity Identity(XElement e) => new(Guid.Parse(e.Attribute("UpdateID")!.Value), int.Parse(e.Attribute("RevisionNumber")!.Value, CultureInfo.InvariantCulture));

    private static string List<T>(string name, string item, IEnumerable<T> values) => $"<{name}>{string.Concat(values.Select(v => $"<{item}>{SecurityElement.Escape(Convert.ToString(v, CultureInfo.InvariantCulture))}</{item}>"))}</{name}>";

    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private static int Int(XElement e, string name) => int.Parse(e.Element(Client + name)!.Value, CultureInfo.InvariantCulture);

    private static bool Bool(XElement e, string name) => e.Element(Client + name)!.Value == "true";

    private static IEnumerable<int> Ints(XElement e, string name) => e.Element(Client + name)?.Elements().Select(i => int.Parse(i.Value, CultureInfo.InvariantCulture)) ?? [];

    private sealed class SoapFaultException(ClientFaultCode code, string message) : Exception(message)
    {
        public ClientFaultCode Code { get; } = code;
    }
}
