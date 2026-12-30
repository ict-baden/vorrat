// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Hosting;
using Vorrat.Protocol;

namespace Vorrat.Api;

/// <summary>Assistent „Rechner anbinden“: Adresse und Zertifikat des Windows-Zugangs, fertige Skripte und Richtlinien. Er verändert nichts.</summary>
internal sealed class ConnectApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var connect = api.MapGroup("/connect").WithTags("Connect computers").Require(Permissions.ComputersManage);
        connect.MapGet("", async (IAccess access, VorratOptions options, Listeners listeners, ClientTls tls, ClientAuthority authority, ISettings settings, CancellationToken ct) =>
        {
            access.Require(Permissions.ComputersManage);
            using var ca = tls.IsOwn ? authority.Authority() : null;
            var certificate = tls.Certificate is { } own ? CertificateView.Of(own) : null;
            var general = await settings.GetAsync<GeneralSettings>(ct);
            var publicHost = Uri.TryCreate(general.PublicUrl, UriKind.Absolute, out var uri) && !uri.IsLoopback ? uri.Host : null;
            var listening = listeners.ClientUrls.Count > 0 ? listeners.Addresses(client: true) : options.EffectiveClientUrls(); // nach dem Ausstellen schon die Adresse, die ab dem nächsten Start gilt
            return new ConnectInfo(Addresses(listening, certificate?.Names ?? [], publicHost), certificate, ca is null ? null : CertificateView.Of(ca),
                RestartRequired: listeners.ClientUrls.Count != options.EffectiveClientUrls().Count, (await settings.GetAsync<ComputerSettings>(ct)).Assignment);
        }).WithSummary("Addresses for Windows computers, certificate and how groups are assigned");
        connect.MapPost("/files", async (ConnectInput input, IAccess access, IComputers computers, MaintenanceService maintenance, ClientTls tls, ClientAuthority authority, CancellationToken ct) =>
        {
            access.Require(Permissions.ComputersManage);
            var checks = new Validation();
            if (ServerAddress(input.Server) is not { } server) checks.Add("server", string.IsNullOrWhiteSpace(input.Server) ? "common.required" : "common.urlInvalid");
            else
            {
                var group = input.GroupId is { } id ? (await computers.GroupsAsync(ct)).FirstOrDefault(g => g.Id == id) : null;
                if (input.GroupId is not null && group is null) checks.Add("groupId", "common.unknownReference");
                if (input.Hour is < 0 or > 23) checks.Add("hour", "common.outOfRange", ("min", 0), ("max", 23));
                checks.ThrowIfInvalid();
                using var ca = tls.IsOwn && server.Scheme == Uri.UriSchemeHttps ? authority.Authority() : null;
                ReadOnlyMemory<byte>? certificate = ca is null ? default(ReadOnlyMemory<byte>?) : ca.RawData; // null würde sonst zu einem leeren Zertifikat
                var windows = group is null ? [] : await maintenance.WindowsAsync(access, group.Id, ct);
                var plan = InstallPlan.For(windows);
                // Ohne eigene Angabe die Zeit, die zu den Fenstern passt; mit eigener die eigene, aber nicht ohne zu sagen, was daran nicht passt.
                if (plan is not null && input is not { Day: null, Hour: null }) plan = InstallPlan.Check(windows, input.Day, input.Hour ?? plan.Hour, plan.SearchHours);
                var automatic = input.Mode == InstallMode.Automatic;
                var schedule = new UpdateSchedule(input.Mode, automatic ? plan is null ? input.Day : plan.Day : null, plan?.Hour ?? input.Hour ?? 3)
                {
                    SearchHours = plan?.SearchHours ?? InstallPlan.UsualSearchHours, WithinWindow = automatic && plan is { IsInside: true },
                };
                var client = new ClientSettings(server, schedule) { TargetGroup = group?.Name, CaCertificate = certificate };
                var used = ClientScripts.Values(client).Select(v => v.Policy).ToHashSet();
                return new ConnectFiles(ClientScripts.ConnectScript(client), ClientScripts.ConnectRegistryFile(client), ClientScripts.DisconnectScript(certificate), ClientScripts.DisconnectRegistryFile(),
                    certificate is { } data ? new ConnectCertificate("vorrat-ca.crt", data) : null, [.. ClientScripts.Policies.Where(p => used.Contains(p.Id))],
                    new ConnectSchedule(schedule.Mode, schedule.Day, automatic ? schedule.Hour : null, schedule.SearchHours, schedule.WithinWindow), automatic && plan is not null ? plan.Warnings : []);
            }
            throw checks.ToException();
        }).WithSummary("Scripts, registry files and group policies that connect a computer, and those that undo it");
    }

    /// <summary>Liest eine Adresse, wie Windows sie braucht: http oder https, Name und Port, sonst nichts.</summary>
    private static Uri? ServerAddress(string? text) =>
        text is { Length: <= 500 } && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0
        && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 ? uri : null;

    /// <summary>
    /// Adressen zum Eintragen auf den Rechnern. Hört der Server auf allen Netzwerkkarten, steht statt des Sterns ein Name: erst die aus dem Zertifikat, denn nur ihnen glaubt
    /// Windows, sonst die öffentliche Adresse der Verwaltung und der Name dieses Servers.
    /// </summary>
    internal static IReadOnlyList<ConnectAddress> Addresses(IReadOnlyList<string> listening, IReadOnlyList<string> certificateNames, string? publicHost)
    {
        var result = new List<ConnectAddress>();
        foreach (var url in listening.OrderByDescending(Listeners.IsHttps))
        {
            var address = BindingAddress.Parse(url);
            if (address.IsUnixPipe) continue;
            var https = Listeners.IsHttps(url);
            var everywhere = address.Host is "*" or "+" or "0.0.0.0" or "[::]";
            IEnumerable<string> names = !everywhere ? [address.Host.Trim('[', ']')] : https && certificateNames.Count > 0 ? certificateNames.Where(n => !n.StartsWith('*')) : [publicHost ?? Environment.MachineName.ToLowerInvariant()];
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase).Take(10))
            {
                var host = name.Contains(':', StringComparison.Ordinal) ? $"[{name}]" : name;
                result.Add(new ConnectAddress($"{(https ? "https" : "http")}://{host}:{address.Port}", https, VorratOptions.IsLoopback($"http://{host}")));
            }
        }
        return [.. result.DistinctBy(a => a.Url).OrderBy(a => a.Local)];
    }
}

/// <summary>Adresse für die Rechner.</summary>
/// <param name="Url">Adresse mit Schema und Port.</param>
/// <param name="Encrypted">Über HTTPS.</param>
/// <param name="Local">Nur auf dem Server selbst erreichbar.</param>
internal sealed record ConnectAddress(string Url, bool Encrypted, bool Local);

/// <summary>Was der Assistent zum Anfang braucht.</summary>
/// <param name="Addresses">Vorschläge; leer, solange der Windows-Zugang nicht eingerichtet ist.</param>
/// <param name="Certificate">Zertifikat des Windows-Zugangs.</param>
/// <param name="Authority">Zertifizierungsstelle dieses Servers; <c>null</c>, wenn das Zertifikat von einer fremden kommt.</param>
/// <param name="RestartRequired">Der Zugang öffnet erst mit dem nächsten Start des Servers.</param>
/// <param name="Assignment">Wer die Gruppe eines Rechners bestimmt; nur bei <see cref="GroupAssignment.Policy"/> wirkt die Gruppe aus den Skripten.</param>
internal sealed record ConnectInfo(IReadOnlyList<ConnectAddress> Addresses, CertificateView? Certificate, CertificateView? Authority, bool RestartRequired, GroupAssignment Assignment);

/// <summary>Angaben für die Skripte.</summary>
internal sealed record ConnectInput
{
    /// <summary>Adresse des Windows-Zugangs.</summary>
    public string? Server { get; init; }

    /// <summary>Gruppe, die der Rechner nennt; ohne Angabe keine.</summary>
    public string? GroupId { get; init; }

    /// <summary>Benachrichtigen oder automatisch installieren.</summary>
    public InstallMode Mode { get; init; } = InstallMode.Automatic;

    /// <summary>Wochentag; ohne Angabe täglich, oder nach den Wartungsfenstern der Gruppe, wenn auch die Stunde fehlt.</summary>
    public DayOfWeek? Day { get; init; }

    /// <summary>Stunde, Ortszeit des Rechners; ohne Angabe passend zu den Wartungsfenstern der Gruppe, ohne Fenster 3 Uhr.</summary>
    public int? Hour { get; init; }
}

/// <summary>Öffentliches Zertifikat der Zertifizierungsstelle.</summary>
/// <param name="FileName">Vorgeschlagener Name.</param>
/// <param name="Content">Inhalt (DER).</param>
internal sealed record ConnectCertificate(string FileName, ReadOnlyMemory<byte> Content);

/// <summary>Zeitplan in den Dateien.</summary>
/// <param name="Mode">Benachrichtigen oder automatisch.</param>
/// <param name="Day">Tag der Installation; <c>null</c>: jeden Tag.</param>
/// <param name="Hour">Stunde der Installation; <c>null</c>, wenn jemand am Rechner sie startet.</param>
/// <param name="SearchHours">Der Rechner sucht spätestens nach so vielen Stunden wieder.</param>
/// <param name="WithinWindow">Die Stunde liegt in einem Wartungsfenster der Gruppe: Windows startet gleich nach der Installation neu, auch wenn jemand angemeldet ist, und holt Verpasstes nicht beim Einschalten nach.</param>
internal sealed record ConnectSchedule(InstallMode Mode, DayOfWeek? Day, int? Hour, int SearchHours, bool WithinWindow);

/// <summary>Alles, was einen Rechner anbindet und wieder löst.</summary>
/// <param name="Script">PowerShell zum Anbinden, samt Zertifizierungsstelle.</param>
/// <param name="Registry">Registrierungsdatei zum Anbinden, ohne Zertifizierungsstelle.</param>
/// <param name="UndoScript">PowerShell zum Lösen.</param>
/// <param name="UndoRegistry">Registrierungsdatei zum Lösen.</param>
/// <param name="Authority">Zertifizierungsstelle zum Verteilen; <c>null</c>, wenn keine nötig ist.</param>
/// <param name="Policies">Gruppenrichtlinien mit derselben Wirkung.</param>
/// <param name="Schedule">Zeitplan, der darin steht.</param>
/// <param name="Warnings">Was daran nicht zu den Wartungsfenstern der Gruppe passt.</param>
internal sealed record ConnectFiles(ClientFile Script, ClientFile Registry, ClientFile UndoScript, ClientFile UndoRegistry, ConnectCertificate? Authority, IReadOnlyList<GroupPolicy> Policies,
    ConnectSchedule Schedule, IReadOnlyList<LocalizedText> Warnings);
