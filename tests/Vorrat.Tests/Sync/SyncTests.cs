// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Sync;

/// <summary>Abgleich gegen den Nachbau von Microsofts Dienst: Auswahl, Anker, Abbruch, Fehler, Betrieb ohne Netz.</summary>
public sealed class SyncTests
{
    [DbTheory]
    public async Task First_the_categories_then_only_what_is_selected(DatabaseKind kind)
    {
        await using var test = await UpstreamServer.StartAsync(kind);
        var admin = await test.Server.SignInAsync();
        await admin.PostAsync("/sync/runs", new { scope = "full" }).Fails(SyncErrors.NothingSelected);
        var started = await admin.PostAsync("/sync/runs", new { scope = "categories" }).Ok(HttpStatusCode.Accepted);
        var categories = await test.EndAsync((string)started["id"]!);
        Assert.Equal((SyncRunState.Succeeded, 6, 0, "Anna Admin"), (categories.State, categories.Done, categories.NewUpdates, categories.RequestedBy!.Name));

        var selection = await admin.GetAsync("/sync/selection?language=de").Ok();
        Assert.Equal((false, 0), ((bool)selection["configured"]!, (int)selection["version"]!));
        var suggested = selection["classifications"]!.AsArray().Where(c => (bool)c!["suggested"]!).Select(c => (Guid)c!["id"]!);
        Assert.Equal([FakeCatalog.Security], suggested);
        Assert.Equal(Company, (Guid)selection["products"]!.AsArray().Single(p => (Guid)p!["id"]! == ProductA)!["parentId"]!);
        await admin.PutAsync("/sync/selection", new { version = 0, products = new[] { ProductA }, classifications = new[] { FakeCatalog.Security, Updates } }).Ok();

        var run = await test.SyncAsync();
        Assert.Equal((SyncRunState.Succeeded, 1, 2, 2), (run.State, run.NewUpdates, run.Done, run.Total));
        var graph = await test.Server.Get<ICatalog>().GraphAsync();
        Assert.Equal([BundleA], graph.Offerable.Select(n => n.UpdateId));
        Assert.True((await test.Server.Get<SyncSelectionService>().GetAsync(test.Server.System, "en")).Products.Single(p => p.Id == ProductA).Synced);

        // Nichts Neues: kein neuer Stand, sonst rechnete der Windows-Zugang nach jedem Abgleich alles neu.
        Assert.Equal((SyncRunState.Succeeded, 0, 0), await test.SyncAsync() is var again ? (again.State, again.NewUpdates, again.Total) : default);
        Assert.Equal(graph.Stamp, (await test.Server.Get<ICatalog>().GraphAsync()).Stamp);
        Assert.Equal(["sync.newUpdates"], await test.EventsAsync("sync"));
        var status = await admin.GetAsync("/sync").Ok();
        Assert.True((bool)status["configured"]! && status["current"] is null && status["lastSuccessAt"] is not null && status["nextAt"] is not null);
    }

    [Fact]
    public async Task Later_runs_ask_only_for_changes_but_for_everything_of_a_new_product()
    {
        await using var test = await UpstreamServer.StartAsync();
        await test.SelectAsync([ProductA]);
        await test.SyncAsync();
        await test.SelectAsync([ProductA, ProductB]);
        await test.SyncAsync();
        var asked = test.Upstream.Requests.Last(r => r.Operation == "GetRevisionIdList").Body;
        Assert.Contains($"<Id>{ProductA}</Id><Delta>true</Delta>", asked);
        Assert.Contains($"<Id>{ProductB}</Id><Delta>false</Delta>", asked);
        Assert.Contains("<Anchor>", asked);
        Assert.Equal(2, (await test.Server.Get<ICatalog>().GraphAsync()).Offerable.Count);

        // Abgewählt und wieder ausgewählt: Was dazwischen kam, hat der Anker übersprungen.
        await test.SelectAsync([ProductA]);
        test.Upstream.Publish(FakeUpdate.Bundle(Guid.NewGuid(), "2026-02 Update for Example OS 2 (KB9000003)", "9000003", ProductB, Updates, [Standard().Single(u => u.Identity.UpdateId == ChildB)]));
        Assert.Equal(0, (await test.SyncAsync()).NewUpdates);
        await test.SelectAsync([ProductA, ProductB]);
        Assert.Equal(1, (await test.SyncAsync()).NewUpdates);
    }

    [DbTheory]
    public async Task Of_many_starts_exactly_one_runs(DatabaseKind kind)
    {
        await using var test = await UpstreamServer.StartAsync(kind);
        test.Upstream.Fail("GetAuthConfig", FakeFault.Hang);
        var service = test.Server.Get<ISync>();
        var starts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                return (await service.StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Categories)).Id;
            }
            catch (ApiException ex) when (ex.Code == SyncErrors.Running.Code)
            {
                return null;
            }
        }));
        Assert.Single(starts, s => s is not null);
    }

    [Fact]
    public async Task A_run_waits_while_another_node_holds_the_lease()
    {
        await using var test = await UpstreamServer.StartAsync();
        var lease = await test.Server.Get<ILeases>().TryAcquireAsync("sync.run");
        var run = await test.Server.Get<ISync>().StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Categories);
        await Task.Delay(500);
        Assert.Empty(test.Upstream.Requests);
        await lease!.DisposeAsync();
        Assert.Equal(SyncRunState.Succeeded, (await test.EndAsync(run.Id)).State);
    }

    [DbTheory]
    public async Task A_failed_run_keeps_the_anchor_and_the_next_one_continues(DatabaseKind kind)
    {
        await using var test = await UpstreamServer.StartAsync(kind);
        await test.SelectAsync();
        var anchors = () => test.Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT name FROM sync_anchors ORDER BY name"));
        test.Upstream.Fail("GetUpdateData", FakeFault.Http(503), 40);
        var failed = await test.SyncAsync();
        Assert.Equal((SyncRunState.Failed, SyncErrors.Busy.Code), (failed.State, failed.Error!.Code));
        Assert.Equal(["categories"], await anchors());
        Assert.Empty((await test.Server.Get<ICatalog>().GraphAsync()).Offerable);

        while (test.Upstream.Requests.Count(r => r.Operation == "GetUpdateData") < 41) await test.SyncAsync(); // bis die Störung aufgebraucht ist
        var status = await test.Server.Get<ISync>().StatusAsync();
        while (status.Last!.State != SyncRunState.Succeeded) status = status with { Last = await test.SyncAsync() };
        Assert.Equal(["categories", "updates"], await anchors());
        Assert.Equal(2, (await test.Server.Get<ICatalog>().GraphAsync()).Offerable.Count);
        var events = await test.EventsAsync("sync");
        Assert.Equal((1, 1), (events.Count(e => e == SyncTopics.Failed), events.Count(e => e == SyncTopics.Recovered))); // nur der Wechsel ist ein Ereignis
    }

    [Fact]
    public async Task What_a_broken_run_has_stored_becomes_visible_with_the_next_one()
    {
        await using var test = await UpstreamServer.StartAsync();
        await test.SelectAsync();
        // Alles aufgenommen, aber der Lauf endete vor der Veröffentlichung.
        await test.Server.Get<ICatalogWriter>().ImportAsync(Actor.System(), Standard().AsSources());
        Assert.Empty((await test.Server.Get<ICatalog>().GraphAsync()).Offerable);
        Assert.Equal((SyncRunState.Succeeded, 0), await test.SyncAsync() is var run ? (run.State, run.Total) : default);
        Assert.Equal(2, (await test.Server.Get<ICatalog>().GraphAsync()).Offerable.Count);
    }

    [Fact]
    public async Task Revisions_Microsoft_does_not_deliver_are_asked_for_again_but_not_forever()
    {
        var updates = Standard();
        var lost = FakeUpdate.Software(Guid.NewGuid(), "Child C", [new FakeFile("windows-kb9000004-x64.cab", FakeCatalog.Content(100, 4))], prerequisites: [X64]);
        var bundle = FakeUpdate.Bundle(Guid.NewGuid(), "2026-02 Update for Example OS 1 (KB9000004)", "9000004", ProductA, FakeCatalog.Security, [lost]);
        await using var test = await UpstreamServer.StartAsync(updates: [.. updates, bundle]); // genannt wird das Teil, geliefert nicht
        await test.SelectAsync();
        var run = await test.SyncAsync();
        Assert.Equal((SyncRunState.Succeeded, 1), (run.State, run.Rejected));
        Assert.Contains(lost.Identity.UpdateId.ToString(), run.Detail);
        Assert.False((await test.Server.Get<ICatalog>().GraphAsync()).Find(bundle.Identity.UpdateId)!.IsOfferable);
        for (var i = 1; i < SyncRunner.MaxTries; i++) Assert.Equal(1, (await test.SyncAsync()).Rejected);
        Assert.Equal(0, (await test.SyncAsync()).Rejected);

        // Eine neue Revision des Bündels nennt ein Teil, das es inzwischen gibt.
        var found = lost.Revised(201);
        test.Upstream.Publish(found, FakeUpdate.Bundle(bundle.Identity.UpdateId, "2026-02 Update for Example OS 1 (KB9000004)", "9000004", ProductA, FakeCatalog.Security, [found], revision: 201));
        await test.SyncAsync();
        Assert.True((await test.Server.Get<ICatalog>().GraphAsync()).Find(bundle.Identity.UpdateId)!.IsOfferable);
    }

    [Fact]
    public async Task Without_a_network_nothing_ever_connects()
    {
        await using var test = await UpstreamServer.StartAsync();
        await test.SelectAsync();
        await test.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline });
        var before = test.Upstream.Requests.Count;
        await test.Server.Get<ISync>().StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Full).Throws(SyncErrors.Offline);
        test.Server.Time.Advance(TimeSpan.FromDays(3)); // Zeitplan
        Assert.Null((await test.Server.Get<ISync>().StatusAsync()).NextAt);
        // Ein Lauf, der noch aus der Zeit mit Netz ansteht
        await test.Server.Db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO sync_runs (id, trigger_kind, scope, state, started_at) VALUES ('alt', 'manual', 'full', 'running', 1)"));
        var run = await test.EndAsync("alt");
        Assert.Equal((SyncRunState.Cancelled, SyncErrors.Offline.Code), (run.State, run.Error!.Code));
        await Task.Delay(500);
        Assert.Equal(before, test.Upstream.Requests.Count);
        Assert.DoesNotContain(SyncTopics.Failed, await test.EventsAsync("sync"));
    }

    [Fact]
    public async Task Switching_to_packages_only_stops_a_run_at_once()
    {
        await using var test = await UpstreamServer.StartAsync();
        test.Upstream.Fail("GetRevisionIdList", FakeFault.Hang);
        var run = await test.Server.Get<ISync>().StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Categories);
        await UpstreamServer.UntilAsync(() => Task.FromResult(test.Upstream.Requests.Any(r => r.Operation == "GetRevisionIdList")));
        await test.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline });
        Assert.Equal((SyncRunState.Cancelled, SyncErrors.Offline.Code), await test.EndAsync(run.Id) is var end ? (end.State, end.Error!.Code) : default);
    }

    [Fact]
    public async Task Cancelling_works_while_Microsoft_is_silent_and_a_new_run_can_start()
    {
        await using var test = await UpstreamServer.StartAsync();
        var admin = await test.Server.SignInAsync();
        using var events = await admin.EventsAsync("sync");
        test.Upstream.Fail("GetRevisionIdList", FakeFault.Hang);
        var id = (string)(await admin.PostAsync("/sync/runs", new { scope = "categories" }).Ok())["id"]!;
        Assert.Equal(id, (string)(await events.NextAsync("sync"))["run"]!);
        await UpstreamServer.UntilAsync(() => Task.FromResult(test.Upstream.Requests.Any(r => r.Operation == "GetRevisionIdList")));
        Assert.Equal("cancelled", (string)(await admin.PostAsync($"/sync/runs/{id}/cancel").Ok())["state"]!);
        Assert.Equal(SyncRunState.Succeeded, (await test.SyncAsync(SyncScope.Categories)).State);
        Assert.Equal("cancelled", (string)(await admin.PostAsync($"/sync/runs/{id}/cancel").Ok())["state"]!); // noch einmal schadet nicht
        Assert.Equal(["succeeded", "cancelled"], (await admin.GetAsync("/sync/runs").Ok())["items"]!.AsArray().Select(r => (string)r!["state"]!));
        await admin.PostAsync($"/sync/runs/{Ids.New()}/cancel").Fails(CommonErrors.NotFound);
    }

    [Fact]
    public async Task A_run_goes_on_after_a_restart_of_the_server()
    {
        await using var test = await UpstreamServer.StartAsync();
        test.Upstream.Fail("GetRevisionIdList", FakeFault.Hang);
        var run = await test.Server.Get<ISync>().StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Categories);
        await UpstreamServer.UntilAsync(() => Task.FromResult(test.Upstream.Requests.Any(r => r.Operation == "GetRevisionIdList")));
        await test.RestartAsync();
        Assert.Equal((SyncRunState.Succeeded, 6), await test.EndAsync(run.Id) is var end ? (end.State, end.Done) : default);
    }

    [Fact]
    public async Task The_schedule_starts_runs_and_repeats_failed_ones_after_an_hour()
    {
        await using var test = await UpstreamServer.StartAsync();
        await test.SelectAsync();
        var sync = test.Server.Get<ISync>();
        var next = (await sync.StatusAsync()).NextAt!.Value;
        Assert.InRange(next - test.Server.Time.GetUtcNow(), TimeSpan.Zero, TimeSpan.FromHours(25));
        test.Upstream.Fail("GetRevisionIdList", FakeFault.Http(403));
        test.Server.Time.Advance(next - test.Server.Time.GetUtcNow() + TimeSpan.FromSeconds(1));
        await UpstreamServer.UntilAsync(async () => (await sync.StatusAsync()).Last is { State: SyncRunState.Failed, Trigger: SyncTrigger.Schedule, RequestedBy: null });
        Assert.InRange((await sync.StatusAsync()).NextAt!.Value - test.Server.Time.GetUtcNow(), TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(60));
        test.Server.Time.Advance(TimeSpan.FromHours(1));
        await UpstreamServer.UntilAsync(async () => (await sync.StatusAsync()).Last is { State: SyncRunState.Succeeded, Trigger: SyncTrigger.Schedule });
        await test.Server.ChangeAsync<SyncSchedule>(s => s with { Enabled = false });
        Assert.Null((await sync.StatusAsync()).NextAt);
    }

    [Fact]
    public async Task The_schedule_goes_on_after_the_clock_ran_ahead_for_a_while()
    {
        await using var test = await UpstreamServer.StartAsync();
        await test.SelectAsync();
        var sync = test.Server.Get<ISync>();
        test.Server.Time.Advance(TimeSpan.FromDays(365));
        await UpstreamServer.UntilAsync(async () => (await sync.StatusAsync()).Last is { State: SyncRunState.Succeeded, Trigger: SyncTrigger.Schedule });
        test.Server.Time.Advance(TimeSpan.FromDays(-365));
        await UpstreamServer.UntilAsync(async () => (await sync.StatusAsync()).NextAt < test.Server.Time.GetUtcNow().AddHours(25));
        var runs = await RunsAsync();
        test.Server.Time.Advance(TimeSpan.FromHours(25));
        await UpstreamServer.UntilAsync(async () => await RunsAsync() == runs + 1);
        Assert.True((await sync.StatusAsync()).LastSuccessAt < test.Server.Time.GetUtcNow().AddMinutes(1));

        Task<long> RunsAsync() => test.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM sync_runs WHERE trigger_kind = 'schedule' AND state = 'succeeded'"));
    }

    [Fact]
    public async Task With_a_full_disk_the_sync_fails_clearly_and_leaves_Microsoft_alone()
    {
        await using var test = await UpstreamServer.StartAsync();
        test.Free = 100L << 20;
        var run = await test.SyncAsync(SyncScope.Categories);
        Assert.Equal((SyncRunState.Failed, SyncErrors.DiskFull.Code), (run.State, run.Error!.Code));
        Assert.Empty(test.Upstream.Requests);
        Assert.Equal([SyncTopics.Failed], await test.EventsAsync("sync"));
        test.Free = 10L << 30;
        Assert.Equal(SyncRunState.Succeeded, (await test.SyncAsync(SyncScope.Categories)).State);
    }

    /// <summary>Die Datenbank nimmt nichts mehr an, obwohl der gemessene Platz reicht, zum Beispiel wegen eines Kontingents.</summary>
    [Fact]
    public async Task While_the_database_refuses_everything_the_attempts_become_rarer()
    {
        var writer = new FullWriter();
        await using var test = await UpstreamServer.StartAsync(services: writer.Register);
        writer.Full = true;
        var run = await test.Server.Get<ISync>().StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Categories);
        // Pausen von 0,1 – 0,2 – 0,4 – 0,8 Sekunden. Geprüft ist nur, dass sie nicht kürzer sind: Wie lange ein Versuch selbst dauert, hängt vom Rechner ab.
        await UpstreamServer.UntilAsync(() => Task.FromResult(writer.Attempts.Count >= 5));
        var attempts = writer.Attempts.Take(5).ToList();
        Assert.InRange(Stopwatch.GetElapsedTime(attempts[3], attempts[4]), TimeSpan.FromMilliseconds(700), TimeSpan.MaxValue);
        Assert.InRange(Stopwatch.GetElapsedTime(attempts[0], attempts[4]), TimeSpan.FromMilliseconds(1300), TimeSpan.MaxValue);
        Assert.Equal(SyncRunState.Running, (await test.Server.Get<SyncService>().GetAsync(test.Server.System, run.Id)).State);
        writer.Full = false;
        await test.Server.Get<SyncService>().CancelAsync(test.Server.System, run.Id); // wer eingreift, wartet nicht auf den nächsten Versuch
        Assert.Equal(SyncRunState.Succeeded, (await test.SyncAsync(SyncScope.Categories)).State);
    }

    /// <summary>Der echte Katalog, der auf Wunsch wie eine volle SQLite-Datenbank antwortet.</summary>
    private sealed class FullWriter : ICatalogWriter
    {
        private ICatalogWriter _inner = null!;
        private readonly ConcurrentQueue<long> _attempts = new();

        public bool Full { get; set; }

        /// <summary>Beginn jedes Versuchs (<see cref="Stopwatch"/>).</summary>
        public IReadOnlyList<long> Attempts => [.. _attempts];

        public void Register(IServiceCollection services)
        {
            var real = services.Last(s => s.ServiceType == typeof(ICatalogWriter));
            services.AddSingleton<ICatalogWriter>(sp =>
            {
                _inner = (ICatalogWriter)(real.ImplementationInstance ?? real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!));
                return this;
            });
        }

        public Task<CatalogImportResult> ImportAsync(Actor actor, IAsyncEnumerable<CatalogSource> updates, Func<DbTx, CatalogImportResult, Task>? inTransaction = null, CancellationToken ct = default)
        {
            _attempts.Enqueue(Stopwatch.GetTimestamp());
            return Full ? throw new Microsoft.Data.Sqlite.SqliteException("database or disk is full", 13) : _inner.ImportAsync(actor, updates, inTransaction, ct);
        }

        public Task PublishAsync(DbTx tx, Actor actor) => _inner.PublishAsync(tx, actor);

        public Task PublishAsync(Actor actor, CancellationToken ct = default) => _inner.PublishAsync(actor, ct);

        public Task<int> RemoveAsync(DbTx tx, Actor actor, IReadOnlyCollection<Guid> updateIds) => _inner.RemoveAsync(tx, actor, updateIds);
    }

    [Theory]
    [InlineData("2026-12-30T01:00:00Z", 3, 1, "2026-12-30T02:00:00Z")] // Berlin ist im Winter eine Stunde voraus
    [InlineData("2026-12-30T02:00:00Z", 3, 1, "2026-12-31T02:00:00Z")] // der Termin selbst zählt nicht noch einmal
    [InlineData("2026-12-30T12:00:00Z", 3, 4, "2026-12-30T14:00:00Z")] // 3, 9, 15, 21 Uhr
    [InlineData("2026-12-30T23:30:00Z", 22, 3, "2026-12-31T05:00:00Z")] // 22, 6, 14 Uhr: die Läufe reichen in den nächsten Tag
    [InlineData("2026-12-30T10:10:00Z", 0, 24, "2026-12-30T11:00:00Z")] // stündlich
    [InlineData("2027-03-27T12:00:00Z", 2, 1, "2027-03-28T01:00:00Z")] // 2 Uhr gibt es an diesem Tag nicht, es wird 3
    [InlineData("2026-10-24T12:00:00Z", 3, 1, "2026-10-25T02:00:00Z")] // Ende der Sommerzeit
    public void Schedules_follow_the_clock_on_the_wall(string after, int hour, int runs, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), SyncSlots.Next(DateTimeOffset.Parse(after), new SyncSchedule { Hour = hour, RunsPerDay = runs }, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")));

    [DbTheory]
    public async Task The_selection_takes_only_what_can_be_chosen(DatabaseKind kind)
    {
        await using var test = await UpstreamServer.StartAsync(kind);
        await test.SelectAsync([ProductA], [FakeCatalog.Security]);
        var admin = await test.Server.SignInAsync();
        var version = (int)(await admin.GetAsync("/sync/selection").Ok())["version"]!;
        var refused = await admin.PutAsync("/sync/selection", new { version, products = new[] { Company, ProductB }, classifications = new[] { ProductA } }).Fails(CommonErrors.Invalid); // ein Hersteller ist kein Produkt
        Assert.Equal((1, 1), (refused.FieldErrors("products").Count, refused.FieldErrors("classifications").Count));
        await admin.PutAsync("/sync/selection", new { version, products = new[] { ProductA } }).Fails(CommonErrors.Invalid);
        await admin.PutAsync("/sync/selection", new { products = new[] { ProductA }, classifications = new[] { FakeCatalog.Security } }).Fails(CommonErrors.VersionRequired);
        await admin.PutAsync("/sync/selection", new { version = version - 1, products = Array.Empty<Guid>(), classifications = Array.Empty<Guid>() }).Fails(CommonErrors.Changed);
        var empty = await admin.PutAsync("/sync/selection", new { version, products = Array.Empty<Guid>(), classifications = Array.Empty<Guid>() }).Ok();
        Assert.Equal((false, version + 1), ((bool)empty["configured"]!, (int)empty["version"]!));
        await admin.PostAsync("/sync/runs", new { scope = "full" }).Fails(SyncErrors.NothingSelected);
        var viewer = await test.Server.SignInWithAsync(Permissions.UpdatesView);
        await viewer.GetAsync("/sync").Fails(CommonErrors.Forbidden);
    }

    [Fact]
    public async Task The_proxy_from_the_settings_is_used()
    {
        await using var test = await UpstreamServer.StartAsync();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        await test.Server.ChangeAsync<UpstreamSettings>(s => s with { ProxyUrl = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}", ProxyUser = "vorrat", ProxyPassword = "geheim" });
        var run = await test.Server.Get<ISync>().StartAsync(test.Server.System, SyncTrigger.Manual, SyncScope.Categories);
        using var connection = await proxy.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(20));
        using var reader = new StreamReader(connection.GetStream());
        Assert.StartsWith($"POST {test.Upstream.Address}", await reader.ReadLineAsync());
        Assert.Empty(test.Upstream.Requests);
        await test.Server.Get<SyncService>().CancelAsync(test.Server.System, run.Id);
    }
}
