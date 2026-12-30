// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Vorrat.Core.Data;
using Vorrat.Core.Sync;

namespace Vorrat.Core.Content;

/// <summary>Freier Platz an einem Ort; Tests setzen eigene Zahlen ein.</summary>
/// <param name="Free">Freie Bytes zu einem vorhandenen Ordner; <c>null</c>, wenn das Betriebssystem sie nicht nennt.</param>
internal sealed record DiskSpace(Func<string, long?> Free)
{
    /// <summary>Vom Betriebssystem, unter Windows auch für Netzlaufwerke ohne Buchstaben.</summary>
    public static DiskSpace System { get; } = new(static path =>
    {
        if (OperatingSystem.IsWindows()) return GetDiskFreeSpaceEx(path, out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
        try
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}

/// <summary>Weckt den <see cref="ContentWorker"/>.</summary>
internal sealed class ContentSignal
{
    /// <summary>Signal.</summary>
    public WorkSignal Work { get; } = new();
}

/// <summary>
/// Der Ordner mit den Update-Dateien: <c>ab/cd/abcd…</c>, benannt nach SHA-256. Eine Kennzeichnungsdatei in der Wurzel verrät, ob es wirklich dieser Ordner ist: Ist
/// eine Platte nicht eingehängt, liegt an ihrer Stelle oft ein leerer Ordner, und der Server lüde sonst alles noch einmal auf die falsche Platte.
/// </summary>
internal sealed class ContentFolder(VorratOptions options, DataFolder data, DiskSpace disk, Db db)
{
    /// <summary>Kennzeichnungsdatei.</summary>
    public const string MarkerFile = "vorrat-inhalt.txt";

    /// <summary>Endung unfertiger Downloads, siehe <see cref="Upstream.Content.ContentRequest.TargetPath"/>.</summary>
    public const string PartExtension = ".part";

    /// <summary>Endung von Dateien, die gerade aus einem Paket kommen.</summary>
    public const string TempExtension = ".tmp";

    /// <summary>Wurzel.</summary>
    public string Root { get; } = data.Path(options.ContentFolder);

    /// <summary>Der Ordner ist da und als der richtige gekennzeichnet.</summary>
    public bool IsPresent => File.Exists(Path.Combine(Root, MarkerFile));

    /// <summary>Freie Bytes; ohne Auskunft gilt der Platz als ausreichend.</summary>
    public long FreeBytes => (Directory.Exists(Root) ? disk.Free(Root) : disk.Free(data.Root)) ?? long.MaxValue / 1024;

    /// <summary>Pfad einer Datei. Nimmt nur eine Prüfsumme an, nie einen Namen von außen.</summary>
    public string PathOf(string sha256) =>
        IsHash(sha256, 64) ? Path.Combine(Root, sha256[..2], sha256[2..4], sha256) : throw new ArgumentException("Keine gültige Prüfsumme.", nameof(sha256));

    /// <summary>Prüfsumme in Kleinbuchstaben mit dieser Zahl von Zeichen.</summary>
    public static bool IsHash(string? text, int length) => text?.Length == length && text.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>
    /// Stellt sicher, dass der Ordner benutzbar ist, und legt ihn beim ersten Mal an. Fehlt er, obwohl es schon Dateien gab, wird nichts angelegt:
    /// <see cref="ContentErrors.FolderUnavailable"/>.
    /// </summary>
    public async Task EnsureAsync(CancellationToken ct)
    {
        if (IsPresent) return;
        if (await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE state = 'ready'"), ct) > 0) throw ContentErrors.FolderUnavailable.Error();
        try
        {
            DataFolder.CreatePrivateFolder(Root);
            await File.WriteAllTextAsync(Path.Combine(Root, MarkerFile), "Update-Dateien von Vorrat. Diese Datei kennzeichnet den Ordner und muss hier bleiben.\nUpdate files of Vorrat. This file marks the folder and has to stay here.\n", ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(ex);
        }
    }

    /// <summary>
    /// Hinweis nach dem Zurückspielen einer Sicherung: Update-Dateien gehören nicht dazu, und ohne den gekennzeichneten Ordner lädt und übernimmt der Server keine, weil auch nur
    /// eine Platte fehlen könnte. <c>null</c>, wenn der Ordner da ist oder es keine Dateien gab.
    /// </summary>
    public async Task<string?> RestoreNoteAsync(CancellationToken ct = default)
    {
        if (IsPresent || await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE state = 'ready'"), ct) is not (> 0 and var count)) return null;
        return $"Achtung: Die {count} Update-Dateien gehören nicht zur Sicherung, und hier fehlt ihr Ordner mit der Kennzeichnung: {Path.Combine(Root, MarkerFile)}\n"
            + "  Gibt es sie noch: vor dem Start die Platte anschließen oder den Ordner zurücklegen.\n"
            + $"  Sind sie verloren: den Ordner {Root} mit einer leeren Datei „{MarkerFile}“ anlegen, beides für das Konto des Dienstes beschreibbar. Der Server merkt dann beim Start, was fehlt, und lädt es neu.\n"
            + "  Ohne Netz braucht der Absender der Pakete danach eine neue Bestandsliste dieses Servers. Bis dahin bekommen die Rechner keine Updates.";
    }

    /// <summary>Fehler mit der Ursache für das Protokoll.</summary>
    public static ApiException Unavailable(Exception inner) => new(ContentErrors.FolderUnavailable.Status, ContentErrors.FolderUnavailable.Code, ContentErrors.FolderUnavailable.Key, null, inner);
}
