// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>Die drei Webdienste des Windows-Zugangs (MS-WUSP 2.1).</summary>
public enum WindowsService
{
    /// <summary><c>/ClientWebService/client.asmx</c></summary>
    Client,

    /// <summary><c>/SimpleAuthWebService/SimpleAuth.asmx</c></summary>
    SimpleAuth,

    /// <summary><c>/ReportingWebService/ReportingWebService.asmx</c></summary>
    Reporting,
}

/// <summary>
/// Unterstützte Funktionen. <c>GetConfig2</c> steht nicht in der Spezifikation, Windows 11 ruft es aber auf. <c>GetTimestamps</c> und
/// <c>SyncPrinterCatalog</c> fehlen absichtlich: Das erste kennt die Spezifikation nicht, das zweite betrifft Treiber.
/// </summary>
public enum WindowsOperation
{
    /// <summary>Einstellungen des Servers.</summary>
    GetConfig,

    /// <summary>Einstellungen des Servers, mit Angaben zum Rechner in der Anfrage.</summary>
    GetConfig2,

    /// <summary>Cookie für alle weiteren Aufrufe.</summary>
    GetCookie,

    /// <summary>Der Rechner stellt sich vor.</summary>
    RegisterComputer,

    /// <summary>Abgleich auf Kategorien beschränken.</summary>
    StartCategoryScan,

    /// <summary>Abgleich der Metadaten.</summary>
    SyncUpdates,

    /// <summary>Kennungen nach einem Serverwechsel neu zuordnen.</summary>
    RefreshCache,

    /// <summary>Weitere Metadaten und Dateiorte.</summary>
    GetExtendedUpdateInfo,

    /// <summary>Angaben zu verschlüsselten Dateien.</summary>
    GetExtendedUpdateInfo2,

    /// <summary>Dateiorte.</summary>
    GetFileLocations,

    /// <summary>Anmeldecookie.</summary>
    GetAuthorizationCookie,

    /// <summary>Ereignisse melden.</summary>
    ReportEventBatch,

    /// <summary>Ereignisse melden, mit Rechnerkennung statt Cookie.</summary>
    ReportEventBatch2,
}

/// <summary>Namensräume und <c>SOAPAction</c>-Werte der Funktionen.</summary>
public static class WindowsOperations
{
    /// <summary>Namensraum des Client-Dienstes.</summary>
    public const string ClientNamespace = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService";

    /// <summary>Namensraum der Anmeldung.</summary>
    public const string SimpleAuthNamespace = "http://www.microsoft.com/SoftwareDistribution/Server/SimpleAuthWebService";

    /// <summary>Namensraum der Meldungen.</summary>
    public const string ReportingNamespace = "http://www.microsoft.com/SoftwareDistribution";

    private static readonly Dictionary<string, WindowsOperation> ByAction = Enum.GetValues<WindowsOperation>().ToDictionary(Action, StringComparer.Ordinal);

    /// <summary>Dienst, zu dem eine Funktion gehört.</summary>
    /// <param name="operation">Funktion.</param>
    public static WindowsService Service(this WindowsOperation operation) => operation switch
    {
        WindowsOperation.GetAuthorizationCookie => WindowsService.SimpleAuth,
        WindowsOperation.ReportEventBatch or WindowsOperation.ReportEventBatch2 => WindowsService.Reporting,
        _ => WindowsService.Client,
    };

    /// <summary>Namensraum der Elemente einer Funktion.</summary>
    /// <param name="operation">Funktion.</param>
    public static string Namespace(this WindowsOperation operation) => operation.Service() switch
    {
        WindowsService.SimpleAuth => SimpleAuthNamespace,
        WindowsService.Reporting => ReportingNamespace,
        _ => ClientNamespace,
    };

    /// <summary>Wert der <c>SOAPAction</c> ohne Anführungszeichen.</summary>
    /// <param name="operation">Funktion.</param>
    public static string Action(this WindowsOperation operation) => $"{operation.Namespace()}/{operation}";

    /// <summary>Funktion zu einer <c>SOAPAction</c>. Der Wert steht wie in SOAP 1.1 verlangt in Anführungszeichen; alles andere ergibt <c>null</c>.</summary>
    /// <param name="service">Dienst, an den die Anfrage ging.</param>
    /// <param name="soapAction">Wert des Kopfes.</param>
    public static WindowsOperation? Find(WindowsService service, string? soapAction)
    {
        if (soapAction is not ['"', .. var action, '"'] || !ByAction.TryGetValue(action, out var operation)) return null;
        return operation.Service() == service ? operation : null;
    }
}
