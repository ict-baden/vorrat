// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Transfer;

namespace Vorrat.Core.Approvals;

/// <summary>Themen, Stände und Ereignisse des Moduls <c>approvals</c>.</summary>
public static class ApprovalTopics
{
    /// <summary>Ereignisthema: Freigabe, Fenster, Regel oder Verteilung geändert (<c>{ update }</c>, bei mehreren <c>{ updates }</c> mit ihrer Zahl, <c>{ rollout }</c>, <c>{ window }</c>, <c>{ blackout }</c> oder <c>{ rule }</c>).</summary>
    public const string Approvals = "approvals";

    /// <summary>
    /// Stand in <see cref="IStamps"/>; steigt mit jeder Änderung an <c>approvals</c>, <c>maintenance_windows</c> und am Zustand von <c>rollouts</c> in derselben
    /// Transaktion. Gleich <see cref="GroupDecisions.Stamp"/>.
    /// </summary>
    public const string Stamp = "approvals";

    /// <summary>Betriebsereignis: Eine Verteilung hat sich wegen Fehlern selbst angehalten. Werte: <c>name</c>, <c>failed</c>, <c>max</c>. Zustandsschlüssel <c>approvals.rolloutPaused:&lt;Kennung&gt;</c>.</summary>
    public const string RolloutPaused = "approvals.rolloutPaused";

    /// <summary>
    /// Betriebsereignis: Eine Verteilung geht nicht weiter, weil nach der Wartezeit zu wenige Rechner installiert haben. Werte: <c>name</c>, <c>installed</c>, <c>computers</c>,
    /// <c>percent</c> (nötig). Zustandsschlüssel wie <see cref="RolloutPaused"/>.
    /// </summary>
    public const string RolloutStalled = "approvals.rolloutStalled";

    /// <summary>Betriebsereignis: Jemand hat sich um eine angehaltene Verteilung gekümmert (fortgesetzt, weitergeschaltet, abgebrochen). Werte: <c>name</c>.</summary>
    public const string RolloutHandled = "approvals.rolloutHandled";

    /// <summary>Betriebsereignis: Eine Verteilung ist fertig. Werte: <c>name</c>.</summary>
    public const string RolloutFinished = "approvals.rolloutFinished";

    /// <summary>
    /// Betriebsereignis: Ein Paket zeigt, dass sein Absender Updates abgelehnt oder zurückgenommen hat, die hier noch freigegeben sind. Werte: <c>sender</c>, <c>count</c>,
    /// <c>updates</c> (Artikelnummern, höchstens zwanzig).
    /// </summary>
    public const string TransferConflict = "approvals.transferConflict";
}

/// <summary>Entscheidung zu einem Update.</summary>
public enum ApprovalAction
{
    /// <summary>Installieren.</summary>
    Install,

    /// <summary>Nur feststellen, wer es braucht. Wie ohne Entscheidung, aber auch für ersetzte Updates.</summary>
    DetectOnly,

    /// <summary>Abgelehnt; gilt immer für alle Gruppen und geht jeder Freigabe vor.</summary>
    Declined,
}

/// <summary>Was ein Update für eine Gruppe gerade bedeutet.</summary>
public enum DecisionReason
{
    /// <summary>Freigegeben, das Wartungsfenster ist offen oder es gibt keines: installieren.</summary>
    Approved,

    /// <summary>Freigegeben, wartet auf das nächste Wartungsfenster.</summary>
    WaitingForWindow,

    /// <summary>In einer laufenden Verteilung, diese Welle ist noch nicht an der Reihe.</summary>
    WaitingForWave,

    /// <summary>Freigegeben über eine Verteilung, die angehalten ist.</summary>
    Paused,

    /// <summary>Ausdrücklich nur feststellen.</summary>
    DetectOnly,

    /// <summary>Noch keine Entscheidung.</summary>
    Undecided,
}

/// <summary>Entscheidung zu einem Update für eine Gruppe.</summary>
/// <param name="Update">Gültige Revision im Katalog.</param>
/// <param name="Reason">Begründung. Installiert wird nur bei <see cref="DecisionReason.Approved"/>; bei allen anderen stellt der Rechner nur fest.</param>
/// <param name="Deadline">
/// Frist, wie Windows sie erfährt; nur bei <see cref="DecisionReason.Approved"/> und nur, wenn sie vor dem Ende des offenen Fensters liegt, denn mit ihrem Ablauf installiert Windows sofort und fragt
/// niemanden mehr. Eine verstrichene bleibt stehen: Dann installiert der Rechner im nächsten Fenster gleich bei der Suche.
/// </param>
/// <param name="Since">
/// Seit wann genau diese Entscheidung für die Gruppe wirkt: Freigabe, Beginn oder Ende des Fensters, Beginn der Welle, Anhalten; bei
/// <see cref="DecisionReason.Undecided"/> die Aufnahme in den Katalog oder, wenn später, die Rücknahme der vorigen Entscheidung. Der Windows-Zugang erkennt daran geänderte Freigaben (<c>ChangedUpdates</c>).
/// </param>
public sealed record UpdateDecision(CatalogNode Update, DecisionReason Reason, DateTimeOffset? Deadline, DateTimeOffset Since)
{
    /// <summary>Installieren, sobald auch die Dateien da sind.</summary>
    public bool Install => Reason == DecisionReason.Approved;
}

/// <summary>Alle Entscheidungen für eine Gruppe zu einem Zeitpunkt. Unveränderlich.</summary>
public sealed record GroupDecisions
{
    /// <summary>Gruppe.</summary>
    public required string GroupId { get; init; }

    /// <summary>Stand der Freigaben, siehe <see cref="ApprovalTopics.Stamp"/>.</summary>
    public required long Stamp { get; init; }

    /// <summary>Katalog, auf dem sie beruhen.</summary>
    public required CatalogGraph Graph { get; init; }

    /// <summary>
    /// Bis hierhin gelten sie, wenn sich an den Ständen nichts ändert: Beginn oder Ende des nächsten Wartungsfensters. <c>null</c> ohne Ende.
    /// </summary>
    public required DateTimeOffset? ValidUntil { get; init; }

    /// <summary>Jetzt darf installiert werden: Ein Fenster ist offen, oder die Gruppe hat keines.</summary>
    public required bool WindowOpen { get; init; }

    /// <summary>Beginn des nächsten Fensters; <c>null</c>, wenn die Gruppe keines hat.</summary>
    public required DateTimeOffset? NextWindowAt { get; init; }

    /// <summary>
    /// Updates, zu denen der Rechner etwas erfahren soll. Was hier fehlt, bekommt er nicht: Abgelehntes, Zurückgezogenes, nicht Anbietbares und
    /// Ersetztes ohne eigene Freigabe. Ist der Nachfolger abgelehnt oder eine Vorabfassung, gilt das alte Update nicht als ersetzt.
    /// </summary>
    public required IReadOnlyDictionary<Guid, UpdateDecision> Updates { get; init; }
}

/// <summary>
/// Freigaben aus Sicht der anderen Module. Prüft keine Rechte.
/// <para>So entsteht eine Entscheidung; die erste zutreffende Regel gilt:</para>
/// <list type="number">
/// <item>nicht anbietbar (<see cref="CatalogNode.IsOfferable"/>): fehlt</item>
/// <item>abgelehnt: fehlt</item>
/// <item>Freigabe <c>install</c> für die Gruppe: <see cref="DecisionReason.Paused"/>, wenn sie aus einer angehaltenen Verteilung stammt; außerhalb der
/// Wartungsfenster <see cref="DecisionReason.WaitingForWindow"/>; sonst <see cref="DecisionReason.Approved"/>. Gilt auch für ersetzte Updates.</item>
/// <item>Freigabe <c>detectOnly</c>: <see cref="DecisionReason.DetectOnly"/>, auch für ersetzte</item>
/// <item>in einer laufenden Verteilung, deren Welle diese Gruppe noch nicht erreicht hat: <see cref="DecisionReason.WaitingForWave"/></item>
/// <item>ersetzt durch etwas, das weder abgelehnt noch eine Vorabfassung ist: fehlt</item>
/// <item>sonst <see cref="DecisionReason.Undecided"/></item>
/// </list>
/// <para>Eine Gruppe ohne Wartungsfenster darf jederzeit installieren, außer in einer Sperrzeit. Die Frist öffnet kein Fenster.</para>
/// </summary>
public interface IApprovals
{
    /// <summary>Entscheidungen für eine Gruppe jetzt. Ergebnis wird je Gruppe zwischengespeichert; ein Aufruf je Anfrage eines Rechners ist in Ordnung.</summary>
    Task<GroupDecisions> DecideAsync(string groupId, CancellationToken ct = default);

    /// <summary>
    /// Updates, die für eine Gruppe freigegeben sind (<see cref="ApprovalAction.Install"/>), ohne Rücksicht auf Fenster, mit dem Zeitpunkt der Freigabe: der Maßstab
    /// für „aktuell“ in Berichten. Abgelehnte und nicht anbietbare fehlen.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DateTimeOffset>> ApprovedAsync(DbSession session, string groupId);

    /// <summary>
    /// Updates, über die für eine Gruppe niemand entschieden hat (<see cref="DecisionReason.Undecided"/>), mit <see cref="UpdateDecision.Since"/>: Braucht ein Rechner eines davon, gilt er
    /// trotzdem als aktuell. Berichte nennen solche Rechner deshalb für sich.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DateTimeOffset>> UndecidedAsync(DbSession session, string groupId);
}

/// <summary>Zustand einer Verteilung.</summary>
public enum RolloutState
{
    /// <summary>Läuft.</summary>
    Running,

    /// <summary>
    /// Angehalten, von Hand oder wegen Fehlern: Kein Rechner beginnt mehr eine Installation daraus. Ausnahme <see cref="RolloutPause.TooFewInstalled"/>: Es beginnt
    /// nur keine neue Welle, die begonnenen installieren weiter.
    /// </summary>
    Paused,

    /// <summary>Alle Wellen sind durch.</summary>
    Finished,

    /// <summary>Abgebrochen; schon erteilte Freigaben daraus sind zurückgenommen.</summary>
    Cancelled,
}

/// <summary>Warum eine Verteilung angehalten ist.</summary>
public enum RolloutPause
{
    /// <summary>Jemand hat sie angehalten.</summary>
    Manual,

    /// <summary>Zu viele Rechner der jetzigen Welle hatten Fehler.</summary>
    TooManyFailed,

    /// <summary>Nach der Wartezeit hatten zu wenige Rechner installiert. Anhalten würde das nur verschlimmern: Die begonnenen Wellen laufen weiter.</summary>
    TooFewInstalled,

    /// <summary>Eine Sicherung wurde zurückgespielt; ob der Stand noch stimmt, muss jemand ansehen.</summary>
    Restored,
}

/// <summary>Fehler des Moduls <c>approvals</c> (4500–4999).</summary>
public static class ApprovalErrors
{
    /// <summary>Das Update lässt sich nicht freigeben: zurückgezogen, verschlüsselt oder unvollständig. Wert: <c>title</c>.</summary>
    public static readonly ErrorCode NotOfferable = new(409, "VOR-4501", "approvals.notOfferable");

    /// <summary>Das Update ist abgelehnt; erst die Ablehnung zurücknehmen. Wert: <c>title</c>.</summary>
    public static readonly ErrorCode Declined = new(409, "VOR-4502", "approvals.declined");

    /// <summary>Den Lizenzbedingungen muss jemand zustimmen. Wert: <c>title</c>.</summary>
    public static readonly ErrorCode EulaRequired = new(409, "VOR-4503", "approvals.eulaRequired");

    /// <summary>Das Update ist schon in einer laufenden Verteilung. Werte: <c>title</c>, <c>rollout</c>.</summary>
    public static readonly ErrorCode AlreadyInRollout = new(409, "VOR-4504", "approvals.alreadyInRollout");

    /// <summary>In diesem Zustand der Verteilung nicht möglich.</summary>
    public static readonly ErrorCode RolloutState = new(409, "VOR-4505", "approvals.rolloutState");

    /// <summary>Keine Gruppe hat eine Welle; damit gibt es nichts zu verteilen.</summary>
    public static readonly ErrorCode NoWaves = new(409, "VOR-4506", "approvals.noWaves");
}

/// <summary>Modul <c>approvals</c>: Freigaben, Verteilungen in Wellen, automatische Regeln und Wartungsfenster.</summary>
public sealed class ApprovalsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "approvals";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddEventTopic(ApprovalTopics.Approvals, Permissions.UpdatesView);
        services.AddEventTypes(ApprovalTopics.RolloutPaused, ApprovalTopics.RolloutStalled, ApprovalTopics.RolloutHandled, ApprovalTopics.RolloutFinished, ApprovalTopics.TransferConflict);
        services.AddSingleton<ApprovalWriter>();
        services.AddSingleton<ApprovalStore>();
        services.AddSingleton<IApprovals>(sp => sp.GetRequiredService<ApprovalStore>());
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<MaintenanceService>();
        services.AddSingleton<RolloutService>();
        services.AddSingleton<ApprovalRuleService>();
        services.AddSingleton<IContentUsage, ApprovalUsage>();
        services.AddSingleton<IContentUsage, OfflineFiles>();
        services.AddSingleton<ICatalogUsage, ApprovalUsage>();
        services.AddSingleton<IComputerGroupUsage, ApprovalUsage>();
        services.AddSingleton<IUpdateExtension, ApprovalUpdateExtension>();
        services.AddSingleton<ITransferSource, ApprovalTransfer>();
        services.AddScheduledTask<ApprovalTask>();
        services.AddScheduledTask<ApprovalCleanupTask>();
        services.AddRestoreCleanup<ApprovalRestoreCleanup>();
    }
}
