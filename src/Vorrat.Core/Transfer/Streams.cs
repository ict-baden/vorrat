// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Vorrat.Core.Transfer;

/// <summary>Ein Abschnitt eines zusammengesetzten Stroms; geöffnet wird er erst, wenn er an der Reihe ist.</summary>
/// <param name="Length">Länge in Bytes.</param>
/// <param name="OpenAsync">Öffnet den Inhalt; der Strom muss sich positionieren lassen.</param>
internal sealed record Segment(long Length, Func<CancellationToken, ValueTask<Stream>> OpenAsync)
{
    public static Segment Of(byte[] bytes) => new(bytes.Length, _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)));

    public static Segment OfFile(string path, long length) => new(length, _ => ValueTask.FromResult<Stream>(OpenFile(path)));

    public static FileStream OpenFile(string path) => new(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, BufferSize = 0, Options = FileOptions.Asynchronous | FileOptions.SequentialScan });
}

/// <summary>
/// Liest Abschnitte hintereinander wie eine Datei, auf Wunsch nur einen Ausschnitt. So gibt es ein Paket, ohne dass es irgendwo als Ganzes liegt: beim Ausgeben aus
/// Update-Dateien und Metadaten, beim Einlesen aus seinen Teilen. Nur asynchrones Lesen.
/// </summary>
internal sealed class SegmentStream : Stream
{
    private readonly IReadOnlyList<Segment> _segments;
    private readonly long[] _starts;
    private readonly long _offset;
    private int _index = -1;
    private Stream? _open;
    private long _position;

    public SegmentStream(IReadOnlyList<Segment> segments, long offset = 0, long? length = null)
    {
        _segments = segments;
        _starts = new long[segments.Count + 1];
        for (var i = 0; i < segments.Count; i++) _starts[i + 1] = checked(_starts[i] + segments[i].Length);
        _offset = offset;
        Length = length ?? _starts[^1] - offset;
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Length, _starts[^1] - offset);
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length { get; }

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= Length || buffer.Length == 0) return 0;
        var at = _offset + _position;
        if (_open is null || at < _starts[_index] || at >= _starts[_index + 1])
        {
            await CloseAsync();
            var index = Array.BinarySearch(_starts, at);
            if (index < 0) index = ~index - 1;
            while (_segments[index].Length == 0) index++; // leere Abschnitte beginnen an derselben Stelle wie der nächste
            _open = await _segments[index].OpenAsync(cancellationToken);
            _index = index;
        }
        var inner = at - _starts[_index];
        if (_open.Position != inner) _open.Position = inner;
        var count = (int)Math.Min(buffer.Length, Math.Min(_starts[_index + 1] - at, Length - _position));
        var read = await _open.ReadAsync(buffer[..count], cancellationToken);
        if (read == 0) throw new EndOfStreamException("Eine Datei ist kürzer als angegeben.");
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Nur asynchron lesen.");

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => Length + offset,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await CloseAsync();
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _open?.Dispose();
        _open = null;
        base.Dispose(disposing);
    }

    private async ValueTask CloseAsync()
    {
        if (_open is not null) await _open.DisposeAsync();
        _open = null;
    }
}

/// <summary>
/// Kopfblöcke des Tar-Formats (ustar), immer gleich gefüllt: normale Datei, Rechte 0644, ohne Besitzer. Gelesen wird kein fremder Kopf, sondern verglichen, ob er
/// genau so aussieht; damit gibt es beim Einlesen weder Pfade noch Verweise noch Sonderfälle, die ein Paket ausnutzen könnte.
/// </summary>
internal static class Tar
{
    public const int Block = 512;
    private const long MaxOctal = 1L << 33;

    /// <summary>Zwei leere Blöcke beenden das Archiv.</summary>
    public static byte[] End { get; } = new byte[2 * Block];

    /// <summary>Füllbytes hinter einem Inhalt.</summary>
    public static int Padding(long size) => (int)((Block - size % Block) % Block);

    /// <summary>Platz eines Eintrags mit Kopf und Füllbytes.</summary>
    public static long Span(long size) => checked(Block + size + Padding(size));

    public static byte[] Header(string name, long size, long unixSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Length, 100);
        var header = new byte[Block];
        Encoding.ASCII.GetBytes(name, header);
        Octal(header.AsSpan(100, 8), 0b110_100_100);
        Octal(header.AsSpan(108, 8), 0);
        Octal(header.AsSpan(116, 8), 0);
        if (size < MaxOctal) Octal(header.AsSpan(124, 12), size);
        else
        {
            header[124] = 0x80; // ab 8 GiB binär, das verstehen GNU tar und bsdtar
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(128, 8), size);
        }
        Octal(header.AsSpan(136, 12), unixSeconds);
        header.AsSpan(148, 8).Fill((byte)' ');
        header[156] = (byte)'0';
        "ustar\000"u8.CopyTo(header.AsSpan(257));
        var sum = 0;
        foreach (var b in header) sum += b;
        Octal(header.AsSpan(148, 7), sum);
        return header;
    }

    /// <summary>Liest Name, Größe und Zeit eines eigenen Kopfs; <c>null</c>, wenn er in irgendeinem Byte anders aussieht.</summary>
    public static (string Name, long Size, long UnixSeconds)? Read(ReadOnlySpan<byte> header)
    {
        var end = header[..100].IndexOf((byte)0);
        var name = Encoding.ASCII.GetString(header[..(end < 0 ? 100 : end)]);
        var size = header[124] == 0x80 ? BinaryPrimitives.ReadInt64BigEndian(header.Slice(128, 8)) : Octal(header.Slice(124, 12));
        var time = Octal(header.Slice(136, 12));
        return name.Length > 0 && size is >= 0 && time is >= 0 && header.SequenceEqual(Header(name, size.Value, time.Value)) ? (name, size.Value, time.Value) : null;
    }

    private static void Octal(Span<byte> field, long value) => Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(field.Length - 1, '0'), field);

    private static long? Octal(ReadOnlySpan<byte> field)
    {
        long value = 0;
        foreach (var b in field[..^1])
        {
            if (b is < (byte)'0' or > (byte)'7') return null;
            value = value * 8 + (b - '0');
        }
        return value;
    }
}

