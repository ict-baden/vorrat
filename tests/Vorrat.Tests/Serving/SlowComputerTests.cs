// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Api;
using Vorrat.Core;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Core.Serving;
using Vorrat.Hosting;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Serving;

/// <summary>Rechner, die ihre Antwort nicht abnehmen oder ihre Anfrage nicht zu Ende bringen, an echten Verbindungen. Sie halten die übrigen nicht auf.</summary>
public sealed class SlowComputerTests
{
    [Fact]
    public async Task A_computer_that_does_not_read_its_answer_holds_up_nobody()
    {
        using var folder = new TempFolder();
        await using var app = await StartAsync(folder, new ServingTimes { Part = TimeSpan.FromSeconds(4) });
        var part = FakeUpdate.Software(Guid.NewGuid(), "Large", [new FakeFile("large.cab", Content(100, 5000))], prerequisites: [X64]);
        part = part with { Xml = part.Xml.Replace("</upd:Update>", $"<upd:ApplicabilityRules><upd:IsInstalled><upd:Text Value=\"{new string('x', 40_000_000)}\" /></upd:IsInstalled></upd:ApplicabilityRules></upd:Update>", StringComparison.Ordinal) };
        var bundle = FakeUpdate.Bundle(Guid.NewGuid(), "Large", "9100000", ProductA, FakeCatalog.Security, [part]);
        var writer = app.Services.GetRequiredService<ICatalogWriter>();
        await writer.ImportAsync(Actor.System(), new[] { bundle, part }.Concat(Standard().Where(u => u.IsCategory)).AsSources());
        await writer.PublishAsync(Actor.System());

        var stuck = new Stuck();
        using var slow = Http(app, "127.0.0.2", stuck);
        using var second = Http(app, "127.0.0.3");
        using var neighbour = Http(app, "127.0.0.2");
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var never = Computer(slow, "LANGSAM").ScanAsync(end.Token);
        await stuck.Reached.Task.WaitAsync(end.Token);
        Assert.Equal([bundle.Identity.UpdateId], (await Computer(second, "PLATZ-01").ScanAsync(end.Token)).DetectOnly);
        // Hinter derselben Adresse geht es weiter, sobald der Server die stehende Verbindung aufgibt.
        Assert.Equal([bundle.Identity.UpdateId], (await Computer(neighbour, "PLATZ-02").ScanAsync(end.Token)).DetectOnly);
        stuck.Go.SetResult();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => never);
        await app.StopAsync();
    }

    [Fact]
    public async Task Unfinished_requests_are_limited_per_address_and_small_ones_in_size()
    {
        using var folder = new TempFolder();
        // Kestrel trennt eine stockende Anfrage nach fünf Sekunden von selbst. Auf einem langsamen Rechner wäre die erste schon weg, bevor die letzte steht.
        await using var app = await StartAsync(folder, services: s => s.Configure<KestrelServerOptions>(o => o.Limits.MinRequestBodyDataRate = null));
        var stalled = new List<TcpClient>();
        try
        {
            // Der Kopf verspricht mehr, als kommt; der Server wartet auf den Rest.
            for (var i = 0; i < ClientConcurrency.PerAddress; i++) stalled.Add(await BeginAsync(app, "127.0.0.2", WindowsOperation.SyncUpdates, 1_000_000));
            using var same = Http(app, "127.0.0.2");
            using var other = Http(app, "127.0.0.3");
            // Kommt die Nachfrage an, bevor alle stehen, belegt sie selbst einen Platz, und eine der stockenden wird abgewiesen: dann eine nachlegen.
            var refused = await UntilAsync(same, HttpStatusCode.ServiceUnavailable, async () => stalled.Add(await BeginAsync(app, "127.0.0.2", WindowsOperation.SyncUpdates, 1_000_000)));
            Assert.Equal(10, refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
            Assert.Equal(HttpStatusCode.NotFound, (await same.GetAsync("/Content/09/x.cab")).StatusCode); // Dateien zählen nicht
            Assert.Equal(HttpStatusCode.OK, (await ConfigAsync(other)).StatusCode);
            foreach (var client in stalled) client.Dispose();
            await UntilAsync(same, HttpStatusCode.OK);

            // Wer nur Einstellungen will, braucht keine Megabytes; das steht fest, bevor etwas gelesen ist.
            using var large = await BeginAsync(app, "127.0.0.3", WindowsOperation.GetConfig, 100_000);
            var buffer = new byte[100];
            var read = await large.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.StartsWith("HTTP/1.1 413", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        }
        finally
        {
            foreach (var client in stalled) client.Dispose();
        }
        await app.StopAsync();
    }

    [Fact]
    public void All_addresses_together_are_limited_too()
    {
        var concurrency = new ClientConcurrency();
        Assert.Equal(ClientConcurrency.Total, Enumerable.Range(0, 1000).Count(n => concurrency.TryEnter($"10.0.0.{n % 100}")));
        concurrency.Leave("10.0.0.1");
        Assert.True(concurrency.TryEnter("10.0.0.200"));
        Assert.False(concurrency.TryEnter("10.0.0.201"));
    }

    private static async Task<WebApplication> StartAsync(TempFolder folder, ServingTimes? times = null, Action<IServiceCollection>? services = null)
    {
        var options = new VorratOptions { DataFolder = folder.Path, Urls = ["http://127.0.0.1:0"], ClientUrls = ["http://127.0.0.1:0"], PasswordIterations = 1000, Log = new LogOptions { File = false, Level = "error" } };
        var app = ServerHost.Build(options, b =>
        {
            b.Services.AddSingleton(times ?? new ServingTimes());
            services?.Invoke(b.Services);
        });
        await app.StartAsync();
        await app.Services.GetRequiredService<SetupService>().CompleteAsync(new SetupInput
        {
            Code = app.Services.GetRequiredService<ServerStart>().SetupCode, InstanceName = "Test", Language = "de", TimeZone = "Europe/Berlin",
            Admin = new SetupAdmin { UserName = "admin", DisplayName = "Anna Admin", Password = VorratFixture.Password },
        }, new ClientInfo("127.0.0.1", null));
        return app;
    }

    private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<Listeners>().Addresses(client: true).Single());

    /// <summary>Verbindungen von einer eigenen Adresse dieses Computers.</summary>
    private static async Task<Socket> ConnectAsync(WebApplication app, string from, CancellationToken ct = default)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, ReceiveBufferSize = 64 * 1024 };
        socket.Bind(new IPEndPoint(IPAddress.Parse(from), 0));
        await socket.ConnectAsync(IPAddress.Loopback, Address(app).Port, ct);
        return socket;
    }

    private static HttpClient Http(WebApplication app, string from, DelegatingHandler? outer = null)
    {
        var inner = new SocketsHttpHandler { ConnectCallback = async (_, ct) => new NetworkStream(await ConnectAsync(app, from, ct), ownsSocket: true) };
        if (outer is not null) outer.InnerHandler = inner;
        return new HttpClient(outer ?? (HttpMessageHandler)inner) { BaseAddress = Address(app) };
    }

    private static WindowsClientSimulator Computer(HttpClient http, string name)
    {
        var client = new WindowsClientSimulator(http, name);
        client.Installed.UnionWith([Company, ProductA, FakeCatalog.Security, Updates, X64]);
        return client;
    }

    private static Task<HttpResponseMessage> ConfigAsync(HttpClient http) => http.SendAsync(WindowsClientSimulator.Request(WindowsOperation.GetConfig, "<protocolVersion>2.90</protocolVersion>"));

    private static async Task<HttpResponseMessage> UntilAsync(HttpClient http, HttpStatusCode status, Func<Task>? before = null)
    {
        for (var i = 0; ; i++)
        {
            var answer = await ConfigAsync(http);
            if (answer.StatusCode == status) return answer;
            Assert.True(i < 200, $"bleibt bei {answer.StatusCode}");
            if (before is not null) await before();
            await Task.Delay(50);
        }
    }

    private static async Task<TcpClient> BeginAsync(WebApplication app, string from, WindowsOperation operation, int length)
    {
        var client = new TcpClient { Client = await ConnectAsync(app, from) };
        var path = operation.Service() == WindowsService.Client ? "/ClientWebService/client.asmx" : throw new ArgumentOutOfRangeException(nameof(operation));
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: updates.example\r\nContent-Type: text/xml; charset=utf-8\r\nSOAPAction: \"{operation.Action()}\"\r\nContent-Length: {length}\r\n\r\n<s:Envelope"));
        return client;
    }

    /// <summary>Nimmt von der ersten großen Antwort nur den Kopf an.</summary>
    private sealed class Stuck : DelegatingHandler
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var answer = await base.SendAsync(request, cancellationToken);
            if (answer.Content.Headers.ContentLength > 10_000_000)
            {
                Reached.TrySetResult();
                await Go.Task.WaitAsync(cancellationToken);
            }
            return answer;
        }
    }
}
