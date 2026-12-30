// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using Vorrat.Hosting;
using Vorrat.Tests.Serving;

namespace Vorrat.Tests.EndToEnd;

/// <summary>
/// Der Server, wie er ausgeliefert wird: Kestrel mit beiden Zugängen auf 127.0.0.1, HTTPS für Windows-Rechner mit eigener Zertifizierungsstelle, alle Module echt. Nur die Adresse
/// von Microsoft, der Takt und die Uhr sind für den Test. Bedient wird er ausschließlich über seine beiden Zugänge.
/// </summary>
internal sealed class RealServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _browser;
    private readonly List<HttpClient> _computers = [];
    private readonly ShiftedTime _time;
    private readonly string _management, _windows;

    private RealServer(WebApplication app, ShiftedTime time, string folder)
    {
        (_app, _time, Folder) = (app, time, folder);
        var listeners = app.Services.GetRequiredService<Listeners>();
        _management = listeners.Addresses(client: false).Single();
        _windows = listeners.Addresses(client: true).Single();
        _browser = new HttpClient(new SocketsHttpHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(_management + "/api/v1/") };
        _browser.DefaultRequestHeaders.Add("X-Vorrat", "1");
        _browser.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("en"));
    }

    /// <summary>Datenordner.</summary>
    public string Folder { get; }

    /// <summary>Erlaubter Ordner für Pakete.</summary>
    public string Carrier => Path.Combine(Folder, "..", Path.GetFileName(Folder) + "-carrier");

    public static async Task<RealServer> StartAsync(string name, Uri upstream)
    {
        var folder = Path.Combine(Path.GetTempPath(), "vorrat-tests", "echt-" + Guid.NewGuid().ToString("N"));
        var time = new ShiftedTime();
        var options = new VorratOptions
        {
            DataFolder = folder, Urls = ["http://127.0.0.1:0"], ClientUrls = ["https://127.0.0.1:0"], ClientHttps = new ClientHttpsOptions { Names = ["127.0.0.1"] }, PasswordIterations = 1000, Log = new LogOptions { File = false, Level = "error" },
        };
        var app = ServerHost.Build(options, b =>
        {
            b.Services.AddSingleton<TimeProvider>(time);
            b.Services.AddSingleton(new UpstreamEndpoints { Service = upstream, ContentHosts = ["127.0.0.1"] });
            b.Services.AddSingleton(new SyncTimes { Poll = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.FromMilliseconds(1) });
            b.Services.AddSingleton(new ContentTimes { Poll = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.FromMilliseconds(1) });
            b.Services.AddSingleton(new DiskSpace(_ => 500L << 30));
            b.Services.AddSingleton(new TaskTimes { Poll = TimeSpan.FromMilliseconds(100), FirstRun = TimeSpan.Zero });
        });
        await app.StartAsync();
        var result = new RealServer(app, time, folder);
        Directory.CreateDirectory(result.Carrier);
        await result.PostAsync("setup", new { code = app.Services.GetRequiredService<ServerStart>().SetupCode, instanceName = name, language = "en", timeZone = "Europe/Berlin", admin = new { userName = "admin", displayName = "Anna Admin", password = VorratFixture.Password } });
        await result.SettingAsync("transfer.folders", new { folders = new[] { Path.GetFullPath(result.Carrier) } });
        return result;
    }

    public Task<JsonNode> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);

    public Task<JsonNode> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);

    public Task<JsonNode> PutAsync(string path, object body) => SendAsync(HttpMethod.Put, path, body);

    public Task<JsonNode> PatchAsync(string path, object body) => SendAsync(HttpMethod.Patch, path, body);

    public async Task<byte[]> DownloadAsync(string path) => await _browser.GetByteArrayAsync(path);

    public Task<JsonNode> UploadAsync(string path, byte[] bytes) => SendAsync(HttpMethod.Post, path, new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } });

    /// <summary>Ändert einen Bereich der Einstellungen.</summary>
    public async Task SettingAsync(string section, object value) => await PutAsync($"settings/{section}", new { version = (int)(await GetAsync($"settings/{section}"))["version"]!, value });

    /// <summary>Ein Windows-Rechner an diesem Server; er vertraut nur dessen Zertifizierungsstelle.</summary>
    public WindowsClientSimulator Computer(string name)
    {
        var authority = _app.Services.GetRequiredService<ClientAuthority>().Authority()!;
        var http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck, CustomTrustStore = { authority } },
            },
        }) { BaseAddress = new Uri(_windows) };
        _computers.Add(http);
        return new WindowsClientSimulator(http, name);
    }

    /// <summary>Lässt Zeit vergehen. Danach läuft, was fällig ist; angemeldet bleibt dabei niemand.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        _time.Advance(time);
        await PostAsync("session", new { userName = "admin", password = VorratFixture.Password });
    }

    /// <summary>Wartet, bis eine Antwort stimmt.</summary>
    public async Task<JsonNode> UntilAsync(string path, Func<JsonNode, bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var answer = await GetAsync(path);
            if (condition(answer)) return answer;
            Assert.True(Stopwatch.GetElapsedTime(started).TotalSeconds < 30, $"{path} bleibt bei {answer.ToJsonString()}");
            await Task.Delay(50);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _browser.Dispose();
        foreach (var computer in _computers) computer.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        foreach (var folder in new[] { Folder, Carrier }) if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body as HttpContent ?? (body is null ? null : new StringContent(VorratJson.Write(body), Encoding.UTF8, "application/json")) };
        using var answer = await _browser.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.IsSuccessStatusCode, $"{method} {path}: {(int)answer.StatusCode} {text}");
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
    }
}
