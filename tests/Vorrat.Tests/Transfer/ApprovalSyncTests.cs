// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Core.Transfer;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Transfer;

/// <summary>Freigaben über mehrere Pakete hinweg: Was der Absender ändert, ablehnt oder zurücknimmt, kommt im Anlagennetz an, und was dort noch gebraucht wird, bleibt liegen.</summary>
public sealed class ApprovalSyncTests
{
    private const string Group = ComputerGroup.TestId;
    private static readonly ExportInput WithApprovals = new() { Sources = ["approvals"] };

    [DbTheory]
    public async Task What_the_sender_stops_stops_at_the_receiver_too(DatabaseKind kind)
    {
        await using var pair = await Pair.StartAsync(accept: true, kind);
        // Eine passende Regel im Anlagennetz findet beides schon entschieden vor und darf es auch später nicht wiederbringen.
        await pair.Plant.Server.Get<ApprovalRuleService>().CreateAsync(pair.Plant.System, new ApprovalRuleInput { Name = "Alles", Definition = new ApprovalRuleDefinition { Products = [ProductA, ProductB], GroupIds = [Group] } });
        await Task.Delay(20);
        await pair.ApproveAsync(pair.Office, null, BundleA, BundleB);
        await pair.CarryAsync();
        Assert.Equal((DecisionReason.Approved, DecisionReason.Approved), (await pair.ReasonAsync(BundleA), await pair.ReasonAsync(BundleB)));

        // Abgelehnt und zurückgenommen, bis nichts mehr freigegeben ist: Auch das ist eine Nachricht.
        await pair.DeclineAsync(pair.Office, BundleA);
        await pair.ResetAsync(pair.Office, BundleB);
        var stopped = await pair.CarryAsync();
        await pair.Plant.Server.RunAsync("approvals.advance");
        Assert.Equal((null, DecisionReason.Undecided), (await pair.ReasonAsync(BundleA), await pair.ReasonAsync(BundleB)));
        Assert.Equal("KB9000001, KB9000002", stopped.Notes.Single(n => n.Key == "approvals.transfer.stopped").Args!["updates"]!.ToString());
        Assert.DoesNotContain(stopped.Notes, n => n.Key == "approvals.transfer.conflict");
        Assert.Equal(1, await pair.CountAsync("SELECT COUNT(*) FROM approval_history WHERE action = 'declined'"));

        // Und wieder zurück, mit geänderter Frist im nächsten Paket.
        await pair.ResetAsync(pair.Office, BundleA);
        await pair.ApproveAsync(pair.Office, pair.In(days: 10), BundleA);
        await pair.CarryAsync();
        Assert.Equal((DecisionReason.Approved, pair.In(days: 10).Date), (await pair.ReasonAsync(BundleA), (await pair.DecisionAsync(BundleA))!.Deadline!.Value.Date));
        await pair.ApproveAsync(pair.Office, pair.In(days: 20), BundleA);
        await pair.CarryAsync();
        Assert.Equal(pair.In(days: 20).Date, (await pair.DecisionAsync(BundleA))!.Deadline!.Value.Date);
        Assert.Equal(0, await pair.CountAsync("SELECT COUNT(*) FROM operational_events WHERE type = 'approvals.transferConflict'"));
    }

    [Fact]
    public async Task What_somebody_decided_here_stays_and_is_reported_by_name()
    {
        await using var pair = await Pair.StartAsync(accept: true);
        await pair.ApproveAsync(pair.Office, null, BundleA, BundleB);
        await pair.CarryAsync();
        await pair.ApproveAsync(pair.Plant, null, BundleA); // unverändert bestätigt: jetzt ist es eine eigene Entscheidung
        await pair.DeclineAsync(pair.Plant, BundleB);
        await pair.DeclineAsync(pair.Office, BundleA);

        var package = await pair.CarryAsync();
        Assert.Equal((DecisionReason.Approved, null), (await pair.ReasonAsync(BundleA), await pair.ReasonAsync(BundleB)));
        var conflict = package.Notes.Single(n => n.Key == "approvals.transfer.conflict");
        Assert.Equal(("KB9000001", "Office"), (conflict.Args!["updates"]!.ToString(), conflict.Args!["sender"]!.ToString()));
        Assert.Equal(1, await pair.CountAsync("SELECT COUNT(*) FROM operational_events WHERE type = 'approvals.transferConflict' AND severity = 'warning'"));
    }

    [Fact]
    public async Task A_stop_that_is_only_a_suggestion_raises_an_alarm()
    {
        await using var pair = await Pair.StartAsync(accept: false);
        await pair.ApproveAsync(pair.Office, null, BundleA, BundleB);
        var first = await pair.CarryAsync();
        Assert.DoesNotContain(first.Notes, n => n.Key == "approvals.transfer.conflict");
        await pair.Plant.Packages.ApplyAsync(pair.Plant.System, first.Id, "approvals");

        await pair.DeclineAsync(pair.Office, BundleA);
        await pair.ResetAsync(pair.Office, BundleB);
        var second = await pair.CarryAsync();
        Assert.Equal(DecisionReason.Approved, await pair.ReasonAsync(BundleA)); // ohne Erlaubnis ändert ein Paket nichts
        Assert.Equal("KB9000001, KB9000002", second.Notes.Single(n => n.Key == "approvals.transfer.conflict").Args!["updates"]!.ToString());
        Assert.Equal(1, await pair.CountAsync("SELECT COUNT(*) FROM operational_events WHERE type = 'approvals.transferConflict'"));
        var lines = (await pair.Plant.Packages.SuggestionsAsync(pair.Plant.System, second.Id)).Single().Lines;
        Assert.Equal([("approvals.transfer.decline", "KB9000001"), ("approvals.transfer.withdraw", "KB9000002")], lines.Select(l => (l.Key, l.Args!["updates"]!.ToString()!)));

        // Wer nur freigeben darf, kann damit nichts ablehnen.
        var user = await pair.Plant.Server.CreateUserAsync("frieda", Permissions.TransferImport, Permissions.UpdatesView, Permissions.UpdatesApprove);
        var approver = (await pair.Plant.Server.Get<IAccessFactory>().ForUserAsync(user.Id))!;
        await pair.Plant.Packages.ApplyAsync(approver, second.Id, "approvals").Throws(CommonErrors.Forbidden);
        await pair.Plant.Packages.ApplyAsync(pair.Plant.System, second.Id, "approvals");
        Assert.Equal((null, DecisionReason.Undecided), (await pair.ReasonAsync(BundleA), await pair.ReasonAsync(BundleB)));
    }

    /// <summary>Jeden Monat löst ein Update das vorige ab. Das ist kein Stopp, sonst käme mit jedem Paket ein Alarm, und den echten läse bald niemand mehr.</summary>
    [Fact]
    public async Task An_update_its_successor_replaces_is_no_stop()
    {
        await using var pair = await Pair.StartAsync(accept: false);
        await pair.ApproveAsync(pair.Office, null, BundleA, BundleB);
        await pair.Plant.Packages.ApplyAsync(pair.Plant.System, (await pair.CarryAsync()).Id, "approvals");

        await pair.AddAsync(3, BundleA);
        await pair.ResetAsync(pair.Office, BundleA);
        var routine = await pair.CarryAsync();
        Assert.DoesNotContain(routine.Notes, n => n.Key == "approvals.transfer.conflict");
        Assert.Equal(0, await pair.CountAsync("SELECT COUNT(*) FROM operational_events WHERE type = 'approvals.transferConflict'"));

        await pair.ResetAsync(pair.Office, BundleB); // ohne Nachfolger ist es einer
        Assert.Equal("KB9000002", (await pair.CarryAsync()).Notes.Single(n => n.Key == "approvals.transfer.conflict").Args!["updates"]!.ToString());
    }

    [Fact]
    public async Task A_deadline_that_passed_on_the_way_is_dropped()
    {
        await using var pair = await Pair.StartAsync(accept: true);
        await pair.ApproveAsync(pair.Office, pair.In(days: 2), BundleA);
        await pair.ApproveAsync(pair.Office, pair.In(days: 10), BundleB);
        var package = await pair.Office.ExportAsync(WithApprovals);
        pair.Plant.Server.Time.Advance(TimeSpan.FromDays(3));
        var imported = await pair.ImportAsync(package);
        Assert.Equal(1, Convert.ToInt32(imported.Notes.Single(n => n.Key == "approvals.transfer.deadlineDropped").Args!["count"]!.ToString()));
        Assert.Equal((DecisionReason.Approved, null), (await pair.ReasonAsync(BundleA), (await pair.DecisionAsync(BundleA))!.Deadline));
        var deadline = (await pair.DecisionAsync(BundleB))!.Deadline;
        Assert.NotNull(deadline);

        // Eine Frist, die hier rechtzeitig ankam, bleibt auch nach ihrem Ablauf dieselbe: Der nächste Stand des Absenders hebt sie nicht auf.
        pair.Plant.Server.Time.Advance(TimeSpan.FromDays(9));
        Assert.DoesNotContain((await pair.CarryAsync()).Notes, n => n.Key == "approvals.transfer.deadlineDropped");
        Assert.Equal(deadline, (await pair.DecisionAsync(BundleB))!.Deadline);
    }

    [DbTheory]
    public async Task Files_nobody_has_decided_on_stay_on_a_server_without_a_network(DatabaseKind kind)
    {
        await using var pair = await Pair.StartAsync(accept: false, kind);
        var peer = await pair.Office.Peers.AddAsync(pair.Office.System, (await pair.Plant.Server.Get<TransferIdentity>().CardAsync(pair.Plant.System)).Bytes);
        var missing = WithApprovals with { PeerId = peer.Id, Content = ExportContent.Missing };
        await pair.ApproveAsync(pair.Office, null, BundleA, BundleB);
        var first = await pair.CarryAsync(missing);

        // Nach den Betriebsferien liegt noch alles da, und das nächste Paket passt.
        await CleanAsync();
        Assert.Equal((ContentState.Ready, ContentState.Ready), (await StateAsync(BundleA), await StateAsync(BundleB)));
        await pair.AddAsync(3);
        await pair.CarryAsync(missing);

        // Abgelehntes darf gehen. Der Absender rechnet es weiter als vorhanden, und trotzdem kommt sein nächstes Paket an.
        await pair.DeclineAsync(pair.Plant, BundleA);
        await CleanAsync();
        Assert.Equal((ContentState.Missing, ContentState.Ready), (await StateAsync(BundleA), await StateAsync(BundleB)));
        await pair.AddAsync(4);
        var last = await pair.CarryAsync(missing);
        Assert.Contains(last.Notes, n => n.Key == "transfer.note.filesGone");

        // Wer es doch freigibt, erfährt, dass die Dateien fehlen.
        await pair.ResetAsync(pair.Plant, BundleA);
        var notes = await pair.Plant.Packages.ApplyAsync(pair.Plant.System, last.Id, "approvals");
        Assert.Equal("KB9000001", notes.Single(n => n.Key == "approvals.transfer.filesMissing").Args!["updates"]!.ToString());
        await pair.Plant.Packages.ApplyAsync(pair.Plant.System, first.Id, "approvals").Throws(CommonErrors.Changed);

        // Was gebraucht wird und fehlt, hält ein Folgepaket weiter auf.
        await pair.AddAsync(5);
        await pair.Plant.ImportAsync(pair.Plant.Carry(await pair.Office.ExportAsync(missing))).Throws(TransferErrors.BaseMissing);

        async Task CleanAsync()
        {
            pair.Plant.Server.Time.Advance(TimeSpan.FromDays(20));
            await pair.Plant.Server.RunAsync("content.cleanup"); // gibt frei
            pair.Plant.Server.Time.Advance(TimeSpan.FromDays(20));
            await pair.Plant.Server.RunAsync("content.cleanup"); // löscht
        }

        async Task<ContentState> StateAsync(Guid id) => (await pair.Plant.Server.Get<IContentFiles>().StatesAsync([id]))[id].State;
    }

    /// <summary>Zwei Server mit echten Freigaben; der zweite vertraut dem ersten.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        private Pair(TransferServer office, TransferServer plant) => (Office, Plant) = (office, plant);

        public TransferServer Office { get; }

        public TransferServer Plant { get; }

        public static async Task<Pair> StartAsync(bool accept, DatabaseKind kind = DatabaseKind.Sqlite)
        {
            var pair = new Pair(await TransferServer.StartAsync("Office", kind), await TransferServer.StartAsync("Plant", kind));
            await pair.Office.AddAsync([.. Standard()]);
            pair.Office.Approved.Clear(); // hier entscheiden nur echte Freigaben
            var peer = await pair.Plant.TrustAsync(pair.Office);
            if (accept) await pair.Plant.Peers.UpdateAsync(pair.Plant.System, peer.Id, new TransferPeerUpdate { AcceptApprovals = true }, peer.Version);
            return pair;
        }

        public DateTimeOffset In(int days) => DateTimeOffset.UtcNow.AddDays(days);

        /// <summary>Ein weiteres Update im Büro, freigegeben.</summary>
        public async Task AddAsync(int number, params Guid[] supersedes)
        {
            var child = FakeUpdate.Software(Guid.NewGuid(), $"Child {number}", [new FakeFile($"windows-kb900000{number}-x64.cab", FakeCatalog.Content(5_000, 50 + number))], prerequisites: [X64]);
            var bundle = FakeUpdate.Bundle(Guid.NewGuid(), $"2026-02 Update (KB900000{number})", $"900000{number}", ProductA, FakeCatalog.Security, [child], supersedes: supersedes);
            await Office.AddAsync([child, bundle]);
            Office.Approved.Clear();
            await ApproveAsync(Office, null, bundle.Identity.UpdateId);
        }

        public Task ApproveAsync(TransferServer server, DateTimeOffset? deadline, params Guid[] ids) => server.Server.Get<ApprovalService>().ApproveAsync(server.System, new ApprovalInput { UpdateIds = ids, GroupIds = [Group], Deadline = deadline });

        public Task DeclineAsync(TransferServer server, params Guid[] ids) => server.Server.Get<ApprovalService>().DeclineAsync(server.System, new DecisionInput { UpdateIds = ids });

        public Task ResetAsync(TransferServer server, params Guid[] ids) => server.Server.Get<ApprovalService>().ResetAsync(server.System, new DecisionInput { UpdateIds = ids });

        public async Task<TransferPackage> CarryAsync(ExportInput? input = null) => await ImportAsync(await Office.ExportAsync(input ?? WithApprovals));

        public async Task<TransferPackage> ImportAsync(TransferPackage package)
        {
            var imported = await Plant.ImportAsync(Plant.Carry(package));
            Assert.True(imported.State == TransferState.Succeeded, imported.Error?.ToString());
            return imported;
        }

        public async Task<UpdateDecision?> DecisionAsync(Guid id) => (await Plant.Server.Get<IApprovals>().DecideAsync(Group)).Updates.GetValueOrDefault(id);

        public async Task<DecisionReason?> ReasonAsync(Guid id) => (await DecisionAsync(id))?.Reason;

        public Task<long> CountAsync(string sql) => Plant.Server.Db.ReadAsync(r => r.ScalarAsync<long>(sql));

        public async ValueTask DisposeAsync()
        {
            await Office.DisposeAsync();
            await Plant.DisposeAsync();
        }
    }
}
