// SPDX-License-Identifier: MIT
using System.Text;

namespace Vorrat.Upstream.Tests.Fakes;

/// <summary>Packverfahren für <see cref="CabinetWriter"/>.</summary>
public enum FakeCompression
{
    /// <summary>Unkomprimiert.</summary>
    Stored = 0,

    /// <summary>MSZIP mit Bezug auf den vorigen Block.</summary>
    MsZip = 1,

    /// <summary>LZX mit allen drei Blockarten.</summary>
    Lzx = 3,
}

/// <summary>Schreibt kleine Cabinets für Tests: ein Ordner, beliebig viele Dateien. Mit cabextract gegengeprüft.</summary>
public static class CabinetWriter
{
    /// <summary>Größe eines Datenblocks.</summary>
    internal const int BlockSize = 32768;

    /// <summary>Ein Cabinet mit einer Datei, wie Microsoft es für Metadaten benutzt.</summary>
    public static byte[] Single(byte[] content, FakeCompression compression = FakeCompression.Lzx) => Write([("blob", content)], compression);

    /// <summary>Ein Cabinet mit mehreren Dateien in einem Ordner.</summary>
    /// <param name="files">Dateien.</param>
    /// <param name="compression">Verfahren.</param>
    /// <param name="windowBits">Fenster bei LZX.</param>
    /// <param name="translateCalls">LZX: Ziele von x86-CALLs umrechnen.</param>
    /// <param name="checksums">Prüfsummen schreiben; sonst 0, „nicht geprüft“.</param>
    /// <param name="reserve">So viele Bytes in jedem reservierten Bereich.</param>
    public static byte[] Write(IReadOnlyList<(string Name, byte[] Content)> files, FakeCompression compression, int windowBits = 21, bool translateCalls = false, bool checksums = true, int reserve = 0)
    {
        var data = files.SelectMany(f => f.Content).ToArray();
        var blocks = compression switch
        {
            FakeCompression.Stored => data.Chunk(BlockSize).ToList(),
            FakeCompression.MsZip => MsZipWriter.Compress(data),
            _ => new LzxWriter(windowBits, translateCalls).Compress(data),
        };

        var directory = new MemoryStream();
        var body = new BinaryWriter(directory);
        uint offset = 0;
        foreach (var (name, content) in files)
        {
            body.Write((uint)content.Length);
            body.Write(offset);
            body.Write((ushort)0);
            body.Write((ushort)0x5D9E); // Datum
            body.Write((ushort)0);
            body.Write((ushort)0x80);   // Name in UTF-8
            body.Write(Encoding.UTF8.GetBytes(name));
            body.Write((byte)0);
            offset += (uint)content.Length;
        }

        var headerSize = 36 + (reserve == 0 ? 0 : 4 + reserve) + 8 + reserve;
        var dataStart = headerSize + (int)directory.Length;
        var total = dataStart + blocks.Sum(b => 8 + reserve + b.Length);

        var result = new MemoryStream();
        var cab = new BinaryWriter(result);
        cab.Write("MSCF"u8);
        cab.Write(0);
        cab.Write(total);
        cab.Write(0);
        cab.Write(headerSize);
        cab.Write(0);
        cab.Write((byte)3);
        cab.Write((byte)1);
        cab.Write((ushort)1);
        cab.Write((ushort)files.Count);
        cab.Write((ushort)(reserve == 0 ? 0 : 4));
        cab.Write((ushort)0);
        cab.Write((ushort)0);
        if (reserve != 0)
        {
            cab.Write((ushort)reserve);
            cab.Write((byte)reserve);
            cab.Write((byte)reserve);
            cab.Write(new byte[reserve]);
        }
        cab.Write(dataStart);
        cab.Write((ushort)blocks.Count);
        cab.Write((ushort)(compression == FakeCompression.Lzx ? 3 | (windowBits << 8) : (int)compression));
        cab.Write(new byte[reserve]);
        cab.Write(directory.ToArray());

        var left = data.Length;
        foreach (var block in blocks)
        {
            var size = Math.Min(left, BlockSize);
            left -= size;
            var head = new byte[4 + reserve];
            BitConverter.TryWriteBytes(head, (ushort)block.Length);
            BitConverter.TryWriteBytes(head.AsSpan(2), (ushort)size);
            cab.Write(checksums ? Checksum(head, Checksum(block, 0)) : 0);
            cab.Write(head);
            cab.Write(block);
        }
        return result.ToArray();
    }

    private static uint Checksum(byte[] data, uint seed)
    {
        var i = 0;
        for (; i + 4 <= data.Length; i += 4) seed ^= BitConverter.ToUInt32(data, i);
        uint rest = 0;
        for (; i < data.Length; i++) rest = (rest << 8) | data[i];
        return seed ^ rest;
    }
}

/// <summary>Ein Zeichen oder eine Wiederholung.</summary>
internal readonly record struct Token(int Length, int Offset, byte Literal);

/// <summary>Einfache Suche nach Wiederholungen; keine überschreitet eine Blockgrenze.</summary>
internal static class Matcher
{
    public static IEnumerable<Token> Run(byte[] data, int window, int maxLength)
    {
        var last = new Dictionary<int, int>();
        for (var i = 0; i < data.Length;)
        {
            var end = Math.Min(data.Length, ((i / CabinetWriter.BlockSize) + 1) * CabinetWriter.BlockSize);
            int length = 0, offset = 0;
            if (i + 3 <= end)
            {
                var key = data[i] | (data[i + 1] << 8) | (data[i + 2] << 16);
                if (last.TryGetValue(key, out var from) && i - from <= window)
                {
                    offset = i - from;
                    while (length < maxLength && i + length < end && data[from + length] == data[i + length]) length++;
                }
            }
            if (length < 3) length = 0;
            yield return length == 0 ? new Token(1, 0, data[i]) : new Token(length, offset, 0);
            for (var stop = i + Math.Max(length, 1); i < stop; i++)
            {
                if (i + 3 <= data.Length) last[data[i] | (data[i + 1] << 8) | (data[i + 2] << 16)] = i;
            }
        }
    }
}

/// <summary>MSZIP mit festem Huffman-Code. Anders als die Klassen von .NET verweist er auf den vorigen Block.</summary>
internal static class MsZipWriter
{
    private static readonly int[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly int[] LengthExtra = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];

    public static List<byte[]> Compress(byte[] data)
    {
        var blocks = new List<byte[]>();
        List<byte> output = [];
        int buffer = 0, count = 0, position = 0;
        foreach (var token in Matcher.Run(data, 32000, 258))
        {
            if (position % CabinetWriter.BlockSize == 0) Start();
            if (token.Offset == 0) Symbol(token.Literal);
            else
            {
                var code = Array.FindLastIndex(LengthBase, b => b <= token.Length);
                Symbol(257 + code);
                Bits(token.Length - LengthBase[code], LengthExtra[code]);
                var extra = token.Offset <= 4 ? 0 : (int)Math.Log2(token.Offset - 1) - 1;
                var slot = token.Offset <= 4 ? token.Offset - 1 : (2 * extra) + ((token.Offset - 1) >> extra);
                Code(slot, 5);
                Bits((token.Offset - 1) & ((1 << extra) - 1), extra);
            }
            position += token.Length;
            if (position % CabinetWriter.BlockSize == 0 || position == data.Length) Finish();
        }
        return blocks;

        void Start()
        {
            output = [(byte)'C', (byte)'K'];
            Bits(1, 1); // letzter Block
            Bits(1, 2); // fester Code
        }

        void Finish()
        {
            Symbol(256);
            if (count > 0) Bits(0, 8 - count);
            blocks.Add([.. output]);
        }

        void Symbol(int symbol)
        {
            if (symbol < 144) Code(48 + symbol, 8);
            else if (symbol < 256) Code(400 + symbol - 144, 9);
            else if (symbol < 280) Code(symbol - 256, 7);
            else Code(192 + symbol - 280, 8);
        }

        void Code(int value, int bits)
        {
            for (var i = bits - 1; i >= 0; i--) Bits((value >> i) & 1, 1);
        }

        void Bits(int value, int bits)
        {
            for (var i = 0; i < bits; i++)
            {
                buffer |= ((value >> i) & 1) << count;
                if (++count != 8) continue;
                output.Add((byte)buffer);
                buffer = count = 0;
            }
        }
    }
}
