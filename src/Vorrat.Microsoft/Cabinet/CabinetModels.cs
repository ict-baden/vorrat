// SPDX-License-Identifier: MIT
namespace Vorrat.Upstream.Cabinet;

/// <summary>Packverfahren eines Ordners in einem Cabinet.</summary>
public enum CabinetCompression
{
    /// <summary>Unkomprimiert.</summary>
    Stored = 0,

    /// <summary>MSZIP (Deflate in Blöcken).</summary>
    MsZip = 1,

    /// <summary>LZX.</summary>
    Lzx = 3,
}

/// <summary>Grenzen beim Lesen eines Cabinets. Sie gelten, bevor Speicher belegt wird.</summary>
public sealed record CabinetLimits
{
    /// <summary>Vorgabe.</summary>
    public static CabinetLimits Default { get; } = new();

    /// <summary>Größtes Cabinet in Bytes.</summary>
    public long MaxCabinetBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>So viele Bytes darf ein Ordner höchstens ergeben. Das größte bekannte Update-XML misst entpackt rund 90 MB.</summary>
    public long MaxFolderBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Höchstzahl der Dateien.</summary>
    public int MaxFiles { get; init; } = 4096;

    /// <summary>Höchstzahl der Ordner.</summary>
    public int MaxFolders { get; init; } = 256;
}

/// <summary>Eine Datei in einem Cabinet.</summary>
/// <param name="Name">Name, wie er im Cabinet steht. Ungeprüft: nicht als Pfad verwenden.</param>
/// <param name="Size">Größe entpackt.</param>
/// <param name="FolderIndex">Ordner, in dem die Datei gepackt ist.</param>
/// <param name="FolderOffset">Beginn im entpackten Ordner.</param>
/// <param name="Compression">Packverfahren des Ordners.</param>
public sealed record CabinetEntry(string Name, int Size, int FolderIndex, int FolderOffset, CabinetCompression Compression);

/// <summary>Das Cabinet ist beschädigt, sprengt eine Grenze oder nutzt etwas, das hier nicht gelesen wird.</summary>
public sealed class CabinetException : Exception
{
    /// <summary>Mit Begründung.</summary>
    public CabinetException(string message) : base(message) { }

    /// <summary>Mit Begründung und Ursache.</summary>
    public CabinetException(string message, Exception inner) : base(message, inner) { }
}
