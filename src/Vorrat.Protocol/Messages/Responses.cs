// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>Antwort an einen Windows-Rechner; schreiben mit <see cref="SoapWriter"/>.</summary>
/// <param name="Operation">Beantwortete Funktion.</param>
public abstract record ProtocolResponse(WindowsOperation Operation);

/// <summary>Anmeldeverfahren in den Einstellungen.</summary>
/// <param name="PlugInId">Name.</param>
/// <param name="ServiceUrl">Teil der Adresse nach <c>http://server:port/</c>.</param>
public sealed record AuthPlugIn(string PlugInId, string ServiceUrl)
{
    /// <summary>Anmeldung über <c>SimpleAuth.asmx</c>, das einzige in MS-WUSP 2.2.2.2.1 vorgesehene Verfahren.</summary>
    public static AuthPlugIn SimpleTargeting { get; } = new("SimpleTargeting", "SimpleAuthWebService/SimpleAuth.asmx");
}

/// <summary>Einstellungen des Servers für die Rechner (MS-WUSP 2.2.2.2.1).</summary>
public sealed record ServerConfig
{
    /// <summary>Vorgabe für <c>MaxExtendedUpdatesPerRequest</c>, wie bei WSUS.</summary>
    public const int DefaultMaxExtendedUpdates = 50;

    /// <summary>Stand der Einstellungen. Rechner schicken ihn in <c>GetCookie</c> zurück; auf ganze Sekunden runden, damit der Vergleich stimmt.</summary>
    public required DateTimeOffset LastChange { get; init; }

    /// <summary>Rechner müssen sich mit <c>RegisterComputer</c> vorstellen.</summary>
    public bool IsRegistrationRequired { get; init; } = true;

    /// <summary>Anmeldeverfahren.</summary>
    public IReadOnlyList<AuthPlugIn> AuthPlugIns { get; init; } = [AuthPlugIn.SimpleTargeting];

    /// <summary>Ereignisse, die gemeldet werden sollen. Leer heißt: Der Eintrag fehlt in der Antwort.</summary>
    public IReadOnlyList<int> AllowedEventIds { get; init; } = Enumerable.Range(1, 599).ToArray();

    /// <summary>Weitere Einstellungen in der Reihenfolge der Antwort.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Properties { get; init; } = DefaultProperties();

    /// <summary>
    /// Vorgaben. Diese Zusammenstellung hat ein Windows 11 26H2 im Versuch angenommen, dort noch mit <c>ODFFileURL</c>, einem Verweis auf
    /// Microsofts Server. Die Spezifikation nennt nur <c>MaxExtendedUpdatesPerRequest</c>, <c>ProtocolVersion</c>, <c>IsInventoryRequired</c>
    /// und <c>ClientReportingLevel</c>.
    /// </summary>
    /// <param name="maxExtendedUpdates">Revisionen je <c>GetExtendedUpdateInfo</c>.</param>
    /// <param name="reportDelayMinMinutes">Meldungen frühestens nach so vielen Minuten.</param>
    /// <param name="reportDelayMaxMinutes">Meldungen spätestens nach so vielen Minuten.</param>
    public static IReadOnlyList<KeyValuePair<string, string>> DefaultProperties(int maxExtendedUpdates = DefaultMaxExtendedUpdates, int reportDelayMinMinutes = 1, int reportDelayMaxMinutes = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExtendedUpdates);
        ArgumentOutOfRangeException.ThrowIfNegative(reportDelayMinMinutes);
        ArgumentOutOfRangeException.ThrowIfLessThan(reportDelayMaxMinutes, reportDelayMinMinutes);
        return
        [
            Of("MaxExtendedUpdatesPerRequest", maxExtendedUpdates), new("ProtocolVersion", "3.2"), Of("AllowUninstall", 0), Of("AutoAcceptEula", 0), Of("AllowDeadline", 0),
            Of("ProvideFeaturedUpdate", 1), Of("ReportBundledPerUpdateEvent", 1), Of("EventBatchFlushAgeMin", reportDelayMinMinutes), Of("EventBatchFlushAgeMax", reportDelayMaxMinutes),
            Of("ReportRetryWaitTimeMin", 30), Of("ReportRetryWaitTimeMax", 60), Of("EventSamplingThreshold", 50), Of("DetectEventSamplingThreshold", 20), Of("CompressBundleEvents", 1),
            Of("ReportAURebootCompletedEvent", 0), Of("ReportMachineInfoExtension", 1), Of("ReportDetectionEventExtension", 1), Of("ReportPredeploymentCheck", 0), Of("AllowExternalEvents", 0),
            Of("CanContentChange", 1), Of("IsHostingExpressContentConfigurable", 0), Of("RefreshFileLocationsWhenRefreshCache", 0), Of("MaxExternalEventPayloadSize", 0), Of("PerformDriverSync", 1),
            new("MicrosoftPreferredCategoryIds", "0FA1201D-4330-4FA8-8AE9-B877473B6441;E0789628-CE08-4437-BE74-2495B842F43B"), Of("DownloadsLimitedBySizeOnRestrictedNetworks", 0),
            Of("ServiceSupportsPerUpdateSampling", 1), new("DualStackDownloadPrefix", ""), new("IPv4OnlyDownloadPrefix", ""), new("BackgroundClientPrefix", ""), new("AcquisitionClientPrefix", ""),
            new("InteractiveUpdateClientPrefix", ""), new("MSPreferredContentPrefix", ""), Of("SyncUpdatesSupportsTreatAppCategoryIdsAsInstalled", 0), Of("SyncUpdatesSupportsAdditionalFragments", 0),
            Of("ClientReportingLevel", 2), Of("IsInventoryRequired", 0),
        ];
    }

    private static KeyValuePair<string, string> Of(string name, int value) => new(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>Antwort auf <c>GetConfig</c>.</summary>
/// <param name="Config">Einstellungen.</param>
public sealed record GetConfigResponse(ServerConfig Config) : ProtocolResponse(WindowsOperation.GetConfig);

/// <summary>Antwort auf <c>GetConfig2</c>; gleicher Inhalt wie bei <c>GetConfig</c>.</summary>
/// <param name="Config">Einstellungen.</param>
public sealed record GetConfig2Response(ServerConfig Config) : ProtocolResponse(WindowsOperation.GetConfig2);

/// <summary>Antwort auf <c>GetAuthorizationCookie</c>.</summary>
/// <param name="Cookie">Anmeldecookie.</param>
public sealed record GetAuthorizationCookieResponse(AuthorizationCookie Cookie) : ProtocolResponse(WindowsOperation.GetAuthorizationCookie);

/// <summary>Antwort auf <c>GetCookie</c>.</summary>
/// <param name="Cookie">Cookie.</param>
public sealed record GetCookieResponse(ClientCookie Cookie) : ProtocolResponse(WindowsOperation.GetCookie);

/// <summary>Antwort auf <c>RegisterComputer</c>; ohne Inhalt.</summary>
public sealed record RegisterComputerResponse() : ProtocolResponse(WindowsOperation.RegisterComputer);

/// <summary>Antwort auf <c>StartCategoryScan</c> (Regeln in MS-WUSP 3.1.5.6).</summary>
/// <param name="PreferredCategoryIds">Kategorien, mit denen der Rechner abgleichen soll.</param>
/// <param name="UnknownCategoryIds">Gewünschte Kategorien, die der Server nicht kennt.</param>
public sealed record StartCategoryScanResponse(IReadOnlyList<Guid> PreferredCategoryIds, IReadOnlyList<Guid> UnknownCategoryIds) : ProtocolResponse(WindowsOperation.StartCategoryScan);

/// <summary>Was der Rechner mit einer Revision tun soll (MS-WUSP 2.2.2.2.4).</summary>
public enum DeploymentAction
{
    /// <summary>Zur Auswahl anbieten, nicht von selbst installieren.</summary>
    OptionalInstall,

    /// <summary>Installieren.</summary>
    Install,

    /// <summary>Entfernen.</summary>
    Uninstall,

    /// <summary>Nicht anbieten, aber den Zustand melden. Das ist die Freigabe „nur feststellen“.</summary>
    PreDeploymentCheck,

    /// <summary>Gesperrt. Statt dessen soll <see cref="PreDeploymentCheck"/> gesendet werden oder gar nichts.</summary>
    Block,

    /// <summary>Weder anbieten noch melden: für Kategorien, Voraussetzungen und andere Abhängigkeiten.</summary>
    Evaluate,

    /// <summary>Teil eines freigegebenen Bündels.</summary>
    Bundle,
}

/// <summary>Freigabe einer Revision für den Rechner.</summary>
/// <param name="Id">Nummer der Freigabe.</param>
/// <param name="Action">Was zu tun ist.</param>
/// <param name="LastChange">Tag der letzten Änderung.</param>
public sealed record Deployment(int Id, DeploymentAction Action, DateOnly LastChange)
{
    /// <summary>Frist; ab dann installiert Windows ohne Rücksicht auf den Zeitplan.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>Von selbst installieren; sonst nur anbieten.</summary>
    public bool IsAssigned { get; init; } = true;

    /// <summary>
    /// Die Felder ab Protokoll 1.8 mitsenden (<c>AutoSelect</c>, <c>AutoDownload</c>, <c>SupersedenceBehavior</c>), immer mit 0.
    /// <c>FlagBitmask</c> bleibt weg wie in den Antworten, die Windows 11 im Versuch angenommen hat.
    /// </summary>
    public bool Version18 { get; init; } = true;
}

/// <summary>Revision in einer Antwort auf <c>SyncUpdates</c>.</summary>
/// <param name="RevisionId">Nummer der Revision auf diesem Server.</param>
/// <param name="Deployment">Freigabe.</param>
/// <param name="IsLeaf">Keine andere Revision setzt diese voraus.</param>
/// <param name="CoreXml">Kernteil der Metadaten; bei geänderten Freigaben <c>null</c>.</param>
public sealed record UpdateInfo(int RevisionId, Deployment Deployment, bool IsLeaf, string? CoreXml);

/// <summary>Antwort auf <c>SyncUpdates</c>.</summary>
/// <param name="NewCookie">Cookie für den nächsten Aufruf.</param>
public sealed record SyncUpdatesResponse(ClientCookie NewCookie) : ProtocolResponse(WindowsOperation.SyncUpdates)
{
    /// <summary>Neue Revisionen.</summary>
    public IReadOnlyList<UpdateInfo> NewUpdates { get; init; } = [];

    /// <summary>Revisionen, die der Rechner vergessen soll.</summary>
    public IReadOnlyList<int> OutOfScopeRevisionIds { get; init; } = [];

    /// <summary>Bekannte Revisionen mit geänderter Freigabe.</summary>
    public IReadOnlyList<UpdateInfo> ChangedUpdates { get; init; } = [];

    /// <summary>Es kommt noch mehr: Der Rechner soll gleich wieder fragen.</summary>
    public bool Truncated { get; init; }

    /// <summary>Noch angeboten, aber außerhalb der gewählten Kategorien. Nur senden, wenn der Rechner die Trennung verlangt hat.</summary>
    public IReadOnlyList<int>? DeployedOutOfScopeRevisionIds { get; init; }

    /// <summary>Der Treiberdurchlauf ist überflüssig; <c>null</c> lässt die Angabe weg (Rechner mit Protokoll unter 1.7).</summary>
    public bool? DriverSyncNotNeeded { get; init; } = true;
}

/// <summary>Neue Zuordnung einer Revision.</summary>
/// <param name="RevisionId">Nummer auf diesem Server.</param>
/// <param name="Update">Weltweite Kennung.</param>
/// <param name="IsLeaf">Keine andere Revision setzt diese voraus.</param>
/// <param name="Deployment">Freigabe.</param>
public sealed record RefreshCacheResult(int RevisionId, UpdateIdentity Update, bool IsLeaf, Deployment Deployment);

/// <summary>Antwort auf <c>RefreshCache</c>. Unbekannte Kennungen fehlen einfach.</summary>
/// <param name="Results">Zuordnungen.</param>
public sealed record RefreshCacheResponse(IReadOnlyList<RefreshCacheResult> Results) : ProtocolResponse(WindowsOperation.RefreshCache);

/// <summary>Teil der Metadaten einer Revision.</summary>
/// <param name="RevisionId">Nummer der Revision.</param>
/// <param name="Xml">Fragment aus <see cref="UpdateFragments"/>.</param>
public sealed record UpdateData(int RevisionId, string Xml);

/// <summary>Ort einer Datei.</summary>
/// <param name="Sha1">SHA-1 der Datei, 20 Bytes. Windows erkennt die Datei daran.</param>
/// <param name="Url">Vollständige Adresse.</param>
public sealed record FileLocation(ReadOnlyMemory<byte> Sha1, string Url);

/// <summary>Antwort auf <c>GetExtendedUpdateInfo</c>.</summary>
/// <param name="Updates">Fragmente; je Revision und Art ein Eintrag.</param>
/// <param name="FileLocations">Orte aller Dateien dieser Revisionen.</param>
/// <param name="OutOfScopeRevisionIds">Angefragte Revisionen, die es für den Rechner nicht mehr gibt.</param>
public sealed record GetExtendedUpdateInfoResponse(IReadOnlyList<UpdateData> Updates, IReadOnlyList<FileLocation> FileLocations, IReadOnlyList<int> OutOfScopeRevisionIds) : ProtocolResponse(WindowsOperation.GetExtendedUpdateInfo);

/// <summary>Leere, gültige Antwort auf <c>GetExtendedUpdateInfo2</c>: Vorrat verteilt keine verschlüsselten Dateien.</summary>
public sealed record GetExtendedUpdateInfo2Response() : ProtocolResponse(WindowsOperation.GetExtendedUpdateInfo2);

/// <summary>Antwort auf <c>GetFileLocations</c>.</summary>
/// <param name="FileLocations">Orte der gefundenen Dateien.</param>
/// <param name="NewCookie">Cookie für den nächsten Aufruf.</param>
public sealed record GetFileLocationsResponse(IReadOnlyList<FileLocation> FileLocations, ClientCookie NewCookie) : ProtocolResponse(WindowsOperation.GetFileLocations);

/// <summary>Antwort auf <c>ReportEventBatch</c>.</summary>
/// <param name="Accepted">Ereignisse angenommen.</param>
public sealed record ReportEventBatchResponse(bool Accepted) : ProtocolResponse(WindowsOperation.ReportEventBatch);

/// <summary>Antwort auf <c>ReportEventBatch2</c>.</summary>
/// <param name="Accepted">Ereignisse angenommen.</param>
public sealed record ReportEventBatch2Response(bool Accepted) : ProtocolResponse(WindowsOperation.ReportEventBatch2);
