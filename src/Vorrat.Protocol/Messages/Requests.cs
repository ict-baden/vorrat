// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>Gelesene Anfrage eines Windows-Rechners. Pflichtangaben nach MS-WUSP 3.1.5 sind geprüft, der Inhalt der Cookies nicht.</summary>
/// <param name="Operation">Aufgerufene Funktion.</param>
public abstract record ProtocolRequest(WindowsOperation Operation);

/// <summary>Einstellungen des Servers abrufen.</summary>
/// <param name="ProtocolVersion">Protokollfassung des Rechners, z. B. <c>2.90</c>.</param>
public sealed record GetConfigRequest(string? ProtocolVersion) : ProtocolRequest(WindowsOperation.GetConfig);

/// <summary>Einstellungen des Servers abrufen, mit Angaben zum Rechner. Nicht in der Spezifikation; so beobachtet an Windows 11 26H2.</summary>
/// <param name="ProtocolVersion">Protokollfassung des Rechners.</param>
/// <param name="ProcessorArchitecture">Prozessor, z. B. <c>Amd64Compatible</c>.</param>
/// <param name="ClientVersion">Fassung des Update-Dienstes.</param>
/// <param name="OsVersion">Fassung von Windows.</param>
public sealed record GetConfig2Request(string? ProtocolVersion, string? ProcessorArchitecture, Version? ClientVersion, Version? OsVersion) : ProtocolRequest(WindowsOperation.GetConfig2);

/// <summary>Anmeldecookie abrufen.</summary>
/// <param name="ClientId">Kennung des Rechners (<c>SusClientId</c>).</param>
/// <param name="TargetGroupName">Zielgruppe aus der Richtlinie des Rechners; unbestätigte Angabe.</param>
/// <param name="DnsName">Name des Rechners.</param>
public sealed record GetAuthorizationCookieRequest(string ClientId, string? TargetGroupName, string DnsName) : ProtocolRequest(WindowsOperation.GetAuthorizationCookie);

/// <summary>Cookie abrufen oder erneuern.</summary>
/// <param name="AuthCookies">Anmeldecookies, eines je Verfahren aus <c>GetConfig</c>.</param>
/// <param name="OldCookie">Bisheriges Cookie, oft abgelaufen oder ohne Inhalt.</param>
/// <param name="LastChange">Stand der Einstellungen, den der Rechner kennt.</param>
/// <param name="CurrentTime">Uhrzeit des Rechners.</param>
/// <param name="ProtocolVersion">Protokollfassung des Rechners.</param>
public sealed record GetCookieRequest(IReadOnlyList<AuthorizationCookie> AuthCookies, ClientCookie? OldCookie, DateTimeOffset LastChange, DateTimeOffset CurrentTime, string? ProtocolVersion) : ProtocolRequest(WindowsOperation.GetCookie);

/// <summary>Angaben eines Rechners über sich (MS-WUSP 2.2.2.2.3). Alles unbestätigt.</summary>
public sealed record ComputerInfo
{
    /// <summary>Name im Netz.</summary>
    public required string DnsName { get; init; }

    /// <summary>Windows-Hauptversion.</summary>
    public int OsMajorVersion { get; init; }

    /// <summary>Windows-Nebenversion.</summary>
    public int OsMinorVersion { get; init; }

    /// <summary>Windows-Buildnummer.</summary>
    public int OsBuildNumber { get; init; }

    /// <summary>Service Pack.</summary>
    public int OsServicePackMajor { get; init; }

    /// <summary>Service Pack, Nebennummer.</summary>
    public int OsServicePackMinor { get; init; }

    /// <summary>Sprache von Windows, z. B. <c>de-DE</c>.</summary>
    public string? OsLocale { get; init; }

    /// <summary>Bezeichnung von Windows. Windows 11 nennt sich hier „Windows 10“; maßgeblich ist <see cref="OsBuildNumber"/>.</summary>
    public string? OsDescription { get; init; }

    /// <summary>Hersteller.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Modell.</summary>
    public string? Model { get; init; }

    /// <summary>BIOS-Fassung.</summary>
    public string? BiosVersion { get; init; }

    /// <summary>BIOS-Name.</summary>
    public string? BiosName { get; init; }

    /// <summary>Datum des BIOS.</summary>
    public DateTimeOffset? BiosReleaseDate { get; init; }

    /// <summary>Prozessor, z. B. <c>AMD64</c>.</summary>
    public string? ProcessorArchitecture { get; init; }

    /// <summary>Merkmale der Windows-Ausgabe.</summary>
    public int SuiteMask { get; init; }

    /// <summary>Produktart: 1 Arbeitsplatz, 2 Domänencontroller, 3 Server.</summary>
    public int OldProductType { get; init; }

    /// <summary>Ausgabe von Windows, z. B. 48 für Pro.</summary>
    public int NewProductType { get; init; }

    /// <summary>Weitere Merkmale.</summary>
    public int SystemMetrics { get; init; }

    /// <summary>Fassung des Update-Dienstes.</summary>
    public required Version ClientVersion { get; init; }

    /// <summary>Hersteller laut Gerät.</summary>
    public string? Oem { get; init; }

    /// <summary>Modell laut Gerät.</summary>
    public string? DeviceType { get; init; }

    /// <summary>Firmware.</summary>
    public string? FirmwareVersion { get; init; }

    /// <summary>Mobilfunkanbieter.</summary>
    public string? MobileOperator { get; init; }
}

/// <summary>Der Rechner stellt sich vor.</summary>
/// <param name="Cookie">Cookie.</param>
/// <param name="Computer">Angaben.</param>
public sealed record RegisterComputerRequest(ClientCookie Cookie, ComputerInfo Computer) : ProtocolRequest(WindowsOperation.RegisterComputer);

/// <summary>Kategorie in einer Anfrage nach <c>StartCategoryScan</c>.</summary>
/// <param name="AndGroup">Kategorien derselben Gruppe gelten gemeinsam, Gruppen untereinander wahlweise.</param>
/// <param name="CategoryId">Kategorie.</param>
public readonly record struct CategoryRelationship(int AndGroup, Guid CategoryId);

/// <summary>Abgleich auf Kategorien beschränken. Kommt ohne Cookie.</summary>
/// <param name="Categories">Gewünschte Kategorien.</param>
public sealed record StartCategoryScanRequest(IReadOnlyList<CategoryRelationship> Categories) : ProtocolRequest(WindowsOperation.StartCategoryScan);

/// <summary>Abgleich der Metadaten (MS-WUSP 2.2.2.2.4 und 3.1.5.7).</summary>
/// <param name="Cookie">Cookie.</param>
public sealed record SyncUpdatesRequest(ClientCookie Cookie) : ProtocolRequest(WindowsOperation.SyncUpdates)
{
    /// <summary>Installierte Revisionen, von denen andere abhängen.</summary>
    public IReadOnlyList<int> InstalledNonLeafUpdateIds { get; init; } = [];

    /// <summary>Übrige Revisionen, die der Rechner schon kennt.</summary>
    public IReadOnlyList<int> OtherCachedUpdateIds { get; init; } = [];

    /// <summary>Treiber, die der Rechner schon kennt.</summary>
    public IReadOnlyList<int> CachedDriverIds { get; init; } = [];

    /// <summary>Treiberdurchlauf statt Softwaredurchlauf.</summary>
    public bool SkipSoftwareSync { get; init; }

    /// <summary>Zahl der Geräte in der Anfrage. Die Geräte selbst werden geprüft und übergangen, weil Vorrat keine Treiber verteilt.</summary>
    public int DeviceCount { get; init; }

    /// <summary>Nur Updates dieser Kategorien; leer ohne Einschränkung.</summary>
    public IReadOnlyList<Guid> FilterCategoryIds { get; init; } = [];

    /// <summary>Der Rechner möchte „nicht mehr angeboten“ und „noch angeboten, aber außerhalb der Kategorien“ getrennt haben.</summary>
    public bool NeedTwoGroupOutOfScopeUpdates { get; init; }

    /// <summary>
    /// Geräteeigenschaften, wie Windows sie unaufgefordert mitschickt, z. B. <c>OSVersion</c> (genaue Fassung von Windows). Nicht in der
    /// Spezifikation. Enthält auch Angaben wie die Mandantenkennung: nur einzelne, benötigte Werte aufheben, nie alle.
    /// </summary>
    public IReadOnlyDictionary<string, string> DeviceAttributes { get; init; } = new Dictionary<string, string>();
}

/// <summary>Kennungen nach einem Serverwechsel neu zuordnen.</summary>
/// <param name="Cookie">Cookie.</param>
/// <param name="Updates">Revisionen, die der Rechner kennt.</param>
public sealed record RefreshCacheRequest(ClientCookie Cookie, IReadOnlyList<UpdateIdentity> Updates) : ProtocolRequest(WindowsOperation.RefreshCache);

/// <summary>Weitere Metadaten und Dateiorte abrufen.</summary>
/// <param name="Cookie">Cookie.</param>
/// <param name="RevisionIds">Revisionen.</param>
/// <param name="InfoTypes">Gewünschte Teile; unbekannte Arten sind schon ausgelassen.</param>
/// <param name="Locales">Gewünschte Sprachen in der Reihenfolge des Rechners, z. B. <c>de-DE</c>, <c>de</c>, <c>en-US</c>.</param>
/// <param name="GeoId">Land nach ISO 3166 für die Lizenzbedingungen.</param>
public sealed record GetExtendedUpdateInfoRequest(ClientCookie Cookie, IReadOnlyList<int> RevisionIds, IReadOnlyList<XmlUpdateFragmentType> InfoTypes, IReadOnlyList<string> Locales, string? GeoId) : ProtocolRequest(WindowsOperation.GetExtendedUpdateInfo);

/// <summary>Angaben zu verschlüsselten Dateien abrufen.</summary>
/// <param name="Cookie">Cookie.</param>
/// <param name="Updates">Revisionen.</param>
/// <param name="InfoTypes">Gewünschte Teile; unbekannte Arten sind schon ausgelassen.</param>
/// <param name="Locales">Gewünschte Sprachen.</param>
public sealed record GetExtendedUpdateInfo2Request(ClientCookie Cookie, IReadOnlyList<UpdateIdentity> Updates, IReadOnlyList<XmlUpdateFragmentType> InfoTypes, IReadOnlyList<string> Locales) : ProtocolRequest(WindowsOperation.GetExtendedUpdateInfo2);

/// <summary>Dateiorte abrufen.</summary>
/// <param name="Cookie">Cookie.</param>
/// <param name="FileDigests">SHA-1 der Dateien, je 20 Bytes.</param>
public sealed record GetFileLocationsRequest(ClientCookie Cookie, IReadOnlyList<ReadOnlyMemory<byte>> FileDigests) : ProtocolRequest(WindowsOperation.GetFileLocations);

/// <summary>Ereignisse melden.</summary>
/// <param name="Cookie">Cookie.</param>
/// <param name="ClientTime">Uhrzeit des Rechners.</param>
/// <param name="Events">Ereignisse.</param>
public sealed record ReportEventBatchRequest(ClientCookie Cookie, DateTimeOffset ClientTime, IReadOnlyList<ReportingEvent> Events) : ProtocolRequest(WindowsOperation.ReportEventBatch);

/// <summary>Ereignisse melden, mit Rechnerkennung statt Cookie. Die Kennung ist damit unbelegt.</summary>
/// <param name="ComputerId">Kennung des Rechners.</param>
/// <param name="ClientTime">Uhrzeit des Rechners.</param>
/// <param name="Events">Ereignisse.</param>
public sealed record ReportEventBatch2Request(string ComputerId, DateTimeOffset ClientTime, IReadOnlyList<ReportingEvent> Events) : ProtocolRequest(WindowsOperation.ReportEventBatch2);

/// <summary>Ereignis eines Rechners (MS-WUSP 2.2.2.3.1).</summary>
public sealed record ReportingEvent
{
    /// <summary>Kennung des Rechners, wie er sie im Ereignis angibt. Verbindlich ist die Kennung aus dem Cookie.</summary>
    public string? ClientId { get; init; }

    /// <summary>Zeitpunkt nach der Uhr des Rechners.</summary>
    public required DateTimeOffset Time { get; init; }

    /// <summary>Kennung dieses einen Ereignisses; schützt vor doppeltem Zählen.</summary>
    public required Guid InstanceId { get; init; }

    /// <summary>Namensraum der Nummern; nur 1 ist belegt.</summary>
    public int NamespaceId { get; init; }

    /// <summary>Nummer des Ereignisses, siehe <see cref="WindowsEvents"/>.</summary>
    public required int EventId { get; init; }

    /// <summary>Teil des Update-Dienstes, der das Ereignis erzeugt hat.</summary>
    public int SourceId { get; init; }

    /// <summary>Betroffene Revision; <c>null</c>, wenn das Ereignis zu keinem Update gehört.</summary>
    public UpdateIdentity? Update { get; init; }

    /// <summary>Fehlernummer (HRESULT); 0 ohne Fehler.</summary>
    public int HResult { get; init; }

    /// <summary>Programm, das den Vorgang ausgelöst hat.</summary>
    public string? AppName { get; init; }

    /// <summary>Werte für die Platzhalter %1, %2 … der Meldung.</summary>
    public IReadOnlyList<string> ReplacementStrings { get; init; } = [];

    /// <summary>Zusatzangaben in der Form <c>Kürzel=Wert</c>; lesbar über <see cref="Vorrat.Protocol.MiscData"/>.</summary>
    public IReadOnlyList<string> MiscData { get; init; } = [];

    /// <summary>Fassung von Windows; der vierte Teil ist kein Patchstand.</summary>
    public Version? OsVersion { get; init; }

    /// <summary>Kennung eines Geräts bei Treibern.</summary>
    public string? DeviceId { get; init; }
}
