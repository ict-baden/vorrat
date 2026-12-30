// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Vorrat.Core;
using Vorrat.Core.Operations;
using Vorrat.Core.Reports;
using Vorrat.Core.Security;
using Vorrat.Protocol;

namespace Vorrat.Api;

/// <summary>Stand der Rechner, Verlauf und Nachweis.</summary>
internal sealed class ReportsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var reports = api.MapGroup("/reports").WithTags("Reports").Require(Permissions.ReportsView);
        reports.MapGet("/status", (IAccess access, ReportService service, CancellationToken ct) => service.StatusAsync(access, ct)).Require(Permissions.ReportsView, Permissions.ComputersView)
            .WithSummary("How many computers are up to date, in total and per group, and what needs attention");
        reports.MapGet("/trend", async (int? days, IAccess access, ReportService service, CancellationToken ct) =>
            new ItemList<ReportDay>(await service.TrendAsync(access, days is null ? 90 : days is >= 1 and <= 366 ? days.Value : throw ListRequest.BadParameter("days"), ct))).Require(Permissions.ReportsView, Permissions.ComputersView)
            .WithSummary("Computers by standing for every day, 90 days by default");
        reports.MapGet("/updates", async (string? group, HttpContext context, IAccess access, ReportService service, ISettings settings, CancellationToken ct) =>
            new ItemList<UpdateStatus>(await service.UpdatesAsync(access, group, await ExportStream.LanguageAsync(context, settings), ct))).WithSummary("Standing of every approved update on the computers it is approved for");
        reports.MapGet("/computers", async (string? group, string? standing, IAccess access, ReportService service, CancellationToken ct) =>
            new ItemList<ComputerStatus>(await service.ComputersAsync(access, group, StandingOf(standing), ct))).WithSummary("Standing of every computer");
        reports.MapPut("/reasons", async (ReasonInput input, IAccess access, ReportService service, CancellationToken ct) => new ReasonAnswer(await service.SetReasonAsync(access, input, ct)))
            .Require(Permissions.ComputersManage).WithSummary("Enter why something is open on a computer; an empty text removes the reason");
        reports.MapGet("/evidence", async (string group, DateOnly from, DateOnly to, HttpContext context, IAccess access, EvidenceService service, ISettings settings, CancellationToken ct) =>
            await service.GetAsync(access, group, from, to, await ExportStream.LanguageAsync(context, settings), ct)).WithSummary("Evidence for a group and a period: decisions, results and open items");

        reports.MapGet("/updates/export", ExportUpdatesAsync).WithSummary("Standing of the updates as CSV, XLSX or JSON lines");
        reports.MapGet("/computers/export", ExportComputersAsync).WithSummary("Standing of the computers as CSV, XLSX or JSON lines");
        reports.MapGet("/evidence/export", ExportEvidenceAsync).WithSummary("Evidence as CSV, XLSX or JSON lines: one row per computer and update");
    }

    private static Standing? StandingOf(string? text) => string.IsNullOrEmpty(text) ? null : EnumText.TryParse<Standing>(text, out var standing) ? standing : throw ListRequest.BadParameter("standing");

    private static async Task<EmptyHttpResult> ExportUpdatesAsync(string? group, HttpContext context, IAccess access, ReportService service, ISettings settings, CancellationToken ct)
    {
        var items = await service.UpdatesAsync(access, group, await ExportStream.LanguageAsync(context, settings), ct);
        await ExportFile.WriteAsync<UpdateStatus>(context, "updates", texts =>
        [
            new("reports.column.update", u => u.Title), new("reports.column.kb", u => u.Kb is null ? null : "KB" + u.Kb), new("reports.column.severity", u => texts.Of("reports.severity.", u.Severity)), new("reports.column.approvedAt", u => u.ApprovedAt),
            new("reports.column.groups", u => u.Groups), new("reports.column.installed", u => u.Installed), new("reports.column.open", u => u.Open), new("reports.column.failed", u => u.Failed), new("reports.column.unknown", u => u.Unknown),
            new("reports.column.notApplicable", u => u.NotApplicable), new("reports.column.percent", u => u.Percent),
        ], (_, _, write) => EachAsync(items, write), "group");
        return TypedResults.Empty;
    }

    private static async Task<EmptyHttpResult> ExportComputersAsync(string? group, string? standing, HttpContext context, IAccess access, ReportService service, CancellationToken ct)
    {
        var items = await service.ComputersAsync(access, group, StandingOf(standing), ct);
        await ExportFile.WriteAsync<ComputerStatus>(context, "computers", texts =>
        [
            new("reports.column.computer", c => c.Name), new("reports.column.group", c => GroupName(texts, c.Group)), new("reports.column.standing", c => texts.Of("reports.standing.", EnumText.Of(c.Standing))),
            new("reports.column.installed", c => c.Installed), new("reports.column.open", c => c.Open), new("reports.column.failed", c => c.Failed), new("reports.column.lastSeenAt", c => c.LastSeenAt), new("reports.column.lastReportAt", c => c.LastReportAt),
            new("reports.column.reason", c => c.Reason?.Text),
        ], (_, _, write) => EachAsync(items, write), "group", "standing");
        return TypedResults.Empty;
    }

    private static async Task<EmptyHttpResult> ExportEvidenceAsync(string group, DateOnly from, DateOnly to, HttpContext context, IAccess access, EvidenceService service, ISettings settings, CancellationToken ct)
    {
        var language = await ExportStream.LanguageAsync(context, settings);
        await ExportFile.WriteAsync<EvidenceLine>(context, "evidence", texts =>
        [
            new("reports.column.group", l => GroupName(texts, l.Group)), new("reports.column.computer", l => l.Row.Computer.Name), new("reports.column.windowsVersion", l => l.Row.Computer.WindowsVersion),
            new("reports.column.standing", l => texts.Of("reports.standing.", EnumText.Of(l.Row.Computer.Standing))), new("reports.column.update", l => l.Row.Update?.Status.Title), new("reports.column.kb", l => l.Row.Update?.Status.Kb is { } kb ? "KB" + kb : null),
            new("reports.column.severity", l => texts.Of("reports.severity.", l.Row.Update?.Status.Severity)), new("reports.column.approvedAt", l => l.Row.Update?.Status.ApprovedAt), new("reports.column.approvedBy", l => l.Row.Update?.ApprovedBy?.Name),
            new("reports.column.deadline", l => l.Row.Update?.Deadline), new("reports.column.comment", l => l.Row.Update?.Comment), new("reports.column.state", l => texts.Of("reports.state.", EnumText.Of(l.Row.State))), new("reports.column.since", l => l.Row.Since),
            new("reports.column.error", l => l.Row.Error is { } e ? $"{e.Text} ({e.Code})" : null), new("reports.column.reason", l => l.Row.Reason?.Text),
        ], (_, format, write) => service.ExportAsync(access, group, from, to, language, format, (g, row) => write(new EvidenceLine(g, row)), ct), "group", "from", "to");
        return TypedResults.Empty;
    }

    private static string? GroupName(ExportTexts texts, Core.Computers.ComputerGroupRef group) => group.NameKey is { } key ? texts.Of("", key) : group.Name;

    private static async Task EachAsync<T>(IEnumerable<T> items, Func<T, Task> write)
    {
        foreach (var item in items) await write(item);
    }

    private sealed record EvidenceLine(Core.Computers.ComputerGroupRef Group, EvidenceRow Row);
}

/// <summary>Eingetragener Grund; leer, wenn er entfernt ist.</summary>
internal sealed record ReasonAnswer(OpenReason? Reason);
