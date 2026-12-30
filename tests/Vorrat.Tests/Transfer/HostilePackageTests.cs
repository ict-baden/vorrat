// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Vorrat.Core;
using Vorrat.Core.Content;
using Vorrat.Core.Transfer;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Transfer;

/// <summary>
/// Feindliche und beschädigte Pakete. Die schlimmsten sind richtig unterschrieben, von einem Absender, dem der Server vertraut; auch dann darf nichts Falsches
/// hineinkommen. Nach jedem Fall ist alles wie vorher.
/// </summary>
public sealed class HostilePackageTests : IAsyncLifetime
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private TransferServer _plant = null!;
    private string _before = "";

    public async Task InitializeAsync()
    {
        _plant = await TransferServer.StartAsync("Plant");
        var peer = await _plant.Peers.AddAsync(_plant.System, Signed("absender", TransferFormat.Write(new SenderCard { Format = "vorrat-absender", Version = 1, CreatedAt = Now, Sender = Sender })).File());
        await _plant.Peers.TrustAsync(_plant.System, peer.Id, new TrustInput(peer.Fingerprint));
        _before = await _plant.VisibleAsync();
    }

    public async Task DisposeAsync()
    {
        await _plant.DisposeAsync();
        _key.Dispose();
    }

    private static DateTimeOffset Now { get; } = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

    private TransferParty Sender => new("Office", TransferKey.Fingerprint(_key.ExportSubjectPublicKeyInfo()));

    /// <summary>Damit die übrigen Fälle etwas beweisen: Ohne Veränderung geht das nachgebaute Paket durch.</summary>
    [Fact]
    public async Task The_replica_without_a_change_is_accepted()
    {
        var done = await _plant.ImportAsync(Save(Build(Contents())));
        Assert.True(done.State == TransferState.Succeeded, done.Error?.ToString());
        Assert.Equal(2, done.NewUpdates);
    }

    [Theory]
    [InlineData("../../etc/cron.d/x")]
    [InlineData("/etc/passwd")]
    [InlineData("metadaten/../../x.xml")]
    [InlineData("metadaten/B0000000-0000-4000-8000-000000000001.200.xml")]
    [InlineData("metadaten/b0000000-0000-4000-8000-000000000001.0200.xml")]
    [InlineData("metadaten\\b0000000-0000-4000-8000-000000000001.200.xml")]
    [InlineData("dateien/x")]
    [InlineData("paket.json")]
    [InlineData("a/b.json")]
    [InlineData("")]
    public Task Names_outside_the_format_are_refused(string name) => RefusedAsync(Build([.. Contents(), (name, "x"u8.ToArray())]), TransferErrors.Unreadable);

    [Fact]
    public async Task Doubled_names_huge_sizes_and_strange_numbers_are_refused()
    {
        var contents = Contents();
        await RefusedAsync(Build([.. contents, contents[0]]), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Files = [m.Files[0] with { Size = TransferFormat.MaxMetadata + 1 }] }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Files = [m.Files[^1] with { Size = -1 }] }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Files = [m.Files[^1] with { Size = long.MaxValue }] }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Counter = long.MaxValue }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Version = 2 }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Format = "vorrat-bestand" }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { PartBytes = 1 }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Files = [.. Enumerable.Range(0, TransferFormat.MaxFiles + 1).Select(i => new PackageFile($"n{i}.json", 0, new string('0', 64)))] }), TransferErrors.Unreadable);
        await RefusedAsync(Build(contents, m => m with { Files = [null!] }), TransferErrors.Unreadable);
    }

    /// <summary>Ein Kopfblock kann behaupten, was er will: Ein 40 GB großes Verzeichnis belegt keinen Speicher.</summary>
    [Fact]
    public async Task Foreign_archives_and_false_headers_are_refused()
    {
        await RefusedAsync(Tar.Header("paket.json", 40L << 30, 0), TransferErrors.Unreadable);
        await RefusedAsync(RandomNumberGenerator.GetBytes(5000), TransferErrors.Unreadable);
        await RefusedAsync("PK\x03\x04"u8.ToArray(), TransferErrors.Unreadable);
        var link = Build(Contents());
        link[156] = (byte)'2'; // Verweis statt Datei
        await RefusedAsync(link, TransferErrors.Unreadable);
    }

    [Fact]
    public async Task A_changed_list_or_a_foreign_key_breaks_the_signature()
    {
        var package = Build(Contents());
        var at = package.AsSpan().IndexOf("\"counter\":7"u8);
        package[at + 10] = (byte)'9';
        await RefusedAsync(package, TransferErrors.SignatureInvalid);

        // Ein anderer Schlüssel, der sich als der bestätigte Absender ausgibt
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await RefusedAsync(Build(Contents(), key: other), TransferErrors.SignatureInvalid);

        // … und einer unter eigenem Namen: unbekannt, nicht vertraut
        var fingerprint = TransferKey.Fingerprint(other.ExportSubjectPublicKeyInfo());
        await RefusedAsync(Build(Contents(), m => m with { Sender = new TransferParty("Office", fingerprint) }, other), TransferErrors.SenderUnknown);
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Null(TransferKey.Parse(Encoding.ASCII.GetBytes(curve.ExportSubjectPublicKeyInfoPem() + "\n")));
    }

    [Fact]
    public async Task Every_flipped_byte_behind_the_list_is_noticed()
    {
        var package = Build(Contents());
        var head = package.AsSpan().LastIndexOf("-----END PUBLIC KEY-----"u8);
        // eine Stelle in jedem Kopfblock und jedem Inhalt
        var manifest = Contents();
        long at = (head + Tar.Block) / Tar.Block * Tar.Block;
        foreach (var (name, bytes) in manifest)
        {
            foreach (var place in new[] { at + 100, at + Tar.Block + bytes.Length / 2 })
            {
                var changed = (byte[])package.Clone();
                changed[place] ^= 1;
                var result = await _plant.ImportAsync(Save(changed));
                Assert.True(result.Error?.Code == TransferErrors.FileCorrupt.Code, $"{name} bei {place}: {result.State} {result.Error}");
            }
            at += Tar.Span(bytes.Length);
        }
        Assert.False(_plant.Copying.Task.IsCompleted, "Es wurde schon etwas übernommen, bevor alles geprüft war.");
        Assert.Equal(_before, await _plant.VisibleAsync());
        Assert.Equal(0, await FilesAsync());
    }

    [Fact]
    public async Task Missing_and_truncated_parts_are_named()
    {
        var big = new FakeFile("big.cab", Content(3_000_000, 4));
        var child = FakeUpdate.Software(Guid.NewGuid(), "Big", [big]);
        var package = Build([Metadata(child), ($"dateien/{big.Sha256}", big.Content)], m => m with { PartBytes = TransferFormat.MinPart });
        var parts = package.Chunk((int)TransferFormat.MinPart).ToList();
        var folder = Directory.CreateDirectory(Path.Combine(_plant.Folder, "parts")).FullName;
        string Name(int n) => Path.Combine(folder, $"p.{n:000}.vorrat");
        await File.WriteAllBytesAsync(Name(1), parts[0]);
        await File.WriteAllBytesAsync(Name(3), parts[2]);
        Assert.Equal(["p.002.vorrat"], await MissingAsync(Name(1)));
        await File.WriteAllBytesAsync(Name(2), parts[1][..^1]);
        Assert.Equal(["p.002.vorrat"], await MissingAsync(Name(3)));
        await File.WriteAllBytesAsync(Name(2), parts[1]);
        File.Delete(Name(1));
        Assert.Equal(["p.001.vorrat"], await MissingAsync(Name(2)));
        await File.WriteAllBytesAsync(Name(1), parts[2]); // vertauscht
        await _plant.ImportAsync(Name(1)).Throws(TransferErrors.Unreadable);
        Assert.Equal(_before, await _plant.VisibleAsync());

        var single = Save(Build(Contents())[..^2000]);
        Assert.Equal([Path.GetFileName(single)], await MissingAsync(single));

        async Task<IReadOnlyList<string>> MissingAsync(string path) => (IReadOnlyList<string>)(await _plant.ImportAsync(path).Throws(TransferErrors.Incomplete)).Args["missing"]!;
    }

    /// <summary>Der Absender ist bestätigt und die Unterschrift stimmt, aber der Inhalt passt nicht zu dem, was Microsoft unterschreibt.</summary>
    [Fact]
    public async Task Files_Microsoft_does_not_describe_are_refused_even_from_a_trusted_sender()
    {
        var own = "echo gotcha"u8.ToArray();
        await CorruptAsync([.. Contents(), ($"dateien/{Hash(own)}", own)]);

        var file = new FakeFile("a.cab", Content(1000, 5));
        var child = FakeUpdate.Software(Guid.NewGuid(), "Child", [file]);
        var sha1 = Convert.ToBase64String(Convert.FromHexString(file.Sha1));
        var wrongSha1 = child with { Xml = child.Xml.Replace(sha1, Convert.ToBase64String(new byte[20]), StringComparison.Ordinal) };
        Assert.NotEqual(child.Xml, wrongSha1.Xml);
        await CorruptAsync([Metadata(wrongSha1), ($"dateien/{file.Sha256}", file.Content)]);
        var wrongSize = child with { Xml = child.Xml.Replace("Size=\"1000\"", "Size=\"999\"", StringComparison.Ordinal) };
        await CorruptAsync([Metadata(wrongSize), ($"dateien/{file.Sha256}", file.Content)]);

        // Beschreibung unter fremder Kennung und eine, die kein XML ist
        await CorruptAsync([($"metadaten/{Guid.NewGuid()}.200.xml", child.XmlBytes)]);
        await CorruptAsync([($"metadaten/{child.Identity}.xml", "<"u8.ToArray())]);

        async Task CorruptAsync(IReadOnlyList<(string, byte[])> contents)
        {
            Assert.Equal(TransferErrors.FileCorrupt.Code, (await _plant.ImportAsync(Save(Build(contents)))).Error?.Code);
            Assert.False(_plant.Copying.Task.IsCompleted, "Es wurde schon etwas übernommen, bevor alles geprüft war.");
            Assert.Equal(_before, await _plant.VisibleAsync());
            Assert.Equal(0, await FilesAsync());
        }
    }

    [Fact]
    public async Task An_older_package_is_refused_after_a_newer_one()
    {
        await _plant.ImportAsync(Save(Build(Contents())));
        var now = await _plant.VisibleAsync();
        await _plant.ImportAsync(Save(Build(Contents(), m => m with { Counter = 6 }))).Throws(TransferErrors.Outdated);
        Assert.Equal(now, await _plant.VisibleAsync());
        Assert.Equal(1, await _plant.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'package.rejected' AND success = 0")));
    }

    [Fact]
    public async Task Nothing_outside_the_allowed_folder_is_read_or_written_not_even_through_a_link()
    {
        var outside = Directory.CreateDirectory(_plant.Folder + "-outside").FullName;
        try
        {
            var package = Path.Combine(outside, "p.vorrat");
            await File.WriteAllBytesAsync(package, Build(Contents()));
            string[] refused = [package, Path.Combine(_plant.Folder, "..", Path.GetFileName(outside), "p.vorrat"), _plant.Folder + "-outside", "p.vorrat", "\0", Path.Combine(_plant.Folder, "nothing.vorrat")];
            foreach (var path in refused) await _plant.ImportAsync(path).Throws(TransferErrors.FolderUnavailable);
            foreach (var path in refused) await _plant.Exports.StartAsync(_plant.System, new ExportInput { Folder = path }).Throws(TransferErrors.FolderUnavailable);

            if (OperatingSystem.IsWindows()) return; // Verweise brauchen dort besondere Rechte
            File.CreateSymbolicLink(Path.Combine(_plant.Folder, "file.vorrat"), package);
            Directory.CreateSymbolicLink(Path.Combine(_plant.Folder, "folder"), outside);
            await _plant.ImportAsync(Path.Combine(_plant.Folder, "file.vorrat")).Throws(TransferErrors.FolderUnavailable);
            await _plant.ImportAsync(Path.Combine(_plant.Folder, "folder", "p.vorrat")).Throws(TransferErrors.FolderUnavailable);
            await _plant.ImportAsync(Path.Combine(_plant.Folder, "folder")).Throws(TransferErrors.FolderUnavailable);
            await _plant.Exports.StartAsync(_plant.System, new ExportInput { Folder = Path.Combine(_plant.Folder, "folder") }).Throws(TransferErrors.FolderUnavailable);
            Assert.Empty((await _plant.Server.Get<TransferFolders>().ListAsync(_plant.System)).Single().Packages);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>Eine Leitung (FIFO) auf einem Datenträger würde den Server beim Öffnen für immer anhalten.</summary>
    [Fact]
    public async Task A_pipe_on_the_carrier_does_not_stop_the_server()
    {
        if (!OperatingSystem.IsLinux()) return;
        var pipe = Path.Combine(_plant.Folder, "p.vorrat");
        using (var process = System.Diagnostics.Process.Start("mkfifo", pipe)) await process.WaitForExitAsync();
        await _plant.ImportAsync(pipe).Throws(TransferErrors.Incomplete).WaitAsync(TimeSpan.FromSeconds(20));
        await _plant.Server.Get<TransferFolders>().ListAsync(_plant.System).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData((1L << 33) - 1)]
    [InlineData(1L << 33)]
    [InlineData(1L << 40)]
    public void Headers_carry_every_size(long size) => Assert.Equal(("dateien/x", size, 1_800_000_000L), Tar.Read(Tar.Header("dateien/x", size, 1_800_000_000)));

    private async Task RefusedAsync(byte[] package, ErrorCode error)
    {
        await _plant.ImportAsync(Save(package)).Throws(error);
        Assert.Equal(_before, await _plant.VisibleAsync());
    }

    private Task<long> FilesAsync() => _plant.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files"));

    private string Save(byte[] package)
    {
        var path = Path.Combine(_plant.Folder, "p.vorrat");
        File.WriteAllBytes(path, package);
        return path;
    }

    private static IReadOnlyList<(string Name, byte[] Bytes)> Contents() => [.. Standard().Select(Metadata), .. Standard().SelectMany(u => u.Files).Select(f => ($"dateien/{f.Sha256}", f.Content))];

    private static (string, byte[]) Metadata(FakeUpdate update) => ($"metadaten/{update.Identity}.xml", update.XmlBytes);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Baut ein Paket von Hand, richtig unterschrieben, aber mit beliebigem Verzeichnis.</summary>
    private byte[] Build(IReadOnlyList<(string Name, byte[] Bytes)> contents, Func<PackageManifest, PackageManifest>? change = null, ECDsa? key = null)
    {
        var manifest = new PackageManifest
        {
            Format = "vorrat-paket", Version = 1, CreatedAt = Now, Sender = Sender, Id = new string('a', 32), Counter = 7, Updates = [BundleA, BundleB], Assumed = new PackageBase([], []),
            Files = [.. contents.Select(c => new PackageFile(c.Name, c.Bytes.Length, Hash(c.Bytes)))],
        };
        var output = new MemoryStream();
        output.Write(Signed("paket", TransferFormat.Write(change?.Invoke(manifest) ?? manifest), key).Head());
        foreach (var (name, bytes) in contents)
        {
            output.Write(Tar.Header(name, bytes.Length, Now.ToUnixTimeSeconds()));
            output.Write(bytes);
            output.Write(new byte[Tar.Padding(bytes.Length)]);
        }
        output.Write(Tar.End);
        return output.ToArray();
    }

    private SignedDocument Signed(string kind, byte[] json, ECDsa? key = null) =>
        new(kind, json, (key ?? _key).SignData(json, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), (key ?? _key).ExportSubjectPublicKeyInfo(), Now.ToUnixTimeSeconds());
}
