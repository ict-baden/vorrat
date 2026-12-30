// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Vorrat.Core.Content;
using Vorrat.Upstream.Metadata;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Transfer;

/// <summary>
/// Ein Paket zum Einlesen: eine Datei, mehrere Teile oder ein ausgepackter Ordner. Alles darin gilt als feindlich. Gelesen wird zuerst nur das unterschriebene
/// Verzeichnis; daraus folgt, was wo stehen muss. Aus dem Paket selbst kommt kein Pfad und keine Größe, der der Server folgt.
/// </summary>
internal sealed class PackageReader
{
    private const int MaxNamed = 20;
    private readonly string? _folder;
    private readonly IReadOnlyList<Segment> _parts;
    private readonly PackageLayout _layout;

    private PackageReader(string name, SignedDocument document, PackageManifest manifest, PackageLayout layout, IReadOnlyList<Segment> parts, string? folder, IReadOnlyList<string> missing)
    {
        Name = name;
        Document = document;
        Manifest = manifest;
        _layout = layout;
        _parts = parts;
        _folder = folder;
        Missing = missing;
    }

    /// <summary>Name für Meldungen.</summary>
    public string Name { get; }

    /// <summary>Unterschriebenes Verzeichnis; die Unterschrift stimmt.</summary>
    public SignedDocument Document { get; }

    public PackageManifest Manifest { get; }

    /// <summary>Fehlende oder zu kurze Teile, höchstens die ersten zwanzig.</summary>
    public IReadOnlyList<string> Missing { get; }

    /// <summary>Größe des ganzen Pakets.</summary>
    public long TotalBytes => _layout.TotalBytes;

    /// <summary>Öffnet ein Paket: Datei, einer seiner Teile oder Ordner. Der Pfad ist schon geprüft (<see cref="TransferFolders.ResolveAsync"/>).</summary>
    public static async Task<PackageReader> OpenAsync(string location, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(location))
            {
                var match = TransferFormat.PartPattern().Match(Path.GetFileName(location));
                return match.Success ? await PackedAsync(Path.GetDirectoryName(location)!, match.Groups["name"].Value, ct) : throw TransferErrors.Unreadable.Error();
            }
            if (File.Exists(Path.Combine(location, TransferFormat.PackageJson))) return await UnpackedAsync(location, ct);
            var names = TransferFolders.PackageFiles(location).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
            return names.Count == 1 ? await PackedAsync(location, names[0], ct) : throw TransferErrors.Unreadable.Error();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not EndOfStreamException)
        {
            throw TransferErrors.FolderUnavailable.Error();
        }
        catch (EndOfStreamException)
        {
            throw TransferErrors.Unreadable.Error();
        }
    }

    private static async Task<PackageReader> PackedAsync(string folder, string name, CancellationToken ct)
    {
        var files = TransferFolders.Parts(folder, name);
        // Bis zum Verzeichnis ist unbekannt, wie viele Teile es gibt: Es zählt, was lückenlos ab dem ersten da ist.
        var first = files.ContainsKey(0) ? [files[0]] : Enumerable.Range(1, files.Count).TakeWhile(files.ContainsKey).Select(i => files[i]).ToList();
        if (first.Count == 0) throw TransferErrors.Incomplete.With(("missing", new[] { TransferFormat.PartName(name, 1, 2) }));
        SignedDocument document;
        await using (var stream = new SegmentStream([.. first.Select(f => Segment.OfFile(f.FullName, f.Length))]))
        {
            try
            {
                document = await SignedDocument.ReadAsync(stream, [TransferFormat.PackageKind], ct);
            }
            catch (EndOfStreamException) when (!files.ContainsKey(0))
            {
                throw TransferErrors.Incomplete.With(("missing", new[] { TransferFormat.PartName(name, first.Count + 1, 2) }));
            }
        }
        var manifest = document.Checked(PackageManifest.Parse(document.Json));
        var layout = PackageLayout.Of(document.Head().Length, manifest);
        var count = layout.PartCount(manifest.PartBytes);
        if (count > TransferFormat.MaxParts) throw TransferErrors.Unreadable.Error();
        var missing = new List<string>();
        var parts = new List<Segment>();
        for (var number = 1; number <= count; number++)
        {
            var length = layout.Part(number, manifest.PartBytes).Length;
            if (files.TryGetValue(count == 1 ? 0 : number, out var file) && file.Length == length) parts.Add(Segment.OfFile(file.FullName, length));
            else if (missing.Count < MaxNamed) missing.Add(TransferFormat.PartName(name, number, (int)count));
        }
        return new PackageReader(name, document, manifest, layout, missing.Count == 0 ? parts : [], null, missing);
    }

    private static async Task<PackageReader> UnpackedAsync(string folder, CancellationToken ct)
    {
        var time = 0L;
        var document = SignedDocument.Verified(TransferFormat.PackageKind, await SmallAsync(TransferFormat.PackageJson, TransferFormat.MaxDocument), await SmallAsync(TransferFormat.PackageSignature, 80), await SmallAsync(TransferFormat.KeyFile, 400), time);
        var manifest = document.Checked(PackageManifest.Parse(document.Json));
        foreach (var part in new[] { TransferFormat.MetadataFolder, TransferFormat.ContentFolder })
        {
            if (TransferFolders.IsLink(Path.Combine(folder, part.TrimEnd('/')))) throw TransferErrors.FolderUnavailable.Error();
        }
        var missing = manifest.Files.Where(f => f.Size > 0 && !(TransferFolders.IsPlainFile(PathOf(folder, f)) && new FileInfo(PathOf(folder, f)).Length == f.Size)).Select(f => f.Name).Take(MaxNamed).ToList();
        return new PackageReader(Path.GetFileName(folder), document, manifest, PackageLayout.Of(document.Head().Length, manifest), [], folder, missing);

        async Task<byte[]> SmallAsync(string name, int max)
        {
            var path = Path.Combine(folder, name);
            if (!TransferFolders.IsPlainFile(path) || new FileInfo(path).Length > max) throw TransferErrors.Unreadable.Error();
            await using var stream = Segment.OpenFile(path);
            var bytes = new byte[Math.Min(stream.Length, max)];
            await stream.ReadExactlyAsync(bytes, ct);
            return bytes;
        }
    }

    /// <summary>Inhalt einer Datei, noch ungeprüft.</summary>
    public Stream Open(int index)
    {
        var file = Manifest.Files[index];
        if (file.Size == 0) return Stream.Null;
        return _folder is null ? new SegmentStream(_parts, _layout.Offsets[index], file.Size) : new SegmentStream([Segment.OfFile(PathOf(_folder, file), file.Size)]);
    }

    /// <summary>
    /// Liest das ganze Paket einmal und prüft: jeden Kopfblock, jede Prüfsumme aus dem unterschriebenen Verzeichnis, jede Kennung im XML und bei Update-Dateien Größe,
    /// SHA-1 und SHA-256 aus Microsofts Metadaten. Jede Abweichung ist ein Fehler, auch eine Datei, die kein Update nennt.
    /// </summary>
    /// <param name="known">Dateien aus Metadaten, die der Server schon hat, für Pakete mit nur den fehlenden Teilen.</param>
    /// <param name="progress">Bekommt die Zahl der gelesenen Bytes.</param>
    /// <param name="ct">Abbruch.</param>
    /// <returns>Beschreibung der Update-Dateien nach SHA-256.</returns>
    public async Task<IReadOnlyDictionary<string, ContentDescription>> VerifyAsync(Func<Task<IReadOnlyList<ContentDescription>>> known, Func<long, Task> progress, CancellationToken ct)
    {
        var descriptions = new Dictionary<string, ContentDescription>(StringComparer.Ordinal);
        var buffer = new byte[1024 * 1024];
        // Metadaten zuerst: Sie sagen, wie die Dateien aussehen müssen.
        foreach (var index in OfKind(PackageFileKind.Metadata))
        {
            await HeaderAsync(index, ct);
            var metadata = Parse(index, await BytesAsync(index, ct), ct);
            foreach (var file in metadata.Files.Concat(metadata.EulaFiles.Select(e => e.File)).Where(f => f is { Sha256: not null, IsEncrypted: false })) Describe(new ContentDescription(file.Sha256!, file.Sha1, file.Size, file.Name), index);
            await progress(Manifest.Files[index].Size);
        }
        foreach (var index in OfKind(PackageFileKind.Source))
        {
            await HeaderAsync(index, ct);
            await BytesAsync(index, ct);
            await progress(Manifest.Files[index].Size);
        }
        var contents = OfKind(PackageFileKind.Content).ToList();
        if (contents.Any(i => !descriptions.ContainsKey(Manifest.Files[i].Sha256)))
        {
            foreach (var file in await known()) descriptions.TryAdd(file.Sha256, file);
        }
        foreach (var index in contents)
        {
            var file = Manifest.Files[index];
            if (!descriptions.TryGetValue(file.Sha256, out var expected) || expected.Size != file.Size) throw Corrupt(index);
            await HeaderAsync(index, ct);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            await using var stream = Open(index);
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                sha1.AppendData(buffer, 0, read);
                await progress(read);
            }
            if (Convert.ToHexStringLower(sha256.GetCurrentHash()) != file.Sha256 || Convert.ToHexStringLower(sha1.GetCurrentHash()) != expected.Sha1) throw Corrupt(index);
        }
        return descriptions;

        void Describe(ContentDescription file, int index)
        {
            if (!descriptions.TryAdd(file.Sha256, file) && descriptions[file.Sha256] is var other && (other.Sha1 != file.Sha1 || other.Size != file.Size)) throw Corrupt(index);
        }
    }

    /// <summary>Liest eine kleinere Datei ganz und prüft sie noch einmal: Ein Datenträger kann seit der Prüfung getauscht sein.</summary>
    public async Task<byte[]> BytesAsync(int index, CancellationToken ct)
    {
        var file = Manifest.Files[index];
        var bytes = new byte[file.Size];
        await using var stream = Open(index);
        await stream.ReadExactlyAsync(bytes, ct);
        return Convert.ToHexStringLower(SHA256.HashData(bytes)) == file.Sha256 ? bytes : throw Corrupt(index);
    }

    /// <summary>Plätze aller Dateien einer Art.</summary>
    public IEnumerable<int> OfKind(PackageFileKind kind) => Enumerable.Range(0, Manifest.Files.Count).Where(i => PackageManifest.KindOf(Manifest.Files[i]) == kind);

    public UpdateIdentity IdentityOf(int index) => PackageManifest.IdentityOf(Manifest.Files[index])!.Value;

    public ApiException Corrupt(int index) => TransferErrors.FileCorrupt.With(("file", Manifest.Files[index].Name));

    private UpdateMetadata Parse(int index, byte[] xml, CancellationToken ct)
    {
        try
        {
            var metadata = UpdateMetadataParser.Parse(xml, ct: ct);
            if (metadata.Identity == IdentityOf(index)) return metadata;
        }
        catch (UpdateMetadataException)
        {
            // unten einheitlich gemeldet
        }
        throw Corrupt(index);
    }

    private async Task HeaderAsync(int index, CancellationToken ct)
    {
        if (_folder is not null) return;
        var header = new byte[Tar.Block];
        await using var stream = new SegmentStream(_parts, _layout.Offsets[index] - Tar.Block, Tar.Block);
        await stream.ReadExactlyAsync(header, ct);
        if (!header.AsSpan().SequenceEqual(Tar.Header(Manifest.Files[index].Name, Manifest.Files[index].Size, Document.UnixSeconds))) throw Corrupt(index);
    }

    private static string PathOf(string folder, PackageFile file) => Path.Combine([folder, .. file.Name.Split('/')]);
}
