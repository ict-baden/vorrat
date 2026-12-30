// SPDX-License-Identifier: MIT
using System.Globalization;

namespace Vorrat.Upstream.Metadata;

/// <summary>
/// Eine Regel, reduziert auf das, was sie über die Fassung von Windows sagt. Entscheidbar sind nur Bedingungen an die Fassung, alles Übrige (Dateien, Registrierung, Ausgabe …) kann wahr oder
/// falsch sein. Statt für einzelne Fassungen zu rechnen, hält die Regel fest, bei welchen sie wahr und bei welchen sie falsch sein <em>kann</em>: dreiwertige Logik nach Kleene für alle
/// Fassungen auf einmal. Eine Menge darf zu groß sein, nie zu klein; im Zweifel ist deshalb beides möglich.
/// </summary>
internal sealed class VersionRule
{
    /// <summary>Mehr Bereiche braucht keine echte Regel; darüber gilt alles als möglich.</summary>
    private const int MaxRanges = 256;

    private const long Last = long.MaxValue;
    private static readonly (long From, long To)[] All = [(0, Last)], Nothing = [];

    // Fassungen 10.0.Build.Revision als eine Zahl; Bereiche einschließlich beider Enden, aufsteigend, ohne Berührung.
    private readonly (long From, long To)[] _true, _false;

    private VersionRule((long, long)[] canBeTrue, (long, long)[] canBeFalse) => (_true, _false) = (Limit(canBeTrue), Limit(canBeFalse));

    /// <summary>Sagt nichts über die Fassung.</summary>
    public static VersionRule Unknown { get; } = new(All, All);

    /// <summary>Immer wahr.</summary>
    public static VersionRule True { get; } = new(All, Nothing);

    /// <summary>Immer falsch.</summary>
    public static VersionRule False { get; } = new(Nothing, All);

    public VersionRule And(VersionRule other) => new(Intersect(_true, other._true), Union(_false, other._false));

    public VersionRule Or(VersionRule other) => new(Union(_true, other._true), Intersect(_false, other._false));

    public VersionRule Not() => new(_false, _true);

    /// <summary>
    /// Fassungen, bei denen die Regel wahr sein kann, gleich mit welcher Revision; <c>null</c>, wenn das alle sind. Die Revision zählt nicht: Ein Update hebt sie selbst an und passte danach
    /// womöglich nicht mehr zu seiner eigenen Regel, obwohl es installiert ist.
    /// </summary>
    public WindowsBuilds? Builds()
    {
        var builds = WindowsBuilds.Of(_true.Select(r => ((int)(r.From >> 32), (int)(r.To >> 32))));
        return builds.Ranges is [(0, int.MaxValue)] ? null : builds;
    }

    /// <summary><c>DeviceAttribute Name="OSVersion" Type="Version"</c>: Vergleich mit einer vierteiligen Fassung.</summary>
    public static VersionRule OfAttribute(string? comparison, string? value)
    {
        if (Parse(comparison) is not { } op || !Version.TryParse(value, out var version) || version.Revision < 0) return Unknown;
        var system = Sign(10, version.Major) is var major and not 0 ? major : Sign(0, version.Minor);
        if (system != 0) return Holds(op, system) ? True : False;
        return Exactly(Range(op, Position(version.Build, version.Revision), Position(version.Build, version.Revision)));
    }

    /// <summary>
    /// <c>WindowsVersion</c> aus den älteren Regeln. Wie Haupt-, Neben- und Buildnummer bei <c>GreaterThan</c> und <c>LessThan</c> zusammenwirken, sagt keine Quelle: Vergleicht Windows sie
    /// nacheinander oder jede für sich? Wo das einen Unterschied macht, bleibt das Ergebnis offen.
    /// </summary>
    /// <param name="comparison">Vergleich, gilt für alle Angaben.</param>
    /// <param name="major">Hauptnummer.</param>
    /// <param name="minor">Nebennummer.</param>
    /// <param name="build">Buildnummer.</param>
    /// <param name="more">Es gibt weitere Bedingungen, etwa an Service Pack oder Art des Systems. Sie können die Regel falsch machen, nie wahr.</param>
    public static VersionRule OfWindowsVersion(string? comparison, int? major, int? minor, int? build, bool more)
    {
        if (Parse(comparison) is not { } op || (major is null && minor is not null) || (major is null && build is null)) return Unknown;
        var builds = build is { } b ? Range(op, Position(b, 0), Position(b, uint.MaxValue)) : All;
        var system = major is null ? 0 : Sign(10, major.Value) is var first and not 0 ? first : Sign(0, minor ?? 0);
        VersionRule result;
        if (major is null) result = Exactly(builds);
        else if (system != 0) result = Holds(op, system) ? new VersionRule(All, Complement(builds)) : False;
        else if (op is not (Comparison.Less or Comparison.Greater)) result = Exactly(builds);
        else if (more) return Unknown;
        else result = build is null ? False : new VersionRule(builds, All);
        return more ? new VersionRule(result._true, All) : result;
    }

    private static VersionRule Exactly((long, long)[] range) => new(range, Complement(range));

    private static long Position(int build, uint revision) => ((long)build << 32) | revision;

    private static long Position(int build, int revision) => Position(build, (uint)revision);

    private static int Sign(int a, int b) => a.CompareTo(b);

    private static bool Holds(Comparison op, int sign) => op switch
    {
        Comparison.Less => sign < 0,
        Comparison.LessOrEqual => sign <= 0,
        Comparison.Equal => sign == 0,
        Comparison.GreaterOrEqual => sign >= 0,
        _ => sign > 0,
    };

    /// <summary>Alle Fassungen, die zu dem Wert zwischen <paramref name="from"/> und <paramref name="to"/> in dieser Beziehung stehen.</summary>
    private static (long, long)[] Range(Comparison op, long from, long to) => op switch
    {
        Comparison.Less => from == 0 ? Nothing : [(0, from - 1)],
        Comparison.LessOrEqual => [(0, to)],
        Comparison.Equal => [(from, to)],
        Comparison.GreaterOrEqual => [(from, Last)],
        _ => to == Last ? Nothing : [(to + 1, Last)],
    };

    private static (long, long)[] Union((long From, long To)[] a, (long From, long To)[] b)
    {
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        var result = new List<(long From, long To)>(a.Length + b.Length);
        for (int i = 0, j = 0; i < a.Length || j < b.Length;)
        {
            var next = j == b.Length || (i < a.Length && a[i].From <= b[j].From) ? a[i++] : b[j++];
            if (result.Count > 0 && (result[^1].To == Last || next.From <= result[^1].To + 1)) result[^1] = (result[^1].From, Math.Max(result[^1].To, next.To));
            else result.Add(next);
        }
        return [.. result];
    }

    private static (long, long)[] Intersect((long From, long To)[] a, (long From, long To)[] b)
    {
        var result = new List<(long, long)>();
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            var (from, to) = (Math.Max(a[i].From, b[j].From), Math.Min(a[i].To, b[j].To));
            if (from <= to) result.Add((from, to));
            if (a[i].To < b[j].To) i++;
            else j++;
        }
        return [.. result];
    }

    private static (long, long)[] Complement((long From, long To)[] ranges)
    {
        var result = new List<(long, long)>(ranges.Length + 1);
        long next = 0;
        foreach (var (from, to) in ranges)
        {
            if (from > next) result.Add((next, from - 1));
            if (to == Last) return [.. result];
            next = to + 1;
        }
        result.Add((next, Last));
        return [.. result];
    }

    private static (long, long)[] Limit((long, long)[] ranges) => ranges.Length > MaxRanges ? All : ranges;

    private static Comparison? Parse(string? text) => text?.ToLowerInvariant() switch
    {
        "lessthan" => Comparison.Less,
        "lessthanorequalto" => Comparison.LessOrEqual,
        "equalto" => Comparison.Equal,
        "greaterthanorequalto" => Comparison.GreaterOrEqual,
        "greaterthan" => Comparison.Greater,
        _ => null,
    };

    /// <summary>Liest eine Nummer; <c>null</c>, wenn sie fehlt oder keine ist.</summary>
    public static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private enum Comparison
    {
        Less,
        LessOrEqual,
        Equal,
        GreaterOrEqual,
        Greater,
    }
}
