// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Sync;

/// <summary>Ein Server mit dem Nachbau von Microsofts Dienst, kurzem Takt, einstellbarem Platz und Freigaben, die der Test bestimmt.</summary>
internal sealed class UpstreamServer : IAsyncDisposable
{
    private UpstreamServer(FakeUpstream upstream) => Upstream = upstream;

    public FakeUpstream Upstream { get; }

    public VorratFixture Server { get; private set; } = null!;

    /// <summary>Freigegebene Updates; ändern mit <see cref="ApproveAsync"/>.</summary>
    public FakeUsage Usage { get; } = new();

    /// <summary>Freie Bytes auf dem Datenträger.</summary>
    public long Free { get; set; } = 500L << 30;

    /// <summary>Ordner der Update-Dateien.</summary>
    public string Folder => Path.Combine(Server.Options.DataFolder, "inhalt");

    /// <summary>Weitere Dienste, nach allen anderen angemeldet.</summary>
    private Action<IServiceCollection>? _more;

    public static async Task<UpstreamServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, IEnumerable<FakeUpdate>? updates = null, Action<IServiceCollection>? services = null)
    {
        var result = new UpstreamServer(await FakeUpstream.StartAsync(updates)) { _more = services };
        try
        {
            result.Server = await VorratFixture.StartAsync(kind, services: result.Services);
            return result;
        }
        catch
        {
            await result.Upstream.DisposeAsync();
            throw;
        }
    }

    public Task RestartAsync() => Server.RestartAsync(services: Services);

    private void Services(IServiceCollection services)
    {
        services.AddSingleton(new UpstreamEndpoints { Service = Upstream.Address, ContentHosts = ["127.0.0.1"] });
        services.AddSingleton(new SyncTimes { Poll = TimeSpan.FromMilliseconds(100), Progress = TimeSpan.Zero, RetryDelay = TimeSpan.FromMilliseconds(1) });
        services.AddSingleton(new ContentTimes { Poll = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.FromMilliseconds(1) });
        services.AddSingleton(new DiskSpace(_ => Free));
        services.AddSingleton<IContentUsage>(Usage);
        _more?.Invoke(services);
    }

    /// <summary>Verlangt einen Lauf und wartet auf sein Ende.</summary>
    public async Task<SyncRun> SyncAsync(SyncScope scope = SyncScope.Full) => await EndAsync((await Server.Get<ISync>().StartAsync(Server.System, SyncTrigger.Manual, scope)).Id);

    public async Task<SyncRun> EndAsync(string id)
    {
        SyncRun run = null!;
        await UntilAsync(async () => (run = await Server.Get<SyncService>().GetAsync(Server.System, id)).State != SyncRunState.Running);
        return run;
    }

    /// <summary>Lädt die Kategorien und wählt aus.</summary>
    public async Task SelectAsync(Guid[]? products = null, Guid[]? classifications = null)
    {
        var service = Server.Get<SyncSelectionService>();
        var selection = await service.GetAsync(Server.System, "en");
        if (selection.Products.Count == 0)
        {
            Assert.Equal(SyncRunState.Succeeded, (await SyncAsync(SyncScope.Categories)).State);
            selection = await service.GetAsync(Server.System, "en");
        }
        await service.SaveAsync(Server.System, new SyncSelectionInput { Products = products ?? [ProductA, ProductB], Classifications = classifications ?? [FakeCatalog.Security, Updates] }, selection.Version);
    }

    /// <summary>Gibt genau diese Updates frei, so wie es das Modul <c>approvals</c> tut: Anforderung und Stand in einer Transaktion.</summary>
    public Task ApproveAsync(params Guid[] updates) => Server.Db.WriteAsync(async tx =>
    {
        Usage.Wanted = updates;
        await Server.Get<IContentFiles>().RequestAsync(tx, updates);
        await Server.Get<IStamps>().BumpAsync(tx, ApprovalTopics.Stamp);
    });

    public async Task<ContentState> StateAsync(Guid update) => (await Server.Get<IContentFiles>().StatesAsync([update]))[update].State;

    public Task WaitAsync(Guid update, ContentState state) => UntilAsync(async () => await StateAsync(update) == state);

    public string PathOf(FakeFile file) => Path.Combine(Folder, file.Sha256[..2], file.Sha256[2..4], file.Sha256);

    /// <summary>Arten der gespeicherten Betriebsereignisse, älteste zuerst.</summary>
    public async Task<IReadOnlyList<string>> EventsAsync(string source) => await Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type FROM operational_events WHERE source = @source ORDER BY id", new { source }));

    public static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 20, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started).TotalSeconds < seconds, $"Nicht eingetreten: {what}");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        await Upstream.DisposeAsync();
    }
}

/// <summary>Freigaben, die der Test vorgibt.</summary>
internal sealed class FakeUsage : IContentUsage
{
    public volatile IReadOnlyCollection<Guid> Wanted = [];

    public Task<IReadOnlyCollection<Guid>> WantedAsync(DbSession session) => Task.FromResult(Wanted);
}
