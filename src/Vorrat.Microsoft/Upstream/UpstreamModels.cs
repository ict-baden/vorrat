// SPDX-License-Identifier: MIT
using System.Net;

namespace Vorrat.Upstream;

/// <summary>Einstellungen für den Abgleich mit Microsoft.</summary>
public sealed record UpstreamOptions
{
    /// <summary>Adresse von Microsofts öffentlichem Dienst.</summary>
    public static readonly Uri MicrosoftAddress = new("https://sws.update.microsoft.com");

    /// <summary>Zufällige Kennung dieser Installation. Einmal erzeugen und aufbewahren; mehr erfährt Microsoft nicht über den Server.</summary>
    public required Guid AccountId { get; init; }

    /// <summary>Adresse des Dienstes. Nur HTTPS; unverschlüsselt ausschließlich zum eigenen Rechner.</summary>
    public Uri BaseAddress { get; init; } = MicrosoftAddress;

    /// <summary>Protokollfassung, als die sich der Server meldet. Microsoft lässt Updates weg, die eine neuere verlangen.</summary>
    public string ProtocolVersion { get; init; } = "1.20";

    /// <summary>Proxy; <c>null</c> für die Einstellung des Systems.</summary>
    public IWebProxy? Proxy { get; init; }

    /// <summary>Höchstdauer einer einzelnen Anfrage samt Antwort.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Versuche je Anfrage bei vorübergehenden Fehlern.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Wartezeit vor dem zweiten Versuch; sie verdoppelt sich jedes Mal bis <see cref="MaxRetryDelay"/> und streut um ein Viertel.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Längste Wartezeit zwischen zwei Versuchen.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>So viele Metadaten-Anfragen laufen höchstens gleichzeitig.</summary>
    public int MaxParallelRequests { get; init; } = 3;

    /// <summary>Höchstzahl der Updates je Anfrage; der Server kann weniger verlangen.</summary>
    public int MaxBatchSize { get; init; } = 100;

    /// <summary>Größte Antwort in Bytes.</summary>
    public long MaxResponseBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Größtes Update-XML entpackt in Bytes.</summary>
    public long MaxXmlBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Höchstzahl der Revisionen in einer Liste.</summary>
    public int MaxRevisions { get; init; } = 3_000_000;
}

/// <summary>Was der Server über sich mitteilt.</summary>
/// <param name="CatalogOnlySync">Dateien kommen nicht von diesem Server, sondern von den genannten Adressen.</param>
/// <param name="MaxUpdatesPerRequest">Höchstzahl der Updates je Anfrage.</param>
/// <param name="ProtocolVersion">Protokollfassung des Servers.</param>
public sealed record UpstreamServerInfo(bool CatalogOnlySync, int MaxUpdatesPerRequest, string? ProtocolVersion);

/// <summary>Auswahl beim Abgleich: Updates, die zu einem der Produkte und zu einer der Klassifikationen gehören.</summary>
/// <param name="Products">Kennungen der Produkte, mindestens eine.</param>
/// <param name="Classifications">Kennungen der Klassifikationen, mindestens eine.</param>
public sealed record UpstreamFilter(IReadOnlyCollection<Guid> Products, IReadOnlyCollection<Guid> Classifications)
{
    /// <summary>
    /// Produkte und Klassifikationen, die seit dem letzten Anker hinzugekommen sind. Für sie wird alles verlangt, für die übrigen nur, was sich
    /// geändert hat.
    /// </summary>
    public IReadOnlyCollection<Guid> AddedSinceAnchor { get; init; } = [];
}

/// <summary>Antwort auf die Frage nach neuen Revisionen.</summary>
/// <param name="Revisions">Neue oder geänderte Revisionen. Auch mit Anker können bekannte darunter sein; Microsoft nennt manche Kategorien jedes Mal.</param>
/// <param name="Anchor">Zeichen für den nächsten Abgleich. Erst speichern, wenn alle Revisionen übernommen sind.</param>
/// <param name="IsComplete">Die Liste ist vollständig, kein Unterschied: kein Anker mitgegeben, oder der Server kennt ihn nicht mehr.</param>
public sealed record RevisionList(IReadOnlyList<UpdateIdentity> Revisions, string? Anchor, bool IsComplete);

/// <summary>Adresse einer Datei.</summary>
/// <param name="Sha1">SHA-1 in Kleinbuchstaben.</param>
/// <param name="Url">Adresse bei Microsoft.</param>
public sealed record UpstreamFileUrl(string Sha1, Uri Url);

/// <summary>Warum es zu einer Revision keine Metadaten gibt.</summary>
public enum UpstreamUpdateFailure
{
    /// <summary>Kein Fehler.</summary>
    None,

    /// <summary>Der Server hat die Revision auch auf einzelne Nachfrage nicht geliefert.</summary>
    NotDelivered,

    /// <summary>Die gepackten Metadaten sind beschädigt oder zu groß.</summary>
    Unreadable,
}

/// <summary>Metadaten einer Revision.</summary>
/// <param name="Identity">Kennung und Revision.</param>
/// <param name="Xml">Das ursprüngliche XML, unverändert in UTF-16 (Little Endian, ohne Marke). Leer bei einem Fehler.</param>
/// <param name="Files">Adressen der Dateien, die Microsoft dazu nennt.</param>
public sealed record UpstreamUpdate(UpdateIdentity Identity, ReadOnlyMemory<byte> Xml, IReadOnlyList<UpstreamFileUrl> Files)
{
    /// <summary>Fehler bei dieser einen Revision; die übrigen sind davon nicht betroffen.</summary>
    public UpstreamUpdateFailure Failure { get; init; }

    /// <summary>Einzelheiten zum Fehler.</summary>
    public string? FailureDetail { get; init; }
}

/// <summary>Fortschritt beim Laden von Metadaten.</summary>
/// <param name="Done">Fertige Revisionen.</param>
/// <param name="Total">Verlangte Revisionen.</param>
/// <param name="ReceivedBytes">Bisher empfangene Bytes.</param>
public readonly record struct UpstreamProgress(int Done, int Total, long ReceivedBytes);

/// <summary>Art eines Fehlers beim Abgleich.</summary>
public enum UpstreamError
{
    /// <summary>Server nicht erreichbar: Name, Verbindung oder Zeitgrenze.</summary>
    Unreachable,

    /// <summary>TLS gescheitert: Zertifikat nicht anerkannt oder keine gemeinsame Fassung.</summary>
    Tls,

    /// <summary>Der Server ist überlastet oder antwortet mit einem Fehler, der vorübergehen kann.</summary>
    ServerBusy,

    /// <summary>Der Server lehnt die Anfrage ab.</summary>
    Rejected,

    /// <summary>Anmeldung auch nach neuem Versuch nicht angenommen.</summary>
    Unauthorized,

    /// <summary>Protokollfassung passt nicht.</summary>
    IncompatibleProtocol,

    /// <summary>Antwort nicht lesbar oder größer als erlaubt.</summary>
    InvalidResponse,
}

/// <summary>Der Abgleich ist gescheitert.</summary>
public sealed class UpstreamException : Exception
{
    /// <summary>Mit Art, Begründung und Ursache.</summary>
    public UpstreamException(UpstreamError error, string message, Exception? inner = null) : base(message, inner) => Error = error;

    /// <summary>Art des Fehlers.</summary>
    public UpstreamError Error { get; }

    /// <summary>Fehlercode aus der Antwort des Servers, zum Beispiel <c>InvalidParameters</c>.</summary>
    public string? ServerCode { get; init; }
}
