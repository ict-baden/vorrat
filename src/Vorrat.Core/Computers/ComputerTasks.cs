// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Core.Computers;

/// <summary>Löscht Rechner, die sich lange nicht gemeldet oder nie vorgestellt haben, alte Ereignisse und nicht mehr benutzte Auswahlen; gibt Entwarnung bei doppelten Kennungen.</summary>
internal sealed class ComputerCleanupTask(Db db, ISettings settings, IAuditLog audit, IEventLog log, ComputerNotifier notifier, Clock clock) : IScheduledTask
{
    /// <summary>So lange muss Ruhe sein, bis eine doppelte Kennung als behoben gilt. Rechner melden sich mindestens täglich, verreiste seltener.</summary>
    internal static readonly TimeSpan DuplicateQuiet = TimeSpan.FromDays(14);

    /// <summary>
    /// Wer sich in dieser Zeit nicht mit <c>RegisterComputer</c> vorgestellt hat, war kein Rechner: Windows tut es Sekunden nach dem ersten Kontakt. Meldet er sich doch noch, entsteht er neu.
    /// </summary>
    internal static readonly TimeSpan Introduction = TimeSpan.FromDays(1);

    private const int Portion = 100, EmptyPortion = 1000;

    public string Name => "computers.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(6);

    public async Task RunAsync(CancellationToken ct)
    {
        var options = await settings.GetAsync<ComputerSettings>(ct);
        var now = clock.Now;
        // Hängt nicht an der Einstellung: Erfundene Kennungen verfälschten sonst für immer jeden Bericht. Was jemand schon in die Hand genommen hat, bleibt.
        while (await db.WriteAsync(async tx =>
        {
            var gone = await tx.ExecuteAsync(
                """
                DELETE FROM computers WHERE id IN (SELECT id FROM computers WHERE registered_at IS NULL AND first_seen_at < @before AND note IS NULL AND (assigned_by = 'policy' OR group_id = @UnassignedId)
                    ORDER BY id LIMIT @EmptyPortion)
                """, new { before = now - Introduction, ComputerGroup.UnassignedId, EmptyPortion });
            if (gone == 0) return 0;
            await audit.AppendAsync(tx, Actor.System(), new AuditEntry("computers", "computer.unregisteredDeleted") { Details = new { count = gone } });
            notifier.ComputerAfter(tx, null);
            return gone;
        }, ct) == EmptyPortion) ct.ThrowIfCancellationRequested();
        if (options.RemoveAfterDays > 0)
        {
            var before = now.AddDays(-options.RemoveAfterDays);
            // In Portionen: Jeder Rechner nimmt hunderte Zeilen mit, und Meldungen anderer sollen nicht lange warten.
            while (await db.WriteAsync(async tx =>
            {
                var gone = await tx.QueryAsync<Row>("SELECT id, name FROM computers WHERE last_seen_at < @before ORDER BY id LIMIT @Portion", new { before, Portion });
                foreach (var computer in gone) await ComputerService.RemoveAsync(tx, audit, notifier, Actor.System(), (computer.Id, computer.Name));
                return gone.Count;
            }, ct) == Portion) ct.ThrowIfCancellationRequested();
        }
        await db.WriteAsync(async tx =>
        {
            foreach (var computer in await tx.QueryAsync<Row>("SELECT id, name, client_id FROM computers WHERE duplicate_at < @before", new { before = now - DuplicateQuiet }))
            {
                await tx.ExecuteAsync("UPDATE computers SET duplicate_at = NULL WHERE id = @Id", new { computer.Id });
                await log.AppendAsync(tx, new OperationalEvent("computers", ComputerTopics.DuplicateResolved, EventSeverity.Info)
                {
                    Args = new Dictionary<string, object?> { ["name"] = computer.Name }, Subject = new EventSubject("computer", computer.Id, computer.Name), ConditionKey = ComputerStore.DuplicateCondition(computer.ClientId), Resolved = true,
                });
                notifier.ComputerAfter(tx, computer.Id);
            }
            await tx.ExecuteAsync("DELETE FROM computer_events WHERE received_at < @before", new { before = now.AddDays(-options.KeepEventsDays) });
            await tx.ExecuteAsync("DELETE FROM computer_offers WHERE used_at < @before AND NOT EXISTS (SELECT 1 FROM computers c WHERE c.offer_id = computer_offers.id)", new { before = now.AddDays(-1) });
        }, ct);
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string ClientId { get; set; } = "";
    }
}

/// <summary>Updates, zu denen ein Rechner etwas gemeldet hat, bleiben im Katalog: Die Einzelansicht braucht ihre Titel.</summary>
internal sealed class ComputerCatalogUsage : ICatalogUsage
{
    public async Task<IReadOnlyCollection<Guid>> InUseAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds) =>
        [.. (await tx.QueryAsync<string>("SELECT DISTINCT update_id FROM computer_updates WHERE update_id {IN ids}", new { ids = UpdateIds.List(updateIds) })).Select(Guid.Parse)];
}

/// <summary>Zeigt in der Updateliste, wie viele Rechner ein Update brauchen.</summary>
internal sealed class ComputerUpdateExtension(Db db, IComputers computers) : IUpdateExtension
{
    public IReadOnlyList<UpdateFilter> Filters { get; } = [new("computerState", "EXISTS (SELECT 1 FROM computer_updates s WHERE s.update_id = u.update_id AND s.state {0})")];

    public async Task AddAsync(IAccess access, IReadOnlyList<UpdateListItem> items, CancellationToken ct)
    {
        if (items.Count == 0 || !access.Has(Permissions.ComputersView)) return;
        var counts = (await db.ReadAsync(r => computers.CountsAsync(r, [.. items.Select(i => i.Id)]), ct)).ToLookup(c => c.UpdateId);
        foreach (var item in items) item.Computers = new UpdateComputers(Sum(counts[item.Id].Select(c => c.Counts)));
    }

    public async Task AddAsync(IAccess access, UpdateDetail update, CancellationToken ct)
    {
        if (!access.Has(Permissions.ComputersView)) return;
        var (groups, counts) = await db.ReadAsync(async r => (await computers.GroupsAsync(r), (await computers.CountsAsync(r, [update.Id])).ToDictionary(c => c.GroupId, c => c.Counts)), ct);
        update.Computers = new UpdateComputers(Sum(counts.Values)) { Groups = [.. groups.Where(g => counts.ContainsKey(g.Id)).Select(g => new UpdateGroupComputers(g.Id, g.Name, counts[g.Id], g.NameKey))] };
    }

    private static UpdateStateCounts Sum(IEnumerable<UpdateStateCounts> counts) => counts.Aggregate(new UpdateStateCounts(0, 0, 0, 0, 0, 0, 0), (a, b) => new UpdateStateCounts(a.Needed + b.Needed, a.Downloaded + b.Downloaded,
        a.InstalledPendingRestart + b.InstalledPendingRestart, a.Installed + b.Installed, a.Failed + b.Failed, a.NotApplicable + b.NotApplicable, a.Unknown + b.Unknown));
}
