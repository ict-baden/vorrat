// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;

namespace Vorrat.Upstream.Cabinet;

/// <summary>
/// MSZIP: Jeder Block ist ein eigener Deflate-Strom hinter der Kennung „CK“, darf sich aber auf die letzten 32 KB davor beziehen. Die Klassen
/// von .NET nehmen kein Wörterbuch an. Deshalb steht hier vor jedem Block die Vorgeschichte als ungepackter Deflate-Block; ihr Ergebnis wird
/// überlesen.
/// </summary>
internal sealed class MsZipDecoder
{
    private const int StoredHeader = 5;
    private readonly byte[] _history = new byte[CabinetReader.BlockSize];
    private int _historyLength;

    public void DecodeBlock(ReadOnlySpan<byte> data, Span<byte> target)
    {
        if (data.Length < 2 || data[0] != 'C' || data[1] != 'K') throw new CabinetException("MSZIP-Block ohne Kennung.");
        data = data[2..];

        var prefix = _historyLength == 0 ? 0 : StoredHeader + _historyLength;
        var input = new byte[prefix + data.Length];
        if (prefix != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(1), (ushort)_historyLength);
            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(3), (ushort)~_historyLength);
            _history.AsSpan(0, _historyLength).CopyTo(input.AsSpan(StoredHeader));
        }
        data.CopyTo(input.AsSpan(prefix));

        try
        {
            using var inflate = new DeflateStream(new MemoryStream(input), CompressionMode.Decompress);
            if (_historyLength != 0) inflate.ReadExactly(_history, 0, _historyLength);
            inflate.ReadExactly(target);
            if (inflate.ReadByte() != -1) throw new CabinetException("MSZIP-Block ist länger als angegeben.");
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new CabinetException("MSZIP-Block ist beschädigt.", ex);
        }

        // nur der letzte Block eines Ordners ist kürzer; danach wird die Vorgeschichte nicht mehr gebraucht
        target.CopyTo(_history);
        _historyLength = target.Length;
    }
}
