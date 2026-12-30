// SPDX-License-Identifier: MIT
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Vorrat.Core;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Hosting;

namespace Vorrat.Api;

/// <summary>Weg zur Anmeldeseite eines Anbieters und zurück. Den Zustand dazwischen hält ein verschlüsseltes, kurzlebiges Cookie.</summary>
internal static class ExternalSignIn
{
    public const string Path = "/api/v1/session/external";
    private const string Cookie = "vorrat_signin";
    private const string Purpose = "signin";
    private static readonly TimeSpan Time = TimeSpan.FromMinutes(10);

    /// <summary>Schickt den Browser zum Anbieter.</summary>
    /// <param name="context">Anfrage.</param>
    /// <param name="provider">Anbieter.</param>
    /// <param name="trial">Nur eine Probe: Danach ist niemand angemeldet.</param>
    /// <param name="settings">Einstellungen.</param>
    /// <param name="secrets">Verschlüsselung.</param>
    /// <param name="clock">Uhr.</param>
    /// <param name="ct">Abbruch.</param>
    public static async Task<IResult> StartAsync(HttpContext context, IRedirectLoginProvider provider, bool trial, ISettings settings, ISecretProtector secrets, Clock clock, CancellationToken ct)
    {
        var start = await provider.StartAsync(await CallbackAsync(context, settings, provider.Id), ct);
        var expires = clock.Now + Time;
        context.Response.Cookies.Append(Cookie, secrets.Protect(Purpose, VorratJson.Write(new State(provider.Id, start.State, expires, trial))), Options(context, expires));
        return Results.Redirect(start.Address.AbsoluteUri);
    }

    /// <summary>Liest den Zustand und verbraucht ihn; <c>null</c>, wenn er fehlt, abgelaufen ist oder zu einem anderen Anbieter gehört.</summary>
    public static State? Take(HttpContext context, ISecretProtector secrets, string provider, Clock clock)
    {
        if (context.Request.Cookies[Cookie] is not { Length: > 0 } cipher) return null;
        State? state;
        try
        {
            state = VorratJson.Read<State>(secrets.Unprotect(Purpose, cipher));
        }
        catch (Exception ex) when (ex is ApiException or JsonException or FormatException)
        {
            return null; // verändert oder von einem anderen Server
        }
        if (state is null || state.Provider != provider || state.ExpiresAt <= clock.Now) return null;
        context.Response.Cookies.Delete(Cookie, Options(context, null)); // gilt nur einmal
        return state;
    }

    /// <summary>
    /// Weiter zur Oberfläche über eine eigene Seite: Bei einer Umleitung käme die Anfrage noch „von der fremden Seite“, und der Browser
    /// hielte das strenge Sitzungscookie zurück.
    /// </summary>
    public static ContentHttpResult Continue(string address) => TypedResults.Content($"<!doctype html><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"0;url={address}\"><title>{ProductInfo.Name}</title>", "text/html; charset=utf-8");

    /// <summary>Rücksprungadresse, wie sie beim Anbieter eingetragen sein muss.</summary>
    public static async Task<Uri> CallbackAsync(HttpContext context, ISettings settings, string provider) => new($"{await BaseAsync(context, settings)}{Path}/{Uri.EscapeDataString(provider)}/callback");

    /// <summary>Adresse des Servers ohne Schrägstrich am Ende: die eingetragene, sonst die dieser Anfrage.</summary>
    public static async Task<string> BaseAsync(HttpContext context, ISettings settings) =>
        ((await settings.GetAsync<GeneralSettings>(context.RequestAborted)).PublicUrl ?? RequestConnection.Origin(context)).TrimEnd('/');

    private static CookieOptions Options(HttpContext context, DateTimeOffset? expires) =>
        new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, Path = Path, Expires = expires, IsEssential = true };

    /// <summary>Zustand zwischen Hin- und Rückweg.</summary>
    internal sealed record State(string Provider, string Data, DateTimeOffset ExpiresAt, bool Trial);
}
