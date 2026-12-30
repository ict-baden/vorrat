// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Transfer;

/// <summary>Themen und Ereignisse des Moduls <c>transfer</c>.</summary>
public static class TransferTopics
{
    /// <summary>Ereignisthema: Ausgabe oder Einlesen begonnen, vorangekommen (höchstens einmal je Sekunde) oder beendet (<c>{ package }</c>).</summary>
    public const string Transfer = "transfer";

    /// <summary>Betriebsereignis: Ein Paket wurde eingelesen. Werte: <c>sender</c>, <c>counter</c>, <c>count</c> neue Updates.</summary>
    public const string Imported = "transfer.imported";

    /// <summary>Betriebsereignis: Ein Paket wurde abgewiesen. Werte: <c>file</c>.</summary>
    public const string Rejected = "transfer.rejected";
}

/// <summary>Was ein Paket enthalten soll.</summary>
/// <param name="UpdateIds">
/// Verlangte Updates. Das Paket enthält dazu selbst alle Teile, Voraussetzungen und Kategorien (<see cref="Catalog.CatalogGraph.Close"/>) und die Dateien, soweit das
/// Gegenüber sie laut seiner Bestandsliste nicht schon hat.
/// </param>
public sealed record TransferScope(IReadOnlyCollection<Guid> UpdateIds);

/// <summary>Bestätigter Absender eines Pakets.</summary>
/// <param name="Fingerprint">Bleibt gleich, auch wenn ihn jemand umbenennt oder entfernt und neu einträgt.</param>
/// <param name="Name">Name auf diesem Server.</param>
public sealed record TransferSender(string Fingerprint, string Name);

/// <summary>
/// Weiterer Inhalt eines Pakets aus einem anderen Modul, zum Beispiel die Freigaben. Anmelden mit <c>services.AddSingleton&lt;ITransferSource, …&gt;()</c>.
/// <c>transfer</c> selbst überträgt Metadaten und Dateien und unterschreibt alles zusammen; was hier ankommt, ist also geprüft und stammt von einem bestätigten
/// Absender. Trotzdem gelten Grenzen: Der Inhalt darf höchstens <see cref="MaxBytes"/> groß sein.
/// </summary>
public interface ITransferSource
{
    /// <summary>Größter Inhalt je Quelle.</summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>Fester Name in Kleinbuchstaben, zugleich der Dateiname im Paket: <c>approvals</c> → <c>approvals.json</c>. Unbekannte Namen übergeht das Einlesen mit einem Hinweis.</summary>
    string Name { get; }

    /// <summary>Beim Ausgeben und Einlesen nur auf ausdrücklichen Wunsch dabei. Die Auswahl steht in der Oberfläche; Text <c>transfer.source.&lt;Name&gt;</c>.</summary>
    bool Optional { get; }

    /// <summary>Inhalt für ein Paket als JSON; <c>null</c>, wenn es nichts zu übertragen gibt.</summary>
    Task<byte[]?> ExportAsync(IAccess access, TransferScope scope, CancellationToken ct);

    /// <summary>
    /// Übernimmt den Inhalt. Läuft in der letzten Transaktion des Einlesens, nachdem Katalog und Dateien aufgenommen sind, und schreibt den eigenen Eintrag im
    /// Systemverlauf. Eine Ausnahme macht auch den Zähler und die Veröffentlichung des Katalogs rückgängig. Gruppen werden nach Namen zugeordnet, denn
    /// Kennungen sind auf jedem Server andere.
    /// </summary>
    /// <returns>Hinweise für den Bericht, z. B. nicht gefundene Gruppen.</returns>
    Task<IReadOnlyList<LocalizedText>> ImportAsync(DbTx tx, IAccess access, TransferSender sender, byte[] content);

    /// <summary>
    /// Statt <see cref="ImportAsync"/>, wenn der Inhalt vorerst nur ein Vorschlag ist: ändert nichts, meldet aber, was dem hiesigen Stand widerspricht und nicht warten sollte.
    /// </summary>
    /// <returns>Hinweise für den Bericht.</returns>
    Task<IReadOnlyList<LocalizedText>> CompareAsync(DbTx tx, TransferSender sender, byte[] content) => Task.FromResult<IReadOnlyList<LocalizedText>>([]);

    /// <summary>
    /// Beschreibt den Inhalt in Zeilen, ohne etwas zu ändern: Hat der Verwalter die Übernahme für diesen Absender nicht erlaubt, zeigt die Oberfläche ihn so als
    /// Vorschlag. Ohne eigene Umsetzung bleibt es beim Namen der Quelle. <paramref name="sender"/> ist leer, wenn darüber nichts mehr zu entscheiden ist.
    /// </summary>
    Task<IReadOnlyList<LocalizedText>> DescribeAsync(IAccess access, TransferSender? sender, byte[] content, CancellationToken ct) => Task.FromResult<IReadOnlyList<LocalizedText>>([]);
}

/// <summary>Ordner für Pakete auf dem Server (Einstellung <c>transfer.folders</c>), zum Beispiel ein eingehängter Datenträger.</summary>
public sealed record TransferSettings
{
    /// <summary>Vollständige Pfade. Nur in diesen Ordnern und darunter schreibt und liest der Server Pakete.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];
}

/// <summary>Richtung eines Pakets.</summary>
public enum TransferDirection
{
    /// <summary>Ausgegeben.</summary>
    Export,

    /// <summary>Eingelesen.</summary>
    Import,
}

/// <summary>Zustand eines Pakets.</summary>
public enum TransferState
{
    /// <summary>In Arbeit.</summary>
    Running,

    /// <summary>Fertig.</summary>
    Succeeded,

    /// <summary>Gescheitert oder abgewiesen; nichts wurde übernommen.</summary>
    Failed,

    /// <summary>Abgebrochen.</summary>
    Cancelled,
}

/// <summary>Fehler des Moduls <c>transfer</c> (6000–6499).</summary>
public static class TransferErrors
{
    /// <summary>Die Unterschrift stimmt nicht: beschädigt oder verändert.</summary>
    public static readonly ErrorCode SignatureInvalid = new(422, "VOR-6001", "transfer.signatureInvalid");

    /// <summary>Der Absender ist hier noch nicht bestätigt. Werte: <c>name</c>, <c>fingerprint</c>.</summary>
    public static readonly ErrorCode SenderUnknown = new(409, "VOR-6002", "transfer.senderUnknown");

    /// <summary>Ein neueres Paket dieses Absenders ist schon eingelesen. Werte: <c>counter</c>, <c>last</c>.</summary>
    public static readonly ErrorCode Outdated = new(409, "VOR-6003", "transfer.outdated");

    /// <summary>Es fehlen Teile des Pakets. Wert: <c>missing</c>.</summary>
    public static readonly ErrorCode Incomplete = new(422, "VOR-6004", "transfer.incomplete");

    /// <summary>Eine Datei im Paket ist beschädigt. Wert: <c>file</c>.</summary>
    public static readonly ErrorCode FileCorrupt = new(422, "VOR-6005", "transfer.fileCorrupt");

    /// <summary>Kein Paket von Vorrat oder eines einer neueren Fassung.</summary>
    public static readonly ErrorCode Unreadable = new(422, "VOR-6006", "transfer.unreadable");

    /// <summary>Es wird schon ein Paket ausgegeben oder eingelesen.</summary>
    public static readonly ErrorCode Running = new(409, "VOR-6007", "transfer.running");

    /// <summary>Der Ordner liegt nicht unter einem der erlaubten Ordner oder ist nicht erreichbar.</summary>
    public static readonly ErrorCode FolderUnavailable = new(422, "VOR-6008", "transfer.folderUnavailable");

    /// <summary>Zu den ausgewählten Updates fehlen Dateien auf diesem Server. Wert: <c>count</c>.</summary>
    public static readonly ErrorCode FilesMissing = new(409, "VOR-6009", "transfer.filesMissing");

    /// <summary>Das Paket setzt Updates oder Dateien voraus, die es hier nicht gibt. Wert: <c>count</c>.</summary>
    public static readonly ErrorCode BaseMissing = new(409, "VOR-6010", "transfer.baseMissing");

    /// <summary>Von diesem Server liegt schon eine neuere Bestandsliste vor.</summary>
    public static readonly ErrorCode InventoryOutdated = new(409, "VOR-6011", "transfer.inventoryOutdated");

    /// <summary>Im Ordner ist zu wenig Platz. Werte: <c>needed</c>, <c>free</c> in ganzen Megabyte.</summary>
    public static readonly ErrorCode FolderFull = new(507, "VOR-6012", "transfer.folderFull");

    /// <summary>Der Server wurde währenddessen beendet.</summary>
    public static readonly ErrorCode Interrupted = new(409, "VOR-6013", "transfer.interrupted");

    /// <summary>Es gibt nichts zu übertragen.</summary>
    public static readonly ErrorCode NothingToSend = new(409, "VOR-6014", "transfer.nothingToSend");
}

/// <summary>Modul <c>transfer</c>. Hier steht, was zum Vertrag gehört; die Dienste ergänzt die Umsetzung.</summary>
public sealed class TransferModule : IModule
{
    /// <inheritdoc/>
    public string Name => "transfer";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddEventTopic(TransferTopics.Transfer);
        services.AddEventTypes(TransferTopics.Imported, TransferTopics.Rejected);
        services.AddSecretColumn("transfer_identity", "secret");
        services.AddContentReference("transfer_peers", "inventory_sha256");
        services.AddContentReference("transfer_contents", "content_sha256");
        services.AddSettings(new SettingsSection<TransferSettings>("transfer.folders", Permissions.OperationsSettings)
            .List(s => s.Folders, 20, folder => folder.Contains('\0') || !Path.IsPathFullyQualified(folder) ? "transfer.folderInvalid" : null));
        services.AddSingleton<TransferIdentity>();
        services.AddSingleton<TransferFolders>();
        services.AddSingleton<TransferUploads>();
        services.AddSingleton<PeerService>();
        services.AddSingleton<PackageService>();
        services.AddSingleton<ExportService>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<TransferJobs>();
        services.AddHostedService(sp => sp.GetRequiredService<TransferJobs>());
        services.AddStartupStep<TransferStartup>();
        services.AddScheduledTask<TransferCleanupTask>();
        services.AddRestoreCleanup<TransferRestoreCleanup>();
    }
}
