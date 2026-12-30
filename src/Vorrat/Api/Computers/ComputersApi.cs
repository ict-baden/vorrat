// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Computers;
using Vorrat.Core.Operations;
using Vorrat.Core.Reports;
using Vorrat.Core.Security;

namespace Vorrat.Api;

/// <summary>Rechner und ihre Gruppen. Neue Rechner entstehen nur, indem sie sich am Windows-Zugang melden.</summary>
internal sealed class ComputersApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var computers = api.MapGroup("/computers").WithTags("Computers").Require(Permissions.ComputersView);
        computers.MapGet("", (HttpContext context, IAccess access, ComputerService service, CancellationToken ct) =>
            service.ListAsync(access, ListRequest.Read(context, "standing").Query, [.. context.Request.Query["standing"].Where(s => !string.IsNullOrEmpty(s)).Select(s => EnumText.TryParse<Standing>(s, out var standing) ? standing : throw ListRequest.BadParameter("standing"))], ct))
            .WithSummary("List computers; ?standing= keeps those that are current, behind, failed or silent");
        computers.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ComputerService service, ISettings settings, CancellationToken ct) =>
        {
            var computer = await service.GetAsync(access, id, await ExportStream.LanguageAsync(context, settings), ct);
            return Versions.Ok(context, computer, computer.Version);
        }).WithSummary("Get a computer");
        computers.MapGet("/{id}/updates", async (string id, HttpContext context, IAccess access, ComputerService service, ISettings settings, CancellationToken ct) =>
            await service.UpdatesAsync(access, id, ListRequest.Read(context, "language").Query, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("List the updates a computer needs, has installed or failed to install");
        computers.MapGet("/{id}/events", async (string id, HttpContext context, IAccess access, ComputerService service, ISettings settings, CancellationToken ct) =>
            await service.EventsAsync(access, id, ListRequest.Read(context, "language").Query, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("List what happened on a computer, newest first");

        var changes = api.MapGroup("/computers").WithTags("Computers").Require(Permissions.ComputersManage);
        changes.MapPut("/{id}", async (string id, ComputerInput input, HttpContext context, IAccess access, ComputerService service, ISettings settings, CancellationToken ct) =>
        {
            var computer = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), await ExportStream.LanguageAsync(context, settings), ct);
            return Versions.Ok(context, computer, computer.Version);
        }).WithSummary("Change the note or the group of a computer");
        changes.MapDelete("/{id}", async (string id, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a computer; it comes back when it reports again");
        changes.MapPost("/assign", async (ComputerAssignment input, IAccess access, ComputerService service, CancellationToken ct) =>
            new AssignedComputers(await service.AssignAsync(access, new IdList { Ids = input.Ids }.Checked(), input.GroupId, ct))).WithSummary("Move several computers to a group, all or none");
        changes.MapPost("/bulk", (BulkRequest input, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return action == "delete" ? BulkResult.RunAsync(ids, id => service.DeleteAsync(access, id, ct)) : throw ListRequest.BadParameter("action");
        }).WithSummary("Delete several computers");

        var groups = api.MapGroup("/computer-groups").WithTags("Computers").Require(Permissions.ComputersManage);
        groups.MapGet("", async (IAccess access, ComputerGroupService service, CancellationToken ct) => new ItemList<ComputerGroupItem>(await service.ListAsync(access, ct))).Require(Permissions.ComputersView).WithSummary("List groups in their order");
        groups.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ComputerGroupService service, CancellationToken ct) =>
        {
            var group = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, group, group.Version);
        }).Require(Permissions.ComputersView).WithSummary("Get a group");
        groups.MapPost("", async (ComputerGroupInput input, HttpContext context, IAccess access, ComputerGroupService service, CancellationToken ct) =>
        {
            var group = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/computer-groups/{group.Id}", group, group.Version);
        }).WithSummary("Create a group");
        groups.MapPut("/{id}", async (string id, ComputerGroupInput input, HttpContext context, IAccess access, ComputerGroupService service, CancellationToken ct) =>
        {
            var group = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, group, group.Version);
        }).WithSummary("Change a group");
        groups.MapDelete("/{id}", async (string id, string? moveTo, HttpContext context, IAccess access, ComputerGroupService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, moveTo, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a group with its approvals; its computers move to ?moveTo= or to the group for new computers");
    }
}

/// <summary>Rechner einer Gruppe zuordnen.</summary>
internal sealed record ComputerAssignment
{
    /// <summary>Rechner.</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    /// <summary>Gruppe.</summary>
    public string? GroupId { get; init; }
}

/// <summary>Zahl der verschobenen Rechner; schon richtig zugeordnete zählen nicht.</summary>
internal sealed record AssignedComputers(int Moved);
