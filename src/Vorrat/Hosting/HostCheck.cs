// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.NetworkInformation;
using Vorrat.Core;
using Vorrat.Core.Operations;

namespace Vorrat.Hosting;

/// <summary>
/// Nimmt nur Anfragen an, deren <c>Host</c> diesen Server meint. Ohne die Prüfung könnte eine fremde Seite ihren eigenen Namen auf die
/// Adresse des Servers zeigen lassen (DNS-Rebinding) und im Browser des Besuchers als „derselbe Ursprung“ mit ihm sprechen. IP-Adressen
/// sind unbedenklich, dafür braucht es keinen Namen, der sich umbiegen ließe.
/// </summary>
internal sealed class HostCheck(RequestDelegate next, VorratOptions options, ISettings settings, ITexts texts, ILogger<HostCheck> log)
{
    private int _reported;
    private readonly HashSet<string> _known = Known(options);
    private readonly List<string> _suffixes = [.. options.AllowedHosts.Where(h => h.StartsWith("*.", StringComparison.Ordinal)).Select(h => h[1..])];

    public async Task InvokeAsync(HttpContext context)
    {
        if (await IsAllowedAsync(context.Request.Host, context.RequestAborted))
        {
            await next(context);
            return;
        }
        var error = CommonErrors.UnknownHost.With(("host", Short(context.Request.Host.Host)));
        // Einmal je Lauf genügt für den Verwalter; sonst füllte jeder Suchlauf im Netz das Protokoll.
        if (Interlocked.Exchange(ref _reported, 1) == 0) log.LogWarning("Anfrage mit unbekanntem Namen „{Host}“ abgelehnt. Gehört er zu diesem Server, in allowedHosts oder als öffentliche Adresse eintragen.", Short(context.Request.Host.Host));
        if (context.Request.Path.StartsWithSegments("/api") || !context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)) throw error;
        // Hier sitzt ein Mensch vor dem Browser, und die Oberfläche mit ihren Texten bekommt er nicht.
        context.Response.StatusCode = error.Status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(texts.Get(RequestLanguage.Of(context), error.Key, error.Args), context.RequestAborted);
    }

    private async Task<bool> IsAllowedAsync(HostString host, CancellationToken ct)
    {
        // HTTP/1.0 ohne Host-Zeile (einfache Überwachung) kann nicht aus einem Browser kommen.
        if (!host.HasValue) return true;
        var name = host.Host.TrimEnd('.');
        if (IPAddress.TryParse(name.Trim('[', ']'), out _) || _known.Contains(name) || _suffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase))) return true;
        return Uri.TryCreate((await settings.GetAsync<GeneralSettings>(ct)).PublicUrl, UriKind.Absolute, out var uri) && string.Equals(uri.Host, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Eigene Namen: localhost, Rechnername mit und ohne Domäne, Namen aus <c>urls</c> und <c>allowedHosts</c>.</summary>
    private static HashSet<string> Known(VorratOptions options)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
        try
        {
            names.Add(Dns.GetHostName());
            if (IPGlobalProperties.GetIPGlobalProperties() is { DomainName.Length: > 0 } network)
            {
                names.Add($"{network.HostName}.{network.DomainName}");
                names.Add($"{Environment.MachineName}.{network.DomainName}");
            }
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or NetworkInformationException or PlatformNotSupportedException)
        {
            // dann gilt nur der kurze Name; weitere stehen in allowedHosts
        }
        foreach (var url in options.Urls) names.Add(BindingAddress.Parse(url).Host);
        names.UnionWith(options.AllowedHosts);
        return names;
    }

    private static string Short(string host) => host.Length > 100 ? host[..100] : host;
}
