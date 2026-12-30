// SPDX-License-Identifier: MIT
using System.Reflection;
using Vorrat.Core.Data;

namespace Vorrat.Core;

/// <summary>
/// Konfiguration, die vor der Datenbank bekannt sein muss: Datei <c>vorrat.json</c>, Umgebung <c>VORRAT_…</c>, Befehlszeile
/// (steigender Vorrang). Alles andere steht als Einstellung in der Datenbank (<see cref="Operations.ISettings"/>).
/// </summary>
public sealed record VorratOptions
{
    /// <summary>Datenordner (vollständiger Pfad).</summary>
    public required string DataFolder { get; init; }

    /// <summary>Adressen der Verwaltung (Oberfläche und API). Vorgabe ist nur der eigene Rechner.</summary>
    public IReadOnlyList<string> Urls { get; init; } = [DefaultUrl];

    /// <summary>
    /// Adressen des Windows-Zugangs, über den Rechner ihre Updates holen. <c>null</c> = <see cref="DefaultClientUrl"/>, sobald es ein Zertifikat
    /// gibt, sonst keine. Unverschlüsselt (<c>http://*:8530</c>) nur, wenn es jemand so einträgt; leer = kein Windows-Zugang.
    /// </summary>
    public IReadOnlyList<string>? ClientUrls { get; init; }

    /// <summary>Zertifikat des Windows-Zugangs.</summary>
    public ClientHttpsOptions ClientHttps { get; init; } = new();

    /// <summary>So viele Anfragen je Minute nimmt der Windows-Zugang von einer Adresse an; 0 = unbegrenzt.</summary>
    public int ClientRequestsPerMinute { get; init; } = 1200;

    /// <summary>Datenbank.</summary>
    public DatabaseOptions Database { get; init; } = new();

    /// <summary>HTTPS-Zertifikat der Verwaltung.</summary>
    public HttpsOptions Https { get; init; } = new();

    /// <summary>
    /// Adressen von Reverse-Proxys, deren <c>X-Forwarded-*</c>-Köpfen der Server glaubt. Ein Netz ist möglich, aber nur, wenn darin keine
    /// Benutzer oder API-Zugänge sitzen: Jeder Rechner darin könnte seine Adresse frei angeben.
    /// </summary>
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];

    /// <summary>So viele Reverse-Proxys stehen hintereinander; nur so viele Stufen von <c>X-Forwarded-For</c> gelten.</summary>
    public int ProxyHops { get; init; } = 1;

    /// <summary>
    /// Weitere Namen, unter denen Browser und API-Zugänge den Server ansprechen (<c>updates.example.com</c>, <c>*.example.com</c>). Ohne
    /// Eintrag gelten IP-Adressen, <c>localhost</c>, der Rechnername und die öffentliche Adresse aus den Einstellungen.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    /// <summary>Protokoll.</summary>
    public LogOptions Log { get; init; } = new();

    /// <summary>Unbeaufsichtigte Einrichtung.</summary>
    public SetupOptions Setup { get; init; } = new();

    /// <summary><c>/metrics</c> anbieten.</summary>
    public bool Metrics { get; init; } = true;

    /// <summary>Größte Anfrage in MiB an die Verwaltung (Hochladen von Paketen).</summary>
    public int MaxRequestMegabytes { get; init; } = 64;

    /// <summary>
    /// Ordner für die Update-Dateien, wenn sie nicht im Datenordner liegen sollen (große Festplatte). Relative Pfade gelten ab dem Datenordner. Mehrere
    /// Knoten brauchen denselben Ordner.
    /// </summary>
    public string ContentFolder { get; init; } = "inhalt";

    /// <summary>Demobetrieb: Beispieldaten, eigener Ordner in Temp.</summary>
    public bool Demo { get; init; }

    /// <summary>Sprache der Beispieldaten, eine aus <see cref="ProductInfo.Languages"/>.</summary>
    public string DemoLanguage { get; init; } = "en";

    /// <summary>Hauptschlüssel für Geheimnisse (Base64, 32 Byte); sonst Datei <c>schluessel</c> im Datenordner.</summary>
    public string? MasterKey { get; init; }

    /// <summary>Kosten des Kennwort-Hashs (PBKDF2-SHA512). Nur für Tests kleiner als die Vorgabe.</summary>
    public int PasswordIterations { get; init; } = Security.PasswordHasher.DefaultIterations;

    /// <summary>Vorgabeadresse.</summary>
    public const string DefaultUrl = "http://127.0.0.1:9330";

    /// <summary>Vorgabeadresse des Windows-Zugangs.</summary>
    public const string DefaultClientUrl = "https://*:8531";

    /// <summary>Die Verwaltung hört nur auf dem eigenen Rechner.</summary>
    public bool LoopbackOnly => Urls.All(IsLoopback);

    /// <summary>Die Adresse ist nur auf dem eigenen Rechner erreichbar.</summary>
    public static bool IsLoopback(string url) => Uri.TryCreate(url.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0"), UriKind.Absolute, out var uri) && uri.IsLoopback;

    /// <summary>
    /// Wirft <see cref="IOException"/>, wenn der Server dorthin keine Verbindung aufbauen darf: Die Demo spricht nur mit dem eigenen Rechner, auch wenn jemand Mailserver, Webhook oder
    /// Anmeldedienst einträgt. Vor jeder ausgehenden Verbindung aufrufen; für Microsoft entscheidet <see cref="Sync.Outbound"/>.
    /// </summary>
    internal void RequireReachable(string host)
    {
        if (Demo && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !(System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address))) throw new IOException("Die Demo verbindet sich nur mit dem eigenen Rechner.");
    }

    /// <summary>Adressen, auf denen der Windows-Zugang wirklich hört.</summary>
    public IReadOnlyList<string> EffectiveClientUrls() =>
        ClientUrls ?? (!string.IsNullOrWhiteSpace(ClientHttps.Certificate) || ClientHttps.Names.Count > 0 || Security.ClientAuthority.ExistsIn(DataFolder) ? [DefaultClientUrl] : []);
}

/// <summary>Angaben zur Datenbank.</summary>
public sealed record DatabaseOptions
{
    /// <summary>Art der Datenbank.</summary>
    public DatabaseKind Kind { get; init; } = DatabaseKind.Sqlite;

    /// <summary>Verbindungszeichenfolge für PostgreSQL (Npgsql). Bei SQLite leer.</summary>
    public string? ConnectionString { get; init; }

    /// <summary>Dateiname der SQLite-Datenbank im Datenordner.</summary>
    public const string SqliteFileName = "vorrat.db";
}

/// <summary>Angaben zum Zertifikat: PFX mit Kennwort oder PEM mit Schlüsseldatei. Relative Pfade gelten ab dem Datenordner.</summary>
public sealed record HttpsOptions
{
    /// <summary>PFX- oder PEM-Datei (bei PEM samt Zwischenzertifikaten).</summary>
    public string? Certificate { get; init; }

    /// <summary>Schlüsseldatei zu einem PEM-Zertifikat; leer, wenn der Schlüssel in derselben Datei steht.</summary>
    public string? Key { get; init; }

    /// <summary>Kennwort der PFX- oder Schlüsseldatei.</summary>
    public string? Password { get; init; }

    /// <summary>Browser anweisen, diesen Rechnernamen ein halbes Jahr lang nur noch verschlüsselt anzusprechen (HSTS).</summary>
    public bool Hsts { get; init; } = true;
}

/// <summary>
/// Zertifikat des Windows-Zugangs: ein eigenes aus einer Datei (z. B. der Zertifizierungsstelle des Unternehmens) oder eines, das der Server mit
/// seiner eigenen Stelle ausstellt und von selbst erneuert.
/// </summary>
public sealed record ClientHttpsOptions
{
    /// <summary>PFX- oder PEM-Datei; hat Vorrang vor <see cref="Names"/>.</summary>
    public string? Certificate { get; init; }

    /// <summary>Schlüsseldatei zu einem PEM-Zertifikat.</summary>
    public string? Key { get; init; }

    /// <summary>Kennwort der PFX- oder Schlüsseldatei.</summary>
    public string? Password { get; init; }

    /// <summary>Namen und Adressen, für die der Server selbst ein Zertifikat ausstellt.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];
}

/// <summary>Angaben zum Protokoll.</summary>
public sealed record LogOptions
{
    /// <summary>Kleinste Stufe: trace, debug, information, warning, error.</summary>
    public string Level { get; init; } = "information";

    /// <summary>Protokolldateien im Datenordner schreiben.</summary>
    public bool File { get; init; } = true;

    /// <summary>Tage, die Protokolldateien bleiben.</summary>
    public int RetainDays { get; init; } = 30;

    /// <summary>Größte Protokolldatei in MiB, danach beginnt eine neue.</summary>
    public int MaxFileMegabytes { get; init; } = 20;

    /// <summary>Warnungen und Fehler zusätzlich ins Windows-Ereignisprotokoll (nur unter Windows).</summary>
    public bool EventLog { get; init; }
}

/// <summary>Einrichtung ohne Browser: legt beim ersten Start das Administratorkonto an.</summary>
public sealed record SetupOptions
{
    /// <summary>Fester Einrichtungscode statt eines zufälligen (Verteilung auf mehrere Knoten).</summary>
    public string? Code { get; init; }

    /// <summary>Benutzername des ersten Administrators.</summary>
    public string? AdminUser { get; init; }

    /// <summary>Kennwort des ersten Administrators; muss bei der ersten Anmeldung geändert werden.</summary>
    public string? AdminPassword { get; init; }

    /// <summary>Datei, in der das Kennwort steht (z. B. ein eingehängtes Geheimnis des Containers).</summary>
    public string? AdminPasswordFile { get; init; }

    /// <summary>Name der Installation.</summary>
    public string? InstanceName { get; init; }
}

/// <summary>Feste Angaben zum Produkt.</summary>
public static class ProductInfo
{
    /// <summary>Produktname.</summary>
    public const string Name = "Vorrat";

    /// <summary>Name des Windows-Dienstes und der systemd-Einheit; unter Windows zugleich der Name seines Kontos.</summary>
    public const string ServiceName = "ictbaden-vorrat";

    /// <summary>Stand der API; steigt nur bei unverträglichen Änderungen.</summary>
    public const int ApiVersion = 1;

    /// <summary>Version ohne Bauangaben.</summary>
    public static string Version { get; } = Informational().Split('+')[0];

    /// <summary>Commit, aus dem gebaut wurde, falls bekannt.</summary>
    public static string? Commit { get; } = Informational().Split('+') is [_, { Length: > 0 } commit, ..] ? commit[..Math.Min(commit.Length, 12)] : null;

    /// <summary>Sprachen der Oberfläche.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["en", "de", "es", "fr", "zh-Hans"];

    /// <summary>Passende unterstützte Sprache zu einer Kennung wie <c>de-AT</c> oder <c>zh-CN</c>.</summary>
    public static string? MatchLanguage(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var exact = Languages.FirstOrDefault(l => l.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var main = tag.Split('-', '_')[0];
        return Languages.FirstOrDefault(l => l.Split('-')[0].Equals(main, StringComparison.OrdinalIgnoreCase));
    }

    private static string Informational() =>
        typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
}

/// <summary>Dieser Serverprozess in einem Verbund von Knoten.</summary>
public sealed class NodeInfo(TimeProvider time)
{
    /// <summary>Kennung: Rechnername und Zufallsteil, je Start neu.</summary>
    public string Id { get; } = $"{Environment.MachineName}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3))}";

    /// <summary>Startzeit.</summary>
    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();
}
