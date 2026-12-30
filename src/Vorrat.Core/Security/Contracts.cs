// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Security;

/// <summary>
/// Rechte des Handelnden für eine Anfrage oder einen Vorgang. Jeder Dienst in Core nimmt sie als Parameter und prüft selbst.
/// </summary>
public interface IAccess
{
    /// <summary>Wer handelt.</summary>
    Actor Actor { get; }

    /// <summary>Hat alle Rechte (Administrator oder der Server selbst).</summary>
    bool IsAdministrator { get; }

    /// <summary>Wirksame Rollen.</summary>
    IReadOnlyList<string> RoleIds { get; }

    /// <summary>Aktive Gruppen des Benutzers.</summary>
    IReadOnlyList<string> GroupIds { get; }

    /// <summary>Hat ein allgemeines Recht aus <see cref="Permissions"/>.</summary>
    bool Has(string permission);

    /// <summary>Wirft 403, wenn das Recht fehlt.</summary>
    void Require(string permission);
}

/// <summary>Rechte außerhalb einer Anfrage: für Aufgaben und Zeitgesteuertes.</summary>
public interface IAccessFactory
{
    /// <summary>Der Server selbst, mit allen Rechten. <paramref name="name"/> steht als Handelnder im Verlauf.</summary>
    IAccess System(string name = ProductInfo.Name);

    /// <summary>Aktuelle Rechte eines Benutzers; <c>null</c>, wenn es ihn nicht gibt oder er gesperrt ist.</summary>
    Task<IAccess?> ForUserAsync(string userId, CancellationToken ct = default);

    /// <summary>Aktuelle Rechte eines API-Zugangs; <c>null</c>, wenn es ihn nicht gibt, er gesperrt oder abgelaufen ist.</summary>
    Task<IAccess?> ForApiClientAsync(string apiClientId, CancellationToken ct = default);

    /// <summary>
    /// Rechte dessen, der etwas veranlasst hat, das der Server jetzt ausführt, in einer laufenden Sitzung und so, wie sie diese sieht;
    /// <c>null</c>, wenn es ihn nicht mehr gibt oder er gesperrt ist. Für den Server selbst wie <see cref="System"/>.
    /// </summary>
    Task<IAccess?> ForAsync(DbSession session, PrincipalRef who);
}

/// <summary>Verschlüsselt Geheimnisse (AES-256-GCM mit dem Hauptschlüssel des Servers).</summary>
public interface ISecretProtector
{
    /// <summary>Verschlüsselt. <paramref name="purpose"/> bindet das Ergebnis an seinen Verwendungsort, z. B. <c>settings.operations.mail</c>.</summary>
    string Protect(string purpose, string plain);

    /// <summary>Entschlüsselt; wirft <see cref="ApiException"/> VOR-7020, wenn der Hauptschlüssel nicht passt oder der Wert verändert wurde.</summary>
    string Unprotect(string purpose, string cipher);

    /// <summary>Wurde mit dem jetzigen Hauptschlüssel verschlüsselt.</summary>
    bool IsCurrent(string cipher);
}

/// <summary>Eine Person oder Gruppe für Auswahl, Mails und Anzeige.</summary>
public sealed record PrincipalInfo(string Id, ActorKind Kind, string Name, string? Detail, string? Email, bool Active)
{
    /// <summary>Ist eine Gruppe (sonst <see cref="Kind"/>).</summary>
    public bool IsGroup { get; init; }

    /// <summary>Sprache für Mails, falls gewählt.</summary>
    public string? Language { get; init; }
}

/// <summary>Verzeichnis der Konten, Gruppen und Rollen für andere Module.</summary>
public interface IPrincipalDirectory
{
    /// <summary>Angaben zu Benutzern und Gruppen; Unbekannte fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<string, PrincipalInfo>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>Aktive Benutzer mit einer der Rollen, direkt oder über Gruppen.</summary>
    Task<IReadOnlyList<PrincipalInfo>> UsersInRolesAsync(IReadOnlyCollection<string> roleIds, CancellationToken ct = default);

    /// <summary>Aktive Mitglieder von Gruppen.</summary>
    Task<IReadOnlyList<PrincipalInfo>> UsersInGroupsAsync(IReadOnlyCollection<string> groupIds, CancellationToken ct = default);

    /// <summary>Namen von Rollen; Unbekannte fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<string, RoleRef>> RolesAsync(IReadOnlyCollection<string> roleIds, CancellationToken ct = default);
}

/// <summary>Verweis auf eine Rolle; <paramref name="NameKey"/> ist bei unveränderten mitgelieferten Rollen der Textschlüssel des Namens.</summary>
public sealed record RoleRef(string Id, string Name, string? NameKey);

/// <summary>Art eines Anmeldeanbieters.</summary>
public enum LoginProviderKind
{
    /// <summary>Name und Kennwort werden hier eingegeben und beim Anbieter geprüft (LDAP).</summary>
    Password,

    /// <summary>Anmeldung auf der Seite des Anbieters mit Rücksprung (OpenID Connect).</summary>
    Redirect,
}

/// <summary>Ein Anmeldeanbieter außerhalb der eigenen Konten.</summary>
public interface ILoginProvider
{
    /// <summary>Kennung; steht als <c>source</c> an den Konten und darf sich nie ändern.</summary>
    string Id { get; }

    /// <summary>Anzeigename auf der Anmeldeseite.</summary>
    string Name { get; }

    /// <summary>Art.</summary>
    LoginProviderKind Kind { get; }
}

/// <summary>Anbieter mit Eingabe von Name und Kennwort.</summary>
public interface IPasswordLoginProvider : ILoginProvider
{
    /// <summary>Prüft die Anmeldung; <c>null</c> bei falschen Daten. Bei Störungen <see cref="SecurityErrors.ProviderUnavailable"/> werfen.</summary>
    Task<ExternalIdentity?> AuthenticateAsync(string userName, string password, CancellationToken ct);
}

/// <summary>Anbieter mit eigener Anmeldeseite.</summary>
public interface IRedirectLoginProvider : ILoginProvider
{
    /// <summary>Beginnt die Anmeldung: Adresse der Anmeldeseite und Zustand, den der Host verschlüsselt im Cookie hält.</summary>
    Task<RedirectStart> StartAsync(Uri callback, CancellationToken ct);

    /// <summary>Schließt die Anmeldung mit den Werten des Rücksprungs und dem Zustand aus <see cref="StartAsync"/> ab.</summary>
    Task<ExternalIdentity> CompleteAsync(Uri callback, IReadOnlyDictionary<string, string> query, string state, CancellationToken ct);
}

/// <summary>Anbieter, bei dem sich eine Person auch abmelden kann.</summary>
public interface ISignOutProvider : ILoginProvider
{
    /// <summary>Adresse zum Abmelden beim Anbieter; <c>null</c>, wenn es keine gibt oder es nicht gewünscht ist.</summary>
    /// <param name="hint">Hinweis aus <see cref="ExternalIdentity.SignOutHint"/>.</param>
    /// <param name="returnTo">Adresse, zu der der Anbieter danach zurückschickt.</param>
    /// <param name="ct">Abbruch.</param>
    Task<Uri?> SignOutAsync(string? hint, Uri returnTo, CancellationToken ct);
}

/// <summary>Beginn einer Anmeldung mit Rücksprung.</summary>
public sealed record RedirectStart(Uri Address, string State);

/// <summary>Liefert die eingeschalteten Anbieter. Die Umsetzungen für LDAP und OpenID Connect melden sich so an.</summary>
public interface ILoginProviderSource
{
    /// <summary>Zurzeit eingeschaltete Anbieter.</summary>
    Task<IReadOnlyList<ILoginProvider>> GetAsync(CancellationToken ct);
}

/// <summary>Vom Anbieter bestätigte Person.</summary>
public sealed record ExternalIdentity
{
    /// <summary>Anbieter (<see cref="ILoginProvider.Id"/>).</summary>
    public required string ProviderId { get; init; }

    /// <summary>Unveränderliche Kennung beim Anbieter (SID, objectGUID, Aussteller + sub) – nie die E-Mail.</summary>
    public required string Subject { get; init; }

    /// <summary>Anmeldename.</summary>
    public required string UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public string? DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary>Unveränderliche Kennungen aller Gruppen beim Anbieter; daraus folgen die Mitgliedschaften in Gruppen dieses Anbieters.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>Konto anlegen, wenn es noch keins gibt.</summary>
    public bool CreateUser { get; init; }

    /// <summary>Rollen für ein neu angelegtes Konto.</summary>
    public IReadOnlyList<string> InitialRoleIds { get; init; } = [];

    /// <summary>Was der Anbieter beim Abmelden sehen will (OpenID Connect: das ID-Token). Wird verschlüsselt mit der Sitzung gespeichert.</summary>
    public string? SignOutHint { get; init; }
}

/// <summary>Fehler des Moduls <c>security</c> (1010, 1012, 1014, 1020–1059).</summary>
public static class SecurityErrors
{
    /// <summary>Nicht angemeldet oder Sitzung beendet.</summary>
    public static readonly ErrorCode SignInRequired = new(401, "VOR-1010", "security.signInRequired");

    /// <summary>Erst das Kennwort ändern.</summary>
    public static readonly ErrorCode PasswordChangeRequired = new(403, "VOR-1012", "security.passwordChangeRequired");

    /// <summary>Anmeldung abgelehnt; der Grund wird nicht verraten.</summary>
    public static readonly ErrorCode InvalidCredentials = new(401, "VOR-1014", "security.invalidCredentials");

    /// <summary>Einrichtungscode falsch.</summary>
    public static readonly ErrorCode SetupCodeWrong = new(403, "VOR-1020", "security.setupCodeWrong");

    /// <summary>Server ist schon eingerichtet.</summary>
    public static readonly ErrorCode SetupDone = new(409, "VOR-1021", "security.setupDone");

    /// <summary>Betrifft den letzten Administrator.</summary>
    public static readonly ErrorCode LastAdministrator = new(409, "VOR-1030", "security.lastAdministrator");

    /// <summary>Mit dem eigenen Konto nicht möglich.</summary>
    public static readonly ErrorCode NotYourself = new(409, "VOR-1031", "security.notYourself");

    /// <summary>Rechte vergeben oder Konten ändern, die über die eigenen Rechte hinausgehen.</summary>
    public static readonly ErrorCode CannotGrant = new(403, "VOR-1032", "security.cannotGrant");

    /// <summary>Mitgelieferte Rolle kann nicht gelöscht werden.</summary>
    public static readonly ErrorCode RoleBuiltIn = new(409, "VOR-1033", "security.roleBuiltIn");

    /// <summary>Die Administratorrolle ist fest.</summary>
    public static readonly ErrorCode AdministratorFixed = new(409, "VOR-1034", "security.administratorFixed");

    /// <summary>Konto wird bei einem Anbieter gepflegt.</summary>
    public static readonly ErrorCode ExternalAccount = new(409, "VOR-1035", "security.externalAccount");

    /// <summary>Mitglieder dieser Gruppe pflegt der Anbieter.</summary>
    public static readonly ErrorCode ExternalGroup = new(409, "VOR-1036", "security.externalGroup");

    /// <summary>API-Schlüssel ungültig, abgelaufen, gesperrt oder von einer nicht zugelassenen Adresse.</summary>
    public static readonly ErrorCode ApiKeyInvalid = new(401, "VOR-1040", "security.apiKeyInvalid");

    /// <summary>Zu viele Schlüssel an einem Zugang.</summary>
    public static readonly ErrorCode TooManyKeys = new(409, "VOR-1041", "security.tooManyKeys");

    /// <summary>Anmeldeanbieter nicht erreichbar.</summary>
    public static readonly ErrorCode ProviderUnavailable = new(503, "VOR-1050", "security.providerUnavailable");

    /// <summary>Anbieter hat bestätigt, aber es gibt hier kein Konto.</summary>
    public static readonly ErrorCode NoAccount = new(403, "VOR-1051", "security.noAccount");

    /// <summary>Name gehört schon einem Konto anderer Herkunft.</summary>
    public static readonly ErrorCode AccountConflict = new(409, "VOR-1052", "security.accountConflict");

    /// <summary>Anmeldung beim Anbieter abgebrochen oder abgelaufen.</summary>
    public static readonly ErrorCode ExternalSignInFailed = new(400, "VOR-1054", "security.externalSignInFailed");

    /// <summary>Anfrage kommt über eine Verbindung, die dafür nicht zulässig ist (nur mit Anmeldung im Browser).</summary>
    public static readonly ErrorCode BrowserOnly = new(409, "VOR-1055", "security.browserOnly");

    /// <summary>Der Anbieter nennt die Gruppen nicht, weil es zu viele sind.</summary>
    public static readonly ErrorCode TooManyGroups = new(403, "VOR-1056", "security.tooManyGroups");

    /// <summary>Der Abgleich hätte auffällig viele Konten gesperrt und hat deshalb nichts geändert.</summary>
    public static readonly ErrorCode SyncImplausible = new(409, "VOR-1057", "security.syncImplausible");

    /// <summary>Das Verzeichnis wird gerade abgeglichen.</summary>
    public static readonly ErrorCode SyncRunning = new(409, "VOR-1058", "security.syncRunning");

    /// <summary>Das Zertifikat des Windows-Zugangs steht in der Konfiguration und wird dort geändert.</summary>
    public static readonly ErrorCode ClientCertificateConfigured = new(409, "VOR-1042", "security.clientAccess.configured");

    /// <summary>Die Zertifizierungsstelle des Windows-Zugangs darf für diese Namen nichts ausstellen. Werte: <c>names</c>, <c>permitted</c>.</summary>
    public static readonly ErrorCode ClientNameNotCovered = new(409, "VOR-1043", "security.clientAccess.nameNotCovered");

    /// <summary>Zum Anbieter gehören noch Konten.</summary>
    public static readonly ErrorCode ProviderInUse = new(409, "VOR-1059", "security.providerInUse");
}
