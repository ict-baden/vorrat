// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Content;

/// <summary>Themen, Stände und Ereignisse des Moduls <c>content</c>.</summary>
public static class ContentTopics
{
    /// <summary>Ereignisthema: Zustand oder Fortschritt von Dateien hat sich geändert (<c>{ state, sha256 }</c>, höchstens einmal je Sekunde).</summary>
    public const string Content = "content";

    /// <summary>
    /// Stand in <see cref="IStamps"/>; steigt in derselben Transaktion, in der eine Datei <c>ready</c> wird oder es nicht mehr ist. Der
    /// Windows-Zugang rechnet dann neu.
    /// </summary>
    public const string Stamp = "content.ready";

    /// <summary>Betriebsereignis: Eine Datei ließ sich nicht laden. Werte: <c>file</c>. Zustandsschlüssel <c>content.failed</c>.</summary>
    public const string Failed = "content.failed";

    /// <summary>Betriebsereignis: Es laden wieder alle Dateien. Beendet <c>content.failed</c> oder <c>content.diskFull</c>.</summary>
    public const string Recovered = "content.recovered";

    /// <summary>Betriebsereignis: Der Platz reicht nicht, das Laden ruht. Werte: <c>needed</c>, <c>free</c> in ganzen Gigabyte. Zustandsschlüssel <c>content.diskFull</c>.</summary>
    public const string DiskFull = "content.diskFull";
}

/// <summary>Zustand einer Update-Datei auf diesem Server.</summary>
public enum ContentState
{
    /// <summary>Wird gebraucht und ist nicht da; sie kommt mit einem Paket. Auch ein Server am Netz kennt das, wenn Microsoft keine Adresse nennt.</summary>
    Missing,

    /// <summary>Wartet auf das Laden.</summary>
    Queued,

    /// <summary>Wird geladen.</summary>
    Loading,

    /// <summary>Vollständig, SHA-1 und SHA-256 geprüft.</summary>
    Ready,

    /// <summary>Laden gescheitert; der Grund steht dabei. Wird in wachsenden Abständen wiederholt.</summary>
    Failed,
}

/// <summary>Dateien eines Updates mit allen gebündelten Teilen.</summary>
/// <param name="State">
/// <c>ready</c> nur, wenn alles da ist; sonst der Zustand, der am meisten sagt: <c>failed</c> vor <c>missing</c> vor <c>loading</c> vor <c>queued</c>. Ohne
/// Dateien <c>ready</c>. Nicht angeforderte Dateien zählen als <c>missing</c>.
/// </param>
/// <param name="ReadyBytes">Vorhandene Bytes.</param>
/// <param name="TotalBytes">Benötigte Bytes; jede Datei einmal.</param>
/// <param name="ReadyAt">Wann die letzte Datei fertig wurde; nur bei <c>ready</c>. Ab da gilt die Freigabe für Windows als geändert.</param>
public sealed record UpdateContentState(ContentState State, long ReadyBytes, long TotalBytes, DateTimeOffset? ReadyAt);

/// <summary>Beschreibung einer Datei; die Prüfsummen stammen aus Microsofts Metadaten.</summary>
/// <param name="Sha256">SHA-256 in Kleinbuchstaben; zugleich der Name im Ordner.</param>
/// <param name="Sha1">SHA-1 in Kleinbuchstaben; so nennt Windows die Datei.</param>
/// <param name="Size">Größe in Bytes.</param>
/// <param name="Name">Dateiname bei Microsoft; daraus kommt die Endung in der Adresse.</param>
public sealed record ContentDescription(string Sha256, string Sha1, long Size, string Name);

/// <summary>Eine fertige Datei.</summary>
/// <param name="File">Beschreibung.</param>
/// <param name="Path">Vollständiger Pfad. Nur lesen; löschen kann sie das Aufräumen, das offene Dateien verschont.</param>
public sealed record ReadyFile(ContentDescription File, string Path);

/// <summary>Was eine Anforderung bedeutet.</summary>
/// <param name="Files">Verlangte Dateien.</param>
/// <param name="Bytes">Ihre Größe.</param>
/// <param name="OpenBytes">Davon noch nicht vorhanden.</param>
public sealed record ContentRequestResult(int Files, long Bytes, long OpenBytes);

/// <summary>Platz für Update-Dateien.</summary>
/// <param name="UsedBytes">Belegt durch fertige Dateien.</param>
/// <param name="OpenBytes">Fehlt noch für alles Angeforderte.</param>
/// <param name="FreeBytes">Frei auf dem Datenträger.</param>
/// <param name="ReservedBytes">Davon soll frei bleiben (Einstellung <see cref="ContentSettings.MinFreeGigabytes"/>).</param>
public sealed record ContentSpace(long UsedBytes, long OpenBytes, long FreeBytes, long ReservedBytes);

/// <summary>
/// Update-Dateien im Ordner <see cref="VorratOptions.ContentFolder"/>. Prüft keine Rechte. Verschlüsselte Dateien und solche ohne SHA-256 kommen nie vor.
/// </summary>
public interface IContentFiles
{
    /// <summary>
    /// Sorgt dafür, dass alle Dateien dieser Updates samt gebündelter Teile und Lizenztexte vorhanden sind oder geladen werden. Legt fehlende Zeilen
    /// an (<c>queued</c>, auf einem Server ohne Netz <c>missing</c>) und stößt das Laden nach dem Commit an; vorhandene behalten ihren Zustand. Aufgerufen in der
    /// Transaktion einer Freigabe und vom Einlesen eines Pakets. Neue Revisionen freigegebener Updates fordert das Modul von selbst an, siehe <see cref="IContentUsage"/>. Der Aufrufer schreibt den Systemverlauf.
    /// </summary>
    Task<ContentRequestResult> RequestAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds);

    /// <summary>Zustand je Update, mit allen gebündelten Teilen der gültigen Revision. Unbekannte Updates fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<Guid, UpdateContentState>> StatesAsync(IReadOnlyCollection<Guid> updateIds, CancellationToken ct = default);

    /// <summary>Zustand einzelner Dateien nach SHA-256; nicht angeforderte fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<string, ContentState>> FileStatesAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default);

    /// <summary>Fertige Datei zu einem SHA-1, für die Auslieferung und <c>GetFileLocations</c>; <c>null</c>, wenn sie nicht da ist.</summary>
    Task<ReadyFile?> FindAsync(string sha1, CancellationToken ct = default);

    /// <summary>Alle fertigen Dateien aus einer Auswahl nach SHA-256, für ein Paket.</summary>
    Task<IReadOnlyList<ReadyFile>> ReadyAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default);

    /// <summary>
    /// Nimmt eine Datei aus einem Paket auf: prüft Größe, SHA-1 und SHA-256 beim Kopieren und stellt sie erst danach unter ihrem Namen bereit. Schon
    /// vorhandene werden übergangen. Falscher Inhalt: <see cref="ContentErrors.Corrupt"/>.
    /// </summary>
    Task AddAsync(ContentDescription file, Stream content, CancellationToken ct = default);

    /// <summary>Platzbedarf.</summary>
    Task<ContentSpace> SpaceAsync(CancellationToken ct = default);

    /// <summary>
    /// Der Ordner ist da. Fehlt er, etwa weil eine Platte nicht eingehängt ist, bleibt der eingetragene Zustand der Dateien stehen, aber ausliefern lässt sich keine. Der
    /// Windows-Zugang bietet dann nichts an, statt jeden Rechner in einen gescheiterten Download zu schicken.
    /// </summary>
    bool IsReachable => true;
}

/// <summary>
/// Nennt Updates, deren Dateien bleiben müssen. Was niemand nennt, löscht das Aufräumen nach einer Schonfrist; auch gibt der Windows-Zugang nur Dateien
/// dieser Updates heraus. Neu gefragt wird, sobald der Stand <c>approvals</c> oder der des Katalogs steigt. Umgesetzt von <c>approvals</c>; anmelden mit
/// <c>services.AddSingleton&lt;IContentUsage, …&gt;()</c>. Ohne Umsetzung wird nichts gelöscht und nichts ausgeliefert.
/// </summary>
public interface IContentUsage
{
    /// <summary>Alle zurzeit für mindestens eine Gruppe freigegebenen Updates.</summary>
    Task<IReadOnlyCollection<Guid>> WantedAsync(DbSession session);

    /// <summary>
    /// Weitere Updates, deren vorhandene Dateien bleiben, zum Beispiel weil sie nicht noch einmal zu bekommen wären. Geladen und ausgeliefert wird dafür nichts, und in ein Paket
    /// kommen sie nicht.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> KeptAsync(DbSession session) => Task.FromResult<IReadOnlyCollection<Guid>>([]);
}

/// <summary>Adressen der Dateien auf dem Windows-Zugang. Der Windows-Zugang schreibt sie in seine Antworten, <c>content</c> beantwortet sie.</summary>
public static class ContentAddress
{
    /// <summary>Beginn aller Adressen; wie bei WSUS, damit Regeln in Firewalls und Zwischenspeichern weiter passen.</summary>
    public const string Prefix = "/Content/";

    /// <summary>Pfad einer Datei, z. B. <c>/Content/09/C0C7…BD09.exe</c>: Ordner aus den letzten zwei Zeichen, SHA-1 in Großbuchstaben, Endung des Namens.</summary>
    public static string PathOf(string sha1, string name)
    {
        var hash = sha1.ToUpperInvariant();
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension.Length is < 2 or > 12 || !extension.AsSpan(1).ContainsOnlyAsciiLettersOrDigits()) extension = ""; // der Name ist fremder Text
        return $"{Prefix}{hash[^2..]}/{hash}{extension}";
    }

    /// <summary>SHA-1 aus dem Dateinamen einer Adresse; <c>null</c>, wenn er keinen enthält. Die Endung zählt nicht.</summary>
    public static string? Sha1Of(string fileName)
    {
        var name = fileName.AsSpan();
        if (name.IndexOf('.') is >= 0 and var dot) name = name[..dot];
        return name.Length == 40 && name.IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 ? name.ToString().ToLowerInvariant() : null;
    }

    private static bool ContainsOnlyAsciiLettersOrDigits(this ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        }
        return true;
    }
}

/// <summary>Laden und Aufheben von Update-Dateien (Einstellung <c>content.files</c>).</summary>
public sealed record ContentSettings
{
    /// <summary>Gleichzeitige Downloads.</summary>
    public int ParallelDownloads { get; init; } = 4;

    /// <summary>So viele Gigabyte bleiben auf dem Datenträger frei; darunter ruht das Laden.</summary>
    public int MinFreeGigabytes { get; init; } = 20;

    /// <summary>So viele Tage bleiben Dateien, die keine Freigabe mehr braucht.</summary>
    public int KeepUnusedDays { get; init; } = 14;

    /// <summary>Höchstens so viele Megabit je Sekunde für alle Downloads zusammen; 0 = unbegrenzt.</summary>
    public int MaxMegabitsPerSecond { get; init; }

    /// <summary>Geladen wird ab dieser vollen Stunde, in der Zeitzone des Servers.</summary>
    public int FromHour { get; init; }

    /// <summary>Und bis zu dieser; gleich <see cref="FromHour"/> = rund um die Uhr. Vor <see cref="FromHour"/> = über Mitternacht.</summary>
    public int UntilHour { get; init; }
}

/// <summary>Fehler des Moduls <c>content</c> (3000–3999).</summary>
public static class ContentErrors
{
    /// <summary>Der Platz reicht nicht.</summary>
    public static readonly ErrorCode DiskFull = new(507, "VOR-3001", "content.diskFull");

    /// <summary>Größe oder Prüfsumme stimmt nicht.</summary>
    public static readonly ErrorCode Corrupt = new(422, "VOR-3002", "content.corrupt");

    /// <summary>Microsofts Dateiserver ist nicht erreichbar.</summary>
    public static readonly ErrorCode Unreachable = new(503, "VOR-3003", "content.unreachable");

    /// <summary>Microsoft hat die Datei nicht mehr oder nennt keine Adresse.</summary>
    public static readonly ErrorCode Unavailable = new(404, "VOR-3004", "content.unavailable");

    /// <summary>Der Ordner für die Dateien ist nicht erreichbar oder nicht beschreibbar.</summary>
    public static readonly ErrorCode FolderUnavailable = new(503, "VOR-3005", "content.folderUnavailable");
}

/// <summary>Modul <c>content</c>. Hier steht, was zum Vertrag gehört; die Dienste ergänzt die Umsetzung.</summary>
public sealed class ContentModule : IModule
{
    /// <inheritdoc/>
    public string Name => "content";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddSingleton(new ContentTimes());
        services.AddSingleton(DiskSpace.System);
        services.AddSingleton<ContentFolder>();
        services.AddSingleton<ContentSignal>();
        services.AddSingleton<ContentFiles>();
        services.AddSingleton<IContentFiles>(sp => sp.GetRequiredService<ContentFiles>());
        services.AddSingleton<ContentRelease>();
        services.AddSingleton<ContentDelivery>();
        services.AddSingleton<ContentService>();
        services.AddSingleton<IUpdateExtension, ContentUpdateExtension>();
        services.AddHostedService<ContentWorker>();
        services.AddScheduledTask<UnusedFilesTask>();
        services.AddScheduledTask<FileCheckTask>();
        services.AddNoticeSource<ContentNotices>();
        services.AddRestoreCleanup<ContentRestoreCleanup>();
        services.AddEventTopic(ContentTopics.Content, Permissions.UpdatesView);
        services.AddEventTypes(ContentTopics.Failed, ContentTopics.Recovered, ContentTopics.DiskFull);
        services.AddSettings(new SettingsSection<ContentSettings>("content.files", Permissions.SyncManage)
            .Integer(s => s.ParallelDownloads, 1, 16)
            .Integer(s => s.MinFreeGigabytes, 1, 10_000, "gigabytes")
            .Integer(s => s.KeepUnusedDays, 0, 3650, "days")
            .Integer(s => s.MaxMegabitsPerSecond, 0, 100_000)
            .Integer(s => s.FromHour, 0, 23)
            .Integer(s => s.UntilHour, 0, 23));
    }
}
