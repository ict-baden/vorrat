// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol;

/// <summary>
/// Grenzen für Anfragen von Windows-Rechnern. Der Windows-Zugang ist ohne Anmeldung erreichbar, deshalb ist jede Größe, Zahl und Dauer gedeckelt.
/// Die Vorgaben lassen gemessenen Anfragen eines Windows 11 26H2 (größte: 94 KB im Treiberdurchlauf) reichlich Luft.
/// </summary>
public sealed record ProtocolLimits
{
    /// <summary>Die Vorgaben.</summary>
    public static ProtocolLimits Default { get; } = new();

    /// <summary>Größte Anfrage in Bytes; darüber Status 413.</summary>
    public int MaxBodyBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>
    /// Größte Anfrage der Funktionen, die nur einzelne Angaben enthalten: Einstellungen, Anmeldung, Vorstellung. Sie kommen, bevor etwas über den Rechner bekannt ist; echte
    /// haben wenige KB.
    /// </summary>
    public int MaxSmallBodyBytes { get; init; } = 64 * 1024;

    /// <summary>So lange darf das Eintreffen der Anfrage insgesamt dauern; danach Status 408.</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>So viele Elemente dürfen ineinander stehen. Die tiefste echte Anfrage braucht 9.</summary>
    public int MaxDepth { get; init; } = 16;

    /// <summary>Elemente der ganzen Anfrage, auch der übergangenen.</summary>
    public int MaxElements { get; init; } = 200_000;

    /// <summary>Zeichen eines gewöhnlichen Textes, z. B. eines Rechnernamens.</summary>
    public int MaxTextLength { get; init; } = 4096;

    /// <summary>Zeichen eines langen Textes: Listen von Kennungen in Ereignissen, Geräteeigenschaften.</summary>
    public int MaxLongTextLength { get; init; } = 1024 * 1024;

    /// <summary>Bytes eines Cookies.</summary>
    public int MaxCookieBytes { get; init; } = 4096;

    /// <summary>Revisionsnummern je Liste in <c>SyncUpdates</c> und Kennungen in <c>RefreshCache</c>.</summary>
    public int MaxCachedUpdates { get; init; } = 60_000;

    /// <summary>Revisionsnummern je <c>GetExtendedUpdateInfo</c>; muss mindestens der gemeldeten <c>MaxExtendedUpdatesPerRequest</c> entsprechen.</summary>
    public int MaxExtendedUpdates { get; init; } = ServerConfig.DefaultMaxExtendedUpdates;

    /// <summary>Prüfsummen je <c>GetFileLocations</c>.</summary>
    public int MaxFileDigests { get; init; } = 5000;

    /// <summary>Ereignisse je Meldung.</summary>
    public int MaxEvents { get; init; } = 1000;

    /// <summary>Einträge kleiner Listen: Sprachen, Kategorien, Zusatzangaben eines Ereignisses.</summary>
    public int MaxSmallList { get; init; } = 256;

    /// <summary>Größte Anfrage einer Funktion.</summary>
    /// <param name="operation">Funktion.</param>
    public int BodyBytes(WindowsOperation operation) => operation switch
    {
        WindowsOperation.GetConfig or WindowsOperation.GetConfig2 or WindowsOperation.GetCookie or WindowsOperation.GetAuthorizationCookie or WindowsOperation.RegisterComputer => Math.Min(MaxSmallBodyBytes, MaxBodyBytes),
        _ => MaxBodyBytes,
    };
}
