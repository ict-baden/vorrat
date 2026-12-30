// SPDX-License-Identifier: MIT
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vorrat.Core;

/// <summary>Datenordner des Servers mit engen Rechten: nur Dienstkonto, Administratoren und System dürfen hinein.</summary>
public sealed class DataFolder
{
    /// <summary>
    /// Öffnet den Ordner. Einen neuen legt er mit engen Rechten an; bei einem vorhandenen prüft er Besitzer und Rechte, entfernt den Zugriff
    /// allgemeiner Gruppen und lehnt fremde Ordner mit <see cref="Data.ConfigurationException"/> ab.
    /// </summary>
    public DataFolder(string path)
    {
        Root = System.IO.Path.GetFullPath(path);
        if (Directory.Exists(Root)) Access = FolderGuard.Secure(Root);
        else CreatePrivateFolder(Root, inherit: false);
        CreatePrivateFolder(Logs);
        CreatePrivateFolder(Temp);
    }

    /// <summary>Wurzel.</summary>
    public string Root { get; }

    /// <summary>Was an den Rechten des vorhandenen Ordners aufgefallen ist.</summary>
    public FolderAccess Access { get; } = FolderAccess.Fine;

    /// <summary>Protokolldateien.</summary>
    public string Logs => Path("logs");

    /// <summary>Zertifizierungsstelle und Zertifikat des Windows-Zugangs.</summary>
    public string ClientAccess => Path(ClientAccessName);

    /// <summary>Name des Ordners <see cref="ClientAccess"/>.</summary>
    public const string ClientAccessName = "windows-zugang";

    /// <summary>Sicherungen.</summary>
    public string Backups => Path("backup");

    /// <summary>Kurzlebige Arbeitsdateien; was dort länger liegt, verschwindet beim Start.</summary>
    public string Temp => Path("tmp");

    /// <summary>Datei oder Ordner unter der Wurzel; absolute Pfade bleiben, wie sie sind.</summary>
    public string Path(string relative) => System.IO.Path.GetFullPath(relative, Root);

    /// <summary>Vorgabe je Betriebssystem.</summary>
    public static string DefaultPath() => OperatingSystem.IsWindows()
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ICT-Baden", "Vorrat")
        : "/var/lib/ictbaden/vorrat";

    /// <summary>Legt einen Ordner an, den nur das eigene Konto, Administratoren und das System lesen dürfen. Vorhandene bleiben unverändert.</summary>
    /// <param name="path">Der Ordner.</param>
    /// <param name="inherit">Unter Windows die Rechte des Ordners darüber übernehmen, wenn der schon geschützt ist. Der Datenordner selbst legt seine Rechte immer fest.</param>
    public static void CreatePrivateFolder(string path, bool inherit = true)
    {
        if (Directory.Exists(path)) return;
        if (OperatingSystem.IsWindows()) CreateWindowsFolder(path, inherit);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Legt eine leere Datei im Ordner an, die nur das eigene Konto, Administratoren und das System lesen dürfen; eine vorhandene bleibt.</summary>
    public void CreatePrivateIfMissing(string relative)
    {
        var path = Path(relative);
        if (File.Exists(path)) return;
        try
        {
            CreatePrivateFile(path).Dispose();
        }
        catch (IOException) when (File.Exists(path))
        {
            // ein anderer Prozess war schneller
        }
    }

    /// <summary>Schreibt eine Datei, die nur das eigene Konto, Administratoren und das System lesen dürfen (unteilbar ersetzt).</summary>
    public static void WritePrivateFile(string path, byte[] content)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = CreatePrivateFile(temp))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) return CreateWindowsFile(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsFolder(string path, bool inherit)
    {
        // Wie bei Dateien: In einem geschützten Ordner gelten dessen Rechte. Legt ein Administrator „logs“ an (service install), käme das Dienstkonto sonst nicht hinein,
        // und der Dienst bräche beim Start ab, ohne es irgendwo vermerken zu können.
        var parent = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(path));
        if (inherit && parent is not null && Directory.Exists(parent) && FolderGuard.IsPrivate(parent))
        {
            Directory.CreateDirectory(path);
            return;
        }
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in PrivateAccounts())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        security.CreateDirectory(path);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsFile(string path)
    {
        // In einem geschützten Ordner gelten dessen Rechte: Sonst käme das Dienstkonto nicht an Dateien, die ein Administrator auf der Konsole anlegt.
        if (FolderGuard.IsPrivate(System.IO.Path.GetDirectoryName(path)!)) return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in PrivateAccounts()) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Delete, FileShare.None, 4096, FileOptions.None, security);
    }

    [SupportedOSPlatform("windows")]
    internal static IEnumerable<SecurityIdentifier> PrivateAccounts()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new[]
        {
            identity.User,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        }.OfType<SecurityIdentifier>().Distinct().ToList();
    }
}
