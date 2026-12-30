// SPDX-License-Identifier: MIT
using Vorrat.Core.Content;
using Vorrat.Core.Security;

namespace Vorrat.Api;

/// <summary>Update-Dateien aus Sicht der Verwaltung: Platz, Warteschlange, Aufräumen. Die Dateien selbst gibt es hier nicht, nur auf dem Windows-Zugang.</summary>
internal sealed class ContentApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var content = api.MapGroup("/content").WithTags("Update files").Require(Permissions.UpdatesView, Permissions.SyncManage);
        content.MapGet("", (IAccess access, ContentService service, CancellationToken ct) => service.OverviewAsync(access, ct)).WithSummary("Space, activity and number of the update files");
        content.MapGet("/files", (IAccess access, ContentService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List update files with state and progress");

        var manage = api.MapGroup("/content").WithTags("Update files").Require(Permissions.SyncManage);
        manage.MapPost("/files/retry", async (IAccess access, ContentService service, CancellationToken ct) =>
        {
            await service.RetryAsync(access, null, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Try all failed downloads again now");
        manage.MapPost("/files/{sha256}/retry", async (string sha256, IAccess access, ContentService service, CancellationToken ct) =>
        {
            await service.RetryAsync(access, sha256, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Try a failed download again now");
        manage.MapGet("/cleanup", (bool? all, IAccess access, ContentService service, CancellationToken ct) => service.PreviewAsync(access, all == true, ct)).WithSummary("What a cleanup would delete; ?all=true ignores how long unused files are kept");
        manage.MapPost("/cleanup", (CleanupInput input, IAccess access, ContentService service, CancellationToken ct) => service.CleanupAsync(access, input.All, ct)).WithSummary("Delete update files no approval needs any more");
        manage.MapPost("/check", async (IAccess access, ContentService service, CancellationToken ct) =>
        {
            await service.CheckAsync(access, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Compare all update files with their checksums, in the background");
    }
}

/// <summary>Umfang des Aufräumens.</summary>
/// <param name="All">Auch Dateien löschen, deren Schonfrist noch läuft.</param>
internal sealed record CleanupInput(bool All = false);
