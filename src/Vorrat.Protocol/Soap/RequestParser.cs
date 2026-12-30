// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>
/// Liest den Inhalt der Anfragen und prüft die Pflichtangaben nach MS-WUSP 3.1.5. Die Reihenfolge der Elemente ist beim Lesen gleichgültig.
/// </summary>
internal sealed class RequestParser(SoapCursor cursor, ProtocolLimits limits)
{
    private const int MaxNameLength = 255;
    private const int MaxLocaleLength = 85; // LOCALE_NAME_MAX_LENGTH

    public ProtocolRequest Read(WindowsOperation operation) => operation switch
    {
        WindowsOperation.GetConfig => GetConfig(),
        WindowsOperation.GetConfig2 => GetConfig2(),
        WindowsOperation.GetCookie => GetCookie(),
        WindowsOperation.RegisterComputer => RegisterComputer(),
        WindowsOperation.StartCategoryScan => StartCategoryScan(),
        WindowsOperation.SyncUpdates => SyncUpdates(),
        WindowsOperation.RefreshCache => RefreshCache(),
        WindowsOperation.GetExtendedUpdateInfo => GetExtendedUpdateInfo(),
        WindowsOperation.GetExtendedUpdateInfo2 => GetExtendedUpdateInfo2(),
        WindowsOperation.GetFileLocations => GetFileLocations(),
        WindowsOperation.GetAuthorizationCookie => GetAuthorizationCookie(),
        WindowsOperation.ReportEventBatch => ReportEventBatch(),
        WindowsOperation.ReportEventBatch2 => ReportEventBatch2(),
        _ => throw cursor.Invalid("SOAPAction"),
    };

    private GetConfigRequest GetConfig()
    {
        string? version = null;
        cursor.Children(name => name == "protocolVersion" && Set(out version, cursor.Text(MaxNameLength)));
        return new GetConfigRequest(version);
    }

    private GetConfig2Request GetConfig2()
    {
        string? protocol = null, processor = null;
        Version? client = null, os = null;
        cursor.Children(name => name == "clientConfiguration" && Do(() => cursor.Children(field => field switch
        {
            "ProtocolVersion" => Set(out protocol, cursor.Text(MaxNameLength)),
            "ProcessorArchitecture" => Set(out processor, cursor.Text(MaxNameLength)),
            "ClientVersion" => Set(out client, VersionOf("MajorVersion", "MinorVersion", "BuildNumber")),
            "OSVersion" => Set(out os, VersionOf("MajorVersion", "MinorVersion", "BuildNumber")),
            _ => false,
        })));
        return new GetConfig2Request(protocol, processor, client, os);
    }

    private GetAuthorizationCookieRequest GetAuthorizationCookie()
    {
        string? client = null, group = null, dns = null;
        cursor.Children(name => name switch
        {
            "clientId" => Set(out client, cursor.Text(MaxNameLength)),
            "targetGroupName" => Set(out group, cursor.Text()),
            "dnsName" => Set(out dns, cursor.Text(MaxNameLength)),
            _ => false,
        });
        return new GetAuthorizationCookieRequest(Required(client, "clientId"), string.IsNullOrWhiteSpace(group) ? null : group, Required(dns, "dnsName"));
    }

    private GetCookieRequest GetCookie()
    {
        List<AuthorizationCookie>? auth = null;
        ClientCookie? old = null;
        DateTimeOffset? change = null, now = null;
        string? version = null;
        cursor.Children(name => name switch
        {
            "authCookies" => Set(out auth, cursor.List("AuthorizationCookie", 8, Authorization)),
            "oldCookie" => Set(out old, Cookie()),
            "lastChange" => Set(out change, cursor.Time()),
            "currentTime" => Set(out now, cursor.Time()),
            "protocolVersion" => Set(out version, cursor.Text(MaxNameLength)),
            _ => false,
        });
        if (auth is not { Count: > 0 }) throw new ProtocolException(ClientFaultCode.InvalidAuthorizationCookie, null, cursor.Operation);
        return new GetCookieRequest(auth, old, change ?? throw cursor.Invalid("lastChange"), now ?? throw cursor.Invalid("currentTime"), version);
    }

    private RegisterComputerRequest RegisterComputer()
    {
        ClientCookie? cookie = null;
        ComputerInfo? computer = null;
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "computerInfo" => Set(out computer, Computer()),
            _ => false,
        });
        return new RegisterComputerRequest(Valid(cookie), computer ?? throw cursor.Invalid("computerInfo"));
    }

    private ComputerInfo Computer()
    {
        Dictionary<string, string> texts = [];
        Dictionary<string, int> numbers = [];
        DateTimeOffset? bios = null;
        cursor.Children(name => name switch
        {
            "DnsName" or "OSLocale" or "ComputerManufacturer" or "ComputerModel" or "BiosVersion" or "BiosName" or "ProcessorArchitecture" or "OSDescription" or "OEM" or "DeviceType" or "FirmwareVersion" or "MobileOperator"
                => Do(() => { if (cursor.Text(1024) is { Length: > 0 } text) texts[name] = text; }),
            "OSMajorVersion" or "OSMinorVersion" or "OSBuildNumber" or "OSServicePackMajorNumber" or "OSServicePackMinorNumber" or "SuiteMask" or "OldProductType" or "NewProductType" or "SystemMetrics"
                or "ClientVersionMajorNumber" or "ClientVersionMinorNumber" or "ClientVersionBuildNumber" or "ClientVersionQfeNumber" => Do(() => numbers[name] = cursor.Int()),
            "BiosReleaseDate" => Set(out bios, cursor.Time()),
            _ => false,
        });
        int Number(string name) => numbers.GetValueOrDefault(name);
        if (Text("DnsName") is not { Length: <= MaxNameLength } dns) throw cursor.Invalid("DnsName");
        return new ComputerInfo
        {
            DnsName = dns,
            OsMajorVersion = Number("OSMajorVersion"), OsMinorVersion = Number("OSMinorVersion"), OsBuildNumber = Number("OSBuildNumber"),
            OsServicePackMajor = Number("OSServicePackMajorNumber"), OsServicePackMinor = Number("OSServicePackMinorNumber"),
            OsLocale = Text("OSLocale"), OsDescription = Text("OSDescription"), Manufacturer = Text("ComputerManufacturer"), Model = Text("ComputerModel"),
            BiosVersion = Text("BiosVersion"), BiosName = Text("BiosName"), BiosReleaseDate = bios, ProcessorArchitecture = Text("ProcessorArchitecture"),
            SuiteMask = Number("SuiteMask"), OldProductType = Number("OldProductType"), NewProductType = Number("NewProductType"), SystemMetrics = Number("SystemMetrics"),
            ClientVersion = VersionFrom(Number("ClientVersionMajorNumber"), Number("ClientVersionMinorNumber"), Number("ClientVersionBuildNumber"), Number("ClientVersionQfeNumber")),
            Oem = Text("OEM"), DeviceType = Text("DeviceType"), FirmwareVersion = Text("FirmwareVersion"), MobileOperator = Text("MobileOperator"),
        };
        string? Text(string name) => texts.GetValueOrDefault(name);
    }

    private StartCategoryScanRequest StartCategoryScan()
    {
        List<CategoryRelationship>? categories = null;
        cursor.Children(name => name == "requestedCategories" && Set(out categories, cursor.List("CategoryRelationship", limits.MaxSmallList, () =>
        {
            int? group = null;
            Guid? category = null;
            cursor.Children(field => field switch
            {
                "IndexOfAndGroup" => Set(out group, cursor.Int()),
                "CategoryId" => Set(out category, cursor.Guid()),
                _ => false,
            });
            return new CategoryRelationship(group ?? throw cursor.Invalid("IndexOfAndGroup"), category ?? throw cursor.Invalid("CategoryId"));
        })));
        return new StartCategoryScanRequest(categories ?? throw cursor.Invalid("requestedCategories"));
    }

    private SyncUpdatesRequest SyncUpdates()
    {
        ClientCookie? cookie = null;
        SyncUpdatesRequest? request = null;
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "parameters" => Set(out request, Parameters()),
            _ => false,
        });
        var valid = Valid(cookie);
        return (request ?? throw cursor.Invalid("parameters")) with { Cookie = valid };
    }

    private SyncUpdatesRequest Parameters()
    {
        List<int> installed = [], other = [], drivers = [];
        List<Guid> categories = [];
        Dictionary<string, string> attributes = [];
        bool skipSoftware = false, twoGroups = false, hasDevices = false;
        var devices = 0;
        cursor.Children(name => name switch
        {
            "InstalledNonLeafUpdateIDs" => Set(out installed, Ints(limits.MaxCachedUpdates)),
            "OtherCachedUpdateIDs" => Set(out other, Ints(limits.MaxCachedUpdates)),
            "CachedDriverIDs" => Set(out drivers, Ints(limits.MaxCachedUpdates)),
            "SkipSoftwareSync" => Set(out skipSoftware, cursor.Bool()),
            "NeedTwoGroupOutOfScopeUpdates" => Set(out twoGroups, cursor.Bool()),
            "SystemSpec" => Do(() =>
            {
                hasDevices = !cursor.IsNil();
                cursor.Children(item => item == "Device" && Do(() => { devices++; cursor.Skip(); }), repeats: true);
            }),
            "FilterCategoryIds" => Set(out categories, cursor.List("CategoryIdentifier", limits.MaxSmallList, () =>
            {
                Guid? id = null;
                cursor.Children(field => field == "Id" && Set(out id, cursor.Guid()));
                return id ?? throw cursor.Invalid("FilterCategoryIds");
            })),
            "ProductsParameters" => Do(() => cursor.Children(field => field == "DeviceAttributes" && Set(out attributes, Attributes(cursor.LongText())))),
            _ => false,
        });
        if (hasDevices && !skipSoftware) throw cursor.Invalid("SystemSpec"); // MS-WUSP 3.1.5.7
        return new SyncUpdatesRequest(new ClientCookie(default, default))
        {
            InstalledNonLeafUpdateIds = installed, OtherCachedUpdateIds = other, CachedDriverIds = drivers, SkipSoftwareSync = skipSoftware, DeviceCount = devices,
            FilterCategoryIds = categories, NeedTwoGroupOutOfScopeUpdates = twoGroups, DeviceAttributes = attributes,
        };
    }

    /// <summary>Zerlegt <c>Name=Wert;Name=Wert;</c>. Kein Teil der Spezifikation: Was nicht passt, fällt weg, statt den Abgleich zu verhindern.</summary>
    private static Dictionary<string, string> Attributes(string text)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (var part in text.AsSpan().Split(';'))
        {
            var pair = text.AsSpan()[part];
            var at = pair.IndexOf('=');
            if (at is <= 0 or > 64 || pair.Length > 512 || result.Count >= 512) continue;
            result.TryAdd(pair[..at].ToString(), pair[(at + 1)..].ToString());
        }
        return result;
    }

    private RefreshCacheRequest RefreshCache()
    {
        ClientCookie? cookie = null;
        List<UpdateIdentity>? updates = null;
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "globalIDs" => Set(out updates, cursor.List("UpdateIdentity", limits.MaxCachedUpdates, Identity)),
            _ => false,
        });
        return new RefreshCacheRequest(Valid(cookie), updates ?? throw cursor.Invalid("globalIDs"));
    }

    private GetExtendedUpdateInfoRequest GetExtendedUpdateInfo()
    {
        ClientCookie? cookie = null;
        List<int>? revisions = null;
        List<XmlUpdateFragmentType>? types = null;
        List<string>? locales = null;
        string? geo = null;
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "revisionIDs" => Set(out revisions, Ints(limits.MaxExtendedUpdates)),
            "infoTypes" => Set(out types, InfoTypes()),
            "locales" => Set(out locales, Locales()),
            "GeoId" => Set(out geo, cursor.Text(16)),
            _ => false,
        });
        var valid = Valid(cookie);
        if (types is null) throw cursor.Invalid("infoTypes");
        if (locales is null && (types.Contains(XmlUpdateFragmentType.Eula) || types.Contains(XmlUpdateFragmentType.LocalizedProperties))) throw cursor.Invalid("locales");
        return new GetExtendedUpdateInfoRequest(valid, revisions ?? throw cursor.Invalid("revisionIDs"), types, locales ?? [], string.IsNullOrEmpty(geo) ? null : geo);
    }

    private GetExtendedUpdateInfo2Request GetExtendedUpdateInfo2()
    {
        ClientCookie? cookie = null;
        List<UpdateIdentity>? updates = null;
        List<XmlUpdateFragmentType> types = [];
        List<string> locales = [];
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "updateIDs" => Set(out updates, cursor.List("UpdateIdentity", limits.MaxExtendedUpdates, Identity)),
            "infoTypes" => Set(out types, InfoTypes()),
            "locales" => Set(out locales, Locales()),
            _ => false,
        });
        return new GetExtendedUpdateInfo2Request(Valid(cookie), updates ?? throw cursor.Invalid("updateIDs"), types, locales);
    }

    private GetFileLocationsRequest GetFileLocations()
    {
        ClientCookie? cookie = null;
        List<ReadOnlyMemory<byte>>? digests = null;
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "fileDigests" => Set(out digests, cursor.List("base64Binary", limits.MaxFileDigests, () => cursor.Bytes(20) is { Length: 20 } sha1 ? new ReadOnlyMemory<byte>(sha1) : throw cursor.Invalid("fileDigests"))),
            _ => false,
        });
        return new GetFileLocationsRequest(Valid(cookie), digests ?? throw cursor.Invalid("fileDigests"));
    }

    private ReportEventBatchRequest ReportEventBatch()
    {
        ClientCookie? cookie = null;
        DateTimeOffset? time = null;
        List<ReportingEvent>? events = null;
        cursor.Children(name => name switch
        {
            "cookie" => Set(out cookie, Cookie()),
            "clientTime" => Set(out time, cursor.Time()),
            "eventBatch" => Set(out events, cursor.List("ReportingEvent", limits.MaxEvents, Event)),
            _ => false,
        });
        return new ReportEventBatchRequest(Valid(cookie), time ?? throw cursor.Invalid("clientTime"), events ?? throw cursor.Invalid("eventBatch"));
    }

    private ReportEventBatch2Request ReportEventBatch2()
    {
        string? computer = null;
        DateTimeOffset? time = null;
        List<ReportingEvent>? events = null;
        cursor.Children(name => name switch
        {
            "computerId" => Set(out computer, cursor.Text(MaxNameLength)),
            "clientTime" => Set(out time, cursor.Time()),
            "eventBatch" => Set(out events, cursor.List("ReportingEvent", limits.MaxEvents, Event)),
            _ => false,
        });
        return new ReportEventBatch2Request(Required(computer, "computerId"), time ?? throw cursor.Invalid("clientTime"), events ?? throw cursor.Invalid("eventBatch"));
    }

    private ReportingEvent Event()
    {
        string? client = null, app = null, device = null;
        DateTimeOffset? time = null;
        Guid? instance = null;
        int? number = null;
        int space = 0, source = 0, result = 0;
        UpdateIdentity? update = null;
        List<string> replacements = [], misc = [];
        Version? os = null;
        cursor.Children(part => part switch
        {
            "BasicData" => Do(() => cursor.Children(name => name switch
            {
                "TargetID" => Do(() => cursor.Children(field => field == "Sid" && Set(out client, cursor.Text(MaxNameLength)))),
                "TimeAtTarget" => Set(out time, cursor.Time()),
                "EventInstanceID" => Set(out instance, cursor.Guid()),
                "NamespaceID" => Set(out space, cursor.Int()),
                "EventID" => Set(out number, cursor.Int()),
                "SourceID" => Set(out source, cursor.Int()),
                "UpdateID" => Set(out update, Identity()),
                "Win32HResult" => Set(out result, cursor.Int()),
                "AppName" => Set(out app, cursor.Text()),
                _ => false,
            })),
            "ExtendedData" => Do(() => cursor.Children(name => name switch
            {
                "ReplacementStrings" => Set(out replacements, Strings(limits.MaxLongTextLength)),
                "MiscData" => Set(out misc, Strings(limits.MaxLongTextLength)),
                "OSVersion" => Set(out os, VersionOf("Major", "Minor", "Build", "Revision")),
                "DeviceID" => Set(out device, cursor.Text()),
                _ => false,
            })),
            _ => false,
        });
        return new ReportingEvent
        {
            ClientId = client, Time = time ?? throw cursor.Invalid("TimeAtTarget"), InstanceId = instance ?? throw cursor.Invalid("EventInstanceID"), NamespaceId = space,
            EventId = number ?? throw cursor.Invalid("EventID"), SourceId = source, Update = update?.UpdateId == Guid.Empty ? null : update, HResult = result, AppName = app,
            ReplacementStrings = replacements, MiscData = misc, OsVersion = os, DeviceId = string.IsNullOrEmpty(device) ? null : device,
        };
    }

    private ClientCookie? Cookie()
    {
        if (cursor.IsNil()) { cursor.Skip(); return null; }
        DateTimeOffset expiration = default;
        byte[] data = [];
        cursor.Children(name => name switch
        {
            "Expiration" => Set(out expiration, cursor.Time()),
            "EncryptedData" => Set(out data, cursor.Bytes(limits.MaxCookieBytes)),
            _ => false,
        });
        return new ClientCookie(expiration, data);
    }

    private ClientCookie Valid(ClientCookie? cookie) => cookie is { Data.Length: > 0 } ? cookie : throw new ProtocolException(ClientFaultCode.InvalidCookie, null, cursor.Operation);

    private AuthorizationCookie Authorization()
    {
        string? plugIn = null;
        byte[] data = [];
        cursor.Children(name => name switch
        {
            "PlugInId" => Set(out plugIn, cursor.Text(MaxNameLength)),
            "CookieData" => Set(out data, cursor.Bytes(limits.MaxCookieBytes)),
            _ => false,
        });
        return new AuthorizationCookie(plugIn ?? "", data);
    }

    private UpdateIdentity Identity()
    {
        Guid? id = null;
        int? revision = null;
        cursor.Children(name => name switch
        {
            "UpdateID" => Set(out id, cursor.Guid()),
            "RevisionNumber" => Set(out revision, cursor.Int()),
            _ => false,
        });
        return new UpdateIdentity(id ?? throw cursor.Invalid("UpdateID"), revision ?? throw cursor.Invalid("RevisionNumber"));
    }

    private Version VersionOf(params string[] names)
    {
        var parts = new int[4];
        cursor.Children(name => Array.IndexOf(names, name) is var at and >= 0 && Do(() => parts[at] = cursor.Int()));
        return names.Length == 4 ? VersionFrom(parts[0], parts[1], parts[2], parts[3]) : new Version(NotNegative(parts[0]), NotNegative(parts[1]), NotNegative(parts[2]));
    }

    private Version VersionFrom(int major, int minor, int build, int revision) => new(NotNegative(major), NotNegative(minor), NotNegative(build), NotNegative(revision));

    private int NotNegative(int value) => value >= 0 ? value : throw cursor.Invalid();

    private List<int> Ints(int max) => cursor.List("int", max, cursor.Int);

    private List<string> Strings(int maxLength) => cursor.List("string", limits.MaxSmallList, () => cursor.Text(maxLength) ?? "");

    private List<string> Locales() => cursor.List("string", limits.MaxSmallList, () => cursor.Text(MaxLocaleLength) ?? "");

    private List<XmlUpdateFragmentType> InfoTypes()
    {
        // Neuere Rechner fordern auch Arten an, die in keiner Spezifikation stehen: auslassen statt ablehnen.
        var names = cursor.List("XmlUpdateFragmentType", limits.MaxSmallList, () => cursor.Text(MaxNameLength) ?? "");
        return [.. Enum.GetValues<XmlUpdateFragmentType>().Where(type => names.Contains(type.ToString()))];
    }

    private string Required(string? value, string name) => string.IsNullOrWhiteSpace(value) ? throw cursor.Invalid(name) : value;

    private static bool Set<T>(out T target, T value) { target = value; return true; }

    private static bool Do(Action action) { action(); return true; }
}
