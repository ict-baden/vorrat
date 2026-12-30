// SPDX-License-Identifier: MIT
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace Vorrat.Protocol;

/// <summary>Einordnung einer Fehlernummer von Windows.</summary>
/// <param name="Key">Beständiger Schlüssel des Textes, siehe <see cref="WindowsErrorTexts"/>; <see cref="WindowsErrors.UnknownKey"/>, wenn die Nummer nicht eingeordnet ist.</param>
/// <param name="Hex">Nummer, wie Windows sie anzeigt, z. B. <c>0x80070070</c>.</param>
/// <param name="HResult">Nummer.</param>
public sealed record WindowsError(string Key, string Hex, int HResult);

/// <summary>
/// Häufige Fehlernummern (HRESULT) von Windows Update nach Microsofts veröffentlichten Listen (<c>wuerror.h</c>, MS-ERREF und die Übersicht
/// „Windows Update common errors“). Nummern, bei denen dasselbe zu tun ist, teilen sich einen Schlüssel.
/// </summary>
public static class WindowsErrors
{
    /// <summary>Schlüssel für Nummern, die nicht eingeordnet sind.</summary>
    public const string UnknownKey = "unknown";

    private static readonly FrozenDictionary<uint, string> Keys = Table().SelectMany(entry => entry.Codes, (entry, code) => KeyValuePair.Create(code, entry.Key)).ToFrozenDictionary();

    /// <summary>Alle Schlüssel samt <see cref="UnknownKey"/>.</summary>
    public static ImmutableArray<string> AllKeys { get; } = [.. Table().Select(entry => entry.Key), UnknownKey];

    /// <summary>Alle eingeordneten Nummern.</summary>
    public static ImmutableArray<uint> KnownCodes => Keys.Keys;

    /// <summary>Ordnet eine Fehlernummer ein; <c>null</c> bei 0, also ohne Fehler.</summary>
    /// <param name="hresult">Nummer, wie der Rechner sie meldet.</param>
    public static WindowsError? Describe(int hresult) => hresult == 0 ? null : new WindowsError(Keys.GetValueOrDefault(unchecked((uint)hresult), UnknownKey), Hex(hresult), hresult);

    /// <summary>Nummer in der Schreibweise von Windows.</summary>
    /// <param name="hresult">Nummer.</param>
    public static string Hex(int hresult) => "0x" + unchecked((uint)hresult).ToString("X8", CultureInfo.InvariantCulture);

    private static (string Key, uint[] Codes)[] Table() =>
    [
        // Verbindung zum Server
        ("serverUnreachable", [0x80072EFD, 0x80240438, 0x80244004, 0x80244005]),
        ("serverNameNotFound", [0x80072EE7, 0x8024402C]),
        ("serverTimeout", [0x80072EE2, 0x8024401C, 0x80244023]),
        ("connectionInterrupted", [0x80072EFE, 0x80072EFF]),
        ("noNetwork", [0x8024001F, 0x80246005]),
        ("certificateProblem", [0x80072F8F, 0x80072F0D]),
        ("certificateDate", [0x80072F05, 0x800B0101]),
        ("certificateName", [0x80072F06]),
        ("proxyProblem", [0x8024401B, 0x80240030]),
        ("serverRefused", [0x80244016, 0x80244017, 0x80244018]),
        ("addressNotFound", [0x80244019]),
        ("serverError", [0x8024401F, 0x80244021, 0x80244007, 0x8024400D, 0x8024400E]),
        ("serverBusy", [0x80244022]),
        ("invalidAnswer", [0x80072F78, 0x80244008, 0x8024400A, 0x8024000E]),
        ("tooManyRounds", [0x80244010]),
        ("internetBlocked", [0x8024002E, 0x8024500C]),

        // Herunterladen und Prüfen
        ("downloadFailed", [0x80240034, 0x80246007, 0x80246008, 0x80D02002]),
        ("fileNotOnServer", [0x80246001]),
        ("fileDamaged", [0x80246002, 0x80096010]),
        ("signatureProblem", [0x800B0100, 0x800B0109]),

        // Zustand des Rechners
        ("diskFull", [0x80070070, 0xC190020E]),
        ("outOfMemory", [0x8007000E]),
        ("accessDenied", [0x80070005]),
        ("fileInUse", [0x80070020]),
        ("fileMissing", [0x80070002, 0x80070003]),
        ("dataDamaged", [0x8007000D]),
        ("registryDamaged", [0x800703F1]),
        ("componentsDamaged", [0x80073712, 0x80073701, 0x800F0831]),
        ("sourceMissing", [0x800F081F]),
        ("updateDatabaseDamaged", [0x80248007]),
        ("serviceDisabled", [0x80070422]),
        ("serviceStopping", [0x8024001E, 0x80240001]),
        ("serviceNotRegistered", [0x80248014, 0x80240042]),
        ("windowsServiceUnavailable", [0x800706BA, 0x800706BE]),

        // Installieren
        ("restartNeeded", [0x80070BC2, 0x80070BC9, 0x80242014]),
        ("restartResultUnknown", [0x80242015, 0x80242016]),
        ("otherInstallationRunning", [0x80070652, 0x80240016]),
        ("installerFailed", [0x80070643, 0x8024200B]),
        ("installationNotCompleted", [0x800F0922]),
        ("installationTimeout", [0x800705B4]),
        ("allFailed", [0x80240022]),
        ("notApplicable", [0x80240017, 0x800F081E]),
        ("servicingStackNeeded", [0x800F0823, 0x80242017]),
        ("canceled", [0x8024000B, 0x800704C7]),
        ("licenseNotAccepted", [0x80240023]),
        ("cannotBeRemoved", [0x80240028, 0x800F0825]),
        ("incompatibleProgram", [0xC1900208]),
        ("requirementsNotMet", [0xC1900200]),
        ("rolledBack", [0xC1900101]),
        ("unexpected", [0x80240FFF, 0x80004005, 0x8000FFFF]),
    ];
}

/// <summary>Texte zu den Schlüsseln von <see cref="WindowsErrors"/>: was los ist und was hilft, in ganzen Sätzen. Sie liegen im Ordner <c>Texts</c>.</summary>
public static class WindowsErrorTexts
{
    private static readonly FrozenDictionary<string, FrozenDictionary<string, string>> ByLanguage =
        ((string[])["en", "de", "es", "fr", "zh-Hans"]).ToFrozenDictionary(language => language, Load, StringComparer.OrdinalIgnoreCase);

    /// <summary>Vorhandene Sprachen.</summary>
    public static ImmutableArray<string> Languages => ByLanguage.Keys;

    /// <summary>Alle Texte einer Sprache nach Schlüssel; Englisch, wenn es die Sprache nicht gibt.</summary>
    /// <param name="language">Sprache, z. B. <c>de</c>.</param>
    public static IReadOnlyDictionary<string, string> For(string language) => ByLanguage.GetValueOrDefault(language) ?? ByLanguage["en"];

    /// <summary>Text zu einem Fehler.</summary>
    /// <param name="error">Fehler.</param>
    /// <param name="language">Sprache.</param>
    public static string Text(WindowsError error, string language) => For(language)[error.Key];

    private static FrozenDictionary<string, string> Load(string language)
    {
        using var stream = typeof(WindowsErrorTexts).Assembly.GetManifestResourceStream($"Texts/windows-errors.{language}.json") ?? throw new InvalidOperationException($"Texte für {language} fehlen");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
