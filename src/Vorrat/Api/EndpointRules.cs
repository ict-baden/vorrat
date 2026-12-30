// SPDX-License-Identifier: MIT
using Vorrat.Core;

namespace Vorrat.Api;

/// <summary>
/// Endpunkte eines Moduls unter <c>/api/v1</c>. Klassen mit leerem Konstruktor im Host werden gefunden. Jeder Endpunkt nennt seinen Zugang
/// mit <see cref="EndpointRules.Require{T}"/>, <see cref="EndpointRules.SignedIn{T}"/> oder <see cref="EndpointRules.Anonymous{T}"/>; ohne
/// startet der Server nicht.
/// </summary>
public interface IApiModule
{
    /// <summary>Meldet die Endpunkte an; <paramref name="api"/> ist die Gruppe <c>/api/v1</c>.</summary>
    void Map(IEndpointRouteBuilder api);
}

/// <summary>
/// Endpunkte des Windows-Zugangs. Klassen mit leerem Konstruktor im Host werden gefunden; Pfade gelten ab der Wurzel. Es gibt sie nur auf den
/// Adressen aus <see cref="VorratOptions.ClientUrls"/>: ohne Anmeldung, ohne Cookies, mit Grenzen für Größe, Dauer und Zahl der Anfragen. Alles, was
/// hier ankommt, kann von irgendwem im Netz stammen.
/// </summary>
public interface IClientEndpointModule
{
    /// <summary>Meldet die Endpunkte an.</summary>
    void Map(IEndpointRouteBuilder endpoints);
}

/// <summary>Zugang zu einem Endpunkt. Die Dienste in Core prüfen unabhängig davon noch einmal.</summary>
/// <param name="AllowAnonymous">Ohne Anmeldung erreichbar.</param>
/// <param name="AnyOf">Eines dieser Rechte genügt; leer = jeder Angemeldete.</param>
internal sealed record EndpointAccess(bool AllowAnonymous, IReadOnlyList<string> AnyOf);

/// <summary>Ausnahmen eines Endpunkts von den allgemeinen Regeln.</summary>
internal sealed record EndpointException(EndpointExceptionKind Kind);

/// <summary>Arten von Ausnahmen.</summary>
internal enum EndpointExceptionKind
{
    /// <summary>Auch vor der Einrichtung erreichbar.</summary>
    DuringSetup,

    /// <summary>Auch erreichbar, solange das Kennwort geändert werden muss.</summary>
    PasswordPending,

    /// <summary>Nimmt große Anfragen an (Hochladen).</summary>
    LargeBody,

    /// <summary>Rücksprung von einer fremden Seite: ohne Prüfung auf <c>X-Vorrat</c>.</summary>
    CrossSite,
}

/// <summary>Angaben an Endpunkten.</summary>
public static class EndpointRules
{
    /// <summary>Verlangt eines dieser allgemeinen Rechte (<see cref="Core.Security.Permissions"/>).</summary>
    public static T Require<T>(this T builder, params string[] anyOf) where T : IEndpointConventionBuilder
    {
        if (anyOf.Length == 0) throw new ArgumentException("Mindestens ein Recht nennen.", nameof(anyOf));
        return builder.WithMetadata(new EndpointAccess(false, anyOf));
    }

    /// <summary>Jeder Angemeldete.</summary>
    public static T SignedIn<T>(this T builder) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointAccess(false, []));

    /// <summary>Ohne Anmeldung. Nur für das, was die Anmeldeseite braucht.</summary>
    public static T Anonymous<T>(this T builder) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointAccess(true, []));

    /// <summary>Nimmt Anfragen bis <see cref="VorratOptions.MaxRequestMegabytes"/> an; sonst gilt 1 MiB.</summary>
    public static T LargeBody<T>(this T builder) where T : IEndpointConventionBuilder => builder.Except(EndpointExceptionKind.LargeBody);

    internal static T Except<T>(this T builder, EndpointExceptionKind kind) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointException(kind));

    internal static bool Allows(this Endpoint endpoint, EndpointExceptionKind kind) => endpoint.Metadata.GetOrderedMetadata<EndpointException>().Any(e => e.Kind == kind);
}
