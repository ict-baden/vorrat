// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;

namespace Vorrat.Api;

/// <summary>Abgleich mit Microsoft: Stand, Läufe, Auswahl. Verbindung und Zeitplan stehen in den Einstellungen <c>sync.connection</c> und <c>sync.schedule</c>.</summary>
internal sealed class SyncApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var sync = api.MapGroup("/sync").WithTags("Sync").Require(Permissions.SyncManage);
        sync.MapGet("", (ISync service, CancellationToken ct) => service.StatusAsync(ct)).WithSummary("Current, last and next sync with Microsoft");
        sync.MapGet("/runs", (IAccess access, SyncService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List sync runs, newest first");
        sync.MapPost("/runs", async (SyncStart input, IAccess access, SyncService service, CancellationToken ct) =>
        {
            if (input.Scope is null) throw new Validation().Add("scope", "common.required").ToException();
            var run = await service.StartAsync(access, SyncTrigger.Manual, input.Scope.Value, ct);
            return TypedResults.Accepted($"/api/v1/sync/runs/{run.Id}", run);
        }).WithSummary("Start a sync in the background: only the categories, or everything selected");
        sync.MapGet("/runs/{id}", (string id, IAccess access, SyncService service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get a sync run");
        sync.MapPost("/runs/{id}/cancel", (string id, IAccess access, SyncService service, CancellationToken ct) => service.CancelAsync(access, id, ct)).WithSummary("Cancel a sync run; a finished one stays as it is");

        sync.MapGet("/selection", async (HttpContext context, IAccess access, SyncSelectionService service, ISettings settings, CancellationToken ct) => await SelectionAsync(context, access, service, settings, ct))
            .WithSummary("Products and classifications with the selection and a suggestion for the first setup");
        sync.MapPut("/selection", async (SyncSelectionInput input, HttpContext context, IAccess access, SyncSelectionService service, ISettings settings, CancellationToken ct) =>
        {
            await service.SaveAsync(access, input, Versions.Required(context, input.Version), ct);
            return await SelectionAsync(context, access, service, settings, ct);
        }).WithSummary("Replace the selection of products and classifications");
    }

    private static async Task<Microsoft.AspNetCore.Http.HttpResults.Ok<SyncSelection>> SelectionAsync(HttpContext context, IAccess access, SyncSelectionService service, ISettings settings, CancellationToken ct)
    {
        var selection = await service.GetAsync(access, await ExportStream.LanguageAsync(context, settings), ct);
        return Versions.Ok(context, selection, selection.Version);
    }
}

/// <summary>Verlangter Lauf.</summary>
internal sealed record SyncStart(SyncScope? Scope);
