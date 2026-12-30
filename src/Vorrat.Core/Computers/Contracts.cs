// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Computers;

/// <summary>Themen, Stände und Ereignisse des Moduls <c>computers</c>.</summary>
public static class ComputerTopics
{
    /// <summary>Ereignisthema: Rechner oder Gruppen haben sich geändert (<c>{ computer }</c> oder <c>{ group }</c>, zusammengefasst auf höchstens eine Meldung je Sekunde).</summary>
    public const string Computers = "computers";

    /// <summary>Betriebsereignis: Mehrere Rechner benutzen dieselbe Kennung (geklont). Werte: <c>name</c>, <c>other</c>. Zustandsschlüssel <c>computers.duplicate:&lt;Kennung&gt;</c>.</summary>
    public const string Duplicate = "computers.duplicate";

    /// <summary>Betriebsereignis: Unter dieser Kennung meldet sich seit zwei Wochen nur noch ein Rechner. Wert: <c>name</c>.</summary>
    public const string DuplicateResolved = "computers.duplicateResolved";

    /// <summary>Stand in <see cref="IStamps"/>; steigt, wenn eine Gruppe entsteht, sich ändert oder verschwindet. Daran hängt, welche Gruppe zu welcher Welle gehört.</summary>
    public const string GroupStamp = "computers.groups";

    /// <summary>Betriebsereignis: Es melden sich mehr neue Rechner als erlaubt; weitere werden abgewiesen. Werte: <c>max</c>. Höchstens einmal je Stunde.</summary>
    public const string TooManyNew = "computers.tooManyNew";

    /// <summary>
    /// Betriebsereignis: Von einer Adresse melden sich mehr neue Rechner als erlaubt; weitere von dort werden abgewiesen. Werte: <c>max</c>, <c>address</c> (bei IPv6 das Netz).
    /// Höchstens einmal je Stunde.
    /// </summary>
    public const string TooManyNewFrom = "computers.tooManyNewFrom";
}

/// <summary>Welle, in der eine Gruppe Updates bekommt. Die Reihenfolge der Werte ist die der Verteilung.</summary>
public enum Wave
{
    /// <summary>Zuerst: wenige Rechner, an denen ein Fehler niemanden aufhält.</summary>
    Test,

    /// <summary>Danach: ausgewählte Rechner im echten Betrieb.</summary>
    Pilot,

    /// <summary>Zuletzt: alle übrigen.</summary>
    Production,
}

/// <summary>Eine Gruppe von Rechnern. Jeder Rechner gehört zu genau einer.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="NameKey">Textschlüssel statt des Namens; nur bei den mitgelieferten Gruppen, solange niemand sie umbenannt hat.</param>
/// <param name="Wave">Welle; <c>null</c>: nimmt nicht an Verteilungen teil, Freigaben nur von Hand.</param>
/// <param name="Position">Reihenfolge in Listen.</param>
/// <param name="Computers">Zahl der Rechner.</param>
public sealed record ComputerGroup(string Id, string Name, string? NameKey, Wave? Wave, int Position, int Computers)
{
    /// <summary>Gruppe „Nicht zugeordnet“: Hier landen neue Rechner. Sie entsteht mit der Datenbank, ist nicht löschbar und hat keine Welle.</summary>
    public const string UnassignedId = "00000000000000000000000000000001";

    /// <summary>Ihr <see cref="NameKey"/>, solange niemand sie umbenannt hat.</summary>
    public const string UnassignedNameKey = "computers.group.unassigned";

    /// <summary>Mitgelieferte Gruppe der ersten Welle. Sie und die beiden folgenden sind von Anfang an da und lassen sich umbenennen und löschen.</summary>
    public const string TestId = "00000000000000000000000000000002";

    /// <summary>Mitgelieferte Gruppe der zweiten Welle.</summary>
    public const string PilotId = "00000000000000000000000000000003";

    /// <summary>Mitgelieferte Gruppe der dritten Welle.</summary>
    public const string ProductionId = "00000000000000000000000000000004";
}

/// <summary>Ein angemeldeter Rechner, so wie der Windows-Zugang ihn braucht.</summary>
/// <param name="Id">Kennung in Vorrat; steht im Cookie.</param>
/// <param name="GroupId">Gruppe zum jetzigen Zeitpunkt; nicht im Cookie aufheben.</param>
/// <param name="IsRegistered">Hat sich schon mit <c>RegisterComputer</c> vorgestellt; sonst antwortet der Windows-Zugang mit <c>RegistrationRequired</c>.</param>
public sealed record ComputerIdentity(string Id, string GroupId, bool IsRegistered);

/// <summary>Womit sich ein Rechner bei <c>GetAuthorizationCookie</c> meldet. Alles unbestätigt.</summary>
/// <param name="ClientId">Kennung des Update-Dienstes (<c>SusClientId</c>).</param>
/// <param name="Name">Rechnername.</param>
/// <param name="TargetGroup">Zielgruppe aus der Richtlinie; gilt nur bei <see cref="GroupAssignment.Policy"/>.</param>
/// <param name="Address">Netzwerkadresse.</param>
public sealed record ComputerHello(string ClientId, string Name, string? TargetGroup, string? Address);

/// <summary>Stand von Windows, wie ein Rechner ihn bei jeder Suche unaufgefordert nennt. Alles unbestätigt.</summary>
/// <param name="System">
/// Vierteilige Fassung des laufenden Systems (<c>OSVersion</c>), <c>10.0.26300.10251</c>: genau das, womit Windows die Regeln der Updates vergleicht. Aktueller als die Angaben aus <c>RegisterComputer</c>.
/// </param>
/// <param name="Servicing">
/// Fassung des letzten kumulativen Updates (<c>LCUVer</c>). Sie taugt nur zur Anzeige: 24H2, 25H2 und 26H2 teilen sich eines, und ein Rechner mit Build 26300 nennt hier <c>10.0.26100.10251</c>.
/// </param>
public sealed record WindowsVersions(Version? System, Version? Servicing = null);

/// <summary>Zustand eines Updates auf einem Rechner.</summary>
/// <param name="ComputerId">Rechner.</param>
/// <param name="GroupId">Seine Gruppe.</param>
/// <param name="UpdateId">Update.</param>
/// <param name="State">Zustand.</param>
/// <param name="HResult">Fehlernummer bei <see cref="UpdateState.Failed"/>; Text über <see cref="WindowsErrors"/>.</param>
/// <param name="At">Seit wann, nach der Uhr des Servers.</param>
public sealed record ComputerUpdateState(string ComputerId, string GroupId, Guid UpdateId, UpdateState State, int? HResult, DateTimeOffset At);

/// <summary>Ein Rechner für Berichte und Verteilungen.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="GroupId">Gruppe.</param>
/// <param name="FirstSeenAt">Erste Meldung.</param>
/// <param name="LastSeenAt">Letzte Verbindung.</param>
/// <param name="LastReportAt">Letzte vollständige Zustandsmeldung; <c>null</c>, solange es keine gab: Dann ist über ihn nichts bekannt.</param>
public sealed record ComputerSummary(string Id, string Name, string GroupId, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, DateTimeOffset? LastReportAt)
{
    /// <summary>Seit wann er in seiner Gruppe ist.</summary>
    public DateTimeOffset GroupedAt { get; init; } = FirstSeenAt;

    /// <summary>
    /// Seine Gruppe hat jemand in Vorrat bestimmt oder bestätigt. Sonst nennt er sie selbst, und ob er überhaupt ist, was er sagt, weiß niemand.
    /// </summary>
    public bool IsConfirmed { get; init; } = true;
}

/// <summary>Zahl der Rechner einer Gruppe je Zustand eines Updates.</summary>
/// <param name="UpdateId">Update.</param>
/// <param name="GroupId">Gruppe.</param>
/// <param name="Counts">Rechner je Zustand. <c>Unknown</c> schließt Rechner ohne Meldung ein; die Summe ist die Größe der Gruppe.</param>
public sealed record UpdateGroupCounts(Guid UpdateId, string GroupId, UpdateStateCounts Counts);

/// <summary>Zustände ausgewählter Updates auf einem Rechner.</summary>
/// <param name="States">Updates je Zustand; <c>Unknown</c> schließt alles ein, wozu er noch nichts gemeldet hat.</param>
/// <param name="NotAskedYet">Davon unbekannt, nur weil er seither noch keine vollständige Meldung geschickt hat.</param>
public sealed record ComputerCounts(UpdateStateCounts States, int NotAskedYet);

/// <summary>
/// Rechner aus Sicht der anderen Module. Prüft keine Rechte. Was von Rechnern kommt, ist unbestätigt: Texte werden gekürzt und von Steuerzeichen
/// befreit gespeichert, Zeiten auf „nicht in der Zukunft“ begrenzt.
/// </summary>
public interface IComputers
{
    /// <summary>
    /// Findet den Rechner zu einer Kennung oder legt ihn an, in „Nicht zugeordnet“ oder in der Zielgruppe seiner Richtlinie, wenn das eingestellt ist und
    /// es die Gruppe gibt. Wechselt zur selben Kennung der Name hin und her, meldet es <see cref="ComputerTopics.Duplicate"/>.
    /// <c>null</c>, wenn in dieser Stunde schon zu viele neue kamen (<see cref="ComputerSettings.NewPerHour"/>, <see cref="ComputerSettings.NewPerHourAndAddress"/>).
    /// Einer anderen Zielgruppe folgt der Server höchstens einmal je Stunde.
    /// </summary>
    Task<ComputerIdentity?> IdentifyAsync(ComputerHello hello, CancellationToken ct = default);

    /// <summary>Rechner aus einem Cookie; <c>null</c>, wenn er inzwischen gelöscht ist. Wird bei jeder Anfrage gebraucht und muss schnell sein.</summary>
    Task<ComputerIdentity?> FindAsync(string computerId, CancellationToken ct = default);

    /// <summary>Übernimmt die Angaben aus <c>RegisterComputer</c>, nur die benannten Spalten der Tabelle <c>computers</c>.</summary>
    Task RegisterAsync(string computerId, ComputerInfo info, CancellationToken ct = default);

    /// <summary>
    /// Vermerkt eine Suche des Rechners (<c>SyncUpdates</c>): Zeit, Adresse und den genauen Windows-Stand, wenn er ihn mitschickt. Schreibt je Rechner höchstens einmal je Minute, eine andere
    /// Fassung von Windows sofort.
    /// </summary>
    Task SeenAsync(string computerId, string? address, WindowsVersions? windows, CancellationToken ct = default);

    /// <summary>
    /// Wertet eine Sendung von Ereignissen in einer Transaktion aus: übergeht schon bekannte (<see cref="ReportingEvent.InstanceId"/>), schreibt die Zustände
    /// (<see cref="ComputerReport"/>), Fehler und den Verlauf des Rechners. Was er „installiert“ nennt, obwohl es auf seine Fassung von Windows gar nicht passen kann
    /// (<see cref="CatalogNode.CanApplyTo"/>), gilt als „passt nicht“: Windows unterscheidet das nicht.
    /// </summary>
    /// <param name="computerId">Rechner aus dem Cookie; was die Ereignisse selbst angeben, zählt nicht.</param>
    /// <param name="clientTime">Uhrzeit des Rechners beim Senden; daraus folgt die Abweichung seiner Uhr.</param>
    /// <param name="events">Ereignisse.</param>
    /// <param name="offered">Updates, zu denen der Server einen Zustand verlangt hat (<c>ServingPlan.Offered</c>), für <see cref="ComputerReport.WithOffered"/>.</param>
    /// <param name="ct">Abbruch.</param>
    Task ReportAsync(string computerId, DateTimeOffset clientTime, IReadOnlyList<ReportingEvent> events, IReadOnlyCollection<Guid> offered, CancellationToken ct = default);

    /// <summary>Alle Gruppen in ihrer Reihenfolge, „Nicht zugeordnet“ zuletzt.</summary>
    Task<IReadOnlyList<ComputerGroup>> GroupsAsync(DbSession session);

    /// <summary>Wie <see cref="GroupsAsync(DbSession)"/> mit eigener Sitzung.</summary>
    Task<IReadOnlyList<ComputerGroup>> GroupsAsync(CancellationToken ct = default);

    /// <summary>Zustände je Update und Gruppe. Jede Gruppe mit mindestens einem Rechner kommt je Update vor.</summary>
    Task<IReadOnlyList<UpdateGroupCounts>> CountsAsync(DbSession session, IReadOnlyCollection<Guid> updateIds);

    /// <summary>
    /// Zustände der genannten Updates, je Rechner einer Gruppe oder aller zusammengezählt; jeder Rechner kommt vor. Für den Stand vieler Rechner viel billiger als
    /// <see cref="StatesAsync"/>, weil „passt nicht“ nicht einzeln durchgereicht wird.
    /// </summary>
    /// <param name="session">Sitzung.</param>
    /// <param name="updates">Updates und seit wann nach ihnen gefragt ist, zum Beispiel der Zeitpunkt der Freigabe.</param>
    /// <param name="groupId">Gruppe; leer: alle Rechner.</param>
    Task<IReadOnlyDictionary<string, ComputerCounts>> ComputerCountsAsync(DbSession session, IReadOnlyDictionary<Guid, DateTimeOffset> updates, string? groupId = null);

    /// <summary>Updates, die mindestens ein Rechner braucht: <c>needed</c>, <c>downloaded</c>, <c>installedPendingRestart</c> oder <c>failed</c>.</summary>
    Task<IReadOnlySet<Guid>> NeededAsync(DbSession session);

    /// <summary>Rechner einer Gruppe oder alle.</summary>
    Task<IReadOnlyList<ComputerSummary>> ListAsync(DbSession session, string? groupId = null);

    /// <summary>
    /// Zustände der genannten Updates auf den Rechnern einer Gruppe oder auf allen, nacheinander und nach Rechner sortiert. <c>unknown</c> und fehlende
    /// Zeilen bedeuten dasselbe.
    /// </summary>
    IAsyncEnumerable<ComputerUpdateState> StatesAsync(DbSession session, IReadOnlyCollection<Guid> updateIds, string? groupId = null);
}

/// <summary>
/// Schützt Gruppen vor dem Löschen. Umgesetzt von <c>approvals</c>, das <c>computers</c> nicht kennt; anmelden mit
/// <c>services.AddSingleton&lt;IComputerGroupUsage, …&gt;()</c>.
/// </summary>
public interface IComputerGroupUsage
{
    /// <summary>Eine laufende Verteilung braucht die Gruppe noch.</summary>
    Task<bool> InRolloutAsync(DbTx tx, ComputerGroup group);
}

/// <summary>Wer die Gruppe eines Rechners bestimmt.</summary>
public enum GroupAssignment
{
    /// <summary>Der Verwalter in Vorrat.</summary>
    Server,

    /// <summary>Die Richtlinie des Rechners (Zielgruppe). Von Hand zugeordnete Rechner bleiben, wo sie sind.</summary>
    Policy,
}

/// <summary>Anmeldung von Rechnern (Einstellung <c>computers.registration</c>).</summary>
public sealed record ComputerSettings
{
    /// <summary>Wer die Gruppe bestimmt.</summary>
    public GroupAssignment Assignment { get; init; } = GroupAssignment.Server;

    /// <summary>So viele neue Rechner nimmt der Server je Stunde auf.</summary>
    public int NewPerHour { get; init; } = 500;

    /// <summary>Davon höchstens so viele von einer Adresse (IPv6: aus einem /64-Netz): ein Fünftel, aufgerundet.</summary>
    internal int NewPerHourAndAddress => (NewPerHour + 4) / 5;

    /// <summary>Nach so vielen Tagen ohne Meldung gilt ein Rechner als verstummt.</summary>
    public int SilentAfterDays { get; init; } = 14;

    /// <summary>Nach so vielen Tagen ohne Meldung löscht ihn der Server; 0 = nie.</summary>
    public int RemoveAfterDays { get; init; }

    /// <summary>So viele Tage bleibt der Verlauf der einzelnen Ereignisse eines Rechners.</summary>
    public int KeepEventsDays { get; init; } = 90;
}

/// <summary>Fehler des Moduls <c>computers</c> (4000–4499).</summary>
public static class ComputerErrors
{
    /// <summary>Die Gruppe „Nicht zugeordnet“ kann nicht gelöscht werden und keine Welle bekommen.</summary>
    public static readonly ErrorCode GroupFixed = new(409, "VOR-4001", "computers.groupFixed");

    /// <summary>Die Gruppe kommt in einer laufenden Verteilung vor.</summary>
    public static readonly ErrorCode GroupInRollout = new(409, "VOR-4002", "computers.groupInRollout");
}

/// <summary>Modul <c>computers</c>: Rechner, Gruppen und der Zustand der Updates auf jedem Rechner.</summary>
public sealed class ComputersModule : IModule
{
    /// <inheritdoc/>
    public string Name => "computers";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddEventTopic(ComputerTopics.Computers, Permissions.ComputersView);
        services.AddEventTypes(ComputerTopics.Duplicate, ComputerTopics.DuplicateResolved, ComputerTopics.TooManyNew, ComputerTopics.TooManyNewFrom);
        services.AddSingleton<ComputerNotifier>();
        services.AddSingleton<OfferCache>();
        services.AddSingleton<IComputers, ComputerStore>();
        services.AddSingleton<ComputerService>();
        services.AddSingleton<ComputerGroupService>();
        services.AddSingleton<ICatalogUsage, ComputerCatalogUsage>();
        services.AddSingleton<IUpdateExtension, ComputerUpdateExtension>();
        services.AddScheduledTask<ComputerCleanupTask>();
        services.AddSettings(new SettingsSection<ComputerSettings>("computers.registration", Permissions.ComputersManage)
            .Choice(s => s.Assignment)
            .Integer(s => s.NewPerHour, 1, 100_000)
            .Integer(s => s.SilentAfterDays, 1, 365, "days")
            .Integer(s => s.RemoveAfterDays, 0, 3650, "days")
            .Integer(s => s.KeepEventsDays, 1, 3650, "days")
            .Validate((s, v) => { if (s.RemoveAfterDays != 0 && s.RemoveAfterDays <= s.SilentAfterDays) v.Add("removeAfterDays", "computers.removeBeforeSilent"); }));
    }
}
