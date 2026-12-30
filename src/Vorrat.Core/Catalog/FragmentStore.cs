// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Vorrat.Core.Data;
using Vorrat.Protocol;
using UpdateIdentity = Vorrat.Protocol.UpdateIdentity;

namespace Vorrat.Core.Catalog;

/// <summary>Die Teile einer Revision, gepackt.</summary>
internal sealed record PreparedFragments(PreparedContent Core, int CoreSize, PreparedContent Extended);

/// <summary>
/// Teile der Metadaten für Windows-Rechner. Sie entstehen einmal bei der Aufnahme und liegen danach gepackt im Inhaltsspeicher. Zurückgezogene
/// Revisionen – im Bestand die große Mehrheit – bekommt kaum ein Rechner je zu sehen; ihre Teile entstehen beim ersten Abruf und bleiben dann ebenso.
/// </summary>
internal sealed class FragmentStore(Db db, IContentStore content)
{
    /// <summary>Teil: ursprüngliches XML.</summary>
    public const string Metadata = "metadata";

    /// <summary>Teil: Kern.</summary>
    public const string Core = "core";

    /// <summary>Teil: erweiterte Angaben, Texte und Lizenzbedingungen.</summary>
    public const string Extended = "extended";

    private const int MaxCachedCharacters = 32 * 1024 * 1024;
    private const int MaxCachedCore = 64 * 1024;
    private readonly ConcurrentDictionary<int, string> _cores = new(); // Nummern werden nie neu vergeben, der Inhalt veraltet also nicht
    private readonly SemaphoreSlim _computing = new(1, 1);
    private long _cached;

    /// <summary>Zerlegt und packt ein Update.</summary>
    public PreparedFragments Split(ReadOnlyMemory<byte> xml, CancellationToken ct = default)
    {
        using var reader = new StreamReader(new MemoryStream(Bytes(xml), writable: false), EncodingOf(xml.Span), detectEncodingFromByteOrderMarks: true);
        var parts = UpdateFragments.Create(reader, ct: ct);
        var extended = new ExtendedParts(parts.Extended, parts.DefaultLanguage, parts.Localized, parts.Eulas);
        return new PreparedFragments(content.Prepare(Encoding.UTF8.GetBytes(parts.Core)), parts.Core.Length, content.Prepare(Encoding.UTF8.GetBytes(VorratJson.Write(extended))));
    }

    public async Task<IReadOnlyDictionary<int, string>> CoreAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct)
    {
        var found = new Dictionary<int, string>();
        var open = new List<int>();
        foreach (var id in revisionIds.Distinct())
        {
            if (_cores.TryGetValue(id, out var core)) found[id] = core;
            else open.Add(id);
        }
        foreach (var (id, bytes) in await PartsAsync(open, Core, ct))
        {
            var core = found[id] = Encoding.UTF8.GetString(bytes);
            if (core.Length > MaxCachedCore) continue;
            if (Interlocked.Read(ref _cached) > MaxCachedCharacters)
            {
                _cores.Clear(); // selten: So viel brauchen die Rechner nur bei sehr vielen Produkten
                Interlocked.Exchange(ref _cached, 0);
            }
            if (_cores.TryAdd(id, core)) Interlocked.Add(ref _cached, core.Length);
        }
        return found;
    }

    public async Task<IReadOnlyDictionary<int, UpdateFragmentSet>> ExtendedAsync(IReadOnlyCollection<int> revisionIds, CancellationToken ct)
    {
        var parts = await PartsAsync([.. revisionIds.Distinct()], Extended, ct);
        var identities = (await db.ReadAsync(r => r.QueryAsync<IdentityRow>("SELECT revision_id, update_id, revision FROM catalog_updates WHERE revision_id {INTS ids}", new { ids = JsonList.OfNumbers(parts.Keys) }), ct)).ToDictionary(r => r.RevisionId);
        var found = new Dictionary<int, UpdateFragmentSet>();
        foreach (var (id, bytes) in parts)
        {
            if (!identities.TryGetValue(id, out var identity)) continue; // inzwischen entfernt
            var part = VorratJson.Read<ExtendedParts>(Encoding.UTF8.GetString(bytes))!;
            found[id] = new UpdateFragmentSet
            {
                Identity = new UpdateIdentity(Guid.Parse(identity.UpdateId), identity.Revision), Core = "", Extended = part.Extended, Localized = part.Texts, Eulas = part.Eulas, DefaultLanguage = part.Language,
            };
        }
        return found;
    }

    public Task<byte[]?> MetadataAsync(int revisionId, CancellationToken ct) => db.ReadAsync(async r =>
        await r.ScalarAsync<string>("SELECT content_sha256 FROM catalog_contents WHERE revision_id = @revisionId AND part = @part", new { revisionId, part = Metadata }) is { } sha ? await content.GetAsync(r, sha) : null, ct);

    private async Task<IReadOnlyDictionary<int, byte[]>> PartsAsync(IReadOnlyCollection<int> ids, string part, CancellationToken ct)
    {
        if (ids.Count == 0) return new Dictionary<int, byte[]>();
        var found = await StoredAsync(ids, part, ct);
        if (found.Count == ids.Count) return found;
        await _computing.WaitAsync(ct); // Zerlegen kostet Speicher: immer nur eines, und nicht dasselbe doppelt
        try
        {
            var open = ids.Where(id => !found.ContainsKey(id)).ToList();
            foreach (var (id, bytes) in await StoredAsync(open, part, ct)) found[id] = bytes;
            foreach (var id in open.Where(id => !found.ContainsKey(id)))
            {
                if (await MetadataAsync(id, ct) is not { } xml) continue;
                var parts = Split(xml, ct);
                await db.WriteAsync(tx => StoreAsync(tx, id, parts), ct);
                foreach (var (_, bytes) in await StoredAsync([id], part, ct)) found[id] = bytes;
            }
        }
        finally
        {
            _computing.Release();
        }
        return found;
    }

    private Task<Dictionary<int, byte[]>> StoredAsync(IReadOnlyCollection<int> ids, string part, CancellationToken ct) => db.ReadAsync(async r =>
    {
        var rows = await r.QueryAsync<PartRow>("SELECT revision_id, content_sha256 FROM catalog_contents WHERE part = @part AND revision_id {INTS ids}", new { part, ids = JsonList.OfNumbers(ids) });
        var contents = await content.GetManyAsync(r, [.. rows.Select(p => p.ContentSha256).Distinct()]);
        return rows.Where(p => contents.ContainsKey(p.ContentSha256)).ToDictionary(p => p.RevisionId, p => contents[p.ContentSha256]);
    }, ct);

    /// <summary>Nur Abgeleitetes, deshalb ohne Eintrag im Systemverlauf.</summary>
    private async Task StoreAsync(DbTx tx, int id, PreparedFragments parts)
    {
        if (await tx.ExecuteAsync("UPDATE catalog_updates SET core_size = @size WHERE revision_id = @id", new { id, size = parts.CoreSize }) == 0) return; // inzwischen entfernt
        foreach (var (part, prepared) in new[] { (Core, parts.Core), (Extended, parts.Extended) })
        {
            await tx.ExecuteAsync("INSERT INTO catalog_contents (revision_id, part, content_sha256) VALUES (@id, @part, @sha) ON CONFLICT (revision_id, part) DO NOTHING", new { id, part, sha = await content.PutAsync(tx, prepared) });
        }
    }

    /// <summary>Der Inhalt als Feld, ohne Kopie, wenn er schon eines ist: Einzelne sind über 90 MB groß.</summary>
    internal static byte[] Bytes(ReadOnlyMemory<byte> memory) =>
        MemoryMarshal.TryGetArray(memory, out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length ? segment.Array : memory.ToArray();

    /// <summary>Wie beim Lesen der Metadaten: Microsoft liefert UTF-16 ohne Marke.</summary>
    private static Encoding EncodingOf(ReadOnlySpan<byte> xml) => xml switch
    {
        [(byte)'<', 0, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        [0, (byte)'<', ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
    };

    private sealed record ExtendedParts(string Extended, string? Language, IReadOnlyList<LocalizedFragment> Texts, IReadOnlyList<EulaFragment> Eulas);

    private sealed class PartRow
    {
        public int RevisionId { get; set; }
        public string ContentSha256 { get; set; } = "";
    }

    private sealed class IdentityRow
    {
        public int RevisionId { get; set; }
        public string UpdateId { get; set; } = "";
        public int Revision { get; set; }
    }
}
