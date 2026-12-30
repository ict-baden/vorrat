// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>Cookie des Servers (MS-WUSP 2.2.3.5). Für den Rechner undurchsichtig; prüfen muss es der Server.</summary>
/// <param name="Expiration">Ablauf im Klartext. Verbindlich ist nur der Ablauf in <paramref name="Data"/>.</param>
/// <param name="Data">Inhalt; leer, wenn der Rechner noch keines hatte.</param>
public sealed record ClientCookie(DateTimeOffset Expiration, ReadOnlyMemory<byte> Data);

/// <summary>Anmeldecookie (MS-WUSP 2.2.3.4).</summary>
/// <param name="PlugInId">Name des Verfahrens, z. B. <c>SimpleTargeting</c>.</param>
/// <param name="Data">Inhalt, für den Rechner undurchsichtig.</param>
public sealed record AuthorizationCookie(string PlugInId, ReadOnlyMemory<byte> Data);

/// <summary>Weltweit eindeutige Kennung einer Revision (MS-WUSP 2.2.3.6).</summary>
/// <param name="UpdateId">Kennung des Updates.</param>
/// <param name="RevisionNumber">Nummer der Revision.</param>
public readonly record struct UpdateIdentity(Guid UpdateId, int RevisionNumber);

/// <summary>Teile der Metadaten, die ein Rechner anfordern kann (MS-WUSP 2.2.2.2.6 und 2.2.2.2.10).</summary>
public enum XmlUpdateFragmentType
{
    /// <summary>Unverändertes Update-XML; Windows fordert es nicht an.</summary>
    Published,

    /// <summary>Kennung, Beziehungen und Regeln, ob ein Update passt.</summary>
    Core,

    /// <summary>Dateien und Angaben zum Einspielen.</summary>
    Extended,

    /// <summary>Prüfregeln; in der Spezifikation nur genannt.</summary>
    VerificationRule,

    /// <summary>Titel und Beschreibung in einer Sprache.</summary>
    LocalizedProperties,

    /// <summary>Lizenzbedingungen.</summary>
    Eula,

    /// <summary>Dateiort, nur <c>GetExtendedUpdateInfo2</c>.</summary>
    FileUrl,

    /// <summary>Schlüssel verschlüsselter Dateien, nur <c>GetExtendedUpdateInfo2</c>.</summary>
    FileDecryption,
}
