// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Vorrat.Core.Data;

namespace Vorrat.Core.Computers;

/// <summary>Eine Auswahl von Updates, zu denen Rechner einen Zustand melden sollten. Dieselbe Auswahl hat immer dieselbe Kennung.</summary>
internal sealed class Offer
{
    private const int Size = 16;

    private Offer(string id, IReadOnlySet<Guid> updates)
    {
        Id = id;
        Updates = updates;
    }

    /// <summary>Kennung aus dem Inhalt.</summary>
    public string Id { get; }

    /// <summary>Updates.</summary>
    public IReadOnlySet<Guid> Updates { get; }

    /// <summary>Fasst eine Auswahl zusammen; die Reihenfolge ist gleichgültig.</summary>
    public static Offer Of(IEnumerable<Guid> updates)
    {
        var set = updates.ToHashSet();
        return new Offer(Convert.ToHexStringLower(SHA256.HashData(Bytes(set)).AsSpan(0, 16)), set);
    }

    /// <summary>Spalte <c>updates</c>.</summary>
    public byte[] ToColumn() => Bytes(Updates);

    /// <summary>Liest die Spalte.</summary>
    public static Offer FromColumn(string id, byte[] bytes)
    {
        var set = new HashSet<Guid>(bytes.Length / Size);
        for (var at = 0; at + Size <= bytes.Length; at += Size) set.Add(new Guid(bytes.AsSpan(at, Size)));
        return new Offer(id, set);
    }

    private static byte[] Bytes(IReadOnlySet<Guid> updates)
    {
        var bytes = new byte[updates.Count * Size];
        var at = 0;
        foreach (var id in updates.Order())
        {
            id.TryWriteBytes(bytes.AsSpan(at, Size));
            at += Size;
        }
        return bytes;
    }
}

/// <summary>Hält die gelesenen Auswahlen im Speicher; sie ändern sich nie, und alle Rechner einer Gruppe teilen sich wenige.</summary>
internal sealed class OfferCache
{
    private const int MaxEntries = 1000;
    private readonly Dictionary<string, Offer> _known = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Die Auswahlen zu diesen Kennungen; fehlende fehlen im Ergebnis.</summary>
    public async Task<IReadOnlyDictionary<string, Offer>> GetAsync(DbSession session, IEnumerable<string> ids)
    {
        var result = new Dictionary<string, Offer>(StringComparer.Ordinal);
        var missing = new List<string>();
        lock (_gate)
        {
            foreach (var id in ids.Distinct())
            {
                if (_known.TryGetValue(id, out var offer)) result[id] = offer;
                else missing.Add(id);
            }
        }
        if (missing.Count == 0) return result;
        foreach (var row in await session.QueryAsync<Row>("SELECT id, updates FROM computer_offers WHERE id {IN missing}", new { missing = JsonList.Of(missing) })) result[row.Id] = Offer.FromColumn(row.Id, row.Updates);
        lock (_gate)
        {
            if (_known.Count + missing.Count > MaxEntries) _known.Clear();
            foreach (var id in missing)
            {
                if (_known.Count < MaxEntries && result.TryGetValue(id, out var offer)) _known[id] = offer;
            }
        }
        return result;
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public byte[] Updates { get; set; } = [];
    }
}
