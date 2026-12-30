// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;

namespace Vorrat.Core.Approvals;

/// <summary>Bringt laufende Verteilungen voran und wendet die Regeln auf neue Updates an. Beides ist billig, wenn es nichts zu tun gibt.</summary>
internal sealed class ApprovalTask(RolloutService rollouts, ApprovalRuleService rules, ILogger<ApprovalTask> log) : IScheduledTask
{
    public string Name => "approvals.advance";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public async Task RunAsync(CancellationToken ct)
    {
        Exception? failure = null;
        foreach (var id in await rollouts.OpenAsync(ct))
        {
            try
            {
                await rollouts.StepAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Eine Verteilung mit einem Fehler darf die übrigen nicht aufhalten; gemeldet wird er am Ende über die Aufgabe.
                log.LogError(ex, "Verteilung {Rollout} kommt nicht voran.", id);
                failure = ex;
            }
        }
        await rules.ApplyAllAsync(ct);
        if (failure is not null) throw new InvalidOperationException($"Mindestens eine Verteilung kommt nicht voran: {failure.Message}", failure);
    }
}

/// <summary>Entfernt Vermerke, die niemand mehr braucht.</summary>
internal sealed class ApprovalCleanupTask(Db db, IStamps stamps, Clock clock) : IScheduledTask
{
    /// <summary>So lange zurück merkt sich der Server zurückgenommene Freigaben. Ein Rechner, der sich so lange nicht gemeldet hat, fängt ohnehin von vorn an.</summary>
    private static readonly TimeSpan KeepChanges = TimeSpan.FromDays(400);

    public string Name => "approvals.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public Task RunAsync(CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await stamps.BumpAsync(tx, ApprovalTopics.Stamp);
        var args = new { before = clock.Now - KeepChanges };
        await tx.ExecuteAsync("DELETE FROM approval_changes WHERE at < @before", args);
        await tx.ExecuteAsync("DELETE FROM approval_rule_updates WHERE at < @before AND NOT EXISTS (SELECT 1 FROM catalog_updates u WHERE u.update_id = approval_rule_updates.update_id)", args);
        await tx.ExecuteAsync("DELETE FROM approvals WHERE updated_at < @before AND NOT EXISTS (SELECT 1 FROM catalog_updates u WHERE u.update_id = approvals.update_id)", args);
        await tx.ExecuteAsync("DELETE FROM maintenance_blackouts WHERE ends_at < @before", args);
    }, ct);
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung stehen Verteilungen, wo sie damals standen, und die Wartezeit ist scheinbar längst um. Weiter geht es erst, wenn jemand
/// nachgesehen hat.
/// </summary>
internal sealed class ApprovalRestoreCleanup(IStamps stamps, Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var now = clock.UnixMs;
        foreach (var rollout in await tx.QueryAsync<RolloutRow>("SELECT * FROM rollouts WHERE state = 'running'"))
        {
            await tx.ExecuteAsync("INSERT INTO rollout_events (id, rollout_id, at, type, wave, args) VALUES (@id, @rollout, @now, 'restored', @Wave, '{}')", new { id = Ids.New(), rollout = rollout.Id, now, rollout.Wave });
        }
        await tx.ExecuteAsync("UPDATE rollouts SET state = 'paused', paused_reason = 'restored', switched_at = @now, updated_at = @now, version = version + 1 WHERE state = 'running'", new { now });
        await stamps.BumpAsync(tx, ApprovalTopics.Stamp);
    }
}
