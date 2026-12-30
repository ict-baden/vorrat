// SPDX-License-Identifier: MIT
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;

namespace Vorrat.Core.Approvals;

/// <summary>
/// Ohne Netz kommt eine gelöschte Datei nur mit einem neuen Paket wieder, und der Absender rechnet sie dem Empfänger als vorhanden an. Deshalb bleiben auf einem solchen
/// Server auch Dateien von Updates, über die noch niemand entschieden hat, bis jemand sie ablehnt oder ein Nachfolger da ist.
/// </summary>
internal sealed class OfflineFiles(ICatalog catalog, ISettings settings) : IContentUsage
{
    public Task<IReadOnlyCollection<Guid>> WantedAsync(DbSession session) => Task.FromResult<IReadOnlyCollection<Guid>>([]);

    public async Task<IReadOnlyCollection<Guid>> KeptAsync(DbSession session)
    {
        if ((await settings.GetAsync<UpstreamSettings>(session)).Mode != OperatingMode.Offline) return [];
        var declined = (await session.QueryAsync<string>("SELECT update_id FROM approvals WHERE group_id IS NULL")).Select(Guid.Parse).ToHashSet();
        var graph = await catalog.GraphAsync(session);
        var replaced = Replacements.Of(graph, declined);
        return [.. graph.Offerable.Where(n => !replaced.Contains(n.UpdateId) && !declined.Contains(n.UpdateId)).Select(n => n.UpdateId)];
    }
}
