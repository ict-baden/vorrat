// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Vorrat.Api;
using Vorrat.Core;
using Vorrat.Core.Data;
using Vorrat.Core.Security;

namespace Vorrat.Hosting;

/// <summary>
/// Begrenzt Anfragen am Windows-Zugang. Ein Modul kann eine eigene Umsetzung anmelden; die zuletzt angemeldete gilt.
/// </summary>
public interface IClientRateLimit
{
    /// <summary>Zählt eine Anfrage; <c>null</c> = zugelassen, sonst die Sekunden, die der Rechner warten soll.</summary>
    int? Enter(HttpContext context);
}

/// <summary>
/// Zählt je Adresse und Minute. Bewusst einfach: Die Zahl der gemerkten Adressen ist begrenzt, damit das Zählen selbst nicht zum Angriff taugt. Abrufe von Dateien zählen nur zu einem
/// Fünfzigstel: Windows holt ein großes Update in tausenden kleinen Stücken, im schnellen Netz hundert je Sekunde, und sie kosten den Server fast nichts.
/// </summary>
internal sealed class AddressRateLimit(VorratOptions options, Clock clock) : IClientRateLimit
{
    private const int MaxAddresses = 100_000;

    /// <summary>So viele Dateiabrufe wiegen eine andere Anfrage auf.</summary>
    internal const int FilesPerRequest = 50;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private long _minute;

    public int? Enter(HttpContext context)
    {
        if (options.ClientRequestsPerMinute == 0) return null;
        var address = Networks.CountingKey(RequestConnection.Address(context));
        var now = clock.UnixMs;
        lock (_lock)
        {
            if (now / 60_000 != _minute)
            {
                _minute = now / 60_000;
                _counts.Clear();
            }
            var count = _counts.GetValueOrDefault(address); // in Dateiabrufen
            var cost = ClientGate.IsFile(context) ? 1 : FilesPerRequest;
            if (count + cost > (long)options.ClientRequestsPerMinute * FilesPerRequest || (count == 0 && _counts.Count >= MaxAddresses)) return (int)(60 - now / 1000 % 60);
            _counts[address] = count + cost;
            return null;
        }
    }
}

/// <summary>
/// Begrenzt, wie viele Anfragen zugleich in Arbeit sind, je Adresse und insgesamt. Jede belegt Speicher für ihren Inhalt und ihre Antwort, so lange der Rechner sich dafür Zeit lässt; ohne
/// diese Grenze nähme ein einzelner dem ganzen Server den Speicher, auch der Verwaltung. Abrufe von Dateien zählen nicht: Sie gehen stückweise von der Platte ins Netz.
/// </summary>
internal sealed class ClientConcurrency
{
    /// <summary>Gleichzeitige Anfragen einer Adresse.</summary>
    internal const int PerAddress = 32;

    /// <summary>Gleichzeitige Anfragen aller Rechner.</summary>
    internal const int Total = 200;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _active = new(StringComparer.Ordinal);
    private int _total;

    /// <summary>Beginnt eine Anfrage; <c>false</c>, wenn es zu viele sind. Sonst gehört ein <see cref="Leave"/> dazu.</summary>
    public bool TryEnter(string address)
    {
        lock (_lock)
        {
            var count = _active.GetValueOrDefault(address);
            if (_total >= Total || count >= PerAddress) return false;
            _total++;
            _active[address] = count + 1;
            return true;
        }
    }

    /// <summary>Beendet eine Anfrage.</summary>
    public void Leave(string address)
    {
        lock (_lock)
        {
            _total--;
            if (--_active[address] == 0) _active.Remove(address);
        }
    }
}

/// <summary>
/// Der Weg einer Anfrage über den Windows-Zugang: ohne Cookies, ohne Anmeldung, ohne Köpfe und Seiten der Verwaltung, dafür mit engen Grenzen.
/// Er kennt nur, was Module als <see cref="IClientEndpointModule"/> anmelden; die Endpunkte der Verwaltung gibt es hier nicht.
/// </summary>
internal static class ClientPipeline
{
    /// <summary>Größte Anfrage; ein Endpunkt kann mit <c>RequestSizeLimitAttribute</c> eine andere Grenze nennen.</summary>
    public const long MaxBody = 4 * 1024 * 1024;

    /// <summary>Längste Bearbeitung; Endpunkte, die Dateien ausliefern, schalten sie mit <c>DisableRequestTimeout()</c> ab.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Baut den Weg mit eigenem Routing. Er teilt mit dem der Verwaltung nichts als die Dienste.</summary>
    public static RequestDelegate Build(WebApplication server, VorratOptions options, IEnumerable<IClientEndpointModule> modules)
    {
        var app = new ApplicationBuilder(server.Services);
        if (options.TrustedProxies.Count > 0) app.UseForwardedHeaders();
        app.Use(server.Services.GetRequiredService<RequestMetrics>().Measure);
        app.UseMiddleware<ClientErrors>();
        app.UseMiddleware<ClientGate>();
        app.UseResponseCompression();
        app.UseRouting();
        app.UseRequestTimeouts();
        app.UseMiddleware<ClientBodyLimit>();
        app.UseEndpoints(endpoints =>
        {
            foreach (var module in modules) module.Map(endpoints);
            if (endpoints.DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().FirstOrDefault(e => e.RoutePattern.RawText?.TrimStart('/').StartsWith("api/", StringComparison.OrdinalIgnoreCase) == true) is { } wrong)
            {
                throw new InvalidOperationException($"{wrong.DisplayName}: Die API der Verwaltung gehört nicht auf den Windows-Zugang.");
            }
        });
        return app.Build();
    }
}

/// <summary>Antwortet bei Fehlern nur mit dem Status; Einzelheiten stehen im Protokoll. SOAP-Fehler schreiben die Dienste selbst.</summary>
internal sealed class ClientErrors(RequestDelegate next, Db db, ILogger<ClientErrors> log)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested)
        {
            log.LogDebug("Anfrage {Path} abgebrochen: {Message}", context.Request.Path, ex.Message);
        }
        catch (Exception ex)
        {
            var status = ex switch
            {
                ApiException api => api.Status,
                BadHttpRequestException bad => bad.StatusCode,
                OperationCanceledException => StatusCodes.Status503ServiceUnavailable, // Zeitgrenze
                _ when db.IsUnavailable(ex) => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError,
            };
            if (status >= 500) log.LogError(ex, "Windows-Zugang: {Method} {Path} von {Address} ist gescheitert.", context.Request.Method, context.Request.Path, RequestConnection.Address(context));
            else log.LogDebug("Windows-Zugang: {Method} {Path} von {Address} abgewiesen: {Message}", context.Request.Method, context.Request.Path, RequestConnection.Address(context), ex.Message);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            context.Response.Clear();
            context.Response.StatusCode = status;
        }
    }
}

/// <summary>Zahl der Anfragen je Adresse und Einrichtung, bevor irgendetwas gelesen wird.</summary>
internal sealed class ClientGate(RequestDelegate next, IClientRateLimit limit, ClientConcurrency concurrency, SetupService setup)
{
    /// <summary>Holt eine Update-Datei.</summary>
    internal static bool IsFile(HttpContext context) => context.Request.Path.StartsWithSegments("/Content", StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext context)
    {
        context.Response.Headers.XContentTypeOptions = "nosniff";
        if (limit.Enter(context) is { } wait)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            return;
        }
        if (await setup.IsRequiredAsync(context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (IsFile(context))
        {
            await next(context);
            return;
        }
        var address = Networks.CountingKey(RequestConnection.Address(context));
        if (!concurrency.TryEnter(address))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "10";
            return;
        }
        try
        {
            await next(context);
        }
        finally
        {
            concurrency.Leave(address);
        }
    }
}

/// <summary>Größe der Anfrage, nach der Angabe des Endpunkts oder <see cref="ClientPipeline.MaxBody"/>.</summary>
internal sealed class ClientBodyLimit(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var limit = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize ?? ClientPipeline.MaxBody;
        if (context.Request.ContentLength > limit)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return Task.CompletedTask;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = limit;
        return next(context);
    }
}
