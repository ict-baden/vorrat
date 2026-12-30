// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Content;

/// <summary>Eine Datei, die ein Rechner bekommen darf.</summary>
/// <param name="Path">Vollständiger Pfad.</param>
/// <param name="Size">Größe.</param>
/// <param name="Sha256">Prüfsumme, zugleich Kennzeichen des Inhalts.</param>
/// <param name="ReadyAt">Seit wann sie da ist; auf allen Knoten gleich.</param>
internal sealed record DeliverableFile(string Path, long Size, string Sha256, DateTimeOffset ReadyAt);

/// <summary>
/// Entscheidet, welche Dateien der Windows-Zugang herausgibt: fertige, die zu einem freigegebenen Update gehören. Wer fragt, ist unbekannt; für ihn sehen alle übrigen
/// aus, als gäbe es sie nicht.
/// </summary>
internal sealed class ContentDelivery(Db db, ContentRelease release, ContentFolder folder)
{
    private readonly Lock _gate = new();
    private (ContentRelease.Basis Basis, Task<HashSet<string>> Files)? _allowed;

    /// <summary>Datei zu einem SHA-1 oder <c>null</c>.</summary>
    public async Task<DeliverableFile?> FindAsync(string sha1, CancellationToken ct)
    {
        if (!release.IsKnown) return null;
        var (row, basis) = await db.ReadAsync(async r => (await r.FirstAsync<ContentRow>("SELECT sha256, size, ready_at FROM content_files WHERE sha1 = @sha1 AND state = 'ready'", new { sha1 }), await release.BasisAsync(r)), ct);
        if (row is null || !(await AllowedAsync(basis).WaitAsync(ct)).Contains(row.Sha256)) return null;
        return new DeliverableFile(folder.PathOf(row.Sha256), row.Size, row.Sha256, row.ReadyAt!.Value);
    }

    /// <summary>Rechnet einmal je Stand der Freigaben und des Katalogs; wer dazwischen fragt, wartet auf dasselbe Ergebnis.</summary>
    private Task<HashSet<string>> AllowedAsync(ContentRelease.Basis basis)
    {
        lock (_gate)
        {
            if (_allowed is { } known && known.Basis == basis && !known.Files.IsFaulted) return known.Files;
            var files = Task.Run(async () => (await db.SnapshotAsync(release.NeededAsync, CancellationToken.None)).Keys.ToHashSet(StringComparer.Ordinal));
            _allowed = (basis, files);
            return files;
        }
    }
}
