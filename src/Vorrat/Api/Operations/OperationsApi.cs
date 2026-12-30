// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Vorrat.Core;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Hosting;

namespace Vorrat.Api;

/// <summary>Serverangaben, Einstellungen, Ereignisse, Hinweise, Mitteilungen, Aufgaben.</summary>
internal sealed class OperationsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/info", InfoAsync).WithTags("Server").Anonymous().Except(EndpointExceptionKind.DuringSetup).Except(EndpointExceptionKind.PasswordPending).WithSummary("Server information for the sign-in page");
        api.MapGet("/system", (IAccess access, SystemInfoService system, CancellationToken ct) => system.GetAsync(access, ct)).WithTags("Server").Require(Permissions.OperationsSystem).WithSummary("Versions, nodes and storage");
        api.MapGet("/third-party-notices", () => TypedResults.Text(WebFiles.ThirdPartyNotices())).WithTags("Server").SignedIn().WithSummary("Licences of third-party components");
        api.MapGet("/events", (HttpContext context, RequestIdentity identity, EventStream stream, string? topics) => stream.RunAsync(context, identity, topics))
            .WithTags("Events").SignedIn().Produces<string>(200, EventStream.ContentType).WithSummary("Server-sent events");

        MapSettings(api.MapGroup("/settings").WithTags("Settings").SignedIn());
        MapNotices(api);

        var log = api.MapGroup("/operations/events").WithTags("Events").Require(Permissions.OperationsAlertsView);
        log.MapGet("", (IAccess access, EventHistory service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List operational events and errors, newest first");
        log.MapGet("/export", (HttpContext context, IAccess access, EventHistory service, CancellationToken ct) =>
            ExportFile.WriteAsync(context, "events", EventColumns, (query, format, write) => service.ExportAsync(access, query, format, write, ct))).WithSummary("Export operational events as CSV, XLSX or JSON lines");
        log.MapGet("/{id}", (string id, IAccess access, EventHistory service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get an operational event");
        log.MapPost("/{id}/resolve", (string id, EventResolution input, IAccess access, EventHistory service, CancellationToken ct) => service.ResolveAsync(access, id, input.Comment, ct))
            .Require(Permissions.OperationsAlerts).WithSummary("Mark an open event as resolved");

        var client = api.MapGroup("/operations/client-access").WithTags("Client access").Require(Permissions.OperationsSystem);
        client.MapGet("", ClientAccess).WithSummary("Addresses and certificate of the listener for Windows computers");
        client.MapPost("/certificate", async (ClientCertificateInput input, IAccess access, ClientAuthorityService service, VorratOptions options, Listeners listeners, ClientTls tls, ClientAuthority authority, CancellationToken ct) =>
        {
            await service.CreateAsync(access, input, ct);
            return ClientAccess(options, listeners, tls, authority);
        }).Require(Permissions.OperationsSettings).WithSummary("Issue a server certificate for these names with the server's own certificate authority");
        client.MapGet("/authority", (IAccess access, ClientAuthorityService service) => TypedResults.File(service.Download(access), "application/pkix-cert", "vorrat-ca.crt")).WithSummary("Download the certificate of the certificate authority for the computers");

        var backups = api.MapGroup("/operations/backups").WithTags("Backups").Require(Permissions.OperationsBackup);
        backups.MapGet("", (IAccess access, BackupSchedule service, CancellationToken ct) => service.GetAsync(access, ct)).WithSummary("Schedule, state and files of the backups on the server");
        backups.MapPost("", async (IAccess access, BackupSchedule service, CancellationToken ct) =>
        {
            await service.RequestAsync(access, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Make a backup now, in the background");

        var tasks = api.MapGroup("/tasks").WithTags("Tasks").Require(Permissions.OperationsTasks);
        tasks.MapGet("", async (IAccess access, TaskRunner runner, CancellationToken ct) => new ItemList<TaskState>(await runner.ListAsync(access, ct))).WithSummary("List scheduled tasks");
        tasks.MapPost("/{name}/run", async (string name, IAccess access, TaskRunner runner, CancellationToken ct) =>
        {
            await runner.RequestAsync(access, name, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Run a task now");
    }

    private static ClientAccessView ClientAccess(VorratOptions options, Listeners listeners, ClientTls tls, ClientAuthority authority)
    {
        using var ca = tls.IsOwn ? authority.Authority() : null;
        var own = tls.IsOwn && options.ClientHttps.Names.Count == 0;
        return new ClientAccessView(listeners.Addresses(client: true), own, tls.Certificate is { } certificate ? CertificateView.Of(certificate) : null, ca is null ? null : CertificateView.Of(ca),
            RestartRequired: listeners.ClientUrls.Count != options.EffectiveClientUrls().Count, HostNames(Environment.MachineName, System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName));
    }

    /// <summary>Namen dieses Rechners, der vollständige zuerst. Gefragt wird nur das Betriebssystem, nicht das Netz.</summary>
    internal static IReadOnlyList<string> HostNames(string machine, string domain)
    {
        var host = machine.Split('.')[0].ToLowerInvariant();
        var full = machine.Contains('.', StringComparison.Ordinal) ? machine.ToLowerInvariant() : domain.Trim('.') is { Length: > 0 } suffix and not "(none)" ? $"{host}.{suffix.ToLowerInvariant()}" : host;
        return [.. new[] { full, host }.Distinct().Where(n => n.Length > 0 && n != "localhost" && Uri.CheckHostName(n) == UriHostNameType.Dns)];
    }

    private static IReadOnlyList<ExportColumn<EventItem>> EventColumns(ExportTexts texts) =>
    [
        new("events.column.at", e => e.At), new("events.column.severity", e => texts.Of("events.severity.", EnumText.Of(e.Severity))), new("events.column.status", e => texts.Of("events.status.", EnumText.Of(e.Status))),
        new("events.column.source", e => texts.Of("audit.area.", e.Source)), new("events.column.message", e => texts.Get(e.Message.Key, e.Message.Args)), new("events.column.subject", e => e.Subject?.Name),
        new("events.column.code", e => e.Error?.Code), new("events.column.detail", e => e.Detail), new("events.column.id", e => e.Id),
    ];

    /// <summary>Jeder Bereich hat sein eigenes Recht; das prüft der Dienst.</summary>
    private static void MapSettings(RouteGroupBuilder settings)
    {
        settings.MapGet("", async (IAccess access, SettingsService service, CancellationToken ct) => new ItemList<SettingsSummary>(await service.ListAsync(access, ct))).WithSummary("Settings sections the caller may change");
        settings.MapGet("/{key}", async (string key, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            var state = await service.ReadAsync(access, key, ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Get a settings section");
        settings.MapPut("/{key}", async (string key, SettingsInput input, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            if (input.Value is null) throw new Validation().Add("value", "common.required").ToException();
            var state = await service.WriteAsync(access, key, input.Value, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Change a settings section");
        settings.MapDelete("/{key}", async (string key, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            var state = await service.ResetAsync(access, key, Versions.Required(context), ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Reset a settings section to its defaults");
    }

    private static void MapNotices(IEndpointRouteBuilder api)
    {
        var notices = api.MapGroup("/notices").WithTags("Notices").SignedIn();
        notices.MapGet("", async (HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
            new ItemList<Notice>(await service.GetAsync(RequestConnection.Notices(context, access), ct))).WithSummary("Current notices for the caller");
        notices.MapPost("/{id}/dismiss", async (string id, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            await service.DismissAsync(RequestConnection.Notices(context, access), id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Hide a notice for the caller");

        var announcements = api.MapGroup("/announcements").WithTags("Notices").Require(Permissions.OperationsNotices);
        announcements.MapGet("", async (IAccess access, NoticeService service, CancellationToken ct) => new ItemList<Announcement>(await service.ListAsync(access, ct))).WithSummary("List announcements");
        announcements.MapPost("", async (AnnouncementInput input, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            var announcement = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/announcements/{announcement.Id}", announcement, announcement.Version);
        }).WithSummary("Create an announcement");
        announcements.MapPatch("/{id}", async (string id, AnnouncementInput input, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            var announcement = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, announcement, announcement.Version);
        }).WithSummary("Change an announcement");
        announcements.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an announcement");
    }

    private static async Task<ServerInfo> InfoAsync(
        HttpContext context, RequestIdentity identity, VorratOptions options, SetupService setup, SignInService signIn, ISettings settings, ILogger<OperationsApi> log, CancellationToken ct)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        IReadOnlyList<ILoginProvider> providers = [];
        try
        {
            providers = await signIn.ProvidersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Anmeldeanbieter sind nicht lesbar; eigene Konten gehen weiter."); // die Anmeldeseite muss trotzdem erscheinen
        }
        return new ServerInfo
        {
            Version = identity.IsSignedIn ? ProductInfo.Version : null,
            SetupRequired = await setup.IsRequiredAsync(ct),
            Demo = options.Demo,
            InstanceName = general.InstanceName,
            Environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor),
            DefaultLanguage = general.DefaultLanguage,
            InsecureTransport = RequestConnection.IsInsecure(context),
            Login = new ServerLogin(true, [.. providers.Select(p => new ServerLoginProvider(p.Id, p.Name, p.Kind, p.Kind == LoginProviderKind.Redirect ? $"/api/v1/session/external/{Uri.EscapeDataString(p.Id)}" : null))]),
        };
    }
}

/// <summary>Bemerkung zum erledigten Ereignis.</summary>
internal sealed record EventResolution(string? Comment);

/// <summary>Zustand des Windows-Zugangs.</summary>
/// <param name="Addresses">Adressen, auf denen er hört; leer, wenn es ihn nicht gibt.</param>
/// <param name="Editable">Das Zertifikat lässt sich hier ausstellen; sonst steht es in der Konfiguration.</param>
/// <param name="Certificate">Zertifikat des Servers.</param>
/// <param name="Authority">Zertifizierungsstelle dieses Servers.</param>
/// <param name="RestartRequired">Der Zugang öffnet erst mit dem nächsten Start des Servers.</param>
/// <param name="SuggestedNames">Namen dieses Rechners als Vorschlag für das Zertifikat.</param>
internal sealed record ClientAccessView(IReadOnlyList<string> Addresses, bool Editable, CertificateView? Certificate, CertificateView? Authority, bool RestartRequired, IReadOnlyList<string> SuggestedNames);

/// <summary>Neue Werte eines Bereichs.</summary>
internal sealed record SettingsInput(int? Version, JsonObject? Value);

/// <summary>Angaben ohne Anmeldung.</summary>
internal sealed record ServerInfo
{
    public string Product { get; init; } = ProductInfo.Name;

    public int ApiVersion { get; init; } = ProductInfo.ApiVersion;

    public string? Version { get; init; }

    public required bool SetupRequired { get; init; }

    public required bool Demo { get; init; }

    public required string InstanceName { get; init; }

    public required ServerEnvironment Environment { get; init; }

    public IReadOnlyList<string> Languages { get; init; } = ProductInfo.Languages;

    public required string DefaultLanguage { get; init; }

    public required bool InsecureTransport { get; init; }

    public required ServerLogin Login { get; init; }
}

/// <summary>Wege der Anmeldung.</summary>
internal sealed record ServerLogin(bool Local, IReadOnlyList<ServerLoginProvider> Providers);

/// <summary>Anmeldeanbieter.</summary>
internal sealed record ServerLoginProvider(string Id, string Name, LoginProviderKind Kind, string? StartUrl);
