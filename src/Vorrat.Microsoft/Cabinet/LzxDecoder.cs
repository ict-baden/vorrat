// SPDX-License-Identifier: MIT
using System.Buffers.Binary;

namespace Vorrat.Upstream.Cabinet;

/// <summary>
/// LZX, wie es in Cabinets vorkommt: Fenster von 2^15 bis 2^21 Bytes, je Datenblock ein Rahmen von höchstens 32 KB, der an einer Wortgrenze
/// beginnt. Fenster, Codelängen und die drei letzten Abstände gelten über Blöcke hinweg. Beschädigte Daten führen zu
/// <see cref="CabinetException"/>, nie zu einem Zugriff außerhalb der Puffer; jeder Schritt verbraucht Eingabe oder erzeugt Ausgabe.
/// </summary>
internal sealed class LzxDecoder
{
    private const int Literals = 256, LengthSymbols = 249, PreTreeSymbols = 20, AlignedSymbols = 8;
    private const int BlockVerbatim = 1, BlockAligned = 2, BlockUncompressed = 3;

    private static readonly int[] PositionBase = new int[51], ExtraBits = new int[51];

    private readonly byte[] _window;
    private readonly int _mask;
    private readonly byte[] _mainLengths;
    private readonly byte[] _lengthLengths = new byte[LengthSymbols];
    private readonly byte[] _preLengths = new byte[PreTreeSymbols];
    private readonly byte[] _alignedLengths = new byte[AlignedSymbols];
    private readonly HuffmanTable _main, _length = new(LengthSymbols), _pre = new(PreTreeSymbols), _aligned = new(AlignedSymbols);

    private int _position;           // Schreibstelle im Fenster
    private long _produced;          // bisher entpackt, begrenzt gültige Abstände
    private int _r0 = 1, _r1 = 1, _r2 = 1;
    private int _blockType, _blockRemaining;
    private bool _headerRead, _padAfterBlock;
    private int _translationSize;    // Dateigröße für die Rückrechnung der CALL-Ziele, 0 = keine

    static LzxDecoder()
    {
        for (int slot = 0, start = 0; slot < PositionBase.Length; slot++)
        {
            ExtraBits[slot] = slot < 4 ? 0 : Math.Min((slot / 2) - 1, 17);
            PositionBase[slot] = start;
            start += 1 << ExtraBits[slot];
        }
    }

    public LzxDecoder(int windowBits)
    {
        _window = new byte[1 << windowBits];
        _mask = _window.Length - 1;
        var slots = windowBits switch { 20 => 42, 21 => 50, _ => windowBits * 2 };
        _mainLengths = new byte[Literals + (slots * 8)];
        _main = new HuffmanTable(_mainLengths.Length);
    }

    /// <summary>Entpackt einen Datenblock vollständig nach <paramref name="target"/>.</summary>
    public void DecodeBlock(ReadOnlySpan<byte> data, Span<byte> target)
    {
        var bits = new BitReader(data);
        if (!_headerRead)
        {
            if (bits.Read(1) == 1) _translationSize = (int)((bits.Read(16) << 16) | bits.Read(16));
            _headerRead = true;
        }

        var frameStart = _produced;
        var written = 0;
        while (written < target.Length)
        {
            if (_blockRemaining == 0) StartBlock(ref bits);
            var run = Math.Min(_blockRemaining, target.Length - written);
            if (_blockType == BlockUncompressed) CopyRaw(ref bits, run);
            else DecodeSymbols(ref bits, run);
            _blockRemaining -= run;
            written += run;
        }

        // Das Fenster ist mindestens so groß wie ein Rahmen; er liegt höchstens in zwei Stücken.
        var from = (_position - written) & _mask;
        var first = Math.Min(written, _window.Length - from);
        _window.AsSpan(from, first).CopyTo(target);
        _window.AsSpan(0, written - first).CopyTo(target[first..]);
        if (_translationSize != 0 && frameStart < 32768L * CabinetReader.BlockSize) UndoCallTranslation(target, (int)frameStart);
    }

    private void StartBlock(ref BitReader bits)
    {
        if (_padAfterBlock)
        {
            bits.SkipPadByte();
            _padAfterBlock = false;
        }
        _blockType = (int)bits.Read(3);
        _blockRemaining = (int)bits.Read(24);
        switch (_blockType)
        {
            case BlockVerbatim or BlockAligned:
                if (_blockType == BlockAligned)
                {
                    for (var i = 0; i < AlignedSymbols; i++) _alignedLengths[i] = (byte)bits.Read(3);
                    _aligned.Build(_alignedLengths);
                }
                ReadLengths(ref bits, _mainLengths.AsSpan(0, Literals));
                ReadLengths(ref bits, _mainLengths.AsSpan(Literals));
                _main.Build(_mainLengths);
                ReadLengths(ref bits, _lengthLengths);
                _length.Build(_lengthLengths);
                break;
            case BlockUncompressed:
                bits.StartRaw();
                _r0 = bits.ReadRawInt32();
                _r1 = bits.ReadRawInt32();
                _r2 = bits.ReadRawInt32();
                _padAfterBlock = (_blockRemaining & 1) != 0;
                if (_blockRemaining == 0) bits.EndRaw();
                break;
            default:
                throw new CabinetException($"LZX-Blockart {_blockType} ist ungültig.");
        }
    }

    /// <summary>Liest Codelängen, gespeichert als Unterschied zu denen des vorigen Blocks.</summary>
    private void ReadLengths(ref BitReader bits, Span<byte> lengths)
    {
        for (var i = 0; i < PreTreeSymbols; i++) _preLengths[i] = (byte)bits.Read(4);
        _pre.Build(_preLengths);
        for (var i = 0; i < lengths.Length;)
        {
            var symbol = _pre.Decode(ref bits);
            int count;
            byte value;
            switch (symbol)
            {
                case 17: count = 4 + (int)bits.Read(4); value = 0; break;
                case 18: count = 20 + (int)bits.Read(5); value = 0; break;
                case 19: count = 4 + (int)bits.Read(1); value = Delta(lengths[i], _pre.Decode(ref bits)); break;
                default: count = 1; value = Delta(lengths[i], symbol); break;
            }
            if (count > lengths.Length - i) throw new CabinetException("LZX-Codelängen laufen über.");
            lengths.Slice(i, count).Fill(value);
            i += count;
        }

        static byte Delta(byte previous, int symbol) => symbol <= 16 ? (byte)((previous - symbol + 17) % 17) : throw new CabinetException("LZX-Codelänge ist ungültig.");
    }

    private void DecodeSymbols(ref BitReader bits, int run)
    {
        var window = _window;
        while (run > 0)
        {
            var symbol = _main.Decode(ref bits);
            if (symbol < Literals)
            {
                window[_position] = (byte)symbol;
                _position = (_position + 1) & _mask;
                _produced++;
                run--;
                continue;
            }

            symbol -= Literals;
            var length = symbol & 7;
            if (length == 7) length += _length.Decode(ref bits);
            length += 2;
            var offset = ReadOffset(ref bits, symbol >> 3);
            if (length > run) throw new CabinetException("LZX-Wiederholung ragt über den Block hinaus.");
            if (offset <= 0 || offset > _produced || offset > window.Length) throw new CabinetException("LZX-Abstand zeigt vor den Anfang.");

            var from = (_position - offset) & _mask;
            if (offset >= length && from + length <= window.Length && _position + length <= window.Length)
            {
                window.AsSpan(from, length).CopyTo(window.AsSpan(_position));
                _position = (_position + length) & _mask;
            }
            else
            {
                for (var i = 0; i < length; i++)
                {
                    window[_position] = window[from];
                    _position = (_position + 1) & _mask;
                    from = (from + 1) & _mask;
                }
            }
            _produced += length;
            run -= length;
        }
    }

    private int ReadOffset(ref BitReader bits, int slot)
    {
        int offset;
        switch (slot)
        {
            case 0:
                return _r0;
            case 1:
                offset = _r1;
                _r1 = _r0;
                return _r0 = offset;
            case 2:
                offset = _r2;
                _r2 = _r0;
                return _r0 = offset;
        }

        var extra = ExtraBits[slot];
        offset = PositionBase[slot] - 2;
        if (_blockType == BlockAligned && extra >= 3)
        {
            offset += (int)bits.Read(extra - 3) << 3;
            offset += _aligned.Decode(ref bits);
        }
        else
        {
            offset += (int)bits.Read(extra);
        }
        _r2 = _r1;
        _r1 = _r0;
        return _r0 = offset;
    }

    private void CopyRaw(ref BitReader bits, int run)
    {
        bits.StartRaw();
        for (var left = run; left > 0;)
        {
            var part = Math.Min(left, _window.Length - _position);
            bits.ReadRaw(_window.AsSpan(_position, part));
            _position = (_position + part) & _mask;
            left -= part;
        }
        _produced += run;
        if (run == _blockRemaining) bits.EndRaw();
    }

    /// <summary>Der Packer ersetzt Ziele von x86-CALLs durch absolute Adressen; hier werden sie wieder relativ.</summary>
    private void UndoCallTranslation(Span<byte> frame, int frameStart)
    {
        if (frame.Length <= 10) return;
        for (var i = 0; i < frame.Length - 10; i++)
        {
            if (frame[i] != 0xE8) continue;
            var here = frameStart + i;
            var field = frame.Slice(i + 1, 4);
            var absolute = BinaryPrimitives.ReadInt32LittleEndian(field);
            if (absolute >= -here && absolute < _translationSize)
                BinaryPrimitives.WriteInt32LittleEndian(field, absolute >= 0 ? absolute - here : absolute + _translationSize);
            i += 4;
        }
    }

    /// <summary>Bits aus 16-Bit-Worten (Little Endian), das höchste zuerst; dazwischen ganze Bytes für ungepackte Blöcke.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _next;
        private ulong _buffer;  // linksbündig
        private int _count;
        private int _missing;   // Nullbits hinter dem Ende; vorausschauen ist erlaubt, verbrauchen nicht
        private bool _raw;

        public uint Peek16()
        {
            if (_count < 16) Fill();
            return (uint)(_buffer >> 48);
        }

        public void Drop(int bits)
        {
            _buffer <<= bits;
            _count -= bits;
            if (_count < _missing) throw new CabinetException("LZX-Daten enden zu früh.");
        }

        public uint Read(int bits)
        {
            if (bits == 0) return 0;
            if (bits > 16) return (Read(bits - 16) << 16) | Read(16);
            var value = Peek16() >> (16 - bits);
            Drop(bits);
            return value;
        }

        private void Fill()
        {
            while (_count <= 48)
            {
                if (_next + 1 < _data.Length)
                {
                    _buffer |= (ulong)BinaryPrimitives.ReadUInt16LittleEndian(_data[_next..]) << (48 - _count);
                    _next += 2;
                }
                else
                {
                    _missing += 16;
                }
                _count += 16;
            }
        }

        /// <summary>Wechselt zu ganzen Bytes: bis zur nächsten Wortgrenze, mindestens aber ein Bit.</summary>
        public void StartRaw()
        {
            if (_raw) return;
            _raw = true;
            if (_next == 0 && _count == 0) return; // Rahmen beginnt mitten in einem ungepackten Block
            var real = _count - _missing;
            var padding = real % 16;
            if (padding == 0) padding = 16;
            if (real < padding) throw new CabinetException("LZX-Daten enden zu früh.");
            _next -= (real - padding) / 8;
            _buffer = 0;
            _count = _missing = 0;
        }

        public void EndRaw() => _raw = false;

        public int ReadRawInt32()
        {
            Span<byte> value = stackalloc byte[4];
            ReadRaw(value);
            return BinaryPrimitives.ReadInt32LittleEndian(value);
        }

        public void ReadRaw(scoped Span<byte> target)
        {
            if (target.Length > _data.Length - _next) throw new CabinetException("LZX-Daten enden zu früh.");
            _data.Slice(_next, target.Length).CopyTo(target);
            _next += target.Length;
        }

        /// <summary>Überliest das Füllbyte hinter einem ungepackten Block ungerader Länge. An einem Rahmenanfang gibt es keines mehr.</summary>
        public void SkipPadByte()
        {
            if (_next != 0 && _next < _data.Length) _next++;
        }
    }

    /// <summary>Kanonischer Huffman-Code. Kurze Codes über eine Tabelle, lange über die Grenzen je Länge.</summary>
    private sealed class HuffmanTable(int symbols)
    {
        private const int FastBits = 10;
        private readonly ushort[] _fast = new ushort[1 << FastBits]; // (Symbol << 5 | Länge), 0 = langer oder unbekannter Code
        private readonly ushort[] _sorted = new ushort[symbols];
        private readonly int[] _limit = new int[17], _offset = new int[17];

        public void Build(ReadOnlySpan<byte> lengths)
        {
            Span<int> count = stackalloc int[17];
            count.Clear();
            foreach (var length in lengths) count[length]++;
            count[0] = 0;

            // _limit[l]: erster 16-Bit-Wert hinter allen Codes bis zur Länge l, linksbündig
            Span<int> next = stackalloc int[17];
            int code = 0, index = 0;
            for (var length = 1; length <= 16; length++)
            {
                next[length] = index;
                _offset[length] = index - (code >> (16 - length));
                code += count[length] << (16 - length);
                index += count[length];
                _limit[length] = code;
                if (code > 65536) throw new CabinetException("LZX-Code ist überbelegt.");
            }

            for (var symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] != 0) _sorted[next[lengths[symbol]]++] = (ushort)symbol;
            }

            Array.Clear(_fast);
            var at = 0;
            var slot = 0;
            for (var length = 1; length <= FastBits; length++)
            {
                for (var i = 0; i < count[length]; i++)
                {
                    var width = 1 << (FastBits - length);
                    _fast.AsSpan(slot, width).Fill((ushort)((_sorted[at++] << 5) | length));
                    slot += width;
                }
            }
        }

        public int Decode(ref BitReader bits)
        {
            var peek = (int)bits.Peek16();
            int entry = _fast[peek >> (16 - FastBits)];
            if (entry != 0)
            {
                bits.Drop(entry & 31);
                return entry >> 5;
            }
            for (var length = FastBits + 1; length <= 16; length++)
            {
                if (peek >= _limit[length]) continue;
                bits.Drop(length);
                return _sorted[_offset[length] + (peek >> (16 - length))];
            }
            throw new CabinetException("LZX-Code ist unbekannt.");
        }
    }
}
