// SPDX-License-Identifier: MIT
namespace Vorrat.Upstream.Metadata;

/// <summary>Art eines Eintrags aus dem Katalog von Microsoft.</summary>
public enum UpdateKind
{
    /// <summary>Hersteller oder Produktfamilie.</summary>
    Category,

    /// <summary>Klassifikation, zum Beispiel „Sicherheitsupdates“.</summary>
    Classification,

    /// <summary>Produkt.</summary>
    Product,

    /// <summary>Regel, mit der ein Rechner eine Eigenschaft an sich feststellt.</summary>
    Detectoid,

    /// <summary>Softwareupdate oder Bündel.</summary>
    Software,

    /// <summary>Treiber.</summary>
    Driver,
}

/// <summary>Verhalten nach dem Installieren oder Entfernen.</summary>
public enum RebootBehavior
{
    /// <summary>Kein Neustart. Gilt auch, wenn das Update nichts angibt.</summary>
    NeverReboots,

    /// <summary>Ein Neustart kann nötig werden.</summary>
    CanRequestReboot,

    /// <summary>Immer ein Neustart.</summary>
    AlwaysRequiresReboot,
}

/// <summary>Verhalten beim Installieren oder Entfernen.</summary>
/// <param name="Reboot">Neustartverhalten.</param>
/// <param name="Impact">„Normal“, „Minor“ oder „RequiresExclusiveHandling“; <c>null</c>, wenn nicht angegeben.</param>
/// <param name="CanRequestUserInput">Kann Eingaben verlangen.</param>
/// <param name="RequiresNetworkConnectivity">Braucht dabei eine Netzverbindung.</param>
public sealed record UpdateBehavior(RebootBehavior Reboot, string? Impact, bool CanRequestUserInput, bool RequiresNetworkConnectivity);

/// <summary>Texte in einer Sprache.</summary>
/// <param name="Language">Sprachkürzel, wie Microsoft es schreibt, zum Beispiel <c>de</c> oder <c>zh-cn</c>.</param>
/// <param name="Title">Titel.</param>
/// <param name="Description">Beschreibung.</param>
/// <param name="UninstallNotes">Hinweise zum Entfernen.</param>
/// <param name="MoreInfoUrl">Adresse mit weiteren Angaben. Fremder Text: vor dem Anzeigen als Verweis prüfen.</param>
/// <param name="SupportUrl">Adresse der Unterstützung. Fremder Text: vor dem Anzeigen als Verweis prüfen.</param>
public sealed record UpdateText(string Language, string Title, string? Description, string? UninstallNotes, string? MoreInfoUrl, string? SupportUrl);

/// <summary>Eine Gruppe von Voraussetzungen: Eine der genannten Kennungen genügt. Mehrere Gruppen müssen alle erfüllt sein.</summary>
/// <param name="AnyOf">Kennungen, ODER-verknüpft.</param>
/// <param name="IsCategory">Die Gruppe ordnet das Update einem Produkt oder einer Klassifikation zu.</param>
public sealed record PrerequisiteGroup(IReadOnlyList<Guid> AnyOf, bool IsCategory);

/// <summary>Eine Gruppe gebündelter Updates: Eines davon genügt. Mehrere Gruppen gelten alle.</summary>
/// <param name="AnyOf">Updates mit fester Revision, ODER-verknüpft.</param>
public sealed record BundleGroup(IReadOnlyList<UpdateIdentity> AnyOf);

/// <summary>Eine Datei eines Updates.</summary>
/// <param name="Name">Dateiname ohne Pfad.</param>
/// <param name="Size">Größe in Bytes.</param>
/// <param name="Sha1">SHA-1 in Kleinbuchstaben; zugleich die Kennung der Datei bei Microsoft.</param>
/// <param name="Sha256">SHA-256 in Kleinbuchstaben; <c>null</c>, wenn das Update keine nennt. Windows 8 und neuer lehnt solche Dateien ab.</param>
/// <param name="PatchingType">Art der Datei, zum Beispiel <c>SelfContained</c> oder <c>Express</c>.</param>
/// <param name="PatchingTypePreferred">Ergänzende Art, zum Beispiel <c>Metadata</c> oder <c>ServicingStack</c>.</param>
/// <param name="Modified">Änderungsdatum.</param>
/// <param name="IsEncrypted">Die Datei ist verschlüsselt und ohne Schlüssel von Microsoft nicht benutzbar.</param>
public sealed record UpdateFile(string Name, long Size, string Sha1, string? Sha256, string? PatchingType, string? PatchingTypePreferred, DateTimeOffset? Modified, bool IsEncrypted);

/// <summary>Lizenzbedingungen in einer Sprache.</summary>
/// <param name="Language">Sprachkürzel.</param>
/// <param name="GeoId">Region, für die der Text gilt; <c>null</c> für alle.</param>
/// <param name="File">Die Datei.</param>
public sealed record UpdateEulaFile(string Language, string? GeoId, UpdateFile File);

/// <summary>Was Vorrat aus dem Update-XML braucht. Das XML selbst bleibt daneben unverändert erhalten.</summary>
public sealed record UpdateMetadata
{
    /// <summary>Kennung und Revision.</summary>
    public required UpdateIdentity Identity { get; init; }

    /// <summary>Art.</summary>
    public required UpdateKind Kind { get; init; }

    /// <summary>Art der Kategorie im Original: <c>Company</c>, <c>ProductFamily</c>, <c>Product</c>, <c>UpdateClassification</c>. Nur bei Kategorien.</summary>
    public string? CategoryType { get; init; }

    /// <summary>Kategorie, die Microsoft beim Abgleich nicht vorauswählt.</summary>
    public bool ExcludedByDefault { get; init; }

    /// <summary>Art des Installationsprogramms, zum Beispiel <c>Cbs</c>, <c>CommandLineInstallation</c> oder <c>OSInstaller</c>. Fehlt bei Bündeln und Regeln.</summary>
    public string? Handler { get; init; }

    /// <summary>Sprache, die gilt, wenn die gewünschte fehlt.</summary>
    public required string DefaultLanguage { get; init; }

    /// <summary>Texte je Sprache.</summary>
    public required IReadOnlyList<UpdateText> Texts { get; init; }

    /// <summary>Erstellt am.</summary>
    public DateTimeOffset? CreationDate { get; init; }

    /// <summary>Artikelnummer ohne „KB“.</summary>
    public string? KbArticle { get; init; }

    /// <summary>Sicherheitsbulletin, zum Beispiel <c>MS17-010</c>. Neuere Updates nennen keines mehr.</summary>
    public string? SecurityBulletin { get; init; }

    /// <summary>Schweregrad: <c>Critical</c>, <c>Important</c>, <c>Moderate</c>, <c>Low</c>.</summary>
    public string? Severity { get; init; }

    /// <summary>Microsoft hat die Revision zurückgezogen. Sie bleibt als Bestandteil älterer Bündel gültig.</summary>
    public bool IsExpired { get; init; }

    /// <summary>Eigenständig verteilbar. Teile eines Bündels sind es nicht.</summary>
    public bool ExplicitlyDeployable { get; init; }

    /// <summary>Als Vorabfassung gekennzeichnet.</summary>
    public bool IsBeta { get; init; }

    /// <summary>Hebt das Betriebssystem auf eine neue Fassung.</summary>
    public bool IsOsUpgrade { get; init; }

    /// <summary>Älteste Protokollfassung, mit der das Update abgeglichen werden darf.</summary>
    public string? CompatibleProtocolVersion { get; init; }

    /// <summary>Fassung des Pakets, zum Beispiel <c>10.0.26100.4946</c>.</summary>
    public string? ReleaseVersion { get; init; }

    /// <summary>
    /// Fassungen von Windows 10.0, auf die das Update nach der Regel <c>IsInstallable</c> passen kann; <c>null</c>, wenn sie keine ausschließt oder fehlt. Bündel haben keine eigene Regel, für sie
    /// zählen ihre Teile. Ein Update, das Windows auf eine neue Fassung hebt, passt danach nicht mehr zu seiner Regel und nennt deshalb nichts.
    /// </summary>
    public WindowsBuilds? Builds { get; init; }

    /// <summary>Verhalten beim Installieren; <c>null</c>, wenn das Update selbst nichts installiert.</summary>
    public UpdateBehavior? Installation { get; init; }

    /// <summary>Verhalten beim Entfernen; <c>null</c>, wenn es sich nicht entfernen lässt.</summary>
    public UpdateBehavior? Uninstallation { get; init; }

    /// <summary>Lässt sich installieren.</summary>
    public bool CanInstall => Installation is not null;

    /// <summary>Lässt sich wieder entfernen.</summary>
    public bool CanUninstall => Uninstallation is not null;

    /// <summary>Kennung der Lizenzbedingungen, denen zugestimmt werden muss.</summary>
    public string? EulaId { get; init; }

    /// <summary>Dateien mit den Lizenzbedingungen je Sprache. Windows lädt sie wie Update-Dateien.</summary>
    public IReadOnlyList<UpdateEulaFile> EulaFiles { get; init; } = [];

    /// <summary>Das Update verlangt die Zustimmung zu Lizenzbedingungen.</summary>
    public bool HasEula => EulaId is not null || EulaFiles.Count != 0;

    /// <summary>Besonders geschützte Angaben, die das Update verlangt, zum Beispiel <c>FileUrl</c> oder <c>FileDecryption</c>.</summary>
    public IReadOnlyList<string> SecuredFragments { get; init; } = [];

    /// <summary>Mindestens eine Datei ist verschlüsselt oder das Update verlangt Schlüssel. Solche Updates kann diese Fassung nicht verteilen.</summary>
    public bool IsEncrypted { get; init; }

    /// <summary>Voraussetzungen: UND über die Gruppen, ODER innerhalb.</summary>
    public IReadOnlyList<PrerequisiteGroup> Prerequisites { get; init; } = [];

    /// <summary>Gebündelte Updates: UND über die Gruppen, ODER innerhalb.</summary>
    public IReadOnlyList<BundleGroup> BundledUpdates { get; init; } = [];

    /// <summary>Dieses Update ist ein Bündel.</summary>
    public bool IsBundle => BundledUpdates.Count != 0;

    /// <summary>Kennungen der Updates, die dieses ersetzt.</summary>
    public IReadOnlyList<Guid> SupersededUpdates { get; init; } = [];

    /// <summary>Dateien.</summary>
    public IReadOnlyList<UpdateFile> Files { get; init; } = [];

    /// <summary>Zugeordnete Klassifikation; fehlt bei Teilen eines Bündels.</summary>
    public Guid? ClassificationId { get; init; }

    /// <summary>Zugeordnete Kategorien ohne die Klassifikation, in der Regel Produkte.</summary>
    public IReadOnlyList<Guid> ProductIds { get; init; } = [];

    /// <summary>Texte in der ersten passenden Sprache: genau, ohne Landeskürzel, Vorgabesprache, Englisch, sonst die erste.</summary>
    public UpdateText TextFor(string language)
    {
        return Find(language) ?? Find(language.Split('-', '_')[0]) ?? Find(DefaultLanguage) ?? Find("en") ?? Texts[0];

        UpdateText? Find(string wanted) => Texts.FirstOrDefault(t => string.Equals(t.Language, wanted, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Das Update-XML ist beschädigt, unvollständig oder sprengt eine Grenze.</summary>
public sealed class UpdateMetadataException : Exception
{
    /// <summary>Mit Begründung.</summary>
    public UpdateMetadataException(string message) : base(message) { }

    /// <summary>Mit Begründung und Ursache.</summary>
    public UpdateMetadataException(string message, Exception inner) : base(message, inner) { }
}
