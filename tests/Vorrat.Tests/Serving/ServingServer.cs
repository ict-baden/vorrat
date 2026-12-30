// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Api;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Tests.Serving;

/// <summary>Ein Server mit echtem Katalog und echtem Windows-Zugang; Freigaben, Rechner und Dateien gibt der Test vor.</summary>
public sealed class ServingServer : IAsyncDisposable
{
    /// <summary>Gruppe der Rechner, solange ein Test nichts anderes sagt.</summary>
    public const string Group = ComputerGroup.UnassignedId;

    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private int _plans;

    private ServingServer()
    {
        Approvals = new FakeApprovals(() => Server.Get<ICatalog>());
        Files = new FakeContentFiles(() => Server.Get<ICatalog>());
    }

    /// <summary>Der Server.</summary>
    public VorratFixture Server { get; private set; } = null!;

    /// <summary>Freigaben.</summary>
    public FakeApprovals Approvals { get; }

    /// <summary>Rechner.</summary>
    public FakeComputers Computers { get; } = new();

    /// <summary>Update-Dateien.</summary>
    public FakeContentFiles Files { get; }

    /// <summary>Abweichende Gruppe je Rechner; leer heißt: gelöscht.</summary>
    public ConcurrentDictionary<string, string> Moved { get; } = new(StringComparer.Ordinal);

    /// <summary>So oft wurden Entscheidungen einer Gruppe abgefragt.</summary>
    public int Plans => _plans;

    /// <summary>Startet einen Server mit diesen Updates.</summary>
    public static async Task<ServingServer> StartAsync(IReadOnlyList<FakeUpdate>? updates = null, DatabaseKind kind = DatabaseKind.Sqlite, Func<VorratOptions, VorratOptions>? configure = null)
    {
        var result = new ServingServer();
        result.Server = await VorratFixture.StartAsync(kind, configure, result.AddServices);
        await result.AddAsync(updates ?? FakeCatalog.Standard());
        return result;
    }

    /// <summary>Startet den Server auf denselben Daten neu.</summary>
    public Task RestartAsync() => Server.RestartAsync(services: AddServices);

    /// <summary>Nimmt Updates auf.</summary>
    public async Task AddAsync(IReadOnlyList<FakeUpdate> updates)
    {
        await Server.AddUpdatesAsync(updates);
        foreach (var file in updates.SelectMany(u => u.Files)) _files[file.Sha1] = file.Content;
    }

    /// <summary>Entscheidet über ein Update; bei einer Freigabe sind die Dateien danach da.</summary>
    public async Task DecideAsync(Guid updateId, DecisionReason reason, DateTimeOffset? deadline = null, string group = Group, bool ready = true)
    {
        Approvals.Set(group, updateId, reason, Now, deadline);
        if (reason == DecisionReason.Approved)
        {
            await Server.Db.WriteAsync(tx => Files.RequestAsync(tx, [updateId]));
            if (ready) await FinishFilesAsync();
        }
        await BumpAsync(ApprovalTopics.Stamp);
    }

    /// <summary>Lehnt ein Update ab.</summary>
    public async Task DeclineAsync(Guid updateId)
    {
        Approvals.Decline(updateId);
        await BumpAsync(ApprovalTopics.Stamp);
    }

    /// <summary>Alle angeforderten Dateien sind da.</summary>
    public async Task FinishFilesAsync()
    {
        Files.Finish(Now);
        await BumpAsync(ContentTopics.Stamp);
    }

    /// <summary>Erhöht einen Stand, wie es das Modul in seiner Transaktion täte.</summary>
    public Task BumpAsync(string stamp) => Server.Db.WriteAsync(tx => Server.Get<IStamps>().BumpAsync(tx, stamp));

    /// <summary>Ein Windows-Rechner, auf den alles aus <see cref="FakeCatalog"/> für das erste Produkt passt.</summary>
    public WindowsClientSimulator Computer(string name = "PLATZ-01", string address = "10.0.0.1", params Guid[] installed)
    {
        var client = new WindowsClientSimulator(Server.WindowsSide(address), name);
        client.Installed.UnionWith(installed.Length > 0 ? installed : [FakeCatalog.Company, FakeCatalog.ProductA, FakeCatalog.Security, FakeCatalog.Updates, FakeCatalog.X64]);
        return client;
    }

    /// <summary>Kennung des Rechners auf dem Server.</summary>
    public async Task<string> IdOfAsync(WindowsClientSimulator client) => (await Computers.IdentifyAsync(new ComputerHello(client.ClientId, client.Name, null, null)))!.Id;

    /// <summary>Uhr des Servers.</summary>
    public DateTimeOffset Now => Server.Get<Clock>().Now;

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => Server.DisposeAsync();

    private void AddServices(IServiceCollection services)
    {
        services.AddSingleton(Intercept<IComputers>(Computers, async (method, call) =>
        {
            if (method.Name is not (nameof(IComputers.FindAsync) or nameof(IComputers.IdentifyAsync)) || call is not Task<ComputerIdentity?> task) return call;
            if (await task is { } found && Moved.TryGetValue(found.Id, out var group)) return Task.FromResult(group.Length == 0 ? null : found with { GroupId = group });
            return task;
        }));
        services.AddSingleton(Intercept<IApprovals>(Approvals, (method, call) =>
        {
            if (method.Name == nameof(IApprovals.DecideAsync)) Interlocked.Increment(ref _plans);
            return Task.FromResult<object?>(call);
        }));
        services.AddSingleton<IContentFiles>(Files);
        services.AddSingleton<IClientEndpointModule>(new ContentEndpoint(_files));
    }

    /// <summary>Lässt Aufrufe durch und gibt dem Test das Ergebnis in die Hand, ohne die ganze Schnittstelle nachzubauen.</summary>
    private static T Intercept<T>(T inner, Func<MethodInfo, object?, Task<object?>> after) where T : class
    {
        var proxy = DispatchProxy.Create<T, Interceptor>();
        ((Interceptor)(object)proxy).Set(inner, after);
        return proxy;
    }

    /// <summary>Umsetzung von <see cref="Intercept{T}"/>.</summary>
    public class Interceptor : DispatchProxy
    {
        private object _inner = null!;
        private Func<MethodInfo, object?, Task<object?>> _after = null!;

        internal void Set(object inner, Func<MethodInfo, object?, Task<object?>> after) => (_inner, _after) = (inner, after);

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _after(targetMethod!, targetMethod!.Invoke(_inner, args)).GetAwaiter().GetResult(); // die Nachbauten antworten sofort
    }

    /// <summary>Liefert die erfundenen Dateien mit Teilabruf aus; geht dem Endpunkt des Moduls <c>content</c> vor.</summary>
    private sealed class ContentEndpoint(ConcurrentDictionary<string, byte[]> files) : IClientEndpointModule
    {
        public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/Content/{folder}/{name}", (string name) =>
            ContentAddress.Sha1Of(name) is { } sha1 && files.TryGetValue(sha1, out var bytes) ? Results.Bytes(bytes, "application/octet-stream", enableRangeProcessing: true) : Results.NotFound()).WithOrder(-1);
    }
}
