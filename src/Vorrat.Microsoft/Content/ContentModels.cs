// SPDX-License-Identifier: MIT
using System.Net;

namespace Vorrat.Upstream.Content;

/// <summary>Einstellungen zum Laden von Update-Dateien.</summary>
public sealed record ContentDownloadOptions
{
    /// <summary>Microsofts Dateiserver.</summary>
    public static readonly IReadOnlyList<string> MicrosoftHosts = ["windowsupdate.com", "update.microsoft.com", "delivery.mp.microsoft.com"];

    /// <summary>Erlaubte Server: der Name selbst und alles darunter. Gilt auch für jede Weiterleitung.</summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = MicrosoftHosts;

    /// <summary>Höchstzahl gleichzeitiger Downloads; weitere warten.</summary>
    public int MaxParallelDownloads { get; init; } = 4;

    /// <summary>Größte Datei in Bytes. Die größten bekannten messen rund 6 GB.</summary>
    public long MaxFileBytes { get; init; } = 32L * 1024 * 1024 * 1024;

    /// <summary>So lange darf der Server schweigen, bevor die Verbindung als tot gilt.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Höchstdauer für eine Datei über alle Versuche.</summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(12);

    /// <summary>Versuche hintereinander, ohne dass Daten ankommen. Jeder Fortschritt setzt die Zählung zurück.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Wartezeit vor dem zweiten Versuch; sie verdoppelt sich bis <see cref="MaxRetryDelay"/> und streut um ein Viertel.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Längste Wartezeit zwischen zwei Versuchen.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Proxy; <c>null</c> für die Einstellung des Systems.</summary>
    public IWebProxy? Proxy { get; init; }

    /// <summary>Wird nach jedem empfangenen Stück mit dessen Größe abgewartet: Bremse für alle Downloads zusammen. Die Wartezeit zählt nicht als Schweigen des Servers.</summary>
    public Func<int, CancellationToken, ValueTask>? Throttle { get; init; }
}

/// <summary>Eine Datei, wie sie das Update beschreibt.</summary>
/// <param name="Url">Adresse bei Microsoft.</param>
/// <param name="Size">Größe in Bytes.</param>
/// <param name="Sha1">SHA-1 als Hexadezimalzahl.</param>
/// <param name="Sha256">SHA-256 als Hexadezimalzahl.</param>
/// <param name="TargetPath">Endgültiger Pfad. Bis zur Prüfung liegt die Datei daneben, mit der Endung <c>.part</c>.</param>
public sealed record ContentRequest(Uri Url, long Size, string Sha1, string Sha256, string TargetPath);

/// <summary>Fortschritt einer Datei.</summary>
/// <param name="Received">Vorhandene Bytes, einschließlich der aus einem früheren Versuch.</param>
/// <param name="Total">Größe.</param>
public readonly record struct ContentProgress(long Received, long Total);

/// <summary>Art eines Fehlers beim Laden.</summary>
public enum ContentError
{
    /// <summary>Die Adresse gehört nicht zu einem erlaubten Server.</summary>
    ForbiddenAddress,

    /// <summary>Server nicht erreichbar oder Verbindung immer wieder unterbrochen.</summary>
    Unreachable,

    /// <summary>Der Server hat die Datei nicht oder gibt sie nicht heraus.</summary>
    Unavailable,

    /// <summary>Größe oder Prüfsumme stimmt nicht.</summary>
    Corrupt,

    /// <summary>Größer als erlaubt.</summary>
    TooLarge,

    /// <summary>Höchstdauer überschritten.</summary>
    Timeout,
}

/// <summary>Eine Datei ließ sich nicht laden. Fehler beim Schreiben, zum Beispiel ein voller Datenträger, kommen als <see cref="IOException"/>.</summary>
public sealed class ContentDownloadException : Exception
{
    /// <summary>Mit Art, Begründung und Ursache.</summary>
    public ContentDownloadException(ContentError error, string message, Exception? inner = null) : base(message, inner) => Error = error;

    /// <summary>Art des Fehlers.</summary>
    public ContentError Error { get; }
}
