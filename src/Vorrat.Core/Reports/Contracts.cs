// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Reports;

/// <summary>Wie aktuell ein Rechner ist. Ein Rechner zählt genau einmal, beim ersten zutreffenden Wert.</summary>
public enum Standing
{
    /// <summary>Hat noch nie einen vollständigen Zustand gemeldet oder ist verstummt (<see cref="Computers.ComputerSettings.SilentAfterDays"/>): Über ihn lässt sich nichts sagen.</summary>
    Silent,

    /// <summary>Mindestens ein freigegebenes Update ist gescheitert.</summary>
    Failed,

    /// <summary>Mindestens ein freigegebenes Update fehlt noch oder wartet auf den Neustart.</summary>
    Behind,

    /// <summary>
    /// Alle für seine Gruppe freigegebenen Updates sind installiert oder passen nicht. Nicht Freigegebenes zählt nicht. Was erst nach seiner letzten Meldung freigegeben wurde, ändert daran drei
    /// Tage lang nichts: Er hatte noch keine Gelegenheit, davon zu erfahren. Sonst gälte mit den täglichen Fassungen des Virenschutzes fast nie ein Rechner als aktuell.
    /// </summary>
    Current,
}

/// <summary>Stand einer Gruppe.</summary>
/// <param name="GroupId">Gruppe.</param>
/// <param name="Current">Aktuelle Rechner.</param>
/// <param name="Behind">Rechner, denen etwas fehlt.</param>
/// <param name="Failed">Rechner mit Fehlern.</param>
/// <param name="Silent">Verstummte Rechner.</param>
public sealed record GroupStanding(string GroupId, int Current, int Behind, int Failed, int Silent)
{
    /// <summary>Für die Gruppe freigegebene Updates. Bei 0 heißt „aktuell“ nur, dass nichts verlangt ist.</summary>
    public required int Approved { get; init; }

    /// <summary>
    /// Rechner, die etwas brauchen, worüber für ihre Gruppe niemand entschieden hat (<see cref="Approvals.IApprovals.UndecidedAsync"/>). Sie zählen daneben bei ihrem Stand, auch bei
    /// <see cref="Current"/>: „Aktuell“ misst nur an Freigegebenem, und ohne diese Zahl sähe eine vergessene Gruppe gut aus.
    /// </summary>
    public required int Undecided { get; init; }

    /// <summary>Alle Rechner.</summary>
    public int Total => Current + Behind + Failed + Silent;
}

/// <summary>
/// Der eine Maßstab für „aktuell“, benutzt von Übersicht, Nachweis, <c>vorrat status</c> und Messwerten, damit überall dieselbe Zahl steht. Beruht auf
/// <see cref="Approvals.IApprovals.ApprovedAsync"/>, <see cref="Computers.IComputers.ListAsync"/> und <see cref="Computers.IComputers.ComputerCountsAsync"/>.
/// </summary>
public interface IStandings
{
    /// <summary>Stand je Gruppe; Gruppen ohne Rechner fehlen. Prüft keine Rechte.</summary>
    Task<IReadOnlyList<GroupStanding>> GroupsAsync(CancellationToken ct = default);

    /// <summary>Wie <see cref="GroupsAsync(CancellationToken)"/> in einer laufenden Sitzung.</summary>
    Task<IReadOnlyList<GroupStanding>> GroupsAsync(DbSession session);

    /// <summary>Stand jedes Rechners einer Gruppe oder aller, nach Kennung.</summary>
    Task<IReadOnlyDictionary<string, Standing>> ComputersAsync(DbSession session, string? groupId = null);
}

/// <summary>Modul <c>reports</c>: Stand der Rechner, Verlauf und Nachweis.</summary>
public sealed class ReportsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "reports";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddSingleton<IStandings, Standings>();
        services.AddSingleton<ReportService>();
        services.AddSingleton<EvidenceService>();
        services.AddScheduledTask<StandingsTask>();
        services.AddMetricSource<StandingMetrics>();
    }
}
