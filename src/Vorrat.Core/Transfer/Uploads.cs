// SPDX-License-Identifier: MIT
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Transfer;

/// <summary>Eine Datei, die hochgeladen werden soll.</summary>
/// <param name="Name">Dateiname, <c>….vorrat</c>.</param>
/// <param name="Size">Größe.</param>
public sealed record UploadFileInput(string? Name, long Size);

/// <summary>Ankündigung.</summary>
/// <param name="Files">Alle Teile des Pakets.</param>
public sealed record UploadInput(IReadOnlyList<UploadFileInput>? Files);

/// <summary>Stand einer Datei.</summary>
/// <param name="Name">Dateiname.</param>
/// <param name="Size">Größe.</param>
/// <param name="Received">So viele Bytes sind da; hier geht es weiter.</param>
public sealed record UploadFileState(string Name, long Size, long Received);

/// <summary>Stand eines Uploads.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Files">Dateien in der angekündigten Reihenfolge; ihr Platz (ab 0) steht in der Adresse beim Hochladen.</param>
/// <param name="Complete">Alles da.</param>
public sealed record UploadState(string Id, IReadOnlyList<UploadFileState> Files, bool Complete);

/// <summary>
/// Hochgeladene Pakete, in Stücken und nach einer Unterbrechung fortsetzbar. Sie liegen beim Speicher der Update-Dateien, weil sie ähnlich groß sind, in einem eigenen
/// Ordner; mehrere Knoten teilen ihn. Was da liegt, ist ungeprüft.
/// </summary>
internal sealed class TransferUploads(VorratOptions options, DataFolder data)
{
    /// <summary>Name des Ordners.</summary>
    public const string FolderName = "uebergabe";

    /// <summary>So viele Uploads dürfen zugleich liegen.</summary>
    public const int MaxOpen = 5;

    /// <summary>So lange bleibt ein Upload, an dem sich nichts tut.</summary>
    public static readonly TimeSpan Abandoned = TimeSpan.FromDays(7);

    private const string StateFile = "upload.json";
    private const long KeepFree = 1L << 30;

    private string Root => Path.Combine(data.Path(options.ContentFolder), FolderName);

    public UploadState Create(IAccess access, UploadInput input)
    {
        access.Require(Permissions.TransferImport);
        var validation = new Validation();
        var files = input.Files ?? [];
        if (files.Count == 0) validation.Add("files", "common.required");
        if (files.Count > TransferFormat.MaxParts) validation.Add("files", "common.tooMany", ("max", TransferFormat.MaxParts));
        for (var i = 0; i < files.Count && validation.Ok; i++)
        {
            if (files[i]?.Name is not { } name || !TransferFormat.PartPattern().IsMatch(name)) validation.Add($"files[{i}].name", "transfer.fileNameInvalid");
            else if (files.Take(i).Any(f => name.Equals(f.Name, StringComparison.OrdinalIgnoreCase))) validation.Add($"files[{i}].name", "common.nameTaken");
            else validation.Range($"files[{i}].size", files[i].Size, 1, TransferFormat.MaxContent);
        }
        validation.ThrowIfInvalid();

        try
        {
            data.CreateFolder(data.Path(options.ContentFolder));
            data.CreateFolder(Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ContentFolder.Unavailable(ex);
        }
        if (Directory.GetDirectories(Root).Length >= MaxOpen) throw CommonErrors.TooManyRequests.Error();
        var needed = files.Sum(f => f.Size);
        if (TransferFolders.Disk(Root).Free is { } free && free - KeepFree < needed) throw TransferFolders.Full(needed, free - KeepFree);
        var id = Ids.New();
        data.CreateFolder(FolderOf(id));
        DataFolder.WritePrivateFile(Path.Combine(FolderOf(id), StateFile), TransferFormat.Write(files.Select(f => new Announced(f.Name!, f.Size)).ToList()));
        return Get(access, id);
    }

    public UploadState Get(IAccess access, string id)
    {
        access.Require(Permissions.TransferImport);
        var files = Load(id).Select(f => new UploadFileState(f.Name, f.Size, Received(id, f.Name))).ToList();
        return new UploadState(id, files, files.All(f => f.Received == f.Size));
    }

    /// <summary>Hängt ein Stück an. <paramref name="offset"/> muss der bisherigen Länge entsprechen; sonst 409, und der Aufrufer fragt den Stand ab.</summary>
    public async Task<UploadFileState> AppendAsync(IAccess access, string id, int index, long offset, Stream content, CancellationToken ct)
    {
        access.Require(Permissions.TransferImport);
        var files = Load(id);
        if (index < 0 || index >= files.Count) throw CommonErrors.NotFound.Error();
        var file = files[index];
        var path = Path.Combine(FolderOf(id), file.Name);
        try
        {
            await using var target = new FileStream(path, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.Asynchronous });
            if (target.Length != offset) throw CommonErrors.Changed.Error();
            target.Position = offset;
            var buffer = new byte[256 * 1024];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                if (target.Position + read > file.Size) throw CommonErrors.TooLarge.Error();
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            Directory.SetLastWriteTimeUtc(FolderOf(id), DateTime.UtcNow);
            return new UploadFileState(file.Name, file.Size, target.Length);
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException && IsShared(ex))
        {
            throw CommonErrors.Changed.Error(); // ein zweites Stück für dieselbe Datei ist noch unterwegs
        }
    }

    /// <summary>Ordner eines vollständigen Uploads zum Einlesen.</summary>
    public string Complete(IAccess access, string id)
    {
        var state = Get(access, id);
        if (!state.Complete) throw TransferErrors.Incomplete.With(("missing", state.Files.Where(f => f.Received != f.Size).Select(f => f.Name).ToList()));
        return FolderOf(id);
    }

    public void Delete(IAccess access, string id)
    {
        access.Require(Permissions.TransferImport);
        Load(id);
        Remove(id);
    }

    /// <summary>Entfernt einen Upload; ein schon fehlender ist kein Fehler.</summary>
    public void Remove(string id)
    {
        if (Ids.IsValid(id) && Directory.Exists(FolderOf(id))) Directory.Delete(FolderOf(id), recursive: true);
    }

    /// <summary>Entfernt liegengebliebene Uploads.</summary>
    public int Clean()
    {
        if (!Directory.Exists(Root)) return 0;
        var old = Directory.GetDirectories(Root).Where(d => Ids.IsValid(Path.GetFileName(d)) && Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow - Abandoned).ToList();
        foreach (var folder in old) Directory.Delete(folder, recursive: true);
        return old.Count;
    }

    private string FolderOf(string id) => Path.Combine(Root, id);

    private long Received(string id, string name) => new FileInfo(Path.Combine(FolderOf(id), name)) is { Exists: true } file ? file.Length : 0;

    private List<Announced> Load(string id)
    {
        var path = Path.Combine(FolderOf(Ids.IsValid(id) ? id : throw CommonErrors.NotFound.Error()), StateFile);
        return File.Exists(path) ? VorratJson.Read<List<Announced>>(File.ReadAllText(path)) ?? [] : throw CommonErrors.NotFound.Error();
    }

    /// <summary>Die Datei ist gerade offen: unter Windows eine Sperre, unter Linux die Sperre, die .NET dort nachbildet.</summary>
    private static bool IsShared(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33 or 11 or 35;

    private sealed record Announced(string Name, long Size);
}
