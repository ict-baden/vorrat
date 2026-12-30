// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;

namespace Vorrat.Upstream.Cabinet;

/// <summary>
/// Liest Cabinets nach MS-CAB: unkomprimiert, MSZIP und LZX, im Speicher und ohne fremde Programme. Der Aufbau und alle Längen werden beim
/// Öffnen geprüft, die Prüfsummen beim Entpacken. Geteilte Cabinets und Quantum werden abgelehnt.
/// </summary>
public sealed class CabinetReader
{
    /// <summary>So viele Bytes ergibt ein Datenblock höchstens.</summary>
    internal const int BlockSize = 32768;

    private const int FlagPrevious = 1, FlagNext = 2, FlagReserve = 4;
    private const int AttributeUtf8Name = 0x80;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly Folder[] _folders;
    private readonly int _blockReserve;

    private CabinetReader(ReadOnlyMemory<byte> data, Folder[] folders, int blockReserve, CabinetEntry[] entries)
    {
        _data = data;
        _folders = folders;
        _blockReserve = blockReserve;
        Entries = entries;
    }

    /// <summary>Dateien in der Reihenfolge des Verzeichnisses.</summary>
    public IReadOnlyList<CabinetEntry> Entries { get; }

    /// <summary>Öffnet ein Cabinet im Speicher. Der Inhalt darf danach nicht verändert werden.</summary>
    /// <exception cref="CabinetException">Kein lesbares Cabinet oder eine Grenze ist überschritten.</exception>
    public static CabinetReader Open(ReadOnlyMemory<byte> data, CabinetLimits? limits = null)
    {
        limits ??= CabinetLimits.Default;
        if (data.Length > limits.MaxCabinetBytes) throw new CabinetException($"Cabinet größer als {limits.MaxCabinetBytes} Bytes.");
        var span = data.Span;
        if (span.Length < 36 || !span[..4].SequenceEqual("MSCF"u8)) throw new CabinetException("Kein Cabinet.");

        var size = BinaryPrimitives.ReadUInt32LittleEndian(span[8..]);
        if (size < 36 || size > span.Length) throw new CabinetException("Größenangabe des Cabinets stimmt nicht.");
        data = data[..(int)size]; // dahinter darf eine Signatur stehen
        span = data.Span;

        var filesAt = BinaryPrimitives.ReadUInt32LittleEndian(span[16..]);
        if (span[25] != 1) throw new CabinetException($"Unbekannte Cabinet-Fassung {span[25]}.{span[24]}.");
        int folderCount = U16(span, 26), fileCount = U16(span, 28), flags = U16(span, 30);
        if ((flags & (FlagPrevious | FlagNext)) != 0) throw new CabinetException("Geteilte Cabinets werden nicht gelesen.");
        if (folderCount > limits.MaxFolders) throw new CabinetException($"Mehr als {limits.MaxFolders} Ordner.");
        if (fileCount > limits.MaxFiles) throw new CabinetException($"Mehr als {limits.MaxFiles} Dateien.");

        int position = 36, folderReserve = 0, blockReserve = 0;
        if ((flags & FlagReserve) != 0)
        {
            Need(span, position, 4);
            folderReserve = span[position + 2];
            blockReserve = span[position + 3];
            position += 4 + U16(span, position);
        }

        var folders = new Folder[folderCount];
        for (var i = 0; i < folderCount; i++)
        {
            Need(span, position, 8);
            folders[i] = ReadFolder(span, position, blockReserve, limits);
            position += 8 + folderReserve;
        }
        return new CabinetReader(data, folders, blockReserve, ReadEntries(span, filesAt, fileCount, folders));
    }

    /// <summary>Liest ein Cabinet aus einem Strom, höchstens bis zur Grenze, und öffnet es.</summary>
    /// <exception cref="CabinetException">Kein lesbares Cabinet oder eine Grenze ist überschritten.</exception>
    public static CabinetReader Open(Stream stream, CabinetLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        limits ??= CabinetLimits.Default;
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        for (int read; (read = stream.Read(buffer)) > 0;)
        {
            if (copy.Length + read > limits.MaxCabinetBytes) throw new CabinetException($"Cabinet größer als {limits.MaxCabinetBytes} Bytes.");
            copy.Write(buffer, 0, read);
        }
        return Open(copy.GetBuffer().AsMemory(0, (int)copy.Length), limits);
    }

    /// <summary>Entpackt ein Cabinet, das genau eine Datei enthält, wie es Microsoft für gepackte Metadaten benutzt.</summary>
    /// <exception cref="CabinetException">Kein lesbares Cabinet oder nicht genau eine Datei.</exception>
    public static byte[] ExtractSingle(ReadOnlyMemory<byte> data, CabinetLimits? limits = null, CancellationToken ct = default)
    {
        var cabinet = Open(data, limits);
        if (cabinet.Entries.Count != 1) throw new CabinetException($"Eine Datei erwartet, {cabinet.Entries.Count} gefunden.");
        return cabinet.Extract(cabinet.Entries[0], ct);
    }

    /// <summary>Entpackt eine Datei. Dafür wird ihr Ordner von vorn bis zu ihrem Ende gelesen; für viele Dateien ist <see cref="ExtractAll"/> schneller.</summary>
    /// <exception cref="CabinetException">Prüfsumme falsch oder Daten beschädigt.</exception>
    public byte[] Extract(CabinetEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Entries.Contains(entry)) throw new ArgumentException("Der Eintrag gehört nicht zu diesem Cabinet.", nameof(entry));
        if (entry.Size == 0) return [];
        var folder = Decode(entry.FolderIndex, entry.FolderOffset + entry.Size, ct);
        return entry.FolderOffset == 0 && entry.Size == folder.Length ? folder : folder.AsSpan(entry.FolderOffset, entry.Size).ToArray();
    }

    /// <summary>Entpackt alle Dateien, jeden Ordner nur einmal. Der übergebene Speicher gilt nur während des Aufrufs.</summary>
    /// <exception cref="CabinetException">Prüfsumme falsch oder Daten beschädigt.</exception>
    public void ExtractAll(Action<CabinetEntry, ReadOnlyMemory<byte>> target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var group in Entries.GroupBy(e => e.FolderIndex))
        {
            var folder = Decode(group.Key, _folders[group.Key].Size, ct);
            foreach (var entry in group) target(entry, folder.AsMemory(entry.FolderOffset, entry.Size));
        }
    }

    private static Folder ReadFolder(ReadOnlySpan<byte> span, int at, int blockReserve, CabinetLimits limits)
    {
        long position = BinaryPrimitives.ReadUInt32LittleEndian(span[at..]);
        int blocks = U16(span, at + 4), type = U16(span, at + 6);
        var compression = (type & 0x0F) switch
        {
            0 => CabinetCompression.Stored,
            1 => CabinetCompression.MsZip,
            3 => CabinetCompression.Lzx,
            var other => throw new CabinetException($"Packverfahren {other} wird nicht gelesen."),
        };
        var windowBits = (type >> 8) & 0x1F;
        if (compression == CabinetCompression.Lzx && windowBits is < 15 or > 21) throw new CabinetException($"LZX-Fenster 2^{windowBits} ist nicht zulässig.");

        // Alle Blockköpfe vorab ablaufen: Danach steht die entpackte Größe fest, und niemand kann mit einer erfundenen Zahl Speicher belegen.
        var start = position;
        long size = 0;
        for (var i = 0; i < blocks; i++)
        {
            Need(span, position, 8 + blockReserve);
            int packed = U16(span, (int)position + 4), unpacked = U16(span, (int)position + 6);
            if (unpacked == 0) throw new CabinetException("Datenblock wird in einem anderen Cabinet fortgesetzt.");
            if (unpacked > BlockSize || (i < blocks - 1 && unpacked != BlockSize && compression != CabinetCompression.Stored)) throw new CabinetException("Ungültige Blockgröße.");
            position += 8 + blockReserve;
            Need(span, position, packed);
            position += packed;
            size += unpacked;
        }
        if (size > limits.MaxFolderBytes || size > Array.MaxLength) throw new CabinetException($"Ordner entpackt größer als {limits.MaxFolderBytes} Bytes.");
        return new Folder(start, blocks, compression, windowBits, (int)size);
    }

    private static CabinetEntry[] ReadEntries(ReadOnlySpan<byte> span, long position, int count, Folder[] folders)
    {
        var entries = new CabinetEntry[count];
        for (var i = 0; i < count; i++)
        {
            Need(span, position, 17);
            var at = (int)position;
            long size = BinaryPrimitives.ReadUInt32LittleEndian(span[at..]), offset = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 4)..]);
            int folder = U16(span, at + 8), attributes = U16(span, at + 14);
            if (folder >= folders.Length) throw new CabinetException("Datei verweist auf einen Ordner außerhalb dieses Cabinets.");
            if (offset + size > folders[folder].Size) throw new CabinetException("Datei ragt über ihren Ordner hinaus.");
            var rest = span[(at + 16)..];
            var length = rest[..Math.Min(rest.Length, 257)].IndexOf((byte)0);
            if (length < 0) throw new CabinetException("Dateiname ohne Ende.");
            var name = ((attributes & AttributeUtf8Name) != 0 ? Encoding.UTF8 : Encoding.Latin1).GetString(rest[..length]);
            entries[i] = new CabinetEntry(name, (int)size, folder, (int)offset, folders[folder].Compression);
            position += 17 + length;
        }
        return entries;
    }

    /// <summary>Entpackt die Blöcke eines Ordners, bis <paramref name="needed"/> Bytes vorliegen.</summary>
    private byte[] Decode(int index, int needed, CancellationToken ct)
    {
        var folder = _folders[index];
        var span = _data.Span;
        var output = new byte[needed];
        var lzx = folder.Compression == CabinetCompression.Lzx ? new LzxDecoder(folder.WindowBits) : null;
        var zip = folder.Compression == CabinetCompression.MsZip ? new MsZipDecoder() : null;
        var block = new byte[BlockSize];
        var position = (int)folder.Start;
        var written = 0;
        for (var i = 0; i < folder.Blocks && written < needed; i++)
        {
            ct.ThrowIfCancellationRequested();
            var checksum = BinaryPrimitives.ReadUInt32LittleEndian(span[position..]);
            int packed = U16(span, position + 4), unpacked = U16(span, position + 6);
            var head = span.Slice(position + 4, 4 + _blockReserve);
            position += 8 + _blockReserve;
            var data = span.Slice(position, packed);
            position += packed;
            if (checksum != 0 && Checksum(head, Checksum(data, 0)) != checksum) throw new CabinetException($"Prüfsumme von Block {i} stimmt nicht.");

            var target = block.AsSpan(0, unpacked);
            if (lzx is not null) lzx.DecodeBlock(data, target);
            else if (zip is not null) zip.DecodeBlock(data, target);
            else if (packed == unpacked) data.CopyTo(target);
            else throw new CabinetException("Unkomprimierter Block mit abweichender Länge.");

            var take = Math.Min(unpacked, needed - written);
            target[..take].CopyTo(output.AsSpan(written));
            written += take;
        }
        return output;
    }

    /// <summary>Prüfsumme nach MS-CAB 3.1: XOR über 32-Bit-Worte, der Rest umgekehrt eingereiht.</summary>
    internal static uint Checksum(ReadOnlySpan<byte> data, uint seed)
    {
        var sum = seed;
        for (; data.Length >= 4; data = data[4..]) sum ^= BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint rest = 0;
        foreach (var value in data) rest = (rest << 8) | value;
        return sum ^ rest;
    }

    private static int U16(ReadOnlySpan<byte> span, int at) => BinaryPrimitives.ReadUInt16LittleEndian(span[at..]);

    private static void Need(ReadOnlySpan<byte> span, long at, int count)
    {
        if (at < 0 || at + count > span.Length) throw new CabinetException("Cabinet endet zu früh.");
    }

    private readonly record struct Folder(long Start, int Blocks, CabinetCompression Compression, int WindowBits, int Size);
}
