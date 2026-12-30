// SPDX-License-Identifier: MIT
using System.Text;
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Protocol;
using static Vorrat.Tests.Computers.ComputerData;

namespace Vorrat.Tests.Computers;

/// <summary>Was Rechner melden und was der Server daraus macht. Alles davon kommt ohne Anmeldung aus dem Netz.</summary>
public sealed class ComputerStoreTests
{
    [DbTheory]
    public async Task A_new_computer_lands_in_the_unassigned_group_and_is_recognised_again(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var computers = server.Get<IComputers>();
        var hello = new ComputerHello("2F6C5A0E-1111-4000-8000-000000000001", "PC-01", "Linie 1", "192.0.2.1");
        var first = await computers.IdentifyAsync(hello);
        Assert.Equal((ComputerGroup.UnassignedId, false), (first!.GroupId, first.IsRegistered)); // die Richtlinie gilt nur, wenn es so eingestellt ist
        Assert.Equal(first, await computers.IdentifyAsync(hello with { ClientId = hello.ClientId.ToLowerInvariant() }));

        await computers.RegisterAsync(first.Id, new ComputerInfo
        {
            DnsName = "PC-01", OsMajorVersion = 10, OsBuildNumber = 26300, OldProductType = 1, OsDescription = "Microsoft Windows 10 Pro", OsLocale = "de-DE", ProcessorArchitecture = "AMD64", ClientVersion = new Version(1512, 2611, 3032, 0),
        });
        Assert.True((await computers.FindAsync(first.Id))!.IsRegistered);
        var detail = await server.Get<ComputerService>().GetAsync(server.System, first.Id, "de");
        Assert.Equal(("Microsoft Windows 11 Pro", 26300, "Linie 1"), (detail.Os, detail.OsBuild, detail.RequestedGroup));
        Assert.Null(await computers.FindAsync("gibt es nicht"));
    }

    [DbTheory]
    public async Task Twenty_first_contacts_at_once_create_one_computer(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => server.Get<IComputers>().IdentifyAsync(new ComputerHello("c1", "PC-01", null, null))));
        Assert.Single(results.Select(r => r!.Id).Distinct());
    }

    [DbTheory]
    public async Task The_policy_decides_only_while_nobody_has_assigned_by_hand(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.ChangeAsync<ComputerSettings>(s => s with { Assignment = GroupAssignment.Policy });
        var line = await server.Get<ComputerGroupService>().CreateAsync(server.System, new ComputerGroupInput { Name = "Linie 1" });
        var computers = server.Get<IComputers>();
        var hello = new ComputerHello("c1", "PC-01", "gibt es nicht; LINIE 1", null);
        var computer = (await computers.IdentifyAsync(hello))!;
        Assert.Equal(line.Id, computer.GroupId);

        server.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(ComputerGroup.ProductionId, (await computers.IdentifyAsync(hello with { TargetGroup = "Produktion" }))!.GroupId); // mitgelieferte Gruppen passen mit jedem ihrer Namen
        await server.Get<ComputerService>().AssignAsync(server.System, [computer.Id], ComputerGroup.PilotId);
        Assert.Equal(ComputerGroup.PilotId, (await computers.IdentifyAsync(hello))!.GroupId);

        // Eine Gruppe, die es erst später gibt, wirkt bei der nächsten Anmeldung.
        var second = (await computers.IdentifyAsync(new ComputerHello("c2", "PC-02", "Linie 2", null)))!;
        Assert.Equal(ComputerGroup.UnassignedId, second.GroupId);
        var later = await server.Get<ComputerGroupService>().CreateAsync(server.System, new ComputerGroupInput { Name = "Linie 2" });
        Assert.Equal(later.Id, (await computers.IdentifyAsync(new ComputerHello("c2", "PC-02", "Linie 2", null)))!.GroupId);
    }

    [DbTheory]
    public async Task Too_many_new_computers_are_refused_and_reported_once(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.ChangeAsync<ComputerSettings>(s => s with { NewPerHour = 3 });
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(n => server.Get<IComputers>().IdentifyAsync(new ComputerHello($"c{n}", $"PC-{n}", null, null))));
        Assert.Equal(3, results.Count(r => r is not null));
        Assert.Equal(1, await EventsAsync(server, ComputerTopics.TooManyNew));
        var known = Array.FindIndex(results, r => r is not null);
        Assert.NotNull(await server.Get<IComputers>().IdentifyAsync(new ComputerHello($"c{known}", $"PC-{known}", null, null))); // bekannte kommen weiter herein

        server.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.NotNull(await server.Get<IComputers>().IdentifyAsync(new ComputerHello("spaeter", "PC-99", null, null)));
    }

    [DbTheory]
    public async Task One_address_does_not_take_the_place_of_the_others(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.ChangeAsync<ComputerSettings>(s => s with { NewPerHour = 20 });
        Task<ComputerIdentity?> Hello(string id, string address) => server.Get<IComputers>().IdentifyAsync(new ComputerHello(id, id, null, address));
        var invented = await Task.WhenAll(Enumerable.Range(0, 30).Select(n => Hello($"c{n}", n % 2 == 0 ? "2001:db8::1" : $"2001:db8::{n:x}:1"))); // derselbe Anschluss
        Assert.Equal(4, invented.Count(c => c is not null));
        Assert.NotNull(await Hello("echt", "10.0.0.1"));
        Assert.Equal((1, 0), (await EventsAsync(server, ComputerTopics.TooManyNewFrom), await EventsAsync(server, ComputerTopics.TooManyNew)));
        server.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.NotNull(await Hello("neu", "2001:db8::1"));
    }

    [DbTheory]
    public async Task Computers_from_a_time_when_the_clock_ran_ahead_block_nothing(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.ChangeAsync<ComputerSettings>(s => s with { NewPerHour = 5, Assignment = GroupAssignment.Policy });
        Task<ComputerIdentity?> Hello(int number, string group) => server.Get<IComputers>().IdentifyAsync(new ComputerHello($"c{number}", $"PC-{number}", group, $"10.0.0.{number}"));
        server.Time.Advance(TimeSpan.FromDays(300));
        for (var n = 0; n < 6; n++) await Hello(n, "Test");
        await server.Get<IComputers>().SeenAsync((await Hello(0, "Test"))!.Id, null, null);
        server.Time.Advance(TimeSpan.FromDays(-300));

        Assert.NotNull(await Hello(99, "Test")); // die fünf von damals füllen diese Stunde nicht
        Assert.Equal(ComputerGroup.PilotId, (await Hello(0, "Pilot"))!.GroupId);
        await server.Get<IComputers>().SeenAsync((await Hello(1, "Test"))!.Id, null, null);
        await server.Get<IComputers>().SeenAsync((await Hello(0, "Pilot"))!.Id, null, null);
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computers WHERE client_id IN ('c0', 'c1') AND (last_seen_at > @ahead OR last_sync_at > @ahead)", new { ahead = server.Time.GetUtcNow().AddMinutes(5) })));
    }

    [DbTheory]
    public async Task Computers_that_never_introduce_themselves_go_after_a_day(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var computers = server.Get<IComputers>();
        async Task<string> HelloAsync(string name) => (await computers.IdentifyAsync(new ComputerHello(name, name, null, "10.0.0.1")))!.Id;
        var (invented, assigned, real) = (await HelloAsync("ERFUNDEN"), await HelloAsync("ZUGEORDNET"), await server.AddComputerAsync("ECHT"));
        await HelloAsync("ERFUNDEN-2");
        await server.Get<ComputerService>().AssignAsync(server.System, [assigned], ComputerGroup.TestId);
        await server.RunAsync("computers.cleanup");
        Assert.NotNull(await computers.FindAsync(invented));
        server.Time.Advance(TimeSpan.FromHours(25));
        await server.RunAsync("computers.cleanup");
        Assert.Null(await computers.FindAsync(invented));
        Assert.NotNull(await computers.FindAsync(assigned));
        Assert.NotNull(await computers.FindAsync(real));
        Assert.Equal("""{"count":2}""", await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT details FROM audit_log WHERE action = 'computer.unregisteredDeleted'"))); // ein Eintrag für alle
    }

    [DbTheory]
    public async Task A_computer_changes_its_group_by_policy_once_an_hour_at_most(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.ChangeAsync<ComputerSettings>(s => s with { Assignment = GroupAssignment.Policy });
        Task<ComputerIdentity?> Hello(string group) => server.Get<IComputers>().IdentifyAsync(new ComputerHello("c1", "PC-01", group, "10.0.0.66"));
        for (var n = 0; n < 50; n++) await Hello(n % 2 == 0 ? "Test" : "Pilot");
        Assert.Equal(ComputerGroup.TestId, (await Hello("Pilot"))!.GroupId);
        Assert.Equal(0L, await MovesAsync());
        server.Time.Advance(TimeSpan.FromMinutes(61));
        for (var n = 0; n < 50; n++) await Hello(n % 2 == 0 ? "Pilot" : "Nicht zugeordnet");
        Assert.Equal(1L, await MovesAsync());
        await server.Get<ComputerService>().AssignAsync(server.System, [(await Hello("Pilot"))!.Id], ComputerGroup.ProductionId); // Menschen warten nicht
        Assert.Equal(2L, await MovesAsync());

        Task<long> MovesAsync() => server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'computer.moved'"));
    }

    [DbTheory]
    public async Task Cloned_computers_are_told_from_renamed_ones(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        Task<ComputerIdentity?> Hello(string name) => server.Get<IComputers>().IdentifyAsync(new ComputerHello("c1", name, null, null));
        async Task<ComputerDuplicate?> Duplicate(string id) => (await server.Get<ComputerService>().GetAsync(server.System, id, "de")).Duplicate;

        var id = (await Hello("PC-01"))!.Id;
        await server.Get<IComputers>().RegisterAsync(id, new ComputerInfo { DnsName = "PC-01", ClientVersion = new Version(1512, 2611, 3032, 0) });
        await Hello("PC-01-NEU");
        await Hello("PC-01-NEU");
        Assert.Null(await Duplicate(id)); // umbenannt
        await Hello("PC-01");
        Assert.Equal("PC-01-NEU", (await Duplicate(id))!.OtherName);
        await Hello("PC-01-NEU");
        await Hello("PC-01");
        Assert.Equal(1, await EventsAsync(server, ComputerTopics.Duplicate)); // einmal melden, nicht bei jedem Wechsel

        await server.RunAsync("computers.cleanup");
        Assert.NotNull(await Duplicate(id));
        server.Time.Advance(TimeSpan.FromDays(15));
        await Hello("PC-01");
        await server.RunAsync("computers.cleanup");
        Assert.Null(await Duplicate(id));
        Assert.Equal(1, await EventsAsync(server, ComputerTopics.DuplicateResolved));
    }

    [DbTheory]
    public async Task A_full_report_replaces_everything_known_before(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Updates(1, 6));
        var all = Enumerable.Range(1, 6).Select(Update).ToArray();
        var id = await server.AddComputerAsync("PC-01");
        Assert.Null(await server.StateAsync(id, all[0])); // noch nichts gemeldet

        await server.ReportAsync(id, all, needed: [all[0], all[1]], installed: [all[2]], failed: [all[3]]);
        Assert.Equal(UpdateState.Needed, (await server.StateAsync(id, all[0]))!.State);
        Assert.Equal(UpdateState.NotApplicable, (await server.StateAsync(id, all[5]))!.State);

        server.Time.Advance(TimeSpan.FromHours(3));
        await server.ReportAsync(id, all[..5], needed: [all[1]], installed: [all[0]]); // 3 und 4 passen nicht mehr, 6 wird nicht mehr angeboten
        var since = (await server.StateAsync(id, all[1]))!.At;
        Assert.True(since < server.Time.GetUtcNow().AddHours(-2)); // unverändert benötigt: seit der ersten Meldung
        Assert.Equal(UpdateState.Installed, (await server.StateAsync(id, all[0]))!.State);
        Assert.Equal([UpdateState.NotApplicable, UpdateState.NotApplicable], [(await server.StateAsync(id, all[2]))!.State, (await server.StateAsync(id, all[3]))!.State]);
        Assert.Null(await server.StateAsync(id, all[5]));
        await server.ReportAsync(id, [], needed: [all[1]], installed: [all[0]]); // der Windows-Zugang weiß gerade nicht, was er angeboten hatte
        Assert.Equal(UpdateState.NotApplicable, (await server.StateAsync(id, all[2]))!.State);
        Assert.Equal(2L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_updates"))); // „passt nicht“ kostet keine Zeile
    }

    [DbTheory]
    public async Task Single_events_change_single_states_and_are_counted_once(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Updates(1, 2));
        Guid[] all = [Update(1), Update(2)];
        var computers = server.Get<IComputers>();
        var id = await server.AddComputerAsync("PC-01");
        await server.ReportAsync(id, all, needed: all);
        var now = server.Time.GetUtcNow();
        ReportingEvent[] batch = [Event(162, now.AddMinutes(-5), all[0]), Event(182, now.AddMinutes(-1), all[0], unchecked((int)0x80070070)), Event(9999, now), Event(169, now, all[1])];
        await computers.ReportAsync(id, now, batch, all);
        var failed = (await server.StateAsync(id, all[0]))!;
        Assert.Equal((UpdateState.Failed, unchecked((int)0x80070070)), (failed.State, failed.HResult));
        Assert.Equal(UpdateState.Needed, (await server.StateAsync(id, all[1]))!.State);

        // Die Zustandsmeldung nennt die Fehlernummer nicht noch einmal: Sie bleibt.
        await server.ReportAsync(id, all, needed: [all[1]], failed: [all[0]]);
        Assert.Equal(unchecked((int)0x80070070), (await server.StateAsync(id, all[0]))!.HResult);
        await computers.ReportAsync(id, now, [Event(183, now, all[0])], all);
        await computers.ReportAsync(id, now, batch, all); // noch einmal gesendet, weil die Antwort verloren ging
        Assert.Equal(UpdateState.Installed, (await server.StateAsync(id, all[0]))!.State);

        var history = await server.Get<ComputerService>().EventsAsync(server.System, id, new ListQuery(), "de");
        Assert.Equal(["installed", "installFailed", "downloaded"], history.Items.Select(e => e.Type));
        Assert.Equal(("Update 1 (deutsch)", "0x80070070"), (history.Items[1].Update!.Title, history.Items[1].Error!.Code));
    }

    [DbTheory]
    public async Task A_removed_update_is_unknown_until_the_next_full_report(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Updates(1, 1));
        var id = await server.AddComputerAsync("PC-01");
        await server.ReportAsync(id, [Update(1)], installed: [Update(1)]);
        var now = server.Time.GetUtcNow();
        await server.Get<IComputers>().ReportAsync(id, now, [Event(222, now, Update(1))], [Update(1)]);
        Assert.Equal(UpdateState.Unknown, (await server.StateAsync(id, Update(1)))!.State);
        var counts = Assert.Single(await server.Db.ReadAsync(r => server.Get<IComputers>().CountsAsync(r, [Update(1)]))).Counts;
        Assert.Equal((1, 0), (counts.Unknown, counts.NotApplicable));
        await server.ReportAsync(id, [Update(1)]);
        Assert.Equal(UpdateState.NotApplicable, (await server.StateAsync(id, Update(1)))!.State);
    }

    [DbTheory]
    public async Task Hostile_reports_leave_no_trace_beyond_their_limits(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Updates(1, 1));
        var computers = server.Get<IComputers>();
        Assert.Null(await computers.IdentifyAsync(new ComputerHello(new string('x', 101), "PC", null, null)));
        Assert.Null(await computers.IdentifyAsync(new ComputerHello("\u0000\t ", "PC", null, null)));
        var name = "PC\u0000\r\n" + new string('ä', 400) + "\ud800";
        var id = (await computers.IdentifyAsync(new ComputerHello("böse\u0000", name, new string('g', 5000), new string('1', 999))))!.Id;
        Assert.Equal("PC" + new string('ä', 253), (await server.Get<ComputerService>().GetAsync(server.System, id, "de")).Name);

        // Uhr und Zeiten am Rand des Möglichen, erfundene und doppelte Updates
        var invented = Enumerable.Range(0, 300).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var clock in new[] { DateTimeOffset.MinValue, DateTimeOffset.MaxValue, server.Time.GetUtcNow() })
        {
            await computers.ReportAsync(id, clock, [Event(183, DateTimeOffset.MaxValue, Update(1)), Event(183, DateTimeOffset.MinValue, Guid.NewGuid()), Event(156, DateTimeOffset.MaxValue, null, 0, "U=" + string.Join(';', invented))], [Update(1)]);
        }
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_updates")));
        Assert.InRange((await server.StateAsync(id, Update(1)))!.At, server.Time.GetUtcNow().AddDays(-366), server.Time.GetUtcNow());
        await computers.ReportAsync("gibt es nicht", server.Time.GetUtcNow(), [Event(183, server.Time.GetUtcNow(), Update(1))], []);
        await computers.SeenAsync("gibt es nicht", null, null);

        var now = server.Time.GetUtcNow();
        for (var i = 0; i < 3; i++) await computers.ReportAsync(id, now, [.. Enumerable.Range(0, 2500).Select(n => Event(161, now.AddMinutes(-n), Update(1), 1))], []);
        Assert.Equal((long)ComputerStore.MaxEvents, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_events")));
    }

    /// <summary>Die Summen beruhen auf einer Abkürzung für „passt nicht“; hier rechnet sie jemand einzeln nach.</summary>
    [DbTheory]
    public async Task Counts_equal_the_single_states_after_many_random_reports(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        const int Count = 12;
        await server.AddUpdatesAsync(Updates(1, Count));
        var all = Enumerable.Range(1, Count).Select(Update).ToArray();
        var random = new Random(11);
        Guid[] Some(double share) => [.. all.Where(_ => random.NextDouble() < share)];
        string[] groups = [ComputerGroup.TestId, ComputerGroup.PilotId, ComputerGroup.UnassignedId];
        var ids = new List<string>();
        for (var n = 0; n < 25; n++) ids.Add(await server.AddComputerAsync($"PC-{n:d2}", groups[n % 3]));
        for (var round = 0; round < 80; round++)
        {
            var id = ids[random.Next(ids.Count - 3)]; // drei melden nie etwas
            if (random.Next(5) == 0) await server.Get<ComputerService>().AssignAsync(server.System, [id], groups[random.Next(3)]);
            else if (random.Next(4) == 0) await server.Get<IComputers>().ReportAsync(id, server.Time.GetUtcNow(), [Event(random.Next(2) == 0 ? 222 : 183, server.Time.GetUtcNow(), all[random.Next(Count)])], []);
            else await server.ReportAsync(id, Some(0.8), Some(0.2), Some(0.2), Some(0.1), Some(0.1), Some(0.1));
        }

        await server.Db.ReadAsync(async r =>
        {
            var computers = server.Get<IComputers>();
            var members = await computers.ListAsync(r);
            var states = new List<ComputerUpdateState>();
            await foreach (var state in computers.StatesAsync(r, all)) states.Add(state);
            Assert.Equal(states.Count, states.DistinctBy(s => (s.ComputerId, s.UpdateId)).Count());
            var known = states.ToDictionary(s => (s.ComputerId, s.UpdateId), s => s.State);
            var counts = await computers.CountsAsync(r, all);
            Assert.Equal(all.Length * members.Select(m => m.GroupId).Distinct().Count(), counts.Count);
            foreach (var count in counts)
            {
                Assert.Equal(UpdateStateCounts.Of(members.Where(m => m.GroupId == count.GroupId).Select(m => known.GetValueOrDefault((m.Id, count.UpdateId)))), count.Counts);
            }
            foreach (var group in groups)
            {
                var own = new List<ComputerUpdateState>();
                await foreach (var state in computers.StatesAsync(r, all, group)) own.Add(state);
                Assert.Equal(states.Where(s => s.GroupId == group).ToHashSet(), own.ToHashSet());
            }
            Assert.Equal(states.Where(s => s.State is UpdateState.Needed or UpdateState.Downloaded or UpdateState.InstalledPendingRestart or UpdateState.Failed).Select(s => s.UpdateId).ToHashSet(), (await computers.NeededAsync(r)).ToHashSet());
            return true;
        });
    }

    [DbTheory]
    public async Task Old_computers_events_and_offers_go(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Updates(1, 2));
        var (old, recent) = (await server.AddComputerAsync("PC-ALT", clientId: "alt"), await server.AddComputerAsync("PC-NEU", clientId: "neu"));
        await server.ReportAsync(old, [Update(1)], needed: [Update(1)]);
        await server.ReportAsync(recent, [Update(1), Update(2)], needed: [Update(1)]);
        await server.Get<IComputers>().ReportAsync(recent, server.Time.GetUtcNow(), [Event(183, server.Time.GetUtcNow(), Update(1))], []);
        server.Time.Advance(TimeSpan.FromDays(100));
        await server.Get<IComputers>().SeenAsync(recent, null, new WindowsVersions(new Version(10, 0, 26300, 1234)));
        await server.RunAsync("computers.cleanup");
        Assert.NotNull(await server.Get<IComputers>().FindAsync(old)); // Vorgabe: nie löschen
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_events")));

        await server.ChangeAsync<ComputerSettings>(s => s with { RemoveAfterDays = 90 });
        await server.RunAsync("computers.cleanup");
        Assert.Null(await server.Get<IComputers>().FindAsync(old));
        Assert.NotNull(await server.Get<IComputers>().FindAsync(recent));
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_offers")));
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_updates")));
    }

    [Fact]
    public void Text_from_computers_is_cleaned()
    {
        Assert.Equal("a b", ComputerStore.Clean(" a\u0007 b\r\n", 10));
        Assert.Equal("😀", ComputerStore.Clean("😀😀", 3)); // kein halbes Zeichen
        Assert.Equal("\ufffd", ComputerStore.Clean("\ud83d", 5));
        Assert.Null(ComputerStore.Clean("\u0000", 5));
        Assert.Equal("PC__1_1_x", ComputerStore.CleanName("PC;=1+1;x\n"));
        Assert.Equal("prüf-platz_01.werk.example", ComputerStore.CleanName("prüf-platz_01.werk.example"));
    }

    private static async Task<long> EventsAsync(VorratFixture server, string type) => await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM operational_events WHERE type = @type", new { type }));
}
