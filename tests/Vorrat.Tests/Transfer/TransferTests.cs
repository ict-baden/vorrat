// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Transfer;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Transfer;

/// <summary>Pakete zwischen zwei echten Servern: der ganze Weg, fehlende Inhalte, Vertrauen, Freigaben, Abbruch und Fortsetzen.</summary>
public sealed class TransferTests
{
    private const long MiB = 1024 * 1024;
    private static readonly Guid BigBundle = new("b0000000-0000-4000-8000-000000000009");

    /// <summary>Ein weiteres Bündel mit einer Datei von zweieinhalb Megabyte, damit ein Paket mehrere Teile braucht.</summary>
    private static IReadOnlyList<FakeUpdate> Big()
    {
        var child = FakeUpdate.Software(new("c0000000-0000-4000-8000-000000000009"), "Big child", [new FakeFile("windows-kb9000009-x64.cab", Content((int)(5 * MiB / 2), 9))], prerequisites: [X64]);
        return [child, FakeUpdate.Bundle(BigBundle, "2026-02 Big Update (KB9000009)", "9000009", ProductA, FakeCatalog.Security, [child])];
    }

    [DbTheory]
    public async Task A_package_in_parts_brings_the_approved_updates_to_the_other_server(DatabaseKind kind)
    {
        await using var office = await TransferServer.StartAsync("Büro Nord", kind);
        await using var plant = await TransferServer.StartAsync("Plant", kind);
        await office.AddAsync([.. Standard(), .. Big()]);
        var package = await office.ExportAsync(new ExportInput { PartBytes = MiB });
        Assert.Equal((3, "vorrat-buero-nord-000001"), (package.Contents.Updates, package.Name));
        var files = Directory.GetFiles(package.Location!).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(["vorrat-buero-nord-000001.001.vorrat", "vorrat-buero-nord-000001.002.vorrat", "vorrat-buero-nord-000001.003.vorrat"], files);

        // Das erste Paket trägt den Absender ein, mehr nicht.
        var folder = plant.Carry(package);
        var before = await plant.VisibleAsync();
        await plant.ImportAsync(folder).Throws(TransferErrors.SenderUnknown);
        var preview = await plant.Imports.InspectAsync(plant.System, new ImportInput { Location = Path.Combine(folder, files[1]!) });
        Assert.Equal([TransferErrors.SenderUnknown.Code], preview.Problems.Select(p => p.Code));
        Assert.Equal((await office.Server.Get<TransferIdentity>().GetAsync(office.System)).Fingerprint, preview.Sender.Fingerprint);
        var wrong = await Assert.ThrowsAsync<ApiException>(() => plant.Peers.TrustAsync(plant.System, preview.Sender.Id, new TrustInput("00000 " + preview.Sender.Fingerprint[6..])));
        Assert.Contains("fingerprint", wrong.Fields!.Keys);
        Assert.Equal(before, await plant.VisibleAsync());

        await plant.Peers.TrustAsync(plant.System, preview.Sender.Id, new TrustInput(preview.Sender.Fingerprint.Replace(" ", "")));
        var imported = await plant.ImportAsync(folder);
        Assert.True(imported.State == TransferState.Succeeded, imported.Error?.ToString());
        Assert.Equal(3, imported.NewUpdates);
        var graph = await plant.Server.Get<ICatalog>().GraphAsync();
        Assert.Equal(new[] { BundleA, BundleB, BigBundle }.Order(), graph.Offerable.Select(n => n.UpdateId).Order());
        Assert.All((await plant.Server.Get<IContentFiles>().StatesAsync([BundleA, BundleB, BigBundle])).Values, s => Assert.Equal(ContentState.Ready, s.State));
        Assert.Equal(1, await plant.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'package.imported'")));

        // Dasselbe noch einmal ist kein neuerer Stand.
        await plant.ImportAsync(folder).Throws(TransferErrors.Outdated);
    }

    [Fact]
    public async Task The_next_package_carries_only_what_is_missing()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard()]);
        await plant.TrustAsync(office);
        var peer = await office.Peers.AddAsync(office.System, (await plant.Server.Get<TransferIdentity>().CardAsync(plant.System)).Bytes);
        var missing = new ExportInput { PeerId = peer.Id, Content = ExportContent.Missing };

        var first = await office.ExportAsync(missing);
        await office.Exports.StartAsync(office.System, missing).Throws(TransferErrors.NothingToSend);
        await office.AddAsync(Big());
        var second = await office.ExportAsync(missing);
        Assert.Equal((2, 1), (second.Contents.Revisions, second.Contents.Files));

        // Ging das erste verloren, passt das zweite nicht; das merkt der Empfänger vorher.
        var before = await plant.VisibleAsync();
        await plant.ImportAsync(plant.Carry(second)).Throws(TransferErrors.BaseMissing);
        Assert.Equal(before, await plant.VisibleAsync());

        // Mit seiner Bestandsliste fängt der Absender dort an, wo der Empfänger wirklich steht.
        await office.Peers.AddAsync(office.System, (await plant.Peers.InventoryAsync(plant.System)).Bytes);
        var third = await office.ExportAsync(missing);
        Assert.Equal((first.Contents.Files + 1, 0), (third.Contents.Files, third.Contents.Assumed));
        Assert.Equal(TransferState.Succeeded, (await plant.ImportAsync(plant.Carry(third))).State);

        var old = (await plant.Peers.InventoryAsync(plant.System)).Bytes;
        plant.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await office.Peers.AddAsync(office.System, (await plant.Peers.InventoryAsync(plant.System)).Bytes);
        await office.Peers.AddAsync(office.System, old).Throws(TransferErrors.InventoryOutdated);
        await office.Exports.StartAsync(office.System, missing).Throws(TransferErrors.NothingToSend);
    }

    [Fact]
    public async Task A_withdrawn_update_is_withdrawn_at_the_receiver_too()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard()]);
        await plant.TrustAsync(office);
        await plant.ImportAsync(plant.Carry(await office.ExportAsync()));
        var peer = await office.Peers.AddAsync(office.System, (await plant.Peers.InventoryAsync(plant.System)).Bytes);

        await office.Server.AddUpdatesAsync(Standard().Single(u => u.Identity.UpdateId == BundleA).Revised(201).Expired());
        var next = await office.ExportAsync(new ExportInput { PeerId = peer.Id, Content = ExportContent.Missing });
        Assert.Equal((1, 0), (next.Contents.Revisions, next.Contents.Files));
        await plant.ImportAsync(plant.Carry(next));
        Assert.DoesNotContain((await plant.Server.Get<ICatalog>().GraphAsync()).Offerable, n => n.UpdateId == BundleA);
    }

    [Fact]
    public async Task Approvals_count_only_when_the_sender_may_bring_them()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard()]);
        var peer = await plant.TrustAsync(office);
        var input = new ExportInput { Sources = ["notes"] };

        var first = await plant.ImportAsync(plant.Carry(await office.ExportAsync(input)));
        Assert.Empty(plant.Source.Imported);
        var suggestion = Assert.Single(await plant.Packages.SuggestionsAsync(plant.System, first.Id));
        Assert.Equal(("notes", SuggestionState.Suggested, 1), (suggestion.Source, suggestion.State, suggestion.Lines.Count));
        Assert.Contains(first.Notes, n => n.Key == "transfer.note.suggested");

        // Wer nur einlesen darf, kann damit weder freigeben noch die Freigabe im Voraus erlauben.
        var user = await plant.Server.CreateUserAsync("carrier", Permissions.TransferImport);
        var carrier = (await plant.Server.Get<IAccessFactory>().ForUserAsync(user.Id))!;
        await plant.Packages.ApplyAsync(carrier, first.Id, "notes").Throws(CommonErrors.Forbidden);
        await plant.Peers.UpdateAsync(carrier, peer.Id, new TransferPeerUpdate { AcceptApprovals = true }, (await plant.Peers.GetAsync(carrier, peer.Id)).Version).Throws(CommonErrors.Forbidden);
        Assert.Empty(plant.Source.Imported);

        await plant.Packages.ApplyAsync(plant.System, first.Id, "notes");
        Assert.Single(plant.Source.Imported);
        await plant.Packages.ApplyAsync(plant.System, first.Id, "notes").Throws(CommonErrors.Changed);

        // Im Voraus erlaubt: Es gilt auch, wenn der Einlesende selbst nicht freigeben darf.
        await plant.Peers.UpdateAsync(plant.System, peer.Id, new TransferPeerUpdate { AcceptApprovals = true }, (await plant.Peers.GetAsync(plant.System, peer.Id)).Version);
        var location = plant.Carry(await office.ExportAsync(input));
        var second = await plant.FinishedAsync((await plant.Imports.StartAsync(carrier, new ImportInput { Location = location })).Id);
        Assert.True(second.State == TransferState.Succeeded, second.Error?.ToString());
        Assert.Equal(("Office", ActorKind.System), (plant.Source.Imported[1].Actor.DisplayName, plant.Source.Imported[1].Actor.Kind));
    }

    /// <summary>Mit dem echten Modul der Freigaben auf beiden Seiten.</summary>
    [DbTheory]
    public async Task Approvals_reach_the_group_of_the_same_name(DatabaseKind kind)
    {
        await using var office = await TransferServer.StartAsync("Office", kind);
        await using var plant = await TransferServer.StartAsync("Plant", kind);
        await office.AddAsync([.. Standard()]);
        office.Approved.Clear(); // hier entscheidet nur die echte Freigabe
        var there = await office.Server.Get<ComputerGroupService>().CreateAsync(office.System, new ComputerGroupInput { Name = "Line 1" });
        var other = await office.Server.Get<ComputerGroupService>().CreateAsync(office.System, new ComputerGroupInput { Name = "Line 2" });
        var here = await plant.Server.Get<ComputerGroupService>().CreateAsync(plant.System, new ComputerGroupInput { Name = "line 1" });
        await office.Server.Get<ApprovalService>().ApproveAsync(office.System, new ApprovalInput { UpdateIds = [BundleA], GroupIds = [there.Id, other.Id] });
        var peer = await plant.TrustAsync(office);
        await plant.Peers.UpdateAsync(plant.System, peer.Id, new TransferPeerUpdate { AcceptApprovals = true }, peer.Version);

        var imported = await plant.ImportAsync(plant.Carry(await office.ExportAsync(new ExportInput { Sources = ["approvals"] })));
        Assert.True(imported.State == TransferState.Succeeded, imported.Error?.ToString());
        Assert.Equal(1, imported.Contents.Updates);
        Assert.Equal([BundleA], (await plant.Server.Db.ReadAsync(r => plant.Server.Get<IApprovals>().ApprovedAsync(r, here.Id))).Keys);
        Assert.Contains(imported.Notes, n => n.Key == "approvals.transfer.groupsMissing");
    }

    [Fact]
    public async Task A_newer_suggestion_replaces_the_older_one()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard()]);
        var peer = await plant.TrustAsync(office);
        var first = await plant.ImportAsync(plant.Carry(await office.ExportAsync(new ExportInput { Sources = ["notes"] })));
        var second = await plant.ImportAsync(plant.Carry(await office.ExportAsync(new ExportInput { Sources = ["notes"] })));
        await plant.Packages.ApplyAsync(plant.System, first.Id, "notes").Throws(CommonErrors.Changed);
        await plant.Peers.RevokeAsync(plant.System, peer.Id);
        await plant.Packages.ApplyAsync(plant.System, second.Id, "notes").Throws(CommonErrors.Changed);
        Assert.Empty(plant.Source.Imported);
    }

    [DbTheory]
    public async Task A_failure_in_the_last_step_takes_everything_back_and_the_next_attempt_succeeds(DatabaseKind kind)
    {
        await using var office = await TransferServer.StartAsync("Office", kind);
        await using var plant = await TransferServer.StartAsync("Plant", kind);
        await office.AddAsync([.. Standard()]);
        var peer = await plant.TrustAsync(office);
        await plant.Peers.UpdateAsync(plant.System, peer.Id, new TransferPeerUpdate { AcceptApprovals = true }, (await plant.Peers.GetAsync(plant.System, peer.Id)).Version);
        var location = plant.Carry(await office.ExportAsync(new ExportInput { Sources = ["notes"] }));
        var stamp = (await plant.Server.Get<ICatalog>().GraphAsync()).Stamp;

        plant.Source.Fails = true;
        var failed = await plant.ImportAsync(location);
        Assert.Equal((TransferState.Failed, CommonErrors.Changed.Code), (failed.State, failed.Error?.Code));
        var graph = await plant.Server.Get<ICatalog>().GraphAsync();
        Assert.Equal((stamp, 0), (graph.Stamp, graph.Offerable.Count));
        Assert.Equal(0, (await plant.Peers.GetAsync(plant.System, peer.Id)).LastImported);

        plant.Source.Fails = false;
        Assert.Equal(TransferState.Succeeded, (await plant.ImportAsync(location)).State);
        Assert.Equal(2, (await plant.Server.Get<ICatalog>().GraphAsync()).Offerable.Count);
        Assert.Equal(1, (await plant.Peers.GetAsync(plant.System, peer.Id)).LastImported);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("revoke")]
    [InlineData("stop")]
    public async Task Whatever_ends_an_import_while_files_are_copied_leaves_the_updates_untouched(string how)
    {
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard()]);
        var peer = await plant.TrustAsync(office);
        var location = plant.Carry(await office.ExportAsync());
        var before = await plant.VisibleAsync();

        plant.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = await plant.Imports.StartAsync(plant.System, new ImportInput { Location = location });
        await plant.Copying.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await plant.Exports.ResumeAsync(plant.System, started.Id).Throws(CommonErrors.Changed);
        await plant.Imports.StartAsync(plant.System, new ImportInput { Location = location }).Throws(TransferErrors.Running);
        if (how == "cancel") await plant.Imports.CancelAsync(plant.System, started.Id);
        if (how == "revoke") await plant.Peers.RevokeAsync(plant.System, peer.Id);
        if (how == "stop") await plant.RestartAsync();
        plant.Hold.SetResult();

        var ended = await plant.FinishedAsync(started.Id);
        Assert.Equal(how == "cancel" ? TransferState.Cancelled : TransferState.Failed, ended.State);
        if (how == "stop") Assert.Equal(TransferErrors.Interrupted.Code, ended.Error?.Code);
        if (how == "revoke") // hier sind die Beschreibungen schon aufgenommen, aber nichts davon gilt
        {
            var graph = await plant.Server.Get<ICatalog>().GraphAsync();
            Assert.Equal((0, before.Split('|')[0]), (graph.Offerable.Count, graph.Stamp.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return;
        }
        Assert.Equal(before, await plant.VisibleAsync());
        plant.Hold = null;
        Assert.Equal(TransferState.Succeeded, (await plant.ImportAsync(location)).State);
    }

    [Fact]
    public async Task An_interrupted_export_continues_and_gives_exactly_the_same_bytes()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await office.AddAsync([.. Standard(), .. Big()]);
        var package = await office.ExportAsync(new ExportInput { PartBytes = MiB, Sources = ["notes"] });
        var original = Directory.GetFiles(package.Location!).ToDictionary(f => f, File.ReadAllBytes);
        var parts = original.Keys.Order().ToList();

        // Stromausfall mitten im zweiten Teil: 300 000 Bytes sind gesichert, dahinter steht Unsinn; der dritte fehlt.
        File.Delete(parts[2]);
        File.Delete(parts[1]);
        await File.WriteAllBytesAsync(parts[1] + ".tmp", [.. original[parts[1]].Take(300_000), .. new byte[500]]);
        await office.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE transfer_packages SET state = 'running', done_bytes = @done, finished_at = NULL WHERE id = @Id", new { package.Id, done = MiB + 300_000 }));
        office.Source.Content = "{\"text\":\"anders\"}"u8.ToArray(); // was inzwischen anders ist, ändert ein begonnenes Paket nicht mehr
        await office.RestartAsync();
        var interrupted = await office.FinishedAsync(package.Id);
        Assert.Equal((TransferState.Failed, TransferErrors.Interrupted.Code, true), (interrupted.State, interrupted.Error?.Code, interrupted.Resumable));

        await office.Exports.ResumeAsync(office.System, package.Id);
        Assert.Equal(TransferState.Succeeded, (await office.FinishedAsync(package.Id)).State);
        Assert.Equal(parts, Directory.GetFiles(package.Location!).Order());
        Assert.All(original, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));
    }

    [Fact]
    public async Task The_estimate_matches_the_package_and_missing_files_hold_it_back()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await office.AddAsync([.. Standard(), .. Big()]);
        var estimate = await office.Exports.EstimateAsync(office.System, new ExportInput { PartBytes = MiB });
        var package = await office.ExportAsync(new ExportInput { PartBytes = MiB });
        Assert.Equal(package.Contents with { Sources = [] }, estimate.Contents with { Sources = [] });
        Assert.InRange(estimate.PackageBytes, package.PackageBytes - 1024, package.PackageBytes + 1024);

        await office.Server.AddUpdatesAsync(Software(5), FakeUpdate.Bundle(new("b0000000-0000-4000-8000-000000000005"), "Without files", "9000005", ProductA, FakeCatalog.Security, [Software(5)]));
        office.Approved.Add(new("b0000000-0000-4000-8000-000000000005"));
        Assert.Equal(1, (await office.Exports.EstimateAsync(office.System, new ExportInput())).MissingFiles);
        await office.Exports.StartAsync(office.System, new ExportInput()).Throws(TransferErrors.FilesMissing);

        static FakeUpdate Software(int seed) => FakeUpdate.Software(new("c0000000-0000-4000-8000-000000000005"), "Child", [new FakeFile("a.cab", Content(1000, seed + 100))]);
    }

    [Fact]
    public async Task After_a_restored_backup_new_packages_are_still_newer_than_all_before()
    {
        await using var office = await TransferServer.StartAsync("Office");
        await office.AddAsync([.. Standard()]);
        await office.ExportAsync();
        await office.Server.Db.WriteAsync(async tx =>
        {
            foreach (var cleanup in office.Server.Get<IEnumerable<IRestoreCleanup>>()) await cleanup.RunAsync(tx, default);
        });
        Assert.True((await office.ExportAsync()).Counter > 1000);
    }

    [Fact]
    public async Task Two_nodes_asking_at_once_agree_on_one_key_and_never_share_a_number()
    {
        await using var office = await TransferServer.StartAsync("Office");
        var identity = office.Server.Get<TransferIdentity>();
        var keys = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => identity.GetAsync(office.System))));
        Assert.Single(keys.Select(k => k.Fingerprint).Distinct());
        var numbers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => identity.NextCounterAsync(office.System.Actor, default))));
        Assert.Equal(Enumerable.Range(1, 20).Select(n => (long)n), numbers.Order());
    }

    /// <summary>Führt genau die Befehle aus docs/transfer-format.md aus und liest danach den ausgepackten Ordner ein.</summary>
    [Fact]
    public async Task The_commands_in_the_documentation_verify_a_package()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/openssl")) return;
        await using var office = await TransferServer.StartAsync("Office");
        await using var plant = await TransferServer.StartAsync("Plant");
        await office.AddAsync([.. Standard(), .. Big()]);
        await plant.TrustAsync(office);
        var folder = plant.Carry(await office.ExportAsync(new ExportInput { PartBytes = MiB, Sources = ["notes"] }));
        var text = await File.ReadAllTextAsync(Path.Combine(Repository(), "docs", "transfer-format.md"));
        var script = text.Split("<!-- commands:begin -->\n```bash\n")[1].Split("```\n<!-- commands:end -->")[0];

        var good = await RunAsync(script, folder);
        Assert.Contains("Verified OK", good);
        Assert.Contains((await office.Server.Get<TransferIdentity>().GetAsync(office.System)).Fingerprint, good);
        Assert.Contains("all files match", good);
        Assert.Contains("nothing else", good);
        Assert.DoesNotContain("not described", good);

        var unpacked = Path.Combine(folder, "check");
        var payload = Directory.GetFiles(Path.Combine(unpacked, "dateien"))[0];
        var bytes = await File.ReadAllBytesAsync(payload);
        await File.WriteAllBytesAsync(payload, [.. bytes[..^1], (byte)~bytes[^1]]);
        var bad = await RunAsync(script[script.IndexOf("# 1.", StringComparison.Ordinal)..], unpacked);
        Assert.DoesNotContain("all files match", bad);
        Assert.Contains("not described", bad);
        Assert.Equal(TransferErrors.FileCorrupt.Code, (await plant.ImportAsync(unpacked)).Error?.Code);
        await File.WriteAllBytesAsync(payload, bytes);
        Assert.Equal(TransferState.Succeeded, (await plant.ImportAsync(unpacked)).State);
    }

    private static string Repository()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Vorrat.slnx"))) folder = Path.GetDirectoryName(folder) ?? throw new DirectoryNotFoundException("Vorrat.slnx");
        return folder;
    }

    private static async Task<string> RunAsync(string script, string folder)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/bash", ["-c", script]) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output + await error;
    }
}
