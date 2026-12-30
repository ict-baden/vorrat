// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using System.Xml.Linq;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Serving;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Serving;

/// <summary>Cookies, Fehler, Grenzen und Meldungen am Windows-Zugang.</summary>
public sealed class ProtocolTests
{
    [Fact]
    public async Task A_computer_from_another_server_starts_over_and_forgets_its_numbers()
    {
        await using var one = await ServingServer.StartAsync();
        await using var two = await ServingServer.StartAsync([.. Standard().Reverse()]); // dieselben Updates, andere Nummern
        await two.DecideAsync(BundleA, DecisionReason.Approved);
        var client = one.Computer();
        await client.ScanAsync();
        var there = client.MoveTo(two.Server.WindowsSide("10.0.0.1"));
        var scan = await there.ScanAsync();
        Assert.Equal([BundleA], scan.Install);
        Assert.Contains("SyncUpdates!ServerChanged", there.Calls);
        Assert.Contains("RefreshCache", there.Calls);
        Assert.Empty(scan.NewRevisions); // alles neu zugeordnet, nichts neu geladen
        await there.DownloadAsync(BundleA);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_foreign_cookie_is_refused_once_and_never_locks_a_computer_out(bool keeps)
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        client.KeepsRejectedCookie = keeps;
        client.Cookie = (DateTimeOffset.UtcNow.AddDays(-1), Convert.ToBase64String(new byte[200])); // von einem WSUS, abgelaufen
        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly);
        Assert.Equal(1, client.Calls.Count(c => c == "GetCookie!InvalidCookie"));
    }

    [Fact]
    public async Task Cookies_expire_and_computers_register_again_when_the_server_forgot_them()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        await client.ScanAsync();
        client.Calls.Clear();
        server.Server.Time.Advance(TimeSpan.FromDays(1.1));
        client.Cookie = client.Cookie!.Value with { Expiration = DateTimeOffset.UtcNow.AddDays(9) }; // die Uhr des Rechners geht anders
        var scan = await client.ScanAsync();
        Assert.Equal(["SyncUpdates!CookieExpired", "GetAuthorizationCookie", "GetCookie", "SyncUpdates", "SyncUpdates"], client.Calls);
        Assert.Empty(scan.NewRevisions.Concat(scan.ChangedRevisions)); // der Stand steckt im alten Cookie

        var id = await server.IdOfAsync(client);
        server.Moved[id] = ""; // gelöscht
        client.Calls.Clear();
        await Assert.ThrowsAsync<WindowsUpdateException>(() => client.ScanAsync()); // der Nachbau legt keinen neuen an
        Assert.Equal("SyncUpdates!CookieExpired", client.Calls[0]);
    }

    [Fact]
    public async Task Changed_settings_reach_the_computers()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        await client.ScanAsync();
        Assert.Equal(("5", "1", "50", "3.2"), (client.Properties["EventBatchFlushAgeMax"], client.Properties["ReportPredeploymentCheck"], client.Properties["MaxExtendedUpdatesPerRequest"], client.Properties["ProtocolVersion"]));
        await server.Server.ChangeAsync<ServingSettings>(s => s with { ReportMinutes = 30 });
        client.Calls.Clear();
        await client.ScanAsync();
        Assert.Equal(["SyncUpdates!ConfigChanged", "GetConfig", "GetAuthorizationCookie", "GetCookie", "SyncUpdates", "SyncUpdates"], client.Calls);
        Assert.Equal("30", client.Properties["EventBatchFlushAgeMax"]);
    }

    [Fact]
    public async Task Cookies_cannot_be_changed_or_used_for_something_else()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        await client.ScanAsync();
        var data = Convert.FromBase64String(client.Cookie!.Value.Data);
        using var http = server.Server.WindowsSide();
        for (var at = 0; at < data.Length; at++)
        {
            var changed = data.ToArray();
            changed[at] ^= 1;
            var expected = at is >= 4 and < 12 ? "ServerChanged" : "InvalidCookie";
            Assert.Equal(expected, await FaultAsync(http, WindowsOperation.SyncUpdates, $"{Cookie(changed)}<parameters/>"));
        }
        foreach (var operation in new[] { WindowsOperation.SyncUpdates, WindowsOperation.RegisterComputer, WindowsOperation.ReportEventBatch, WindowsOperation.GetFileLocations, WindowsOperation.RefreshCache, WindowsOperation.GetExtendedUpdateInfo2 })
        {
            Assert.Equal("InvalidCookie", await FaultAsync(http, operation, Cookie([])));
        }
        var sealer = server.Server.Get<CookieSealer>();
        var authorization = sealer.Seal(new ServingCookie(CookieKind.Authorization, await server.IdOfAsync(client), server.Now.AddDays(1)));
        Assert.Equal("InvalidCookie", await FaultAsync(http, WindowsOperation.SyncUpdates, $"{Cookie(authorization)}<parameters/>"));
    }

    [Fact]
    public async Task Hostile_and_broken_requests_get_a_fault_or_a_status_but_never_an_unhandled_error()
    {
        await using var server = await ServingServer.StartAsync();
        var client = server.Computer();
        await client.ScanAsync();
        using var http = server.Server.WindowsSide();
        var cookie = Cookie(Convert.FromBase64String(client.Cookie!.Value.Data));

        // Erfundene, negative und doppelte Nummern: übergangen und als „nicht mehr gültig“ gemeldet.
        using (var answer = await http.SendAsync(WindowsClientSimulator.Request(WindowsOperation.SyncUpdates, $"{cookie}<parameters><InstalledNonLeafUpdateIDs><int>-1</int><int>2147483647</int></InstalledNonLeafUpdateIDs><OtherCachedUpdateIDs><int>999999</int><int>999999</int></OtherCachedUpdateIDs><SkipSoftwareSync>false</SkipSoftwareSync></parameters>")))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Contains("<OutOfScopeRevisionIDs><int>-1</int><int>999999</int><int>2147483647</int></OutOfScopeRevisionIDs>", await answer.Content.ReadAsStringAsync());
        }
        using (var answer = await http.SendAsync(WindowsClientSimulator.Request(WindowsOperation.GetExtendedUpdateInfo, $"{cookie}<revisionIDs><int>424242</int></revisionIDs><infoTypes><XmlUpdateFragmentType>Extended</XmlUpdateFragmentType></infoTypes>")))
        {
            Assert.Contains("<OutOfScopeRevisionIDs><int>424242</int></OutOfScopeRevisionIDs>", await answer.Content.ReadAsStringAsync());
        }

        Assert.Equal("InvalidParameters", await FaultAsync(http, WindowsOperation.SyncUpdates, $"{cookie}<parameters><SystemSpec><Device/></SystemSpec><SkipSoftwareSync>false</SkipSoftwareSync></parameters>"));
        Assert.Equal("InvalidParameters", await FaultAsync(http, WindowsOperation.GetExtendedUpdateInfo, $"{cookie}<revisionIDs>{string.Concat(Enumerable.Repeat("<int>1</int>", 51))}</revisionIDs><infoTypes/>"));
        Assert.Equal("InvalidParameters", await FaultAsync(http, WindowsOperation.GetAuthorizationCookie, "<clientId> </clientId><dnsName>x</dnsName>"));
        Assert.Equal("InvalidAuthorizationCookie", await FaultAsync(http, WindowsOperation.GetCookie, $"<authCookies><AuthorizationCookie><PlugInId>SimpleTargeting</PlugInId><CookieData>AAAA</CookieData></AuthorizationCookie></authCookies><lastChange>{await LastChangeAsync(http)}</lastChange><currentTime>2027-01-01T00:00:00Z</currentTime><protocolVersion>quatsch</protocolVersion>"));

        async Task<HttpStatusCode> PostAsync(string path, string body, string? action, string type = "text/xml")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, type) };
            if (action is not null) request.Headers.TryAddWithoutValidation("SOAPAction", action);
            using var answer = await http.SendAsync(request);
            return answer.StatusCode;
        }
        var sync = $"\"{WindowsOperation.SyncUpdates.Action()}\"";
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("ClientWebService/client.asmx", "kein XML", sync));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("ClientWebService/client.asmx", "<!DOCTYPE x [<!ENTITY a \"b\">]><x>&a;</x>", sync));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await PostAsync("ClientWebService/client.asmx", "{}", sync, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await PostAsync("ClientWebService/client.asmx", new string(' ', 4 * 1024 * 1024 + 1), sync));
        Assert.Equal(HttpStatusCode.InternalServerError, await PostAsync("ClientWebService/client.asmx", "<x/>", null)); // Fault: SOAPAction fehlt
        Assert.Equal(HttpStatusCode.InternalServerError, await PostAsync("SimpleAuthWebService/SimpleAuth.asmx", "<x/>", sync)); // Fault: falscher Dienst
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.GetAsync("ClientWebService/client.asmx")).StatusCode);
        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly); // der Rechner selbst merkt davon nichts
    }

    [Fact]
    public async Task Addresses_of_files_follow_the_address_the_computer_used()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        using var http = server.Server.WindowsSide();
        http.BaseAddress = new Uri("https://WSUS-ersatz.werk.example:8531/");
        var client = new WindowsClientSimulator(http, "PLATZ-02");
        client.Installed.UnionWith([Company, ProductA, FakeCatalog.Security, X64]);
        await client.ScanAsync();
        var file = Standard().Single(u => u.Identity.UpdateId == ChildA).Files.Single();
        var expected = "https://wsus-ersatz.werk.example:8531" + ContentAddress.PathOf(file.Sha1, file.Name);
        Assert.Equal(expected, client.FileUrls[file.Sha1], ignoreCase: true);

        using var answer = await http.SendAsync(WindowsClientSimulator.Request(WindowsOperation.GetFileLocations, $"{Cookie(Convert.FromBase64String(client.Cookie!.Value.Data))}<fileDigests><base64Binary>{Convert.ToBase64String(Convert.FromHexString(file.Sha1))}</base64Binary><base64Binary>{Convert.ToBase64String(new byte[20])}</base64Binary></fileDigests>"));
        var text = await answer.Content.ReadAsStringAsync();
        Assert.Contains(expected, text, StringComparison.OrdinalIgnoreCase);
        Assert.Single(XDocument.Parse(text).Descendants(), e => e.Name.LocalName == "Url");
    }

    [Fact]
    public async Task Failures_become_one_event_and_reports_name_only_what_the_computer_checked()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var clients = new[] { server.Computer("PLATZ-01", "10.0.0.1"), server.Computer("PLATZ-02", "10.0.0.2") };
        foreach (var client in clients)
        {
            await client.ScanAsync();
            client.Failed.Add(BundleA);
            await client.ReportAsync([client.Event(182, BundleA, unchecked((int)0x80070643)), client.Event(182, Guid.NewGuid(), unchecked((int)0x80073D02))]); // das zweite ist aus dem Store
        }
        await clients[0].SendEventsAsync([clients[0].Event(148, null, unchecked((int)0x8024402C)), clients[0].Event(9999)]);
        var events = await server.Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type || ' ' || args FROM operational_events WHERE source = 'serving' ORDER BY id"));
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.StartsWith(ServingTopics.UpdateFailed, StringComparison.Ordinal) && e.Contains("PLATZ-01") && e.Contains("0x80070643") && e.Contains("KB9000001"));
        Assert.Contains(events, e => e.StartsWith(ServingTopics.ScanFailed, StringComparison.Ordinal) && e.Contains("0x8024402C"));

        // Ein Update, das erst nach der Suche kam, hat der Rechner noch nicht geprüft; sein Fehlen in der Meldung sagt nichts.
        var newer = Guid.NewGuid();
        await server.AddAsync([FakeUpdate.Bundle(newer, "New", "9000009", ProductA, FakeCatalog.Security, [Standard().Single(u => u.Identity.UpdateId == ChildA)])]);
        server.Computers.Reports.Clear();
        await clients[0].ReportAsync();
        Assert.DoesNotContain(newer, server.Computers.Reports.Single().Offered);
        await clients[0].ScanAsync();
        await clients[0].ReportAsync();
        Assert.Contains(newer, server.Computers.Reports.Last().Offered);

        using var http = server.Server.WindowsSide();
        using var second = await http.SendAsync(WindowsClientSimulator.Request(WindowsOperation.ReportEventBatch2, $"<computerId>{clients[0].ClientId}</computerId><clientTime>2027-01-01T00:00:00Z</clientTime><eventBatch/>"));
        Assert.Contains("<ReportEventBatch2Result>false</ReportEventBatch2Result>", await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Too_many_new_computers_are_put_off_and_somebody_hears_about_it()
    {
        await using var server = await ServingServer.StartAsync();
        var known = server.Computer();
        await known.ScanAsync();
        server.Computers.Full = true;
        Assert.Equal(0x80244016u, (await Assert.ThrowsAsync<WindowsUpdateException>(() => server.Computer("PLATZ-99", "10.0.0.9").ScanAsync())).Code);
        await known.ScanAsync();
        Assert.Contains("serving.notice.refused", (await (await server.Server.SignInWithAsync(Permissions.ComputersView)).GetAsync("/notices").Ok()).Text);
        Assert.DoesNotContain("serving.notice.refused", (await (await server.Server.SignInWithAsync(Permissions.UpdatesView)).GetAsync("/notices").Ok()).Text);
        var writer = new MetricWriter();
        await server.Server.Get<ServingStatistics>().CollectAsync(writer, default);
        Assert.Contains("vorrat_client_computers_refused_total 1\n", writer.ToString());
        Assert.Contains("vorrat_client_scans_total 2\n", writer.ToString());
        Assert.Contains("vorrat_client_faults_total{code=\"ServerBusy\"} 1\n", writer.ToString());
        server.Server.Time.Advance(TimeSpan.FromHours(3));
        Assert.DoesNotContain("serving.notice.refused", (await (await server.Server.SignInAsync()).GetAsync("/notices").Ok()).Text);
    }

    [Fact]
    public void One_computer_cannot_use_up_the_server()
    {
        var time = new ShiftedTime(new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        var throttle = new ComputerThrottle(new Clock(time));
        var active = Enumerable.Range(0, ComputerThrottle.AtOnce).Select(_ => throttle.Enter("a")).ToList();
        Assert.All(active, Assert.NotNull);
        Assert.Null(throttle.Enter("a"));
        throttle.Enter("b")!.Dispose();
        active[0]!.Dispose();
        for (var i = ComputerThrottle.AtOnce; i < ComputerThrottle.PerMinute; i++) throttle.Enter("a")!.Dispose();
        Assert.Null(throttle.Enter("a"));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(throttle.Enter("a"));
    }

    [Fact]
    public async Task Large_answers_wait_for_each_other_but_nobody_holds_up_the_others()
    {
        var budget = new AnswerBudget(new ServingTimes { Room = TimeSpan.FromSeconds(30) });
        Task<IDisposable?> Reserve(long megabytes, string computer, string address, CancellationToken ct = default) => budget.ReserveAsync(megabytes * 1024 * 1024, computer, address, ct);
        Assert.Null(await budget.ReserveAsync(1024 * 1024 - 1, "a", "10.0.0.1", default));

        // Der Größte an einer langsamen Leitung: Eine zweite so große passt noch daneben, eine dritte wartet, und an ihr kommen die kleineren vorbei.
        var slow = await Reserve(200, "a", "10.0.0.1");
        Task<IDisposable?>[] behind = [Reserve(1, "a", "10.0.0.1"), Reserve(4, "b", "10.0.0.1")]; // jeder Rechner eine nach der anderen, und seine Adresse hat ihren Teil
        Assert.DoesNotContain(behind, b => b.IsCompleted);
        var second = await Reserve(20, "c", "10.0.0.2");
        var third = Reserve(45, "d", "10.0.0.3");
        Assert.False(third.IsCompleted);
        var small = await Reserve(4, "e", "10.0.0.4").WaitAsync(TimeSpan.FromSeconds(10));

        // Wer aufgibt, hinterlässt nichts.
        using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reserve(30, "f", "10.0.0.5", impatient.Token));
        second!.Dispose();
        small!.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(10)))!.Dispose();
        Assert.DoesNotContain(behind, b => b.IsCompleted);
        slow!.Dispose();
        slow.Dispose();
        foreach (var held in await Task.WhenAll(behind).WaitAsync(TimeSpan.FromSeconds(10))) held!.Dispose();
        foreach (var held in await Task.WhenAll(Reserve(32, "g", "10.0.0.6"), Reserve(32, "h", "10.0.0.7")).WaitAsync(TimeSpan.FromSeconds(10))) held!.Dispose();
    }

    [Fact]
    public async Task Who_finds_no_room_for_a_large_answer_is_told_to_come_back()
    {
        var budget = new AnswerBudget(new ServingTimes { Room = TimeSpan.FromMilliseconds(50) });
        const long Large = 32 * 1024 * 1024;
        using var first = await budget.ReserveAsync(Large, "a", "10.0.0.1", default);
        var second = await budget.ReserveAsync(Large, "b", "10.0.0.2", default);
        Assert.Equal(ClientFaultCode.ServerBusy, (await Assert.ThrowsAsync<ProtocolException>(() => budget.ReserveAsync(Large, "c", "10.0.0.3", default))).Fault!.Code);
        second!.Dispose();
        (await budget.ReserveAsync(Large, "c", "10.0.0.3", default))!.Dispose();
    }

    [Fact]
    public void Invented_errors_do_not_hide_real_ones()
    {
        var time = new ShiftedTime(new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        var memory = new FailureMemory(new Clock(time), max: 50);
        var update = Guid.NewGuid();
        Assert.Equal(FailureMemory.PerComputer, Enumerable.Range(0, 1000).Count(n => memory.IsNew("a", Guid.Empty, n))); // einer allein kommt nicht weit
        Assert.True(memory.IsNew("b", update, 1));
        Assert.False(memory.IsNew("c", update, 1)); // derselbe Fehler auf dem nächsten Rechner
        for (var n = 0; n < 1000; n++) memory.IsNew($"d{n}", Guid.Empty, 10_000 + n); // auch viele zusammen verschließen es nicht
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(memory.IsNew("e", update, 2));
        Assert.False(memory.IsNew("f", update, 2));
        time.Advance(TimeSpan.FromDays(1));
        Assert.True(memory.IsNew("f", update, 2));
        Assert.True(memory.IsNew("a", update, 3));
    }

    [Fact]
    public async Task A_failed_update_is_reported_although_somebody_invents_search_errors()
    {
        await using var server = await ServingServer.StartAsync();
        await server.DecideAsync(BundleA, DecisionReason.Approved);
        var (loud, real) = (server.Computer("LAUT", "10.0.0.66"), server.Computer("PLATZ-01", "10.0.0.1"));
        await loud.ScanAsync();
        for (var n = 0; n < 60; n++) await loud.SendEventsAsync([loud.Event(148, null, unchecked((int)0x80240000) + n)]);
        await real.ScanAsync();
        real.Failed.Add(BundleA);
        await real.ReportAsync([real.Event(182, BundleA, unchecked((int)0x80070643))]);
        var events = await server.Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type FROM operational_events WHERE source = 'serving'"));
        Assert.Equal(FailureMemory.PerComputer, events.Count(e => e == ServingTopics.ScanFailed));
        Assert.Single(events, ServingTopics.UpdateFailed);
    }

    private static string Cookie(byte[] data) => $"<cookie><Expiration>2027-01-01T00:00:00Z</Expiration><EncryptedData>{Convert.ToBase64String(data)}</EncryptedData></cookie>";

    private static async Task<string> LastChangeAsync(HttpClient http)
    {
        using var answer = await http.SendAsync(WindowsClientSimulator.Request(WindowsOperation.GetConfig, "<protocolVersion>2.90</protocolVersion>"));
        return XDocument.Parse(await answer.Content.ReadAsStringAsync()).Descendants().Single(e => e.Name.LocalName == "LastChange").Value;
    }

    private static async Task<string> FaultAsync(HttpClient http, WindowsOperation operation, string body)
    {
        using var answer = await http.SendAsync(WindowsClientSimulator.Request(operation, body));
        Assert.Equal(HttpStatusCode.InternalServerError, answer.StatusCode);
        Assert.Equal("text/xml", answer.Content.Headers.ContentType!.MediaType);
        return XDocument.Parse(await answer.Content.ReadAsStringAsync()).Descendants("ErrorCode").Single().Value;
    }
}
