// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>Fehlerarten, die Windows versteht (MS-WUSP 2.2.2.4). Die Namen stehen so in der Antwort.</summary>
public enum ClientFaultCode
{
    /// <summary>Cookie nicht lesbar. Der Rechner beginnt von vorn und ruft danach <c>RefreshCache</c> auf.</summary>
    InvalidCookie,

    /// <summary>Einstellungen geändert. Der Rechner holt Einstellungen und Cookies neu.</summary>
    ConfigChanged,

    /// <summary>Der Rechner muss sich erst mit <c>RegisterComputer</c> vorstellen.</summary>
    RegistrationRequired,

    /// <summary>Cookie von einem anderen Server. Der Rechner beginnt von vorn und ruft danach <c>RefreshCache</c> auf.</summary>
    ServerChanged,

    /// <summary>Unerwarteter Fehler; der Rechner versucht es später wieder.</summary>
    InternalServerError,

    /// <summary>Cookie abgelaufen; der Rechner holt sich einen neuen.</summary>
    CookieExpired,

    /// <summary>Ungültige Angaben. Die Meldung nennt den Parameter.</summary>
    InvalidParameters,

    /// <summary>Anmeldecookie in <c>GetCookie</c> ungültig.</summary>
    InvalidAuthorizationCookie,

    /// <summary><c>RegisterComputer</c> aufgerufen, obwohl der Server es nicht verlangt.</summary>
    RegistrationNotRequired,

    /// <summary>Server überlastet; der Rechner versucht es später wieder.</summary>
    ServerBusy,

    /// <summary>Dateien liegen woanders; der Rechner ruft <c>GetFileLocations</c> auf.</summary>
    FileLocationChanged,
}

/// <summary>Fehler, wie er als SOAP-Fault an den Rechner geht.</summary>
/// <param name="Code">Fehlerart.</param>
/// <param name="Message">Kurzer Zusatz ohne Interna, bei <see cref="ClientFaultCode.InvalidParameters"/> der Name des Parameters.</param>
public sealed record ClientFault(ClientFaultCode Code, string? Message = null)
{
    /// <summary>Kennung dieses einen Fehlers, zum Wiederfinden im Protokoll.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Aufgerufene Funktion, wenn bekannt.</summary>
    public WindowsOperation? Operation { get; init; }
}

/// <summary>
/// Eine Anfrage wird abgelehnt. Mit <see cref="Fault"/> gehört ein SOAP-Fault in die Antwort (Status 500, SOAP 1.1 Abschnitt 6.2), ohne ihn
/// genügt der Status: Dann war es keine Anfrage eines Windows-Rechners.
/// </summary>
public sealed class ProtocolException : Exception
{
    /// <summary>Ablehnung mit SOAP-Fault.</summary>
    /// <param name="code">Fehlerart.</param>
    /// <param name="message">Kurzer Zusatz, bei <see cref="ClientFaultCode.InvalidParameters"/> der Name des Parameters.</param>
    /// <param name="operation">Aufgerufene Funktion.</param>
    public ProtocolException(ClientFaultCode code, string? message = null, WindowsOperation? operation = null) : base(message is null ? code.ToString() : $"{code}: {message}")
    {
        Fault = new ClientFault(code, message) { Operation = operation };
        HttpStatus = 500;
    }

    /// <summary>Ablehnung nur mit Status.</summary>
    /// <param name="httpStatus">Status, z. B. 400, 408, 413 oder 415.</param>
    /// <param name="reason">Grund für das Protokoll des Servers.</param>
    /// <param name="inner">Ursache.</param>
    public ProtocolException(int httpStatus, string reason, Exception? inner = null) : base(reason, inner) => HttpStatus = httpStatus;

    /// <summary>HTTP-Status der Antwort.</summary>
    public int HttpStatus { get; }

    /// <summary>Inhalt der Antwort; leer, wenn der Status genügt.</summary>
    public ClientFault? Fault { get; }
}
