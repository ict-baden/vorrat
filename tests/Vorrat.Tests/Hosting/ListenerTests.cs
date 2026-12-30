// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Api;
using Vorrat.Core;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Hosting;

namespace Vorrat.Tests.Hosting;

/// <summary>Verwaltung und Windows-Zugang: getrennte Adressen, getrennte Endpunkte, eigenes Zertifikat.</summary>
public sealed class ListenerTests
{
    [Fact]
    public async Task Neither_side_answers_the_paths_of_the_other_over_the_network()
    {
        using var folder = new TempFolder();
        var options = new VorratOptions
        {
            DataFolder = folder.Path, Urls = ["http://127.0.0.1:0"], ClientUrls = ["http://127.0.0.1:0", "https://127.0.0.1:0"], ClientHttps = new ClientHttpsOptions { Names = ["127.0.0.1"] },
            PasswordIterations = 1000, Log = new LogOptions { File = false, Level = "error" },
        };
        await using var app = ServerHost.Build(options, b => b.Services.AddSingleton<IClientEndpointModule, Probe>());
        await app.StartAsync();
        await SetUpAsync(app);
        var listeners = app.Services.GetRequiredService<Listeners>();
        var management = Assert.Single(listeners.Addresses(client: false));
        var client = listeners.Addresses(client: true);
        Assert.Equal(2, client.Count);
        using var http = Trusting(app.Services.GetRequiredService<ClientAuthority>().Authority()!);

        string[] ownPaths = ["/", "/index.html", "/ui/app.js", "/i18n/index.json", "/health/live", "/health/ready", "/metrics", "/api/v1/info", "/api/v1/session", "/api/v1/openapi.json"];
        foreach (var path in ownPaths)
        {
            Assert.Contains((await http.GetAsync(management + path)).StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
            foreach (var side in client) Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(side + path)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(management + "/probe")).StatusCode);
        foreach (var side in client)
        {
            // Der Rumpf stammt vom Modul, und nichts aus der Anfrage ändert etwas daran, zu welcher Seite sie gehört.
            using var request = new HttpRequestMessage(HttpMethod.Get, side + "/probe");
            request.Headers.Host = new Uri(management).Authority;
            request.Headers.Add("X-Vorrat", "1");
            using var answer = await http.SendAsync(request);
            Assert.Equal("da", await answer.Content.ReadAsStringAsync());
        }
        await app.StopAsync();
    }

    [Fact]
    public async Task The_client_side_knows_no_management()
    {
        await using var server = await StartAsync();
        using var windows = server.WindowsSide();
        foreach (var endpoint in ((IEndpointRouteBuilder)server.App).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var path = "/" + endpoint.RoutePattern.RawText!.TrimStart('/').Replace("{number:long}", "1");
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal));
                using var answer = await windows.SendAsync(request);
                Assert.True(answer.StatusCode == HttpStatusCode.NotFound, $"{method} {path}: {(int)answer.StatusCode}");
            }
        }
        await server.Anonymous().GetAsync("~/probe").ContinueWith(t => Assert.Equal(HttpStatusCode.NotFound, t.Result.Status));
        await (await server.SignInAsync()).GetAsync("/openapi.json").ContinueWith(t => Assert.DoesNotContain("probe", t.Result.IsOk().Text));
    }

    [Fact]
    public async Task Cookies_keys_and_management_headers_play_no_role()
    {
        await using var server = await StartAsync();
        var admin = await server.SignInAsync();
        using var windows = server.WindowsSide();
        windows.DefaultRequestHeaders.Add("Cookie", $"vorrat_session={admin.SessionKey}");
        using var answer = await windows.GetAsync("/probe");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.False(answer.Headers.Contains("Set-Cookie"));
        foreach (var header in new[] { "Content-Security-Policy", "Strict-Transport-Security", "X-Frame-Options" }) Assert.False(answer.Headers.Contains(header));
        // Rechte gibt es hier nicht: Wer sie in einem Endpunkt verlangt, bekommt einen Fehler und nie versehentlich jemanden.
        Assert.Equal(HttpStatusCode.InternalServerError, (await windows.GetAsync("/probe/rechte")).StatusCode);
    }

    [Fact]
    public async Task Errors_tell_nothing()
    {
        await using var server = await StartAsync();
        using var windows = server.WindowsSide();
        using var answer = await windows.GetAsync("/probe/fehler");
        Assert.Equal((HttpStatusCode.InternalServerError, ""), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Size_and_number_of_requests_are_limited()
    {
        await using var server = await StartAsync(o => o with { ClientRequestsPerMinute = 5 });
        using (var windows = server.WindowsSide("10.0.0.1"))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await windows.PostAsync("/probe/klein", new ByteArrayContent(new byte[101]))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await windows.PostAsync("/probe/klein", new ByteArrayContent(new byte[100]))).StatusCode);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await windows.PostAsync("/probe", new ByteArrayContent(new byte[ClientPipeline.MaxBody + 1]))).StatusCode);
            for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, (await windows.GetAsync("/probe")).StatusCode);
            using var refused = await windows.GetAsync("/probe");
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        }
        using (var loading = server.WindowsSide("10.0.0.3"))
        {
            // Ein großes Update kommt in vielen kleinen Stücken; dabei geht dem Rechner die Zahl seiner Anfragen nicht aus.
            for (var i = 0; i < 4 * AddressRateLimit.FilesPerRequest; i++) Assert.Equal(HttpStatusCode.NotFound, (await loading.GetAsync("/Content/09/x.cab")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await loading.GetAsync("/probe")).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await loading.GetAsync("/Content/09/x.cab")).StatusCode);
        }
        using (var other = server.WindowsSide("10.0.0.2")) Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/probe")).StatusCode);
        server.Time.Advance(TimeSpan.FromMinutes(1));
        using (var again = server.WindowsSide("10.0.0.1")) Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/probe")).StatusCode);
        await server.Anonymous("10.0.0.1").GetAsync("/info").Ok(); // die Verwaltung zählt nicht mit
    }

    [Fact]
    public async Task Nothing_is_served_before_the_setup()
    {
        await using var server = await VorratFixture.StartEmptyAsync(services: s => s.AddSingleton<IClientEndpointModule, Probe>());
        using var windows = server.WindowsSide();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await windows.GetAsync("/probe")).StatusCode);
    }

    [Fact]
    public async Task The_api_of_the_management_cannot_be_mapped_on_the_client_side() =>
        Assert.Contains("api/v1/falsch", (await Assert.ThrowsAsync<InvalidOperationException>(() => VorratFixture.StartEmptyAsync(services: s => s.AddSingleton<IClientEndpointModule, Wrong>()))).Message);

    [Fact]
    public void Addresses_follow_the_configuration()
    {
        using var folder = new TempFolder();
        VorratOptions Load(params (string Key, string Value)[] values) => Configuration.Load(folder.Path, new Dictionary<string, string>(), n => values.FirstOrDefault(v => v.Key == n).Value);
        Assert.Empty(Load().EffectiveClientUrls()); // ohne Zertifikat kein Zugang
        Assert.Equal(["https://*:8531"], Load(("VORRAT_CLIENT_HTTPS_NAMES", "updates.example")).EffectiveClientUrls());
        Assert.Equal(["https://*:8531"], Load(("VORRAT_CLIENT_HTTPS_CERTIFICATE", "server.pfx")).EffectiveClientUrls());
        Assert.Empty(Load(("VORRAT_CLIENT_HTTPS_NAMES", "updates.example"), ("VORRAT_CLIENT_URLS", "none")).EffectiveClientUrls());
        Assert.Equal(["http://*:8530"], Load(("VORRAT_CLIENT_URLS", "http://*:8530")).EffectiveClientUrls());
        Assert.Contains("clientUrls", Assert.Throws<ConfigurationException>(() => Load(("VORRAT_CLIENT_URLS", "http://*:9330"))).Message); // derselbe Port wie die Verwaltung
        File.WriteAllText(Path.Combine(folder.Path, "vorrat.json"), """{ "clientUrls": ["none"], "clientHttps": { "names": ["updates.example"] }, "clientRequestsPerMinute": 30 }""");
        Assert.Empty(Load().EffectiveClientUrls());
        Assert.Equal((30, "updates.example"), (Load().ClientRequestsPerMinute, Load().ClientHttps.Names.Single()));
        Assert.Contains("clientHttps.names", Assert.Throws<ConfigurationException>(() => Load(("VORRAT_CLIENT_HTTPS_NAMES", "a b"))).Message);
    }

    [Theory]
    [InlineData("SRV-01", "werk.example", "srv-01.werk.example|srv-01")]
    [InlineData("srv-01", "(none)", "srv-01")] // so meldet Linux eine fehlende Domäne
    [InlineData("srv-01.werk.example", "", "srv-01.werk.example|srv-01")]
    [InlineData("localhost", "", "")]
    [InlineData("a b", "", "")]
    public void The_names_of_this_computer_are_suggested_for_the_certificate(string machine, string domain, string expected) => Assert.Equal(expected, string.Join('|', Vorrat.Api.OperationsApi.HostNames(machine, domain)));

    [Fact]
    public async Task The_authority_stays_and_the_certificate_renews_itself()
    {
        await using var server = await StartAsync();
        var authority = server.Get<ClientAuthority>();
        Assert.Null(authority.Authority());
        var first = authority.Create(["updates.example", "10.0.0.5"]);
        var ca = authority.Authority()!;
        Assert.True(first.Certificate.MatchesHostname("updates.example") && first.Certificate.MatchesHostname("10.0.0.5"));
        Assert.True(Trusted(first.Certificate, ca, server.Time.GetUtcNow()));
        var folder = Path.Combine(server.Options.DataFolder, DataFolder.ClientAccessName);
        Assert.All(new[] { ClientAuthority.AuthorityKeyFile, ClientAuthority.ServerFile }, f => Assert.StartsWith("v1.", File.ReadAllText(Path.Combine(folder, f)))); // verschlüsselt

        authority.Refresh();
        Assert.Same(first, authority.Current);
        server.Time.Advance(ClientAuthority.ServerLifetime * 0.7);
        authority.Refresh();
        var second = authority.Current!;
        Assert.NotEqual(first.Certificate.Thumbprint, second.Certificate.Thumbprint);
        Assert.Equal(first.Names, second.Names);
        Assert.Equal(ca.Thumbprint, authority.Authority()!.Thumbprint);
        Assert.True(Trusted(second.Certificate, ca, server.Time.GetUtcNow()));

        // Andere Namen in der Konfiguration ergeben ein neues Zertifikat derselben Stelle, solange sie zu ihr gehören.
        await server.RestartAsync(o => o with { ClientHttps = new ClientHttpsOptions { Names = ["neu.updates.example"] }, ClientUrls = [] }, s => s.AddSingleton<IClientEndpointModule, Probe>());
        _ = server.Get<ClientTls>();
        Assert.Equal(["neu.updates.example"], server.Get<ClientAuthority>().Current!.Names);
        Assert.Equal(ca.Thumbprint, server.Get<ClientAuthority>().Authority()!.Thumbprint);
    }

    [Fact]
    public async Task A_wrong_master_key_never_replaces_the_authority()
    {
        using var folder = new TempFolder();
        var data = new DataFolder(folder.Path);
        var options = new VorratOptions { DataFolder = folder.Path, ClientHttps = new ClientHttpsOptions { Names = ["updates.example"] } };
        ClientAuthority Open(string? key) => new(options, data, new SecretProtector(MasterKey.Load(options with { MasterKey = key }, data)), new Clock(TimeProvider.System), Microsoft.Extensions.Logging.Abstractions.NullLogger<ClientAuthority>.Instance);
        using (var first = Open(null)) first.Refresh();
        var before = await File.ReadAllBytesAsync(Path.Combine(data.ClientAccess, ClientAuthority.AuthorityFile));
        using var other = Open(Convert.ToBase64String(new byte[32]));
        Assert.Contains("Hauptschlüssel", Assert.Throws<ConfigurationException>(other.Refresh).Message);
        Assert.Contains("Hauptschlüssel", Assert.Throws<ConfigurationException>(() => other.Create(["x.example"])).Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(data.ClientAccess, ClientAuthority.AuthorityFile)));
    }

    [Fact]
    public async Task Administrators_issue_and_download_the_certificate()
    {
        await using var server = await StartAsync();
        var admin = await server.SignInAsync();
        var before = await admin.GetAsync("/operations/client-access").Ok();
        Assert.True(before["certificate"] is null && before["authority"] is null && !(bool)before["restartRequired"]!);
        Assert.Contains("clientAccess.missing", (await admin.GetAsync("/notices").Ok()).Text);
        await admin.GetAsync("/operations/client-access/authority").Fails(CommonErrors.NotFound);
        Assert.Contains("security.clientAccess.nameInvalid", (await admin.PostAsync("/operations/client-access/certificate", new { names = new[] { "a b" } })).FieldErrors("names"));
        Assert.Contains("common.required", (await admin.PostAsync("/operations/client-access/certificate", new { names = Array.Empty<string>() })).FieldErrors("names"));
        var after = await admin.PostAsync("/operations/client-access/certificate", new { names = new[] { "updates.example" } }).Ok();
        Assert.Equal((true, "updates.example"), ((bool)after["restartRequired"]!, (string)after["certificate"]!["names"]![0]!));
        using var ca = X509CertificateLoader.LoadCertificate((await admin.GetAsync("/operations/client-access/authority").Ok()).Bytes);
        Assert.False(ca.HasPrivateKey);
        Assert.Equal((string)after["authority"]!["sha256"]!, ca.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256));
        Assert.Contains("clientCertificate.created", (await admin.GetAsync("/audit").Ok()).Text);

        var reader = await server.SignInWithAsync(Permissions.OperationsSystem);
        await reader.GetAsync("/operations/client-access").Ok();
        await reader.PostAsync("/operations/client-access/certificate", new { names = new[] { "x.example" } }).Fails(CommonErrors.Forbidden);
        Assert.Equal("updates.example", (string)after["authority"]!["names"]!.AsArray().Single()!);
        await admin.PostAsync("/operations/client-access/certificate", new { names = new[] { "updates.example", "x.example" } }).Fails(SecurityErrors.ClientNameNotCovered);

        await server.RestartAsync(o => o with { ClientHttps = new ClientHttpsOptions { Names = ["updates.example"] } });
        await (await server.SignInAsync()).PostAsync("/operations/client-access/certificate", new { names = new[] { "x.example" } }).Fails(SecurityErrors.ClientCertificateConfigured);
    }

    [Fact]
    public async Task A_backup_brings_the_authority_back()
    {
        await using var server = await StartAsync();
        server.Get<ClientAuthority>().Create(["updates.example"]);
        var thumbprint = server.Get<ClientAuthority>().Authority()!.Thumbprint;
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        using var other = new TempFolder();
        var options = server.Options with { DataFolder = other.Path };
        await BackupService.RestoreAsync(file, new DataFolder(other.Path), ServerHost.Modules, options, new Clock(server.Time));
        await using var services = ServerHost.BuildServices(options);
        var restored = services.GetRequiredService<ClientAuthority>();
        restored.Refresh();
        Assert.Equal(thumbprint, restored.Authority()!.Thumbprint);
        Assert.Equal(["updates.example"], restored.Current!.Names);
    }

    private static Task<VorratFixture> StartAsync(Func<VorratOptions, VorratOptions>? configure = null) => VorratFixture.StartAsync(configure: o => (configure ?? (x => x))(o with { ClientUrls = null }), services: s => s.AddSingleton<IClientEndpointModule, Probe>());

    private static async Task SetUpAsync(WebApplication app)
    {
        await app.Services.GetRequiredService<SetupService>().CompleteAsync(new SetupInput
        {
            Code = app.Services.GetRequiredService<ServerStart>().SetupCode, InstanceName = "Test", Language = "de", TimeZone = "Europe/Berlin",
            Admin = new SetupAdmin { UserName = "admin", DisplayName = "Anna Admin", Password = VorratFixture.Password },
        }, new ClientInfo("127.0.0.1", null));
    }

    private static HttpClient Trusting(X509Certificate2 authority) => new(new SocketsHttpHandler
    {
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, errors) => (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 && Trusted((X509Certificate2)certificate!, authority, DateTimeOffset.UtcNow) },
    });

    private static bool Trusted(X509Certificate2 certificate, X509Certificate2 authority, DateTimeOffset at)
    {
        using var chain = new X509Chain { ChainPolicy = { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck, VerificationTime = at.UtcDateTime } };
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(certificate);
    }

    private sealed class Probe : IClientEndpointModule
    {
        public void Map(IEndpointRouteBuilder endpoints)
        {
            endpoints.MapGet("/probe", () => "da");
            endpoints.MapPost("/probe", async (HttpRequest request) => { await request.Body.CopyToAsync(Stream.Null); });
            endpoints.MapPost("/probe/klein", async (HttpRequest request) => { await request.Body.CopyToAsync(Stream.Null); }).WithMetadata(new RequestSizeLimitAttribute(100));
            endpoints.MapGet("/probe/fehler", string () => throw new InvalidOperationException("geheim"));
            endpoints.MapGet("/probe/rechte", (IAccess access) => access.Actor.DisplayName);
        }
    }

    private sealed class Wrong : IClientEndpointModule
    {
        public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/api/v1/falsch", () => "x");
    }
}
