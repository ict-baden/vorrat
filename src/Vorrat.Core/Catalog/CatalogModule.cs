// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Catalog;

/// <summary>Modul <c>catalog</c>: Updates, Kategorien und ihre Beziehungen.</summary>
public sealed class CatalogModule : IModule
{
    /// <inheritdoc/>
    public string Name => "catalog";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddSingleton<GraphStore>();
        services.AddSingleton<FragmentStore>();
        services.AddSingleton<ICatalog, CatalogReader>();
        services.AddSingleton<ICatalogWriter, CatalogWriter>();
        services.AddSingleton<UpdateService>();
        services.AddContentReference("catalog_contents", "content_sha256");
        services.AddScheduledTask<CatalogCleanupTask>();
        services.AddRestoreCleanup<CatalogRestoreCleanup>();
        services.AddNoticeSource<CatalogNotices>();
        services.AddEventTopic(CatalogTopics.Catalog, Permissions.UpdatesView);
    }
}

/// <summary>
/// Entfernt zurückgezogene Updates, die niemand mehr braucht. Allein der Virenschutz bringt jeden Monat rund 20 000 Teile, die nach wenigen Tagen
/// zurückgezogen sind; ohne Aufräumen wüchse der Katalog ohne Ende.
/// </summary>
internal sealed class CatalogCleanupTask(Db db, ICatalogWriter writer, IEnumerable<ICatalogUsage> usages, Clock clock) : IScheduledTask
{
    /// <summary>So lange bleibt Zurückgezogenes auf jeden Fall.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromDays(30);

    public string Name => "catalog.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct) => await db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("UPDATE catalog_sequence SET next = next WHERE id = 1"); // nichts aufnehmen, während hier geprüft wird
        if (await ServerValues.GetAsync(tx, CatalogTopics.Unpublished) is not null) return; // Entfernen veröffentlicht, und ein halb Aufgenommenes darf dabei nicht gültig werden
        var before = clock.Now - Grace;
        var graph = await GraphStore.LoadAsync(tx, 0);
        var unwanted = graph.Nodes.Where(n => n is { IsLatest: true, IsExpired: true, Kind: UpdateKind.Software or UpdateKind.Driver } && n.ImportedAt < before).Select(n => n.UpdateId).ToHashSet();
        foreach (var usage in usages)
        {
            if (unwanted.Count > 0) unwanted.ExceptWith(await usage.InUseAsync(tx, [.. unwanted]));
        }
        // Was bleibt, hält auch seine Teile und Voraussetzungen.
        foreach (var node in graph.Close(graph.Nodes.Where(n => !unwanted.Contains(n.UpdateId))).Nodes) unwanted.Remove(node.UpdateId);
        if (unwanted.Count > 0) await writer.RemoveAsync(tx, Actor.System(), unwanted);
    }, ct);
}

/// <summary>Hinweis, wenn etwas Unterbrochenes liegen bleibt: Bis dahin ruhen Regeln und neue Wellen, und das soll niemand suchen müssen.</summary>
internal sealed class CatalogNotices(Db db, ICatalog catalog, Clock clock) : INoticeSource
{
    /// <summary>So lange ohne neue Portion gilt ein Abgleich oder ein Einlesen als liegen geblieben.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromHours(1);

    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!(context.Access.Has(Permissions.UpdatesApprove) || context.Access.Has(Permissions.SyncManage) || context.Access.Has(Permissions.TransferImport))) return [];
        var since = await db.ReadAsync(r => r.ScalarAsync<long?>("SELECT updated_at FROM server_values WHERE name = @name", new { name = CatalogTopics.Unpublished }), ct);
        if (since is null || DateTimeOffset.FromUnixTimeMilliseconds(since.Value) > clock.Now - Patience || !(await catalog.GraphAsync(ct)).IsProvisional) return [];
        return [new Notice("catalog.unpublished", NoticeSeverity.Warning, "catalog.notice.unpublished") { Since = DateTimeOffset.FromUnixTimeMilliseconds(since.Value) }];
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung: Nummern, die seither vergeben wurden, kennt die Datenbank nicht mehr, wohl aber die Rechner. Neue beginnen deshalb
/// weit dahinter.
/// </summary>
internal sealed class CatalogRestoreCleanup : IRestoreCleanup
{
    /// <summary>Mehr Revisionen nimmt kein Server zwischen zwei Sicherungen auf; der Vorrat an Nummern reicht für 2000 Rücksicherungen.</summary>
    internal const int Gap = 1_000_000;

    public Task RunAsync(DbTx tx, CancellationToken ct) => tx.ExecuteAsync("UPDATE catalog_sequence SET next = next + @gap WHERE id = 1", new { gap = Gap });
}
