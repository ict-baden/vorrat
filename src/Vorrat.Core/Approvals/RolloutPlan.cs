// SPDX-License-Identifier: MIT
using Vorrat.Core.Computers;

namespace Vorrat.Core.Approvals;

/// <summary>Wie es nach einer Welle weitergeht.</summary>
/// <param name="Wave">Welle.</param>
/// <param name="Automatic">Die nächste beginnt nach der Wartezeit von selbst, wenn genug Rechner installiert haben; sonst wartet sie auf jemanden.</param>
/// <param name="WaitHours">Wartezeit in Stunden. Sie beginnt, sobald die Dateien da sind und das Wartungsfenster jeder Gruppe der Welle einmal offen war.</param>
public sealed record RolloutWavePlan(Wave Wave, bool Automatic = true, int WaitHours = 72);

/// <summary>Plan einer Verteilung.</summary>
public sealed record RolloutPlan
{
    /// <summary>Vorgabe für <see cref="Waves"/>: drei Tage je Welle, dann von selbst weiter.</summary>
    public static IReadOnlyList<RolloutWavePlan> DefaultWaves { get; } = [new(Wave.Test), new(Wave.Pilot), new(Wave.Production)];

    /// <summary>Wellen; Wellen ohne Gruppe entfallen. Was fehlt, nimmt nicht teil.</summary>
    public IReadOnlyList<RolloutWavePlan> Waves { get; init; } = DefaultWaves;

    /// <summary>So viel Prozent der Rechner einer Welle müssen installiert haben, damit die nächste von selbst beginnt. Rechner, zu denen kein Update passt, zählen nicht.</summary>
    public int MinInstalledPercent { get; init; } = 80;

    /// <summary>Haben mehr Rechner der jetzigen Welle einen Fehler, hält die Verteilung an.</summary>
    public int MaxFailed { get; init; }

    /// <summary>Frist je Welle in Tagen nach ihrem Beginn.</summary>
    public int? DeadlineDays { get; init; }

    /// <summary>Prüft die Angaben und bringt die Wellen in ihre Reihenfolge.</summary>
    internal RolloutPlan Checked(Validation validation, string prefix = "")
    {
        var waves = Waves ?? [];
        if (waves.Count == 0) validation.Add($"{prefix}waves", "common.required");
        if (waves.DistinctBy(w => w.Wave).Count() != waves.Count) validation.Add($"{prefix}waves", "common.unknownValue");
        foreach (var wave in waves) validation.Range($"{prefix}waves", wave.WaitHours, 0, 24 * 90);
        validation.Range($"{prefix}minInstalledPercent", MinInstalledPercent, 0, 100);
        validation.Range($"{prefix}maxFailed", MaxFailed, 0, 100_000);
        if (DeadlineDays is { } days) validation.Range($"{prefix}deadlineDays", days, 0, 365);
        return this with { Waves = [.. waves.OrderBy(w => w.Wave)] };
    }
}

/// <summary>Stand einer Welle. Jeder Rechner zählt einmal, über alle Updates der Verteilung.</summary>
/// <param name="Installed">Alle passenden Updates sind installiert.</param>
/// <param name="Failed">Mindestens eines ist gescheitert.</param>
/// <param name="Open">Noch nicht fertig, wartet auf den Neustart oder hat noch nichts gemeldet.</param>
/// <param name="NotApplicable">Kein Update passt.</param>
public sealed record WaveStanding(int Installed, int Failed, int Open, int NotApplicable)
{
    /// <summary>
    /// Zählen nicht mit: Sie kamen erst nach dem Beginn der Welle durch ihre eigene Richtlinie in die Gruppe, und niemand hat sie seither zugeordnet.
    /// </summary>
    public int Unconfirmed { get; init; }

    /// <summary>Rechner, auf die es ankommt.</summary>
    public int Relevant => Installed + Failed + Open;

    /// <summary>Anteil der fertigen, abgerundet; 100, wenn es auf keinen Rechner ankommt. Sind dort nur unbestätigte, ist nichts erprobt: 0.</summary>
    public int Percent => Relevant > 0 ? (int)(100L * Installed / Relevant) : Unconfirmed > 0 && NotApplicable == 0 ? 0 : 100;
}

/// <summary>Was als Nächstes zu tun ist.</summary>
internal enum RolloutStep
{
    /// <summary>Nichts: Wartezeit läuft, oder es wartet auf jemanden.</summary>
    Wait,

    /// <summary>Nächste Welle beginnen.</summary>
    Advance,

    /// <summary>Fertig.</summary>
    Finish,

    /// <summary>Anhalten: zu viele Fehler.</summary>
    StopFailed,

    /// <summary>Nicht weitergehen: zu wenige fertig.</summary>
    StopTooFew,
}

/// <summary>Die Regel, nach der eine Verteilung weitergeht, als reine Funktion.</summary>
internal static class RolloutRules
{
    /// <summary>Entscheidet für die jetzige Welle einer laufenden Verteilung.</summary>
    /// <param name="plan">Welle.</param>
    /// <param name="isLast">Danach kommt keine mehr. Die letzte endet mit der Wartezeit, auch wenn noch nicht alle Rechner fertig sind.</param>
    /// <param name="minPercent">Nötiger Anteil.</param>
    /// <param name="maxFailed">Erlaubte Rechner mit Fehlern.</param>
    /// <param name="waitFrom">Beginn der Wartezeit; <c>null</c>, solange noch nicht jeder installieren konnte.</param>
    /// <param name="standing">Stand der Welle.</param>
    /// <param name="now">Jetzt.</param>
    public static RolloutStep Next(RolloutWavePlan plan, bool isLast, int minPercent, int maxFailed, DateTimeOffset? waitFrom, WaveStanding standing, DateTimeOffset now)
    {
        if (standing.Failed > maxFailed) return RolloutStep.StopFailed;
        if (waitFrom is not { } from || now < from.AddHours(plan.WaitHours)) return RolloutStep.Wait;
        if (isLast) return RolloutStep.Finish;
        if (!plan.Automatic) return RolloutStep.Wait;
        return standing.Percent >= minPercent ? RolloutStep.Advance : RolloutStep.StopTooFew;
    }

    /// <summary>
    /// Beginn der Wartezeit: wenn die Dateien da sind und danach in jeder Gruppe mit Rechnern einmal installiert werden durfte. Sonst wäre die Zeit um, bevor ein
    /// monatliches Fenster auch nur begonnen hat.
    /// </summary>
    public static DateTimeOffset? WaitFrom(DateTimeOffset started, DateTimeOffset? filesReady, IEnumerable<MaintenanceSchedule> groups)
    {
        if (filesReady is not { } ready) return null;
        var from = ready > started ? ready : started;
        var latest = from;
        foreach (var schedule in groups)
        {
            if (schedule.OpenFrom(from) is not { } open) return null;
            if (open > latest) latest = open;
        }
        return latest;
    }
}
