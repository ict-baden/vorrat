// SPDX-License-Identifier: MIT
using System.Text;
using Vorrat.Upstream.Cabinet;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Upstream.Tests;

public class CabinetReaderTests
{
    public static TheoryData<FakeCompression, int, int> Shapes()
    {
        var data = new TheoryData<FakeCompression, int, int>();
        foreach (var size in (int[])[1, 11, 32767, 32768, 32769, 400_001])
        {
            data.Add(FakeCompression.Stored, size, 15);
            data.Add(FakeCompression.MsZip, size, 15);
            foreach (var window in (int[])[15, 16, 18, 20, 21]) data.Add(FakeCompression.Lzx, size, window);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EntpacktWasGepacktWurde(FakeCompression compression, int size, int window)
    {
        var content = Mixed(size);
        var cab = CabinetWriter.Write([("daten.bin", content)], compression, window, translateCalls: size % 2 == 1);

        var cabinet = CabinetReader.Open(cab);

        var entry = Assert.Single(cabinet.Entries);
        Assert.Equal(("daten.bin", size, (int)compression), (entry.Name, entry.Size, (int)entry.Compression));
        Assert.Equal(content, cabinet.Extract(entry));
    }

    [Theory]
    [InlineData(FakeCompression.Stored)]
    [InlineData(FakeCompression.MsZip)]
    [InlineData(FakeCompression.Lzx)]
    public void MehrereDateienMitReserviertenBereichen(FakeCompression compression)
    {
        (string, byte[])[] files = [("a.txt", Mixed(40_000)), ("leer", []), ("ordner\\übung.txt", Mixed(33_333)), ("c", Mixed(7))];
        var cabinet = CabinetReader.Open(new MemoryStream(CabinetWriter.Write(files, compression, reserve: 20)));

        Assert.Equal(files.Select(f => f.Item1), cabinet.Entries.Select(e => e.Name));
        Assert.Equal(files.Select(f => f.Item2), cabinet.Entries.Select(e => cabinet.Extract(e)));
        var all = new List<byte[]>();
        cabinet.ExtractAll((_, data) => all.Add(data.ToArray()));
        Assert.Equal(files.Select(f => f.Item2), all);
    }

    [Theory]
    [InlineData(FakeCompression.Stored)]
    [InlineData(FakeCompression.MsZip)]
    [InlineData(FakeCompression.Lzx)]
    public void FalschePruefsummeFaelltAuf(FakeCompression compression)
    {
        var cab = CabinetWriter.Single(Mixed(50_000), compression);
        cab[^9] ^= 1;
        Assert.Contains("Prüfsumme", Assert.Throws<CabinetException>(() => CabinetReader.ExtractSingle(cab)).Message);
    }

    [Theory]
    [InlineData(FakeCompression.Stored)]
    [InlineData(FakeCompression.MsZip)]
    [InlineData(FakeCompression.Lzx)]
    public void AbgeschnittenIstImmerEinSaubererFehler(FakeCompression compression)
    {
        var cab = CabinetWriter.Single(Mixed(300), compression);
        for (var length = 0; length < cab.Length; length++)
        {
            var part = cab[..length];
            Assert.Throws<CabinetException>(() => CabinetReader.ExtractSingle(part));
            if (length < 12) continue;
            BitConverter.TryWriteBytes(part.AsSpan(8), length); // Größenangabe passend gefälscht
            Assert.Throws<CabinetException>(() => CabinetReader.ExtractSingle(part));
        }
    }

    [Theory]
    [InlineData(FakeCompression.Stored)]
    [InlineData(FakeCompression.MsZip)]
    [InlineData(FakeCompression.Lzx)]
    public void VerfaelschteDatenErgebenNieEtwasAnderesAlsCabinetException(FakeCompression compression)
    {
        var original = CabinetWriter.Write([("a", Mixed(70_000))], compression, translateCalls: true, checksums: false);
        var random = new Random(4711);
        for (var round = 0; round < 1500; round++)
        {
            var cab = original.ToArray();
            for (var i = random.Next(1, 6); i > 0; i--) cab[random.Next(round % 3 == 0 ? 100 : cab.Length)] = (byte)random.Next(256);
            try
            {
                var cabinet = CabinetReader.Open(cab, new CabinetLimits { MaxFolderBytes = 1 << 20 });
                foreach (var entry in cabinet.Entries) cabinet.Extract(entry);
            }
            catch (CabinetException)
            {
                // erwartet
            }
        }
    }

    [Fact]
    public void GrenzenGelten()
    {
        var cab = CabinetWriter.Write([("a", new byte[100_000]), ("b", [1])], FakeCompression.Lzx);

        Assert.Throws<CabinetException>(() => CabinetReader.Open(cab, new CabinetLimits { MaxFolderBytes = 100_000 }));
        Assert.Throws<CabinetException>(() => CabinetReader.Open(cab, new CabinetLimits { MaxFiles = 1 }));
        Assert.Throws<CabinetException>(() => CabinetReader.Open(cab, new CabinetLimits { MaxFolders = 0 }));
        Assert.Throws<CabinetException>(() => CabinetReader.Open(cab, new CabinetLimits { MaxCabinetBytes = cab.Length - 1 }));
        Assert.Throws<CabinetException>(() => CabinetReader.Open(new MemoryStream(cab), new CabinetLimits { MaxCabinetBytes = cab.Length - 1 }));
        Assert.Throws<CabinetException>(() => CabinetReader.ExtractSingle(cab)); // zwei Dateien
        Assert.Equal(2, CabinetReader.Open(cab, new CabinetLimits { MaxFolderBytes = 100_001 }).Entries.Count);
    }

    [Fact]
    public void GeteilteCabinetsUndQuantumWerdenAbgelehnt()
    {
        var divided = CabinetWriter.Single([1, 2, 3], FakeCompression.Stored);
        divided[30] = 2;
        Assert.Contains("Geteilte", Assert.Throws<CabinetException>(() => CabinetReader.Open(divided)).Message);

        var quantum = CabinetWriter.Single([1, 2, 3], FakeCompression.Stored);
        quantum[42] = 2;
        Assert.Contains("Packverfahren 2", Assert.Throws<CabinetException>(() => CabinetReader.Open(quantum)).Message);
    }

    [Fact]
    public void AngehaengteSignaturStoertNicht()
    {
        var content = Encoding.Unicode.GetBytes("<a/>");
        byte[] signed = [.. CabinetWriter.Single(content), .. new byte[500]];
        Assert.Equal(content, CabinetReader.ExtractSingle(signed));
    }

    [Fact]
    public void AbbruchWirktAuchMittenImEntpacken()
    {
        var cab = CabinetWriter.Single(new byte[1 << 20]);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => CabinetReader.ExtractSingle(cab, ct: stop.Token));
    }

    /// <summary>Text, Nullen, Zufall und Bytefolgen, die wie x86-CALLs aussehen: jede Blockart und jeder Codeweg kommt vor.</summary>
    internal static byte[] Mixed(int size)
    {
        var random = new Random(size);
        var data = new List<byte>(size + 200);
        while (data.Count < size)
        {
            switch (random.Next(5))
            {
                case 0: data.AddRange(Encoding.Unicode.GetBytes($"<upd:UpdateIdentity UpdateID=\"{random.Next(50)}\" />")); break;
                case 1: data.AddRange(new byte[random.Next(400)]); break;
                case 2: data.AddRange(FakeCatalog.Content(random.Next(120), random.Next(10))); break;
                case 3: data.Add(0xE8); data.AddRange(BitConverter.GetBytes(random.Next(-size, size))); break;
                default: data.AddRange(Encoding.ASCII.GetBytes("Voraussetzung ")); break;
            }
        }
        return [.. data.Take(size)];
    }
}
