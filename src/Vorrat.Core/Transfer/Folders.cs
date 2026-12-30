// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Transfer;

/// <summary>Ein erlaubter Ordner.</summary>
/// <param name="Path">Pfad auf dem Server.</param>
/// <param name="Available">Zurzeit erreichbar; ein Datenträger kann fehlen.</param>
/// <param name="FreeBytes">Freier Platz, falls bekannt.</param>
/// <param name="FileSystem">Dateisystem, falls bekannt.</param>
/// <param name="MaxFileBytes">Größte mögliche Datei: 4 GiB auf FAT32, sonst <c>null</c>. Größere Pakete werden dann von selbst geteilt.</param>
/// <param name="Packages">Darin gefundene Pakete, ungeprüft.</param>
public sealed record TransferFolder(string Path, bool Available, long? FreeBytes, string? FileSystem, long? MaxFileBytes, IReadOnlyList<FoundPackage> Packages);

/// <summary>Ein gefundenes Paket, nur nach Dateinamen.</summary>
/// <param name="Location">Angabe zum Einlesen.</param>
/// <param name="Name">Name.</param>
/// <param name="Files">Zahl der Teile; 0 bei einem ausgepackten Paket.</param>
/// <param name="Bytes">Größe der Teile zusammen.</param>
/// <param name="ModifiedAt">Zuletzt geändert.</param>
public sealed record FoundPackage(string Location, string Name, int Files, long Bytes, DateTimeOffset ModifiedAt);

/// <summary>
/// Ordner, in die der Server Pakete schreibt und aus denen er liest. Ein Datenträger kann von irgendwem stammen: Verweise darauf (Symlinks) führen nie aus dem
/// erlaubten Ordner hinaus, weil der Server keinem folgt.
/// </summary>
internal sealed class TransferFolders(ISettings settings)
{
    private const int MaxFound = 200;
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public async Task<IReadOnlyList<TransferFolder>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.TransferExport)) access.Require(Permissions.TransferImport);
        var folders = (await settings.GetAsync<TransferSettings>(ct)).Folders;
        return await Task.Run(() => folders.Select(folder =>
        {
            try
            {
                var path = Path.GetFullPath(folder);
                if (!Directory.Exists(path)) return new TransferFolder(folder, false, null, null, null, []);
                var disk = Disk(path);
                return new TransferFolder(folder, true, disk.Free, disk.Format, disk.MaxFile, access.Has(Permissions.TransferImport) ? Find(path) : []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new TransferFolder(folder, false, null, null, null, []);
            }
        }).ToList(), ct);
    }

    /// <summary>
    /// Prüft eine Angabe von außen: vorhanden, unter einem erlaubten Ordner, auf dem Weg dorthin kein Verweis. <paramref name="any"/> verzichtet auf die erlaubten Ordner, siehe
    /// <see cref="ExportInput.AnyFolder"/>.
    /// </summary>
    public async Task<string> ResolveAsync(string? path, CancellationToken ct, bool any = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path)) throw TransferErrors.FolderUnavailable.Error();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (any) return !IsLink(full) && (Directory.Exists(full) || File.Exists(full)) ? full : throw TransferErrors.FolderUnavailable.Error();
        foreach (var folder in (await settings.GetAsync<TransferSettings>(ct)).Folders)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var inside = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!full.Equals(root, Comparison) && !full.StartsWith(inside, Comparison)) continue;
            for (var at = full; at.Length > root.Length; at = Path.GetDirectoryName(at)!)
            {
                if (IsLink(at)) throw TransferErrors.FolderUnavailable.Error();
            }
            if (Directory.Exists(full) || File.Exists(full)) return full;
        }
        throw TransferErrors.FolderUnavailable.Error();
    }

    /// <summary>Platz und Grenzen eines Datenträgers. Netzlaufwerke unter Windows nennen beides nicht.</summary>
    public static (long? Free, string? Format, long? MaxFile) Disk(string path)
    {
        try
        {
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : path);
            var format = drive.DriveFormat;
            return (drive.AvailableFreeSpace, format, format.ToUpperInvariant() is "VFAT" or "MSDOS" or "FAT" or "FAT32" ? TransferFormat.Fat32Limit : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, null, null);
        }
    }

    /// <summary>Fehler mit gerundeten Angaben: gebraucht wird eher zu viel, frei eher zu wenig genannt.</summary>
    public static ApiException Full(long needed, long free) => TransferErrors.FolderFull.With(("needed", (needed + (1 << 20) - 1) >> 20), ("free", Math.Max(0, free) >> 20));

    /// <summary>Verweis statt Datei oder Ordner, auch ein ins Leere führender.</summary>
    public static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    /// <summary>Eine gewöhnliche Datei mit Inhalt. Geräte und Leitungen haben keine Größe; sie zu öffnen, könnte den Server anhalten.</summary>
    public static bool IsPlainFile(string path)
    {
        var file = new FileInfo(path);
        return file is { Exists: true, LinkTarget: null, Length: > 0 };
    }

    /// <summary>Teile eines Pakets im selben Ordner nach Nummer; 0 bei einer einzelnen Datei.</summary>
    public static IReadOnlyDictionary<int, FileInfo> Parts(string folder, string name)
    {
        var parts = new Dictionary<int, FileInfo>();
        foreach (var file in PackageFiles(folder).Where(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.File.Name, StringComparer.Ordinal)) parts.TryAdd(file.Number, file.File);
        return parts;
    }

    public static IEnumerable<(string Name, int Number, FileInfo File)> PackageFiles(string folder) =>
        from file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).Take(10_000)
        let match = TransferFormat.PartPattern().Match(file.Name)
        where match.Success && IsPlainFile(file.FullName)
        select (match.Groups["name"].Value, match.Groups["number"].Success ? int.Parse(match.Groups["number"].ValueSpan, System.Globalization.CultureInfo.InvariantCulture) : 0, file);

    /// <summary>Sucht im Ordner und eine Ebene darunter.</summary>
    private static List<FoundPackage> Find(string root)
    {
        var found = new List<FoundPackage>();
        var below = new DirectoryInfo(root).EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System }).Where(d => d.LinkTarget is null).Take(1000);
        foreach (var folder in below.Select(d => d.FullName).Prepend(root))
        {
            try
            {
                var manifest = new FileInfo(Path.Combine(folder, TransferFormat.PackageJson));
                if (manifest is { Exists: true, LinkTarget: null }) found.Add(new FoundPackage(folder, Path.GetFileName(folder), 0, 0, manifest.LastWriteTimeUtc));
                found.AddRange(PackageFiles(folder).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(g =>
                    new FoundPackage(g.OrderBy(f => f.Number).First().File.FullName, g.Key, g.Count(), g.Sum(f => f.File.Length), g.Max(f => f.File.LastWriteTimeUtc))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ordner eines Datenträgers, den dieses Konto nicht lesen darf
            }
            if (found.Count >= MaxFound) break;
        }
        return [.. found.OrderByDescending(f => f.ModifiedAt).Take(MaxFound)];
    }
}
