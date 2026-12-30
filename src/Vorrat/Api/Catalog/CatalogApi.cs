// SPDX-License-Identifier: MIT
using Vorrat.Core.Catalog;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Api;

/// <summary>
/// Updates und Kategorien, nur lesend: Der Katalog ändert sich durch den Abgleich und durch Pakete. Texte kommen in der Sprache aus <c>?language=</c>,
/// sonst in der des Browsers.
/// </summary>
internal sealed class CatalogApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var updates = api.MapGroup("/updates").WithTags("Updates").Require(Permissions.UpdatesView);
        updates.MapGet("", async (HttpContext context, IAccess access, UpdateService service, ISettings settings, CancellationToken ct) =>
            await service.ListAsync(access, ListRequest.Read(context, "language").Query, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("List updates that can be approved, newest first");
        updates.MapGet("/{id}", async (string id, int? revision, HttpContext context, IAccess access, UpdateService service, ISettings settings, CancellationToken ct) =>
            await service.GetAsync(access, id, revision, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("Get an update with its files and what it replaces; an older revision with ?revision=");

        var catalog = api.MapGroup("/catalog").WithTags("Updates").Require(Permissions.UpdatesView, Permissions.SyncManage);
        catalog.MapGet("", (IAccess access, UpdateService service, CancellationToken ct) => service.OverviewAsync(access, ct)).WithSummary("Size of the catalogue");
        catalog.MapGet("/categories", async (HttpContext context, IAccess access, UpdateService service, ISettings settings, CancellationToken ct) =>
            await service.CategoriesAsync(access, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("List products and classifications with the number of updates");
    }
}
