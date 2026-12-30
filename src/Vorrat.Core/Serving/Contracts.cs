// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Catalog;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Serving;

/// <summary>Ereignisse des Moduls <c>serving</c>.</summary>
public static class ServingTopics
{
    /// <summary>
    /// Betriebsereignis: Ein Update ließ sich auf einem Rechner nicht laden oder installieren. Werte: <c>title</c>, <c>computer</c>, <c>error</c> (Fehlernummer).
    /// Je Update und Fehlernummer höchstens einmal am Tag, für den ersten Rechner; alle Rechner zeigt die Einzelansicht des Updates.
    /// </summary>
    public const string UpdateFailed = "serving.updateFailed";

    /// <summary>Betriebsereignis: Ein Rechner konnte nicht nach Updates suchen. Werte: <c>computer</c>, <c>error</c>. Je Fehlernummer höchstens einmal am Tag.</summary>
    public const string ScanFailed = "serving.scanFailed";
}

/// <summary>Stufe in <c>SyncUpdates</c>. Eine Stufe beginnt erst, wenn der Rechner die vorige kennt; die Reihenfolge der Werte ist die der Stufen.</summary>
public enum ServingStage
{
    /// <summary>Ohne Voraussetzungen, andere hängen davon ab: Kategorien, Klassifikationen, Regeln.</summary>
    Roots,

    /// <summary>Mit Voraussetzungen, andere hängen davon ab.</summary>
    Intermediate,

    /// <summary>Einzelne Updates, von denen nichts abhängt, auch die Teile der Bündel.</summary>
    Leaves,

    /// <summary>Bündel, von denen nichts abhängt. Nach ihren Teilen, wie in den Antworten, die ein Windows 11 im Versuch angenommen hat.</summary>
    Bundles,
}

/// <summary>Eine Revision, die Rechner einer Gruppe bekommen.</summary>
/// <param name="Node">Revision im Katalog.</param>
/// <param name="Stage">Stufe.</param>
/// <param name="Action">
/// <c>Install</c> für Freigegebenes mit vollständigen Dateien, <c>PreDeploymentCheck</c> für alles übrige Angebotene, <c>Bundle</c> für Teile von Bündeln, <c>Evaluate</c> für
/// Kategorien, Regeln und Voraussetzungen. Kommt eine Revision mehrfach vor, gilt die höchste in dieser Reihenfolge.
/// </param>
/// <param name="Deadline">Frist; nur bei <c>Install</c>.</param>
/// <param name="ChangedAt">Seit wann <paramref name="Action"/> und <paramref name="Deadline"/> so sind: der spätere Zeitpunkt aus Entscheidung und Vollständigkeit der Dateien.</param>
public sealed record PlannedRevision(CatalogNode Node, ServingStage Stage, DeploymentAction Action, DateTimeOffset? Deadline, DateTimeOffset ChangedAt);

/// <summary>Was alle Rechner einer Gruppe zu einem Zeitpunkt bekommen. Unveränderlich; wird für die ganze Gruppe einmal gerechnet.</summary>
public sealed class ServingPlan
{
    private readonly Dictionary<int, PlannedRevision> _numbers;

    /// <summary>Baut den Plan aus fertigen Einträgen.</summary>
    /// <param name="groupId">Gruppe.</param>
    /// <param name="graph">Katalog, auf dem er beruht.</param>
    /// <param name="revisions">Revisionen; sortiert wird hier.</param>
    /// <param name="validUntil">Ende der Gültigkeit.</param>
    public ServingPlan(string groupId, CatalogGraph graph, IEnumerable<PlannedRevision> revisions, DateTimeOffset? validUntil)
    {
        GroupId = groupId;
        Graph = graph;
        Revisions = [.. revisions.OrderBy(r => r.Stage).ThenBy(r => r.Node.RevisionId)];
        ValidUntil = validUntil;
        _numbers = Revisions.ToDictionary(r => r.Node.RevisionId);
        Offered = [.. Revisions.Where(r => r.Action is DeploymentAction.Install or DeploymentAction.PreDeploymentCheck).Select(r => r.Node.UpdateId).Distinct()];
    }

    /// <summary>Gruppe.</summary>
    public string GroupId { get; }

    /// <summary>Katalog, auf dem er beruht.</summary>
    public CatalogGraph Graph { get; }

    /// <summary>Revisionen nach Stufe und Nummer.</summary>
    public IReadOnlyList<PlannedRevision> Revisions { get; }

    /// <summary>Bis hierhin gilt er, wenn sich an Katalog, Freigaben und Dateien nichts ändert.</summary>
    public DateTimeOffset? ValidUntil { get; }

    /// <summary>Updates, zu denen die Rechner einen Zustand melden sollen.</summary>
    public IReadOnlyList<Guid> Offered { get; }

    /// <summary>Eintrag zu einer Nummer; <c>null</c>, wenn der Rechner sie nicht oder nicht mehr bekommen soll.</summary>
    public PlannedRevision? Find(int revisionId) => _numbers.GetValueOrDefault(revisionId);
}

/// <summary>
/// Der Plan je Gruppe. Umgesetzt von <c>serving</c> aus <see cref="Approvals.IApprovals"/>, <see cref="Content.IContentFiles"/> und <see cref="CatalogGraph.Close"/>; benutzt von den
/// SOAP-Diensten und von der Einzelansicht eines Rechners („Was bekommt er?“).
/// </summary>
public interface IServingPlan
{
    /// <summary>
    /// Plan für eine Gruppe jetzt. Zwischengespeichert, solange die Stände <see cref="CatalogTopics.Stamp"/>, <see cref="Approvals.ApprovalTopics.Stamp"/> und
    /// <see cref="Content.ContentTopics.Stamp"/> gleich sind und <see cref="ServingPlan.ValidUntil"/> nicht erreicht ist. Nach einer Änderung rechnet je Gruppe
    /// nur eine Anfrage, die übrigen warten darauf.
    /// </summary>
    Task<ServingPlan> PlanAsync(string groupId, CancellationToken ct = default);
}

/// <summary>
/// Verhalten gegenüber den Rechnern (Einstellung <c>serving.clients</c>). Eine Änderung hebt <c>LastChange</c> in <c>GetConfig</c>; die Rechner holen sie
/// sich bei der nächsten Verbindung.
/// </summary>
public sealed record ServingSettings
{
    /// <summary>So viele Minuten nach einem Ereignis sollen Rechner es spätestens melden. Windows hält das nicht immer ein; beobachtet sind bis zu 15 Minuten.</summary>
    public int ReportMinutes { get; init; } = 5;

    /// <summary>So viele Revisionen gehen höchstens in eine Antwort.</summary>
    public int MaxRevisions { get; init; } = 200;

    /// <summary>
    /// Ab so vielen Megabyte Kernteilen wird eine Antwort abgeschnitten; der Rechner fragt dann gleich weiter. Eine einzelne größere Revision geht allein hinaus.
    /// </summary>
    public int MaxAnswerMegabytes { get; init; } = 4;
}

/// <summary>Modul <c>serving</c>. Hier steht, was zum Vertrag gehört; die Dienste ergänzt die Umsetzung.</summary>
public sealed class ServingModule : IModule
{
    /// <inheritdoc/>
    public string Name => "serving";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddSettings(new SettingsSection<ServingSettings>(SettingsKey, Permissions.ComputersManage)
            .Integer(s => s.ReportMinutes, 1, 1440, "minutes")
            .Integer(s => s.MaxRevisions, 10, 1000)
            .Integer(s => s.MaxAnswerMegabytes, 1, 64, "megabytes"));
        services.AddEventTypes(ServingTopics.UpdateFailed, ServingTopics.ScanFailed);
        services.AddSingleton<IServingPlan, ServingPlanner>();
        services.AddSingleton<PlanStates>();
        services.AddSingleton<ServerIdentity>();
        services.AddSingleton<IStartupStep>(sp => sp.GetRequiredService<ServerIdentity>());
        services.AddSingleton<CookieSealer>();
        services.AddSingleton<ComputerThrottle>();
        services.AddSingleton(new ServingTimes());
        services.AddSingleton<AnswerBudget>();
        services.AddSingleton<ServingStatistics>();
        services.AddSingleton<IMetricSource>(sp => sp.GetRequiredService<ServingStatistics>());
        services.AddSingleton<INoticeSource>(sp => sp.GetRequiredService<ServingStatistics>());
        services.AddSingleton<FailureReporter>();
        services.AddSingleton<ServingService>();
    }

    /// <summary>Bereich der Einstellungen.</summary>
    internal const string SettingsKey = "serving.clients";
}
