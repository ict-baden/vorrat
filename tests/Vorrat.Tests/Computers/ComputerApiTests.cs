// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net;
using Vorrat.Core;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Protocol;
using Xunit.Abstractions;
using static Vorrat.Tests.Computers.ComputerData;

namespace Vorrat.Tests.Computers;

/// <summary>Rechner und Gruppen über die API.</summary>
public sealed class ComputerApiTests(ITestOutputHelper output)
{
    [DbTheory]
    public async Task Computers_can_be_filtered_paged_and_opened(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Updates(1, 3));
        Guid[] all = [Update(1), Update(2), Update(3)];
        var silent = await server.AddComputerAsync("PC-STILL", ComputerGroup.TestId);
        server.Time.Advance(TimeSpan.FromDays(15));
        var first = await server.AddComputerAsync("PC-01", ComputerGroup.TestId);
        var second = await server.AddComputerAsync("PC-02");
        await server.ReportAsync(first, all, needed: [all[0]], failed: [all[1]], installed: [all[2]]);
        await server.ReportAsync(second, all, needed: all[..2]);
        var viewer = await server.SignInWithAsync(Permissions.ComputersView);

        async Task<string> Names(string query) => string.Join(' ', (await viewer.GetAsync($"/computers?{query}").Ok()).Json["items"]!.AsArray().Select(c => (string)c!["name"]!));
        Assert.Equal("PC-01 PC-02 PC-STILL", await Names(""));
        Assert.Equal("PC-01 PC-STILL", await Names($"filter.group={ComputerGroup.TestId}"));
        Assert.Equal("PC-STILL", await Names("filter.silent=true"));
        Assert.Equal("PC-01 PC-02", await Names($"filter.needs={all[0]}"));
        Assert.Equal("PC-01", await Names($"filter.failed={all[1]}"));
        Assert.Equal("PC-02 PC-STILL", await Names("filter.state=!failed"));
        Assert.Equal("PC-02", await Names("q=02"));
        await viewer.GetAsync("/computers?filter.unsinn=1").Fails(CommonErrors.BadRequest);

        // Der Stand folgt dem Maßstab der Berichte: Nichts ist freigegeben, also fehlt nichts, auch wenn etwas gescheitert ist.
        Assert.Equal("PC-01 PC-02", await Names("standing=current"));
        Assert.Equal("PC-01 PC-02 PC-STILL", await Names("standing=current&standing=silent"));
        Assert.Equal("PC-STILL", await Names($"standing=silent&filter.group={ComputerGroup.TestId}"));
        Assert.Equal("", await Names("standing=failed"));
        await viewer.GetAsync("/computers?standing=unsinn").Fails(CommonErrors.BadRequest);
        Assert.Equal("current", (string)(await viewer.GetAsync($"/computers/{first}").Ok()).Json["standing"]!);

        var page = (await viewer.GetAsync("/computers?limit=2&sort=-name").Ok()).Json;
        var rest = (await viewer.GetAsync($"/computers?limit=2&sort=-name&cursor={page["next"]}").Ok()).Json;
        Assert.Equal(["PC-STILL", "PC-02", "PC-01"], page["items"]!.AsArray().Concat(rest["items"]!.AsArray()).Select(c => (string)c!["name"]!));
        Assert.Equal((3, null), ((int)page["total"]!, rest["next"]));

        var detail = (await viewer.GetAsync($"/computers/{first}").Ok()).Json;
        Assert.Equal(("computers.group.test", 1, 1, 1), ((string)detail["group"]!["nameKey"]!, (int)detail["updates"]!["needed"]!, (int)detail["updates"]!["installed"]!, (int)detail["updates"]!["failed"]!));
        var updates = (await viewer.GetAsync($"/computers/{first}/updates?filter.state=needed&language=de").Ok()).Json["items"]!.AsArray();
        Assert.Equal("Update 1 (deutsch)", (string)Assert.Single(updates)!["title"]!);
        await viewer.GetAsync($"/computers/{Ids.New()}/updates").Fails(CommonErrors.NotFound);

        // Zustände in der Updateliste, aber nur für Leute, die Rechner sehen dürfen
        var both = await server.SignInWithAsync(Permissions.ComputersView, Permissions.UpdatesView);
        var listed = (await both.GetAsync($"/updates?filter.id={all[1]}").Ok()).Json["items"]![0]!["computers"]!["counts"]!;
        Assert.Equal((1, 1, 0, 1), ((int)listed["needed"]!, (int)listed["failed"]!, (int)listed["notApplicable"]!, (int)listed["unknown"]!));
        Assert.Equal(2, (await both.GetAsync("/updates?filter.computerState=needed").Ok()).Json["items"]!.AsArray().Count);
        Assert.Equal(2, (await both.GetAsync($"/updates/{all[0]}").Ok()).Json["computers"]!["groups"]!.AsArray().Count);
        var other = await server.SignInWithAsync(Permissions.UpdatesView);
        Assert.Null((await other.GetAsync($"/updates/{all[0]}").Ok()).Json["computers"]);
        await server.StopAsync();
        _ = silent;
    }

    [DbTheory]
    public async Task Changing_and_assigning_needs_the_right_and_the_present_version(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var (first, second) = (await server.AddComputerAsync("PC-01"), await server.AddComputerAsync("PC-02"));
        var viewer = await server.SignInWithAsync(Permissions.ComputersView);
        await viewer.PutAsync($"/computers/{first}", new { version = 1, note = "x" }).Fails(CommonErrors.Forbidden);
        await viewer.PostAsync("/computers/assign", new { ids = new[] { first }, groupId = ComputerGroup.TestId }).Fails(CommonErrors.Forbidden);

        var manager = await server.SignInWithAsync(Permissions.ComputersManage);
        await manager.PutAsync($"/computers/{first}", new { note = "x" }).Fails(CommonErrors.VersionRequired);
        var changed = (await manager.PutAsync($"/computers/{first}", new { version = 1, note = "Steuert die Presse" }).Ok()).Json;
        Assert.Equal("Steuert die Presse", (string)changed["note"]!);
        await manager.PutAsync($"/computers/{first}", new { version = 1, note = "alt" }).Fails(CommonErrors.Changed);

        await manager.PostAsync("/computers/assign", new { ids = new[] { first, Ids.New() }, groupId = ComputerGroup.TestId }).Fails(CommonErrors.NotFound); // alle oder keinen
        Assert.Equal(ComputerGroup.UnassignedId, (await server.Get<IComputers>().FindAsync(first))!.GroupId);
        Assert.NotEmpty((await manager.PostAsync("/computers/assign", new { ids = new[] { first }, groupId = "weg" }).Fails(CommonErrors.Invalid)).FieldErrors("groupId"));
        Assert.Equal(2, (int)(await manager.PostAsync("/computers/assign", new { ids = new[] { first, second }, groupId = ComputerGroup.TestId }).Ok()).Json["moved"]!);
        Assert.Equal(0, (int)(await manager.PostAsync("/computers/assign", new { ids = new[] { first, second }, groupId = ComputerGroup.TestId }).Ok()).Json["moved"]!);
        Assert.Equal(2L, await AuditAsync(server, "computer.moved"));

        var bulk = (await manager.PostAsync("/computers/bulk", new { action = "delete", ids = new[] { first, "weg" } }).Ok()).Json["results"]!.AsArray();
        Assert.Equal([true, false], bulk.Select(r => (bool)r!["ok"]!));
        Assert.Null(await server.Get<IComputers>().FindAsync(first));
    }

    [DbTheory]
    public async Task Groups_can_be_created_renamed_and_deleted_with_their_computers_moved(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var manager = await server.SignInWithAsync(Permissions.ComputersManage);
        Assert.Equal(["test", "pilot", "production", null], (await manager.GetAsync("/computer-groups").Ok()).Json["items"]!.AsArray().Select(g => (string?)g!["wave"]));

        var line = (await manager.PostAsync("/computer-groups", new { name = "Linie 1", description = "Abfüllung", wave = "production" }).Ok(HttpStatusCode.Created)).Json;
        await manager.PostAsync("/computer-groups", new { name = "LINIE 1" }).Fails(CommonErrors.NameTaken);
        Assert.NotEmpty((await manager.PostAsync("/computer-groups", new { name = "a;b" }).Fails(CommonErrors.Invalid)).FieldErrors("name"));
        var id = (string)line["id"]!;
        Assert.Equal(["computers.group.test", "computers.group.pilot", "computers.group.production", null, "computers.group.unassigned"], (await manager.GetAsync("/computer-groups").Ok()).Json["items"]!.AsArray().Select(g => (string?)g!["nameKey"]));

        var renamed = (await manager.PutAsync($"/computer-groups/{ComputerGroup.TestId}", new { version = 1, name = "Büro" }).Ok()).Json;
        Assert.Equal(("Büro", null, "test"), ((string)renamed["name"]!, (string?)renamed["nameKey"], (string)renamed["wave"]!)); // ein eigener Name bleibt in jeder Sprache
        await manager.PutAsync($"/computer-groups/{ComputerGroup.UnassignedId}", new { version = 1, wave = "test" }).Fails(ComputerErrors.GroupFixed);
        await manager.DeleteAsync($"/computer-groups/{ComputerGroup.UnassignedId}?version=1").Fails(ComputerErrors.GroupFixed);

        var computer = await server.AddComputerAsync("PC-01", id);
        await manager.DeleteAsync($"/computer-groups/{id}?version=1&moveTo={id}").Fails(CommonErrors.Invalid);
        await manager.DeleteAsync($"/computer-groups/{id}?version=7").Fails(CommonErrors.Changed);
        await manager.DeleteAsync($"/computer-groups/{id}?version=1&moveTo={ComputerGroup.PilotId}").Ok(HttpStatusCode.NoContent);
        Assert.Equal(ComputerGroup.PilotId, (await server.Get<IComputers>().FindAsync(computer))!.GroupId);
        await manager.DeleteAsync($"/computer-groups/{ComputerGroup.PilotId}?version=1").Ok();
        Assert.Equal(ComputerGroup.UnassignedId, (await server.Get<IComputers>().FindAsync(computer))!.GroupId);
        Assert.Equal(1L, await AuditAsync(server, "computerGroup.updated"));
        Assert.Equal(2L, await AuditAsync(server, "computerGroup.deleted"));
    }

    [Fact]
    public async Task Open_pages_hear_about_computers_but_not_about_every_single_one()
    {
        await using var server = await VorratFixture.StartAsync();
        var viewer = await server.SignInWithAsync(Permissions.ComputersView);
        using var events = await viewer.EventsAsync("computers");
        var first = await server.AddComputerAsync("PC-0");
        for (var n = 1; n < 30; n++) await server.AddComputerAsync($"PC-{n}");
        Assert.Equal(first, (string?)(await events.NextAsync("computers"))["computer"]);
        Assert.Null((await events.NextAsync("computers"))["computer"]); // alle übrigen zusammen
    }

    /// <summary>5000 Rechner, 2000 angebotene Updates, je Rechner 60 mit einem Zustand: Eine Seite der Updateliste und eine Meldung bleiben schnell.</summary>
    [Fact]
    public async Task Five_thousand_computers_and_two_thousand_updates_stay_quick()
    {
        const int Computers = 5000, Offered = 2000, States = 60;
        await using var server = await VorratFixture.StartAsync();
        var updates = Enumerable.Range(1, Offered).Select(Update).ToArray();
        var offer = Offer.Of(updates);
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO computer_offers (id, updates, used_at) VALUES (@Id, @bytes, 0)", new { offer.Id, bytes = offer.ToColumn() });
            await tx.ExecuteAsync("""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < @last)
                INSERT INTO computers (id, client_id, name, name_key, group_id, assigned_by, grouped_at, first_seen_at, first_from, last_seen_at, last_report_at, updated_at, version, offer_id)
                SELECT printf('%032d', i), 'c' || i, 'PC-' || i, 'pc-' || i, printf('%032d', 1 + i % 4), 'server', @now, @now, '', @now, @now, @now, 1, @Id FROM n
                """, new { last = Computers - 1, now = server.Time.GetUtcNow(), offer.Id });
            // die ersten 30 Updates kennt jeder, die übrigen verteilen sich
            await tx.ExecuteAsync("""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < @last)
                INSERT INTO computer_updates (computer_id, update_id, state, at) SELECT c.id, 'b3000000-0000-4000-8000-' || printf('%012d', CASE WHEN n.i < 30 THEN n.i + 1 ELSE 31 + (c.rowid * 7 + n.i * 61) % 1970 END),
                    CASE n.i % 5 WHEN 0 THEN 'needed' WHEN 1 THEN 'failed' ELSE 'installed' END, @now FROM computers c CROSS JOIN n WHERE true ON CONFLICT DO NOTHING
                """, new { last = States - 1, now = server.Time.GetUtcNow() });
        });
        var store = server.Get<IComputers>();
        var rows = await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_updates"));

        async Task<(long Milliseconds, T Result)> Time<T>(Func<Task<T>> action)
        {
            await action();
            var watch = Stopwatch.StartNew();
            var result = await action();
            return (watch.ElapsedMilliseconds, result);
        }
        var counts = await Time(() => server.Db.ReadAsync(r => store.CountsAsync(r, updates[..100])));
        var needed = await Time(() => server.Db.ReadAsync(store.NeededAsync));
        var states = await Time(() => server.Db.ReadAsync(async r =>
        {
            var number = 0;
            await foreach (var _ in store.StatesAsync(r, updates[..100])) number++;
            return number;
        }));
        var list = await Time(() => server.Get<ComputerService>().ListAsync(server.System, new ListQuery { Sort = "-lastSeenAt" }));
        await server.AddUpdatesAsync(Updates(1, 200));
        var report = await Time(async () =>
        {
            await server.ReportAsync(new string('0', 31) + "7", updates, needed: updates[..100], installed: updates[100..200]);
            return true;
        });
        output.WriteLine($"Zeilen {rows}, Summen 100 Updates {counts.Milliseconds} ms, benötigt {needed.Milliseconds} ms, Zustände 100 Updates ({states.Result}) {states.Milliseconds} ms, Liste {list.Milliseconds} ms, Meldung {report.Milliseconds} ms");

        Assert.All(counts.Result.GroupBy(c => c.UpdateId), u => Assert.Equal(Computers, u.Sum(c => c.Counts.Needed + c.Counts.Failed + c.Counts.Installed + c.Counts.NotApplicable)));
        Assert.Equal(100 * Computers, states.Result);
        Assert.True(counts.Milliseconds < 3000 && list.Milliseconds < 1000 && report.Milliseconds < 1000 && states.Milliseconds < 10_000, "zu langsam, siehe Ausgabe");
    }

    private static async Task<long> AuditAsync(VorratFixture server, string action) => await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = @action", new { action }));
}
