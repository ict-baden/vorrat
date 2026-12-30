// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Protocol;
using Vorrat.Upstream;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Catalog;

/// <summary>Themen und Stände des Katalogs.</summary>
public static class CatalogTopics
{
    /// <summary>
    /// Ereignisthema: Der Katalog wurde veröffentlicht (<c>{ stamp }</c>). Wer daraus etwas ableitet, zum Beispiel automatische Freigaben, hört
    /// darauf und sieht zusätzlich im Takt nach.
    /// </summary>
    public const string Catalog = "catalog";

    /// <summary>Stand in <see cref="IStamps"/>; steigt mit jeder Veröffentlichung und jedem Entfernen. Gleich <see cref="CatalogGraph.Stamp"/>.</summary>
    public const string Stamp = "catalog.graph";

    /// <summary>
    /// Wert in <see cref="ServerValues"/>: Es ist etwas aufgenommen, aber noch nicht veröffentlicht. <see cref="ICatalogWriter"/> setzt ihn mit jeder Portion und entfernt ihn beim
    /// Veröffentlichen. Siehe <see cref="CatalogGraph.IsProvisional"/>.
    /// </summary>
    public const string Unpublished = "catalog.unpublished";
}

/// <summary>Ein Update zur Aufnahme in den Katalog, wie es von Microsoft oder aus einem Paket kommt.</summary>
/// <param name="Identity">Erwartete Kennung; das XML muss dieselbe nennen.</param>
/// <param name="Xml">Das ursprüngliche XML, unverändert (<see cref="UpstreamUpdate.Xml"/>).</param>
/// <param name="Urls">Adressen der Dateien bei Microsoft; leer, wenn das Update aus einem Paket kommt.</param>
public sealed record CatalogSource(UpdateIdentity Identity, ReadOnlyMemory<byte> Xml, IReadOnlyList<UpstreamFileUrl> Urls);

/// <summary>Eine nicht aufgenommene Revision.</summary>
/// <param name="Identity">Kennung.</param>
/// <param name="Reason">Technische Begründung für Protokoll und Ereignis.</param>
public sealed record CatalogRejection(UpdateIdentity Identity, string Reason);

/// <summary>Was eine Aufnahme bewirkt hat; über mehrere Portionen lässt es sich mit <c>+</c> zusammenzählen.</summary>
/// <param name="Added">Neu aufgenommene Revisionen aller Arten.</param>
/// <param name="NewUpdates">Davon neue, eigenständig verteilbare und gültige Updates: die Zahl für „12 neue Updates“.</param>
/// <param name="Expired">Davon zurückgezogene Revisionen.</param>
/// <param name="Known">Schon vorhandene, übergangene Revisionen.</param>
/// <param name="Rejected">Nicht lesbare Revisionen. Sie halten die übrigen nicht auf.</param>
public sealed record CatalogImportResult(int Added, int NewUpdates, int Expired, int Known, IReadOnlyList<CatalogRejection> Rejected)
{
    /// <summary>Nichts geschehen.</summary>
    public static CatalogImportResult None { get; } = new(0, 0, 0, 0, []);

    /// <summary>Summe zweier Ergebnisse.</summary>
    public static CatalogImportResult operator +(CatalogImportResult a, CatalogImportResult b) =>
        new(a.Added + b.Added, a.NewUpdates + b.NewUpdates, a.Expired + b.Expired, a.Known + b.Known, [.. a.Rejected, .. b.Rejected]);
}

/// <summary>
/// Nimmt Updates in den Katalog auf; benutzt vom Abgleich und vom Einlesen eines Pakets.
/// <para>
/// Ablauf: <see cref="ImportAsync"/> mit allen Revisionen, danach einmal <see cref="PublishAsync(Actor, CancellationToken)"/>. Bis dahin arbeiten Freigaben und
/// Windows-Zugang mit dem vorigen Stand weiter; ein abgebrochener Lauf hinterlässt nur Revisionen, die der nächste übergeht. Startet der Server mitten in
/// einem Lauf neu, sind die schon aufgenommenen sichtbar; angeboten wird davon nur, was vollständig ist (<see cref="CatalogNode.IsComplete"/>), und bis zum
/// Veröffentlichen entscheidet nichts von selbst darüber (<see cref="CatalogGraph.IsProvisional"/>).
/// </para>
/// <para>
/// Zusagen: Jede Revision hat genau eine Nummer, die nie einer anderen gegeben wird, auch nicht nach Entfernen und erneutem Aufnehmen. Erneutes
/// Aufnehmen ändert nichts außer den Adressen der Dateien. Die Reihenfolge ist gleichgültig: Es gilt die höchste Revision, und Bündel dürfen vor
/// ihren Teilen kommen.
/// </para>
/// </summary>
public interface ICatalogWriter
{
    /// <summary>
    /// Nimmt Updates in Portionen auf, jede in einer eigenen Transaktion mit Eintrag im Systemverlauf. Hält nie mehr als eine Portion im Speicher;
    /// die Quelle darf deshalb beliebig lang sein und beim Lesen aus dem Netz laden.
    /// </summary>
    /// <param name="actor">Handelnder für den Verlauf.</param>
    /// <param name="updates">Updates.</param>
    /// <param name="inTransaction">
    /// Läuft in jeder Transaktion vor dem Ende, mit dem Ergebnis dieser Portion: Alleinrecht prüfen, Fortschritt speichern. Nur Datenbank; kann bei einem
    /// Konflikt mehrmals laufen.
    /// </param>
    /// <param name="ct">Abbruch zwischen den Portionen und beim Vorbereiten.</param>
    Task<CatalogImportResult> ImportAsync(Actor actor, IAsyncEnumerable<CatalogSource> updates, Func<DbTx, CatalogImportResult, Task>? inTransaction = null, CancellationToken ct = default);

    /// <summary>
    /// Macht das Aufgenommene gültig: berechnet „ersetzt“, Größe und Neustartverhalten der Bündel neu, erhöht den Stand
    /// <see cref="CatalogTopics.Stamp"/> und meldet <see cref="CatalogTopics.Catalog"/> nach dem Commit.
    /// </summary>
    /// <remarks>Der Abgleich speichert seinen Anker in derselben Transaktion, das Paket seinen Zähler.</remarks>
    Task PublishAsync(DbTx tx, Actor actor);

    /// <summary>Wie <see cref="PublishAsync(DbTx, Actor)"/> in eigener Transaktion.</summary>
    Task PublishAsync(Actor actor, CancellationToken ct = default);

    /// <summary>Entfernt Updates mit allen Revisionen und veröffentlicht. Ihre Nummern bleiben vergeben. Liefert die Zahl der entfernten Revisionen.</summary>
    Task<int> RemoveAsync(DbTx tx, Actor actor, IReadOnlyCollection<Guid> updateIds);
}

/// <summary>
/// Lesender Zugang zum Katalog für die anderen Module. Prüft keine Rechte; das tut der Dienst, der die Angaben nach außen gibt.
/// </summary>
public interface ICatalog
{
    /// <summary>
    /// Voraussetzungen, Bündel und Ersetzungen im Speicher, auf dem Stand der letzten Veröffentlichung. Unveränderlich; bei jeder Anfrage neu holen (kostet eine
    /// kleine Abfrage) und während einer Berechnung behalten.
    /// </summary>
    Task<CatalogGraph> GraphAsync(CancellationToken ct = default);

    /// <summary>Wie <see cref="GraphAsync(CancellationToken)"/> innerhalb einer laufenden Sitzung (Transaktion).</summary>
    Task<CatalogGraph> GraphAsync(DbSession session);

    /// <summary>
    /// Welche der Revisionen geladen werden müssen. Vorhandene fehlen, ebenso vom Aufräumen entfernte: Microsoft nennt Bekanntes immer wieder, und
    /// Abgelaufenes soll nicht zurückkommen.
    /// </summary>
    Task<IReadOnlyList<UpdateIdentity>> MissingAsync(IReadOnlyCollection<UpdateIdentity> identities, CancellationToken ct = default);

    /// <summary>Kernteile für <c>SyncUpdates</c> nach Revisionsnummer. Unbekannte Nummern fehlen im Ergebnis.</summary>
    /// <remarks>Einzelne sind über 45 Millionen Zeichen lang; vorher mit <see cref="CatalogNode.CoreSize"/> begrenzen. Kleine liegen im Speicher.</remarks>
    Task<IReadOnlyDictionary<int, string>> CoreAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct = default);

    /// <summary>
    /// Übrige Teile für <c>GetExtendedUpdateInfo</c> nach Revisionsnummer: <see cref="UpdateFragmentSet.Extended"/>, Texte aller Sprachen (Auswahl mit
    /// <see cref="UpdateFragmentSet.BestLocalized"/>) und Lizenzbedingungen. <see cref="UpdateFragmentSet.Core"/> ist hier leer.
    /// </summary>
    Task<IReadOnlyDictionary<int, UpdateFragmentSet>> ExtendedAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct = default);

    /// <summary>Das ursprüngliche XML einer Revision, Byte für Byte wie aufgenommen; <c>null</c>, wenn es sie nicht gibt.</summary>
    Task<byte[]?> MetadataAsync(int revisionId, CancellationToken ct = default);

    /// <summary>
    /// Dateien genau dieser Revisionen, ohne die Teile von Bündeln; dafür die Nummern aus <see cref="CatalogGraph.Close"/> nehmen. Dieselbe Datei kommt je
    /// Revision einmal vor.
    /// </summary>
    Task<IReadOnlyList<CatalogFile>> FilesAsync(DbSession session, IReadOnlyCollection<int> revisionIds);

    /// <summary>Wie <see cref="FilesAsync(DbSession, IReadOnlyCollection{int})"/> mit eigener Sitzung.</summary>
    Task<IReadOnlyList<CatalogFile>> FilesAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct = default);

    /// <summary>Kurzangaben zu Updates für Listen, Berichte und Ereignisse. Entfernte und unbekannte fehlen im Ergebnis.</summary>
    /// <param name="updateIds">Updates.</param>
    /// <param name="language">Sprache der Oberfläche, siehe <see cref="ProductInfo.Languages"/>.</param>
    /// <param name="ct">Abbruch.</param>
    Task<IReadOnlyDictionary<Guid, UpdateSummary>> SummariesAsync(IReadOnlyCollection<Guid> updateIds, string language, CancellationToken ct = default);

    /// <summary>Produkte und Klassifikationen mit Namen: für die Auswahl beim Abgleich, für Filter und für Regeln.</summary>
    Task<CatalogCategories> CategoriesAsync(string language, CancellationToken ct = default);
}

/// <summary>
/// Schützt Updates vor dem Aufräumen. Module, die sich auf Updates beziehen (Freigaben, Zustände der Rechner), melden sich mit
/// <c>services.AddSingleton&lt;ICatalogUsage, …&gt;()</c> an.
/// </summary>
public interface ICatalogUsage
{
    /// <summary>Welche dieser Updates noch gebraucht werden. Läuft in der Transaktion, die danach entfernt.</summary>
    Task<IReadOnlyCollection<Guid>> InUseAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds);
}

/// <summary>Verwendung einer Datei.</summary>
public enum CatalogFileKind
{
    /// <summary>Teil des Updates.</summary>
    Payload,

    /// <summary>Lizenzbedingungen in einer Sprache.</summary>
    Eula,
}

/// <summary>Eine Datei einer Revision.</summary>
/// <param name="RevisionId">Revision.</param>
/// <param name="Kind">Verwendung.</param>
/// <param name="Name">Dateiname ohne Pfad.</param>
/// <param name="Size">Größe in Bytes.</param>
/// <param name="Sha1">SHA-1 in Kleinbuchstaben; daran erkennt Windows die Datei.</param>
/// <param name="Sha256">SHA-256 in Kleinbuchstaben; <c>null</c>, wenn Microsoft keine nennt. Solche Dateien nimmt Windows nicht an, sie werden nie geladen.</param>
/// <param name="PatchingType">Art, zum Beispiel <c>SelfContained</c> oder <c>Express</c>.</param>
/// <param name="IsEncrypted">Verschlüsselt und deshalb nicht verteilbar.</param>
/// <param name="Url">Adresse bei Microsoft; <c>null</c>, wenn das Update aus einem Paket stammt.</param>
public sealed record CatalogFile(int RevisionId, CatalogFileKind Kind, string Name, long Size, string Sha1, string? Sha256, string? PatchingType, bool IsEncrypted, string? Url);

/// <summary>Kurzangaben zu einem Update.</summary>
/// <param name="Id">Kennung des Updates.</param>
/// <param name="Title">Titel in der gewünschten Sprache.</param>
/// <param name="Kb">Artikelnummer ohne „KB“.</param>
/// <param name="Severity">Schweregrad: <c>critical</c>, <c>important</c>, <c>moderate</c>, <c>low</c> oder <c>null</c>.</param>
/// <param name="ClassificationId">Klassifikation.</param>
/// <param name="CreatedAt">Erscheinungsdatum.</param>
/// <param name="Expired">Von Microsoft zurückgezogen.</param>
/// <param name="Superseded">Durch ein neueres ersetzt.</param>
public sealed record UpdateSummary(Guid Id, string Title, string? Kb, string? Severity, Guid? ClassificationId, DateTimeOffset? CreatedAt, bool Expired, bool Superseded);

/// <summary>Eine Kategorie des Katalogs.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name in der gewünschten Sprache.</param>
/// <param name="Kind"><c>classification</c>, <c>product</c> oder <c>category</c> (Hersteller und Produktfamilie, nur zur Gliederung).</param>
/// <param name="ParentId">Übergeordnete Kategorie.</param>
/// <param name="Updates">Verteilbare, gültige Updates im Katalog, die ihr unmittelbar zugeordnet sind.</param>
/// <param name="ExcludedByDefault">Microsoft empfiehlt, sie nicht vorauszuwählen.</param>
public sealed record CatalogCategory(Guid Id, string Name, Upstream.Metadata.UpdateKind Kind, Guid? ParentId, int Updates, bool ExcludedByDefault);

/// <summary>Produkte und Klassifikationen, nach Namen sortiert.</summary>
/// <param name="Classifications">Klassifikationen.</param>
/// <param name="Products">Produkte und ihre Gliederung.</param>
public sealed record CatalogCategories(IReadOnlyList<CatalogCategory> Classifications, IReadOnlyList<CatalogCategory> Products);

/// <summary>Weiterer Filter der Updateliste, beigesteuert von einem anderen Modul.</summary>
/// <param name="Name">Name in der API: <c>filter.&lt;Name&gt;</c>.</param>
/// <param name="Condition">
/// Bedingung mit <c>{0}</c> für den Vergleich, wie bei <see cref="ListDefinition.Related"/>. Das Update der Zeile ist <c>u.update_id</c>, seine
/// Revision <c>u.revision_id</c>: <c>EXISTS (SELECT 1 FROM approvals a WHERE a.update_id = u.update_id AND a.action {0})</c>.
/// </param>
public sealed record UpdateFilter(string Name, string Condition);

/// <summary>
/// Ergänzt Liste und Einzelansicht der Updates um Angaben eines anderen Moduls. Anmelden mit
/// <c>services.AddSingleton&lt;IUpdateExtension, …&gt;()</c>. Die Felder sind vorgegeben, damit sich die API nicht mit jedem Modul ändert:
/// <c>Approvals</c> füllen die Freigaben, <c>Computers</c> die Rechner, <c>Content</c> die Dateien. Ohne das nötige Recht des Lesers bleiben sie leer.
/// </summary>
public interface IUpdateExtension
{
    /// <summary>Weitere Filter.</summary>
    IReadOnlyList<UpdateFilter> Filters => [];

    /// <summary>Ergänzt eine Seite der Liste, mit einer Abfrage für alle Einträge zusammen.</summary>
    Task AddAsync(IAccess access, IReadOnlyList<UpdateListItem> items, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Ergänzt die Einzelansicht; <see cref="UpdateListItem"/>-Felder sind durch <see cref="AddAsync(IAccess, IReadOnlyList{UpdateListItem}, CancellationToken)"/> schon gefüllt.</summary>
    Task AddAsync(IAccess access, UpdateDetail update, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Freigabe eines Updates, zusammengefasst über alle Gruppen.</summary>
public enum ApprovalSummary
{
    /// <summary>Noch niemand hat entschieden.</summary>
    Undecided,

    /// <summary>Für alle Gruppen freigegeben.</summary>
    Approved,

    /// <summary>Für einen Teil der Gruppen freigegeben.</summary>
    PartlyApproved,

    /// <summary>Abgelehnt.</summary>
    Declined,
}

/// <summary>Freigabe für eine Gruppe.</summary>
/// <param name="GroupId">Gruppe.</param>
/// <param name="GroupName">Name der Gruppe.</param>
/// <param name="Action"><c>install</c> oder <c>detectOnly</c>; <c>null</c> ohne Entscheidung.</param>
/// <param name="Deadline">Frist.</param>
/// <param name="ApprovedAt">Zeitpunkt der Entscheidung.</param>
/// <param name="GroupNameKey">Textschlüssel statt des Namens, solange niemand eine mitgelieferte Gruppe umbenannt hat.</param>
public sealed record UpdateGroupApproval(string GroupId, string GroupName, string? Action, DateTimeOffset? Deadline, DateTimeOffset? ApprovedAt, string? GroupNameKey);

/// <summary>Freigaben eines Updates.</summary>
/// <param name="Summary">Zusammenfassung.</param>
/// <param name="ApprovedGroups">Zahl der Gruppen mit <c>install</c>.</param>
public sealed record UpdateApprovals(ApprovalSummary Summary, int ApprovedGroups)
{
    /// <summary>Je Gruppe; nur in der Einzelansicht.</summary>
    public IReadOnlyList<UpdateGroupApproval>? Groups { get; init; }
}

/// <summary>Zustände der Rechner einer Gruppe.</summary>
/// <param name="GroupId">Gruppe.</param>
/// <param name="GroupName">Name der Gruppe.</param>
/// <param name="Counts">Rechner je Zustand.</param>
/// <param name="GroupNameKey">Textschlüssel statt des Namens, solange niemand eine mitgelieferte Gruppe umbenannt hat.</param>
public sealed record UpdateGroupComputers(string GroupId, string GroupName, UpdateStateCounts Counts, string? GroupNameKey);

/// <summary>Zustände eines Updates auf den Rechnern.</summary>
/// <param name="Counts">Rechner je Zustand, über alle Gruppen.</param>
public sealed record UpdateComputers(UpdateStateCounts Counts)
{
    /// <summary>Je Gruppe; nur in der Einzelansicht.</summary>
    public IReadOnlyList<UpdateGroupComputers>? Groups { get; init; }
}

/// <summary>Dateien eines Updates auf diesem Server.</summary>
/// <param name="State">Zustand insgesamt: <c>ready</c> nur, wenn alles da ist.</param>
/// <param name="ReadyBytes">Vorhandene Bytes.</param>
/// <param name="TotalBytes">Benötigte Bytes.</param>
public sealed record UpdateContent(Content.ContentState State, long ReadyBytes, long TotalBytes);

/// <summary>Eintrag der Updateliste.</summary>
public record UpdateListItem
{
    /// <summary>Kennung des Updates.</summary>
    public required Guid Id { get; init; }

    /// <summary>Revision bei Microsoft.</summary>
    public required int Revision { get; init; }

    /// <summary>Titel in der Sprache des Lesers.</summary>
    public required string Title { get; init; }

    /// <summary>Artikelnummer ohne „KB“.</summary>
    public string? Kb { get; init; }

    /// <summary>Schweregrad: <c>critical</c>, <c>important</c>, <c>moderate</c>, <c>low</c> oder <c>null</c>.</summary>
    public string? Severity { get; init; }

    /// <summary>Klassifikation.</summary>
    public NamedRef? Classification { get; init; }

    /// <summary>Produkte.</summary>
    public required IReadOnlyList<NamedRef> Products { get; init; }

    /// <summary>Erscheinungsdatum.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>In diesen Katalog aufgenommen.</summary>
    public required DateTimeOffset ImportedAt { get; init; }

    /// <summary>Größe aller Dateien, die der Server dafür braucht. Ein Rechner lädt davon oft nur einen Teil.</summary>
    public required long Size { get; init; }

    /// <summary>Neustartverhalten.</summary>
    public required Upstream.Metadata.RebootBehavior Reboot { get; init; }

    /// <summary>Durch ein neueres ersetzt.</summary>
    public required bool Superseded { get; init; }

    /// <summary>Von Microsoft zurückgezogen.</summary>
    public required bool Expired { get; init; }

    /// <summary>Kann von diesem Server verteilt werden. Nein bei verschlüsselten Dateien und wenn Teile oder Voraussetzungen im Katalog fehlen.</summary>
    public required bool Deployable { get; init; }

    /// <summary>Freigaben; <c>null</c> ohne Recht oder solange das Modul fehlt.</summary>
    public UpdateApprovals? Approvals { get; set; }

    /// <summary>Zustände der Rechner; <c>null</c> ohne Recht oder solange das Modul fehlt.</summary>
    public UpdateComputers? Computers { get; set; }

    /// <summary>Dateien auf diesem Server; <c>null</c>, solange das Modul fehlt.</summary>
    public UpdateContent? Content { get; set; }
}

/// <summary>Verweis auf ein anderes Update.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Title">Titel; <c>null</c>, wenn es nicht im Katalog ist.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="Expired">Zurückgezogen.</param>
public sealed record UpdateRef(Guid Id, string? Title, string? Kb, bool Expired);

/// <summary>Datei in der Einzelansicht.</summary>
public sealed record UpdateFileItem
{
    /// <summary>Dateiname.</summary>
    public required string Name { get; init; }

    /// <summary>Größe in Bytes.</summary>
    public required long Size { get; init; }

    /// <summary>SHA-1.</summary>
    public required string Sha1 { get; init; }

    /// <summary>SHA-256.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Verwendung.</summary>
    public required CatalogFileKind Kind { get; init; }

    /// <summary>Verschlüsselt und deshalb nicht verteilbar.</summary>
    public required bool Encrypted { get; init; }

    /// <summary>Zustand auf diesem Server; <c>null</c>, solange das Modul <c>content</c> fehlt.</summary>
    public Content.ContentState? State { get; set; }
}

/// <summary>Eine Revision eines Updates.</summary>
/// <param name="Revision">Revision bei Microsoft.</param>
/// <param name="RevisionId">Nummer auf diesem Server; Windows merkt sie sich.</param>
/// <param name="Expired">Zurückgezogen.</param>
/// <param name="ImportedAt">Aufgenommen.</param>
public sealed record UpdateRevisionItem(int Revision, int RevisionId, bool Expired, DateTimeOffset ImportedAt);

/// <summary>Einzelansicht eines Updates.</summary>
public sealed record UpdateDetail : UpdateListItem
{
    /// <summary>Ergänzt einen Eintrag der Liste.</summary>
    [SetsRequiredMembers]
    public UpdateDetail(UpdateListItem item) : base(item)
    {
        Files = [];
        Supersedes = [];
        SupersededBy = [];
        Revisions = [];
    }

    /// <summary>Nummer der gezeigten Revision auf diesem Server.</summary>
    public required int RevisionId { get; init; }

    /// <summary>Beschreibung in der Sprache des Lesers.</summary>
    public string? Description { get; init; }

    /// <summary>Hinweise zum Entfernen.</summary>
    public string? UninstallNotes { get; init; }

    /// <summary>Weitere Angaben bei Microsoft; geprüft auf <c>http</c> und <c>https</c>.</summary>
    public string? MoreInfoUrl { get; init; }

    /// <summary>Unterstützung bei Microsoft; geprüft auf <c>http</c> und <c>https</c>.</summary>
    public string? SupportUrl { get; init; }

    /// <summary>Sicherheitsbulletin älterer Updates.</summary>
    public string? Bulletin { get; init; }

    /// <summary>Lässt sich wieder entfernen.</summary>
    public required bool CanUninstall { get; init; }

    /// <summary>Verlangt die Zustimmung zu Lizenzbedingungen.</summary>
    public required bool HasEula { get; init; }

    /// <summary>Vorabfassung.</summary>
    public required bool Beta { get; init; }

    /// <summary>Dateien einschließlich der gebündelten Teile, jede einmal.</summary>
    public required IReadOnlyList<UpdateFileItem> Files { get; init; }

    /// <summary>Was dieses Update ersetzt, soweit im Katalog.</summary>
    public required IReadOnlyList<UpdateRef> Supersedes { get; init; }

    /// <summary>Was dieses Update unmittelbar ersetzt.</summary>
    public required IReadOnlyList<UpdateRef> SupersededBy { get; init; }

    /// <summary>Vorhandene Revisionen, die neueste zuerst.</summary>
    public required IReadOnlyList<UpdateRevisionItem> Revisions { get; init; }
}

/// <summary>Kennzahlen des Katalogs.</summary>
/// <param name="Updates">Verteilbare, gültige Updates.</param>
/// <param name="Superseded">Davon ersetzt.</param>
/// <param name="Revisions">Alle gespeicherten Revisionen einschließlich Kategorien und Teile.</param>
/// <param name="Products">Produkte, zu denen es Updates gibt.</param>
/// <param name="ChangedAt">Letzte Aufnahme.</param>
public sealed record CatalogOverview(long Updates, long Superseded, long Revisions, int Products, DateTimeOffset? ChangedAt);

/// <summary>Fehler des Moduls <c>catalog</c> (2000–2499).</summary>
public static class CatalogErrors
{
    /// <summary>Die 32-Bit-Nummern für Revisionen sind aufgebraucht.</summary>
    public static readonly ErrorCode NumbersExhausted = new(500, "VOR-2001", "catalog.numbersExhausted");
}
