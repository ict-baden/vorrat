// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Api;

/// <summary>Freigaben, Verteilungen, automatische Regeln und Wartungsfenster.</summary>
internal sealed class ApprovalsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var approvals = api.MapGroup("/approvals").WithTags("Approvals");
        approvals.MapPost("", (ApprovalInput input, IAccess access, ApprovalService service, CancellationToken ct) => service.ApproveAsync(access, input, ct)).Require(Permissions.UpdatesApprove).WithSummary("Approve updates for groups, or only detect who needs them");
        approvals.MapPost("/decline", (DecisionInput input, IAccess access, ApprovalService service, CancellationToken ct) => service.DeclineAsync(access, input, ct)).Require(Permissions.UpdatesDecline).WithSummary("Decline updates for all groups");
        approvals.MapPost("/reset", (DecisionInput input, IAccess access, ApprovalService service, CancellationToken ct) => service.ResetAsync(access, input, ct)).Require(Permissions.UpdatesApprove, Permissions.UpdatesDecline).WithSummary("Withdraw decisions, for some groups or for all");
        approvals.MapPost("/copy", (CopyInput input, IAccess access, ApprovalService service, CancellationToken ct) => service.CopyAsync(access, input, ct)).Require(Permissions.UpdatesApprove).WithSummary("Give a group, usually a new one, the approvals another group already has");
        approvals.MapGet("/replaced", async (HttpContext context, IAccess access, ApprovalService service, ISettings settings, CancellationToken ct) =>
            new ItemList<ReplacedUpdate>(await service.ReplacedAsync(access, await ExportStream.LanguageAsync(context, settings), ct))).Require(Permissions.UpdatesView).WithSummary("List approved updates whose successor is approved everywhere too; they can be declined");
        approvals.MapGet("/history/{updateId}", async (Guid updateId, IAccess access, ApprovalService service, CancellationToken ct) =>
            new ItemList<PastDecision>(await service.HistoryAsync(access, updateId, ct))).Require(Permissions.UpdatesView).WithSummary("What was decided about an update so far, newest first, including what was withdrawn");
        approvals.MapGet("/groups/{groupId}", async (string groupId, HttpContext context, IAccess access, ApprovalService service, ISettings settings, CancellationToken ct) =>
            await service.DecisionsAsync(access, groupId, await ExportStream.LanguageAsync(context, settings), ct)).Require(Permissions.UpdatesView).WithSummary("What applies to a group right now, and why");

        MapRollouts(api.MapGroup("/rollouts").WithTags("Approvals").Require(Permissions.UpdatesApprove));
        MapRules(api.MapGroup("/approval-rules").WithTags("Approvals").Require(Permissions.UpdatesApprove));
        MapMaintenance(api.MapGroup("/maintenance").WithTags("Approvals").Require(Permissions.ComputersManage));
    }

    private static void MapRollouts(RouteGroupBuilder rollouts)
    {
        rollouts.MapGet("", (IAccess access, RolloutService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.UpdatesView).WithSummary("List rollouts, newest first");
        rollouts.MapGet("/{id}", async (string id, HttpContext context, IAccess access, RolloutService service, ISettings settings, CancellationToken ct) => await DetailAsync(id, context, access, service, settings, ct))
            .Require(Permissions.UpdatesView).WithSummary("Get a rollout with the progress of every wave");
        rollouts.MapPost("", async (RolloutInput input, HttpContext context, IAccess access, RolloutService service, ISettings settings, CancellationToken ct) =>
        {
            var id = await service.StartAsync(access, input, ct);
            var rollout = await service.GetAsync(access, id, await ExportStream.LanguageAsync(context, settings), ct);
            return Versions.Created(context, $"/rollouts/{id}", rollout, rollout.Version);
        }).WithSummary("Start a rollout with its first wave");
        Change("pause", (service, access, id, version, ct) => service.PauseAsync(access, id, version, ct), "Pause a rollout: computers that have not started yet wait");
        Change("resume", (service, access, id, version, ct) => service.ResumeAsync(access, id, version, ct), "Go on; the waiting time of the present wave starts again");
        Change("next", (service, access, id, version, ct) => service.SkipAsync(access, id, version, ct), "Start the next wave now, or finish after the last one");
        Change("cancel", (service, access, id, version, ct) => service.CancelAsync(access, id, version, ct), "Cancel a rollout and withdraw its approvals");

        void Change(string name, Func<RolloutService, IAccess, string, int, CancellationToken, Task> change, string summary) =>
            rollouts.MapPost("/{id}/" + name, async (string id, HttpContext context, IAccess access, RolloutService service, ISettings settings, CancellationToken ct) =>
            {
                await change(service, access, id, Versions.Required(context), ct);
                return await DetailAsync(id, context, access, service, settings, ct);
            }).WithSummary(summary);
    }

    private static async Task<Microsoft.AspNetCore.Http.HttpResults.Ok<RolloutDetail>> DetailAsync(string id, HttpContext context, IAccess access, RolloutService service, ISettings settings, CancellationToken ct)
    {
        var rollout = await service.GetAsync(access, id, await ExportStream.LanguageAsync(context, settings), ct);
        return Versions.Ok(context, rollout, rollout.Version);
    }

    private static void MapRules(RouteGroupBuilder rules)
    {
        rules.MapGet("", async (IAccess access, ApprovalRuleService service, CancellationToken ct) => new ItemList<ApprovalRuleItem>(await service.ListAsync(access, ct))).Require(Permissions.UpdatesView).WithSummary("List approval rules");
        rules.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ApprovalRuleService service, CancellationToken ct) =>
        {
            var rule = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, rule, rule.Version);
        }).Require(Permissions.UpdatesView).WithSummary("Get an approval rule");
        rules.MapPost("", async (ApprovalRuleInput input, HttpContext context, IAccess access, ApprovalRuleService service, CancellationToken ct) =>
        {
            var rule = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/approval-rules/{rule.Id}", rule, rule.Version);
        }).WithSummary("Create an approval rule; it decides about updates that arrive from now on");
        rules.MapPut("/{id}", async (string id, ApprovalRuleInput input, HttpContext context, IAccess access, ApprovalRuleService service, CancellationToken ct) =>
        {
            var rule = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, rule, rule.Version);
        }).WithSummary("Change an approval rule");
        rules.MapDelete("/{id}", async (string id, IAccess access, ApprovalRuleService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an approval rule; what it approved stays");
        rules.MapPost("/preview", async (ApprovalRuleDefinition input, HttpContext context, IAccess access, ApprovalRuleService service, ISettings settings, CancellationToken ct) =>
            await service.PreviewAsync(access, input, await ExportStream.LanguageAsync(context, settings), ct)).Require(Permissions.UpdatesView).WithSummary("Dry run: which of the present updates a rule matches; changes nothing");
        rules.MapPost("/{id}/run", async (string id, IAccess access, ApprovalRuleService service, CancellationToken ct) => new RuleRun(await service.RunAsync(access, id, ct))).WithSummary("Apply a rule once to all present updates");
    }

    private static void MapMaintenance(RouteGroupBuilder maintenance)
    {
        maintenance.MapGet("", (DateTimeOffset? from, DateTimeOffset? to, IAccess access, MaintenanceService service, CancellationToken ct) => service.OverviewAsync(access, from, to, ct))
            .Require(Permissions.ComputersView).WithSummary("Maintenance windows, blackouts and the times when each group may install");
        maintenance.MapPost("/windows", async (MaintenanceWindowInput input, HttpContext context, IAccess access, MaintenanceService service, CancellationToken ct) =>
        {
            var window = await service.CreateWindowAsync(access, input, ct);
            return Versions.Created(context, $"/maintenance/windows/{window.Id}", window, window.Version);
        }).WithSummary("Create a maintenance window");
        maintenance.MapPut("/windows/{id}", async (string id, MaintenanceWindowInput input, HttpContext context, IAccess access, MaintenanceService service, CancellationToken ct) =>
        {
            var window = await service.UpdateWindowAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, window, window.Version);
        }).WithSummary("Change a maintenance window");
        maintenance.MapDelete("/windows/{id}", async (string id, IAccess access, MaintenanceService service, CancellationToken ct) =>
        {
            await service.DeleteWindowAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a maintenance window; a group without any may install at any time");
        maintenance.MapPost("/blackouts", async (BlackoutInput input, HttpContext context, IAccess access, MaintenanceService service, CancellationToken ct) =>
        {
            var blackout = await service.CreateBlackoutAsync(access, input, ct);
            return Versions.Created(context, $"/maintenance/blackouts/{blackout.Id}", blackout, blackout.Version);
        }).WithSummary("Create a blackout, for one group or for all");
        maintenance.MapPut("/blackouts/{id}", async (string id, BlackoutInput input, HttpContext context, IAccess access, MaintenanceService service, CancellationToken ct) =>
        {
            var blackout = await service.UpdateBlackoutAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, blackout, blackout.Version);
        }).WithSummary("Change a blackout");
        maintenance.MapDelete("/blackouts/{id}", async (string id, IAccess access, MaintenanceService service, CancellationToken ct) =>
        {
            await service.DeleteBlackoutAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a blackout");
    }
}

/// <summary>Zahl der Updates, über die eine Regel entschieden hat.</summary>
internal sealed record RuleRun(int Updates);
