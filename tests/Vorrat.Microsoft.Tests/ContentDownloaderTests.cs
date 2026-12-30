// SPDX-License-Identifier: MIT
using Vorrat.Upstream.Content;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Upstream.Tests;

public sealed class ContentDownloaderTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("vorrat-test-").FullName;
    private readonly FakeFile _file = new("daten.cab", FakeCatalog.Content(1_000_000, 7));
    private FakeUpstream _server = null!;

    private string Target => Path.Combine(_folder, "ab", _file.Sha256);

    private string Part => Target + ".part";

    public async Task InitializeAsync() => _server = await FakeUpstream.StartAsync([FakeUpdate.Software(Guid.NewGuid(), "x", [_file])]);

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task LaedtPrueftUndStelltBereit()
    {
        using var downloader = Downloader();
        var progress = new List<ContentProgress>();
        await downloader.DownloadAsync(Request(), new Recorder(progress));

        Assert.Equal(_file.Content, await File.ReadAllBytesAsync(Target));
        Assert.False(File.Exists(Part));
        Assert.Equal(new ContentProgress(1_000_000, 1_000_000), progress[^1]);

        await downloader.DownloadAsync(Request()); // schon da: keine zweite Anfrage
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task SetztNachAbbruchDerVerbindungFort()
    {
        _server.Fail(FakeUpstream.Content, FakeFault.Abort(300_000), 2);
        using var downloader = Downloader();
        await downloader.DownloadAsync(Request());

        Assert.Equal(_file.Content, await File.ReadAllBytesAsync(Target));
        Assert.Equal(["", "bytes=300000-", "bytes=600000-"], _server.Requests.Select(r => r.Body));
    }

    [Fact]
    public async Task SetztNachNeustartFort()
    {
        await WritePartAsync(_file.Content[..400_000]);
        using var downloader = Downloader();
        await downloader.DownloadAsync(Request());
        Assert.Equal("bytes=400000-", Assert.Single(_server.Requests).Body);
        Assert.Equal(_file.Content, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task BeschaedigterRestWirdGanzNeuGeladen()
    {
        await WritePartAsync(new byte[400_000]);
        using var downloader = Downloader();
        await downloader.DownloadAsync(Request());
        Assert.Equal(["bytes=400000-", ""], _server.Requests.Select(r => r.Body));
        Assert.Equal(_file.Content, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task ServerOhneTeilabruf()
    {
        await WritePartAsync(_file.Content[..400_000]);
        _server.SupportsRanges = false;
        using var downloader = Downloader();
        await downloader.DownloadAsync(Request());
        Assert.Equal(_file.Content, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task FalscherInhaltWirdNieBereitgestellt()
    {
        _server.TamperContent = data => [.. data[..^1], (byte)(data[^1] ^ 1)];
        using var downloader = Downloader();
        Assert.Equal(ContentError.Corrupt, await ErrorAsync(downloader, Request()));
        Assert.False(File.Exists(Target) || File.Exists(Part));
    }

    [Fact]
    public async Task BeidePruefsummenMuessenStimmen()
    {
        using var downloader = Downloader();
        Assert.Equal(ContentError.Corrupt, await ErrorAsync(downloader, Request() with { Sha1 = new string('0', 40) }));
        Assert.Equal(ContentError.Corrupt, await ErrorAsync(downloader, Request() with { Sha256 = new string('0', 64) }));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task FalscheGroesseWirdVorDemLadenErkannt()
    {
        _server.TamperContent = data => [.. data, 1];
        using var downloader = Downloader();
        Assert.Equal(ContentError.Corrupt, await ErrorAsync(downloader, Request()));
        await WritePartAsync(_file.Content[..10]);
        Assert.Equal(ContentError.Corrupt, await ErrorAsync(downloader, Request()));
    }

    [Fact]
    public async Task EndloseAntwortBleibtBegrenzt()
    {
        _server.Fail(FakeUpstream.Content, FakeFault.Endless);
        using var downloader = Downloader();
        Assert.Equal(ContentError.Corrupt, await ErrorAsync(downloader, Request()));
        Assert.True(new FileInfo(Part).Length <= 1_000_000);
    }

    [Fact]
    public async Task FehlerDesServers()
    {
        using var downloader = Downloader();
        _server.Fail(FakeUpstream.Content, FakeFault.Http(503));
        await downloader.DownloadAsync(Request());
        File.Delete(Target);

        _server.Fail(FakeUpstream.Content, FakeFault.Http(503), 2);
        Assert.Equal(ContentError.Unreachable, await ErrorAsync(downloader, Request()));
        Assert.Equal(ContentError.Unavailable, await ErrorAsync(downloader, Request() with { Url = new Uri(_server.Address, "content/0000/x") }));
    }

    [Fact]
    public async Task SchweigenUndHoechstdauer()
    {
        _server.Fail(FakeUpstream.Content, FakeFault.Hang);
        using (var downloader = Downloader(o => o with { StallTimeout = TimeSpan.FromMilliseconds(200) }))
        {
            await downloader.DownloadAsync(Request()); // zweiter Versuch gelingt
        }
        File.Delete(Target);

        _server.Fail(FakeUpstream.Content, FakeFault.Hang);
        using var limited = Downloader(o => o with { MaxDuration = TimeSpan.FromMilliseconds(200) });
        Assert.Equal(ContentError.Timeout, await ErrorAsync(limited, Request()));
    }

    [Fact]
    public async Task AbbruchLaesstDenTeilLiegen()
    {
        await WritePartAsync(_file.Content[..400_000]);
        _server.Fail(FakeUpstream.Content, FakeFault.Hang);
        using var downloader = Downloader();
        using var stop = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(Request(), ct: stop.Token));
        Assert.Equal(400_000, new FileInfo(Part).Length);
    }

    [Fact]
    public async Task WeiterleitungNurZuErlaubtenServern()
    {
        using var downloader = Downloader();
        _server.RedirectContentTo = "/{0}";
        await downloader.DownloadAsync(Request());
        File.Delete(Target);

        _server.RedirectContentTo = "http://example.invalid/{0}";
        Assert.Equal(ContentError.ForbiddenAddress, await ErrorAsync(downloader, Request()));
    }

    [Theory]
    [InlineData("http://download.windowsupdate.com/a.cab", true)]
    [InlineData("http://dl.delivery.mp.microsoft.com/filestreamingservice/files/x", true)]
    [InlineData("https://sws.update.microsoft.com/x", true)]
    [InlineData("https://WindowsUpdate.com/x", true)]
    [InlineData("https://windowsupdate.com./x", true)]
    [InlineData("http://boesewindowsupdate.com/a.cab", false)]
    [InlineData("http://windowsupdate.com.example.org/a.cab", false)]
    [InlineData("http://microsoft.com/a.cab", false)]
    [InlineData("http://mp.microsoft.com/a.cab", false)]
    [InlineData("http://windowsupdate.com@example.org/a.cab", false)]
    [InlineData("http://benutzer@download.windowsupdate.com/a.cab", false)]
    [InlineData("ftp://download.windowsupdate.com/a.cab", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("http://127.0.0.1/a.cab", false)]
    public async Task VorgabeErlaubtNurMicrosoft(string url, bool allowed)
    {
        using var downloader = new ContentDownloader();
        Assert.Equal(allowed, downloader.IsAllowed(new Uri(url)));
        if (!allowed) Assert.Equal(ContentError.ForbiddenAddress, await ErrorAsync(downloader, Request() with { Url = new Uri(url) }));
    }

    [Fact]
    public async Task GrenzenUndUngueltigeAngaben()
    {
        using var downloader = Downloader(o => o with { MaxFileBytes = 999_999 });
        Assert.Equal(ContentError.TooLarge, await ErrorAsync(downloader, Request()));
        await Assert.ThrowsAsync<ArgumentException>(() => downloader.DownloadAsync(Request() with { Sha1 = "zz" }));
        await Assert.ThrowsAsync<ArgumentException>(() => downloader.DownloadAsync(Request() with { Sha256 = new string('g', 64) }));
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task HoechstzahlGleichzeitigerDownloads()
    {
        _server.Fail(FakeUpstream.Content, FakeFault.Hang, 10);
        using var downloader = Downloader(o => o with { MaxParallelDownloads = 2 });
        using var stop = new CancellationTokenSource();
        var running = Enumerable.Range(0, 5).Select(i => downloader.DownloadAsync(Request() with { TargetPath = Path.Combine(_folder, $"{i}") }, ct: stop.Token)).ToList();
        await Task.Delay(400);
        Assert.Equal(2, _server.Requests.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadAsync(Request() with { TargetPath = Path.Combine(_folder, "0") }));
        await stop.CancelAsync();
        foreach (var task in running) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    private ContentRequest Request() => new(_server.UrlOf(_file), _file.Content.Length, _file.Sha1, _file.Sha256, Target);

    private static ContentDownloader Downloader(Func<ContentDownloadOptions, ContentDownloadOptions>? change = null)
    {
        var options = new ContentDownloadOptions { AllowedHosts = ["127.0.0.1"], RetryDelay = TimeSpan.FromMilliseconds(1), MaxRetryDelay = TimeSpan.FromMilliseconds(5), MaxAttempts = 2 };
        return new ContentDownloader(change?.Invoke(options) ?? options);
    }

    private static async Task<ContentError> ErrorAsync(ContentDownloader downloader, ContentRequest request) => (await Assert.ThrowsAsync<ContentDownloadException>(() => downloader.DownloadAsync(request))).Error;

    private async Task WritePartAsync(byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Part)!);
        await File.WriteAllBytesAsync(Part, content);
    }

    private sealed class Recorder(List<ContentProgress> list) : IProgress<ContentProgress>
    {
        public void Report(ContentProgress value) => list.Add(value);
    }
}
