// SPDX-License-Identifier: MIT
namespace Vorrat.Upstream.Tests.Fakes;

/// <summary>
/// Schreibt gültiges LZX nach der offenen Beschreibung, nicht dicht, aber mit allem, was ein Entpacker können muss: Blöcke der drei Arten, deren
/// Grenzen nicht auf Rahmengrenzen fallen, wiederholte Abstände, Codelängen als Unterschied zum vorigen Block und umgerechnete CALL-Ziele.
/// </summary>
internal sealed class LzxWriter(int windowBits, bool translateCalls)
{
    // ungerade und größer als ein Rahmen, damit Blöcke mitten in Rahmen beginnen und enden
    private const int BlockLength = 45_001;

    private readonly int _slots = windowBits switch { 20 => 42, 21 => 50, _ => windowBits * 2 };
    private readonly List<byte[]> _frames = [];
    private readonly int[] _repeat = [1, 1, 1];
    private List<byte> _output = [];
    private int _buffer, _count;

    public List<byte[]> Compress(byte[] data)
    {
        var source = translateCalls ? Translate(data) : data;
        Bits(translateCalls ? 1 : 0, 1);
        if (translateCalls)
        {
            Bits(data.Length >> 16, 16);
            Bits(data.Length & 0xFFFF, 16);
        }

        byte[] mainLengths = new byte[256 + (_slots * 8)], lengthLengths = new byte[249];
        var tokens = Matcher.Run(source, (1 << windowBits) - 3, 257).ToList();
        var position = 0;
        for (int next = 0, number = 0; next < tokens.Count; number++)
        {
            var first = next;
            var size = 0;
            while (next < tokens.Count && size < BlockLength) size += tokens[next++].Length;
            var block = tokens[first..next];
            if (number % 3 == 2) Raw(source, ref position, size, block);
            else Packed(block, size, aligned: number % 3 == 1, ref position, source.Length, mainLengths, lengthLengths);
        }
        return _frames;
    }

    private void Packed(List<Token> tokens, int size, bool aligned, ref int position, int total, byte[] mainLengths, byte[] lengthLengths)
    {
        var symbols = new List<(int Main, int Length, int Slot, int Extra, int Tokens)>();
        int[] main = new int[mainLengths.Length], length = new int[249], low = new int[8];
        foreach (var token in tokens)
        {
            if (token.Offset == 0)
            {
                main[token.Literal]++;
                symbols.Add((token.Literal, -1, 0, 0, 1));
                continue;
            }
            var (slot, extra) = Slot(token.Offset);
            var header = Math.Min(token.Length - 2, 7);
            var symbol = 256 + (slot * 8) + header;
            main[symbol]++;
            if (header == 7) length[token.Length - 9]++;
            if (Footer(slot) >= 3) low[extra & 7]++;
            symbols.Add((symbol, header == 7 ? token.Length - 9 : -1, slot, extra, token.Length));
        }

        Bits(aligned ? 2 : 1, 3);
        Bits(size, 24);
        var alignedLengths = Huffman.Lengths(low, 7);
        if (aligned)
        {
            foreach (var value in alignedLengths) Bits(value, 3);
        }
        var newMain = Huffman.Lengths(main, 16);
        var newLength = Huffman.Lengths(length, 16);
        Lengths(newMain.AsSpan(0, 256), mainLengths.AsSpan(0, 256));
        Lengths(newMain.AsSpan(256), mainLengths.AsSpan(256));
        Lengths(newLength, lengthLengths);

        int[] mainCodes = Huffman.Codes(newMain), lengthCodes = Huffman.Codes(newLength), alignedCodes = Huffman.Codes(alignedLengths);
        foreach (var (symbol, lengthSymbol, slot, extra, covered) in symbols)
        {
            Bits(mainCodes[symbol], newMain[symbol]);
            if (lengthSymbol >= 0) Bits(lengthCodes[lengthSymbol], newLength[lengthSymbol]);
            var footer = Footer(slot);
            if (symbol >= 256 && footer > 0)
            {
                if (aligned && footer >= 3)
                {
                    Bits(extra >> 3, footer - 3);
                    Bits(alignedCodes[extra & 7], alignedLengths[extra & 7]);
                }
                else
                {
                    Bits(extra, footer);
                }
            }
            position += covered;
            if (position % CabinetWriter.BlockSize == 0 || position == total) EndFrame();
        }
    }

    private void Raw(byte[] source, ref int position, int size, List<Token> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.Offset != 0) Slot(token.Offset); // hält die wiederholten Abstände für den Kopf aktuell
        }
        Bits(3, 3);
        Bits(size, 24);
        Bits(0, 16 - _count); // mindestens ein Bit, bei glatter Lage ein ganzes Wort
        foreach (var value in _repeat) _output.AddRange(BitConverter.GetBytes(value));
        for (var end = position + size; position < end;)
        {
            _output.Add(source[position++]);
            if (position == end && size % 2 != 0) _output.Add(0);
            if (position % CabinetWriter.BlockSize == 0 || position == source.Length) EndFrame();
        }
    }

    /// <summary>Slot und Zusatzbits eines Abstands; führt die drei letzten Abstände nach.</summary>
    private (int Slot, int Extra) Slot(int offset)
    {
        var known = Array.IndexOf(_repeat, offset);
        if (known >= 0)
        {
            (_repeat[0], _repeat[known]) = (_repeat[known], _repeat[0]);
            return (known, 0);
        }
        (_repeat[2], _repeat[1], _repeat[0]) = (_repeat[1], _repeat[0], offset);
        var formatted = offset + 2;
        int slot = 0, start = 0;
        while (formatted >= start + (1 << Footer(slot))) start += 1 << Footer(slot++);
        return (slot, formatted - start);
    }

    private static int Footer(int slot) => slot < 4 ? 0 : Math.Min((slot / 2) - 1, 17);

    private void Lengths(ReadOnlySpan<byte> wanted, Span<byte> previous)
    {
        var items = new List<(int Symbol, int Extra, int Bits, int Second)>();
        for (var i = 0; i < wanted.Length;)
        {
            var run = 1;
            while (i + run < wanted.Length && wanted[i + run] == wanted[i]) run++;
            var delta = (previous[i] - wanted[i] + 17) % 17;
            if (wanted[i] == 0 && run >= 20) items.Add((18, (run = Math.Min(run, 51)) - 20, 5, -1));
            else if (wanted[i] == 0 && run >= 4) items.Add((17, run - 4, 4, -1));
            else if (run >= 4) items.Add((19, (run = Math.Min(run, 5)) - 4, 1, delta));
            else
            {
                items.Add((delta, 0, 0, -1));
                run = 1;
            }
            i += run;
        }
        wanted.CopyTo(previous);

        var counts = new int[20];
        foreach (var item in items)
        {
            counts[item.Symbol]++;
            if (item.Second >= 0) counts[item.Second]++;
        }
        var lengths = Huffman.Lengths(counts, 15);
        var codes = Huffman.Codes(lengths);
        foreach (var value in lengths) Bits(value, 4);
        foreach (var item in items)
        {
            Bits(codes[item.Symbol], lengths[item.Symbol]);
            Bits(item.Extra, item.Bits);
            if (item.Second >= 0) Bits(codes[item.Second], lengths[item.Second]);
        }
    }

    private void Bits(int value, int count)
    {
        for (var i = count - 1; i >= 0; i--)
        {
            _buffer = (_buffer << 1) | ((value >> i) & 1);
            if (++_count != 16) continue;
            _output.Add((byte)_buffer);
            _output.Add((byte)(_buffer >> 8));
            _buffer = _count = 0;
        }
    }

    private void EndFrame()
    {
        if (_count != 0) Bits(0, 16 - _count);
        _frames.Add([.. _output]);
        _output = [];
    }

    private static byte[] Translate(byte[] data)
    {
        var result = data.ToArray();
        for (var frame = 0; frame < data.Length; frame += CabinetWriter.BlockSize)
        {
            var end = Math.Min(data.Length - frame, CabinetWriter.BlockSize) - 10;
            for (var i = 0; i < end; i++)
            {
                if (result[frame + i] != 0xE8) continue;
                var here = frame + i;
                var relative = BitConverter.ToInt32(result, here + 1);
                if (relative >= -here && relative < data.Length - here) BitConverter.TryWriteBytes(result.AsSpan(here + 1), relative + here);
                else if (relative >= data.Length - here && relative < data.Length) BitConverter.TryWriteBytes(result.AsSpan(here + 1), relative - data.Length);
                i += 4;
            }
        }
        return result;
    }

    /// <summary>Kanonischer Huffman-Code mit begrenzter Länge.</summary>
    private static class Huffman
    {
        public static byte[] Lengths(int[] counts, int limit)
        {
            var lengths = new byte[counts.Length];
            var weights = counts.ToArray();
            var used = Enumerable.Range(0, counts.Length).Where(i => counts[i] > 0).ToList();
            if (used.Count == 0) return lengths;
            if (used.Count == 1) used.Add(used[0] == 0 ? 1 : 0); // ein vollständiger Code braucht zwei Einträge
            while (true)
            {
                var queue = new PriorityQueue<int[], long>();
                foreach (var symbol in used) queue.Enqueue([symbol], Math.Max(weights[symbol], 1));
                Array.Clear(lengths);
                while (queue.Count > 1)
                {
                    queue.TryDequeue(out var a, out var weightA);
                    queue.TryDequeue(out var b, out var weightB);
                    foreach (var symbol in (int[])[.. a!, .. b!]) lengths[symbol]++;
                    queue.Enqueue([.. a!, .. b!], weightA + weightB);
                }
                if (lengths.Max() <= limit) return lengths;
                foreach (var symbol in used) weights[symbol] = (weights[symbol] / 2) + 1;
            }
        }

        public static int[] Codes(byte[] lengths)
        {
            var codes = new int[lengths.Length];
            var code = 0;
            for (var length = 1; length <= 16; length++, code <<= 1)
            {
                for (var symbol = 0; symbol < lengths.Length; symbol++)
                {
                    if (lengths[symbol] == length) codes[symbol] = code++;
                }
            }
            return codes;
        }
    }
}
