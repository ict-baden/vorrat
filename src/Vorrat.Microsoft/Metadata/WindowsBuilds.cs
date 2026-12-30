// SPDX-License-Identifier: MIT
using System.Globalization;

namespace Vorrat.Upstream.Metadata;

/// <summary>
/// Fassungen von Windows 10.0 (Windows 10, 11 und die Server ab 2016), auf die ein Update nach seinen eigenen Regeln passen kann, als Bereiche von Buildnummern. Was nicht darin steht, scheidet
/// mit Sicherheit aus; was darin steht, kann an anderen Bedingungen trotzdem scheitern.
/// </summary>
public sealed class WindowsBuilds
{
    private readonly (int From, int To)[] _ranges;

    private WindowsBuilds((int From, int To)[] ranges) => _ranges = ranges;

    /// <summary>Passt auf keine Fassung.</summary>
    public static WindowsBuilds None { get; } = new([]);

    /// <summary>Bereiche einschließlich beider Enden, aufsteigend, ohne Berührung.</summary>
    public IReadOnlyList<(int From, int To)> Ranges => _ranges;

    /// <summary>Fasst Bereiche zusammen; Reihenfolge und Überschneidungen sind gleichgültig.</summary>
    public static WindowsBuilds Of(IEnumerable<(int From, int To)> ranges)
    {
        var result = new List<(int From, int To)>();
        foreach (var range in ranges.Where(r => r.From <= r.To).OrderBy(r => r.From))
        {
            if (result.Count > 0 && range.From <= (long)result[^1].To + 1) result[^1] = (result[^1].From, Math.Max(result[^1].To, range.To));
            else result.Add(range);
        }
        return result.Count == 0 ? None : new WindowsBuilds([.. result]);
    }

    /// <summary>Das Update kann auf diese Fassung passen.</summary>
    public bool Contains(int build)
    {
        foreach (var (from, to) in _ranges)
        {
            if (build >= from && build <= to) return true;
        }
        return false;
    }

    /// <summary>Was in einem von beiden steht.</summary>
    public WindowsBuilds Union(WindowsBuilds other) => Of(_ranges.Concat(other._ranges));

    /// <summary>Was in beiden steht.</summary>
    public WindowsBuilds Intersect(WindowsBuilds other) => Of(from a in _ranges from b in other._ranges select (Math.Max(a.From, b.From), Math.Min(a.To, b.To)));

    /// <summary>Knappe Schreibweise für die Datenbank: <c>26300</c>, <c>22621-22631</c>, <c>-14392,26100-</c>; leer für keine.</summary>
    public override string ToString() => string.Join(',', _ranges.Select(r =>
        r.From == r.To ? Text(r.From) : $"{(r.From == 0 ? "" : Text(r.From))}-{(r.To == int.MaxValue ? "" : Text(r.To))}"));

    /// <summary>Liest <see cref="ToString"/>.</summary>
    /// <exception cref="FormatException">Der Text hat eine andere Form.</exception>
    public static WindowsBuilds Parse(string text)
    {
        return text.Length == 0 ? None : Of(text.Split(',').Select(One));

        static (int, int) One(string part)
        {
            var at = part.IndexOf('-', StringComparison.Ordinal);
            if (at < 0) return (Number(part), Number(part));
            return (at == 0 ? 0 : Number(part[..at]), at == part.Length - 1 ? int.MaxValue : Number(part[(at + 1)..]));
        }

        static int Number(string part) => int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static string Text(int build) => build.ToString(CultureInfo.InvariantCulture);
}
