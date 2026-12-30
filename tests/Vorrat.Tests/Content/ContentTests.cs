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
using Vorrat.Core.Serving;
using Vorrat.Core.Sync;
using Vorrat.Protocol;
using Vorrat.Tests.Sync;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.UpdateFiles;

/// <summary>Laden, Aufheben und Prüfen der Update-Dateien gegen den Nachbau von Microsofts Dateiserver.</summary>
public sealed class ContentTests
{
    private static readonly FakeFile FileA = Standard().Single(u => u.Identity.UpdateId == ChildA).Files[0], FileB = Standard().Single(u => u.Identity.UpdateId == ChildB).Files[0];

    private static async Task<UpstreamServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite)
    {
        var test = await UpstreamServer.StartAsync(kind);
        await test.SelectAsync();
        await test.SyncAsync();
        return test;
    }

    [DbTheory]
    public async Task Approved_updates_are_downloaded_and_checked(DatabaseKind kind)
    {
        await using var test = await StartAsync(kind);
        Assert.Equal(ContentState.Missing, await test.StateAsync(BundleA)); // niemand braucht es
        var stamp = await StampAsync(test);
        var result = await test.Server.Db.WriteAsync(tx => test.Server.Get<IContentFiles>().RequestAsync(tx, [BundleA, Guid.NewGuid()]));
        Assert.Equal(new ContentRequestResult(1, 200_000, 200_000), result);
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Ready);
        Assert.Equal(FileA.Content, await File.ReadAllBytesAsync(test.PathOf(FileA)));
        Assert.True(await StampAsync(test) > stamp);
        var state = (await test.Server.Get<IContentFiles>().StatesAsync([BundleA]))[BundleA];
        Assert.True(state is { ReadyBytes: 200_000, TotalBytes: 200_000, ReadyAt: not null });
        Assert.Equal(test.PathOf(FileA), (await test.Server.Get<IContentFiles>().FindAsync(FileA.Sha1))!.Path);

        var admin = await test.Server.SignInAsync();
        Assert.Equal("ready", (string)(await admin.GetAsync($"/updates/{BundleA}").Ok())["files"]![0]!["state"]!);
        var overview = await admin.GetAsync("/content").Ok();
        Assert.Equal(("idle", 200_000L, 1), ((string)overview["activity"]!, (long)overview["space"]!["usedBytes"]!, (int)overview["files"]!["ready"]!));
        await (await test.Server.SignInWithAsync(Permissions.UpdatesView)).PostAsync("/content/cleanup", new { }).Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Failed_downloads_pause_and_continue_where_they_stopped(DatabaseKind kind)
    {
        await using var test = await StartAsync(kind);
        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Abort(80_000)); // danach geht nichts mehr voran
        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Http(503), 5);
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Failed);
        var admin = await test.Server.SignInAsync();
        var file = (await admin.GetAsync("/content/files?filter.state=failed").Ok())["items"]![0]!;
        Assert.Equal((80_000L, ContentErrors.Unreachable.Code, 1), ((long)file["receivedBytes"]!, (string)file["error"]!["code"]!, (int)file["attempts"]!));
        Assert.Equal("waitingForRetry", (string)(await admin.GetAsync("/content").Ok())["activity"]!);
        await Task.Delay(400);
        Assert.Equal(ContentState.Failed, await test.StateAsync(BundleA)); // die Pause gilt

        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Http(404));
        test.Server.Time.Advance(TimeSpan.FromMinutes(6));
        await UpstreamServer.UntilAsync(async () => await test.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files WHERE attempts = 2 AND state = 'failed'")) == 1);
        test.Server.Time.Advance(TimeSpan.FromMinutes(6)); // die zweite Pause ist länger
        await Task.Delay(400);
        Assert.Equal(ContentState.Failed, await test.StateAsync(BundleA));
        await (await test.Server.SignInAsync()).PostAsync($"/content/files/{FileA.Sha256}/retry").Ok();
        await test.WaitAsync(BundleA, ContentState.Ready);
        Assert.Equal("bytes=80000-", test.Upstream.Requests.Last(r => r.Operation == FakeUpstream.Content).Body);
        Assert.Equal([ContentTopics.Failed, ContentTopics.Recovered], await test.EventsAsync("content"));
    }

    [Fact]
    public async Task A_file_with_a_wrong_checksum_is_never_ready()
    {
        await using var test = await StartAsync();
        test.Upstream.TamperContent = content => { var copy = content.ToArray(); copy[5] ^= 1; return copy; };
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Failed);
        Assert.False(File.Exists(test.PathOf(FileA)));
        Assert.Null(await test.Server.Get<IContentFiles>().FindAsync(FileA.Sha1));
        Assert.Contains(ContentErrors.Corrupt.Code, await test.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT error FROM content_files")));
    }

    [Fact]
    public async Task Downloads_rest_before_the_disk_is_full()
    {
        await using var test = await StartAsync();
        test.Free = (20L << 30) + 100_000; // 20 GB sollen frei bleiben; die Datei braucht 200 000 Bytes
        await test.ApproveAsync(BundleA);
        await UpstreamServer.UntilAsync(async () => (await test.EventsAsync("content")).Contains(ContentTopics.DiskFull));
        var admin = await test.Server.SignInAsync();
        Assert.Equal("diskFull", (string)(await admin.GetAsync("/content").Ok())["activity"]!);
        Assert.Contains("content.notice.diskFull", (await admin.GetAsync("/notices").Ok()).Text);
        Assert.DoesNotContain(test.Upstream.Requests, r => r.Operation == FakeUpstream.Content);
        test.Free = 100L << 30;
        await test.WaitAsync(BundleA, ContentState.Ready);
        await UpstreamServer.UntilAsync(async () => (await test.EventsAsync("content")).Count == 2);
        Assert.DoesNotContain("content.notice", (await admin.GetAsync("/notices").Ok()).Text);
    }

    [Fact]
    public async Task A_notice_warns_before_downloads_have_to_rest()
    {
        await using var test = await StartAsync();
        await test.Server.ChangeAsync<ContentSettings>(s => s with { FromHour = 1, UntilHour = 2 }); // lädt jetzt nicht
        test.Server.Time.Advance(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(12) - DateTimeOffset.UtcNow);
        test.Free = 20L << 30;
        await test.ApproveAsync(BundleA);
        var admin = await test.Server.SignInAsync();
        Assert.Contains("content.notice.spaceTight", (await admin.GetAsync("/notices").Ok()).Text);
        Assert.Equal("waitingForWindow", (string)(await admin.GetAsync("/content").Ok())["activity"]!);
        await Task.Delay(400);
        Assert.DoesNotContain(test.Upstream.Requests, r => r.Operation == FakeUpstream.Content);
    }

    [DbTheory]
    public async Task Files_without_an_approval_go_after_the_grace_period(DatabaseKind kind)
    {
        await using var test = await StartAsync(kind);
        await test.ApproveAsync(BundleA, BundleB);
        await test.WaitAsync(BundleA, ContentState.Ready);
        await test.WaitAsync(BundleB, ContentState.Ready);
        await test.ApproveAsync(BundleB);
        await UpstreamServer.UntilAsync(async () => (await test.Server.Get<ContentRelease>().PreviewAsync(all: true, default)).Files == 1);
        var admin = await test.Server.SignInAsync();
        Assert.Equal(0, (int)(await admin.GetAsync("/content/cleanup").Ok())["files"]!);
        await test.Server.RunAsync("content.cleanup");
        Assert.True(File.Exists(test.PathOf(FileA)));

        // Wieder freigegeben: Die Schonfrist beginnt später von vorn.
        await test.ApproveAsync(BundleA, BundleB);
        test.Server.Time.Advance(TimeSpan.FromDays(15));
        await test.ApproveAsync(BundleB);
        await test.Server.RunAsync("content.cleanup");
        Assert.True(File.Exists(test.PathOf(FileA)));

        admin = await test.Server.SignInAsync();
        var preview = await admin.GetAsync("/content/cleanup?all=true").Ok();
        Assert.Equal((1, 200_000L, FileA.Name), ((int)preview["files"]!, (long)preview["bytes"]!, (string)preview["items"]![0]!["name"]!));
        var stamp = await StampAsync(test);
        Assert.Equal(200_000L, (long)(await admin.PostAsync("/content/cleanup", new { all = true }).Ok())["bytes"]!);
        Assert.False(File.Exists(test.PathOf(FileA)));
        Assert.True(File.Exists(test.PathOf(FileB)));
        Assert.True(await StampAsync(test) > stamp);
        await test.ApproveAsync(BundleA, BundleB); // kommt neu
        await test.WaitAsync(BundleA, ContentState.Ready);
    }

    [Fact]
    public async Task An_approval_during_the_cleanup_keeps_its_files()
    {
        await using var test = await StartAsync();
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Ready);
        for (var i = 0; i < 10; i++)
        {
            await test.ApproveAsync();
            await Task.WhenAll(test.Server.Get<ContentRelease>().RunAsync(Actor.System(), all: true, default), test.ApproveAsync(BundleA));
            await test.WaitAsync(BundleA, ContentState.Ready);
            Assert.Equal(FileA.Content, await File.ReadAllBytesAsync(test.PathOf(FileA)));
        }
    }

    [Fact]
    public async Task Withdrawing_an_approval_stops_its_download()
    {
        await using var test = await StartAsync();
        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Hang);
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Loading);
        await test.ApproveAsync();
        await test.WaitAsync(BundleA, ContentState.Queued);
        await test.Server.RunAsync("content.cleanup");
        Assert.Equal(0L, await test.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM content_files")));
    }

    [Fact]
    public async Task A_new_revision_of_an_approved_update_brings_its_files()
    {
        await using var test = await StartAsync();
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Ready);
        var child = FakeUpdate.Software(ChildA, "Child A", [new FakeFile("windows-kb9000001-v2-x64.cab", FakeCatalog.Content(3_000, 9))], revision: 201, prerequisites: [X64]);
        test.Upstream.Publish(child, FakeUpdate.Bundle(BundleA, "2026-01 Cumulative Update for Example OS 1 (KB9000001)", "9000001", ProductA, FakeCatalog.Security, [child], revision: 201));
        await test.SyncAsync();
        await test.WaitAsync(BundleA, ContentState.Ready);
        Assert.Equal(3_000, (await test.Server.Get<IContentFiles>().StatesAsync([BundleA]))[BundleA].TotalBytes);
        await UpstreamServer.UntilAsync(async () => (await test.Server.Get<ContentRelease>().PreviewAsync(all: true, default)).Bytes == 200_000);
    }

    [Fact]
    public async Task Damaged_and_lost_files_are_replaced()
    {
        await using var test = await StartAsync();
        await test.ApproveAsync(BundleA, BundleB);
        await test.WaitAsync(BundleA, ContentState.Ready);
        await test.WaitAsync(BundleB, ContentState.Ready);
        await using (var file = File.OpenWrite(test.PathOf(FileA))) file.WriteByte((byte)~FileA.Content[0]);
        File.Delete(test.PathOf(FileB));
        Assert.Null(await test.Server.Get<IContentFiles>().FindAsync(FileB.Sha1));
        await test.Server.RunAsync("content.check"); // heute geladen: nur Größe und Dasein
        await UpstreamServer.UntilAsync(() => Task.FromResult(File.Exists(test.PathOf(FileB))));
        Assert.NotEqual(FileA.Content, await File.ReadAllBytesAsync(test.PathOf(FileA)));

        var stray = Path.Combine(test.Folder, "ab", "cd", "abcd" + new string('0', 60));
        var foreign = Path.Combine(test.Folder, "ab", "cd", "notizen.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        foreach (var path in new[] { stray, foreign })
        {
            await File.WriteAllTextAsync(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-20));
        }
        await (await test.Server.SignInAsync()).PostAsync("/content/check").Ok();
        await test.Server.RunAsync("content.check");
        await test.WaitAsync(BundleA, ContentState.Ready);
        Assert.Equal(FileA.Content, await File.ReadAllBytesAsync(test.PathOf(FileA)));
        Assert.Equal((false, true), (File.Exists(stray), File.Exists(foreign)));
    }

    [Fact]
    public async Task A_missing_disk_is_not_mistaken_for_missing_files()
    {
        await using var test = await StartAsync();
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Ready);
        Directory.Move(test.Folder, test.Folder + "-weg");
        Directory.CreateDirectory(test.Folder); // ein leerer Einhängepunkt
        await Assert.ThrowsAsync<ApiException>(() => test.Server.RunAsync("content.check"));
        await test.ApproveAsync(BundleA, BundleB);
        await Task.Delay(500);
        Assert.Empty(Directory.EnumerateFileSystemEntries(test.Folder));
        var admin = await test.Server.SignInAsync();
        Assert.Equal("folderUnavailable", (string)(await admin.GetAsync("/content").Ok())["activity"]!);
        Assert.Contains("content.notice.folderUnavailable", (await admin.GetAsync("/notices").Ok()).Text);
        await Assert.ThrowsAsync<ApiException>(() => test.Server.Get<ContentRelease>().RunAsync(Actor.System(), all: true, default));
        Directory.Delete(test.Folder);
        Directory.Move(test.Folder + "-weg", test.Folder);
        await test.WaitAsync(BundleB, ContentState.Ready);
        Assert.Equal(ContentState.Ready, await test.StateAsync(BundleA));
    }

    [Fact]
    public async Task Without_a_network_files_come_only_with_packages()
    {
        await using var test = await StartAsync();
        await test.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline });
        var before = test.Upstream.Requests.Count;
        await test.ApproveAsync(BundleA, BundleB);
        await Task.Delay(500);
        Assert.Equal((ContentState.Missing, before), (await test.StateAsync(BundleA), test.Upstream.Requests.Count));
        Assert.Equal("offline", (string)(await (await test.Server.SignInAsync()).GetAsync("/content").Ok())["activity"]!);

        var files = test.Server.Get<IContentFiles>();
        var description = new ContentDescription(FileA.Sha256, FileA.Sha1, FileA.Content.Length, FileA.Name);
        await files.AddAsync(description, new MemoryStream([.. FileA.Content[..^1], 0])).Throws(ContentErrors.Corrupt);
        await files.AddAsync(description, new MemoryStream(FileA.Content[..^1])).Throws(ContentErrors.Corrupt);
        await files.AddAsync(description with { Sha1 = FileB.Sha1 }, new MemoryStream(FileA.Content)).Throws(ContentErrors.Corrupt);
        await files.AddAsync(description with { Sha256 = "../../../../" + FileA.Sha256[12..] }, new MemoryStream(FileA.Content)).Throws(ContentErrors.Corrupt);
        Assert.Equal(ContentState.Missing, await test.StateAsync(BundleA));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => files.AddAsync(description, new MemoryStream(FileA.Content))));
        Assert.Equal(ContentState.Ready, await test.StateAsync(BundleA));
        Assert.Equal([test.PathOf(FileA)], Directory.EnumerateFiles(test.Folder, FileA.Sha256[..4] + "*", SearchOption.AllDirectories)); // keine Reste
        Assert.Equal(before, test.Upstream.Requests.Count);

        await test.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Online });
        await test.WaitAsync(BundleB, ContentState.Ready);
    }

    [Fact]
    public async Task A_file_from_a_package_survives_the_failure_of_its_own_download()
    {
        await using var test = await StartAsync();
        var files = test.Server.Get<ContentFiles>();
        await test.ApproveAsync(BundleA);
        await files.AddAsync(new ContentDescription(FileA.Sha256, FileA.Sha1, FileA.Content.Length, FileA.Name), new MemoryStream(FileA.Content));
        await test.Server.Db.WriteAsync(tx => files.SetFailedAsync(tx, FileA.Sha256, ContentState.Loading, ContentErrors.Unavailable.Error().ToInfo(), null, test.Server.Time.GetUtcNow()));
        Assert.Equal(ContentState.Ready, await test.StateAsync(BundleA));
        Assert.Empty(await test.EventsAsync("content"));
    }

    /// <summary>Zurückgespielt auf einem neuen Rechner oder die Platte ist weg: Die Einträge sagen „da“, die Dateien fehlen.</summary>
    [Fact]
    public async Task Without_its_folder_nothing_is_offered_and_the_restore_says_what_to_do()
    {
        await using var test = await StartAsync();
        await test.Server.Get<ApprovalService>().ApproveAsync(test.Server.System, new ApprovalInput { UpdateIds = [BundleA], GroupIds = [ComputerGroup.UnassignedId] });
        await test.WaitAsync(BundleA, ContentState.Ready);
        Assert.Equal(DeploymentAction.Install, await ActionAsync());
        Assert.Null(await test.Server.Get<ContentFolder>().RestoreNoteAsync());

        Directory.Move(test.Folder, test.Folder + "-weg");
        Assert.Equal(DeploymentAction.PreDeploymentCheck, await ActionAsync());
        var note = await test.Server.Get<ContentFolder>().RestoreNoteAsync();
        Assert.Contains(Path.Combine(test.Folder, ContentFolder.MarkerFile), note);

        // Der Schritt aus dem Hinweis: Danach findet die Prüfung heraus, was fehlt, und der Server lädt es neu.
        Directory.CreateDirectory(test.Folder);
        await File.WriteAllTextAsync(Path.Combine(test.Folder, ContentFolder.MarkerFile), "");
        await test.Server.RunAsync(FileCheckTask.TaskName);
        await test.WaitAsync(BundleA, ContentState.Ready);
        Assert.True(File.Exists(test.PathOf(FileA)));
        Assert.Equal(DeploymentAction.Install, await ActionAsync());

        async Task<DeploymentAction> ActionAsync() => (await test.Server.Get<IServingPlan>().PlanAsync(ComputerGroup.UnassignedId)).Revisions.Single(r => r.Node.UpdateId == BundleA).Action;
    }

    [Fact]
    public async Task A_retry_planned_while_the_clock_ran_ahead_does_not_wait_until_then()
    {
        await using var test = await StartAsync();
        test.Server.Time.Advance(TimeSpan.FromDays(365));
        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Http(404));
        await test.ApproveAsync(BundleA);
        await test.WaitAsync(BundleA, ContentState.Failed);
        test.Server.Time.Advance(TimeSpan.FromDays(-365));
        await test.WaitAsync(BundleA, ContentState.Ready);
    }

    [Fact]
    public async Task Switching_to_packages_only_stops_a_download_at_once()
    {
        await using var test = await StartAsync();
        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Hang);
        await test.ApproveAsync(BundleA);
        await UpstreamServer.UntilAsync(() => Task.FromResult(test.Upstream.Requests.Any(r => r.Operation == FakeUpstream.Content)));
        await test.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline });
        await test.WaitAsync(BundleA, ContentState.Missing);
        Assert.Single(test.Upstream.Requests, r => r.Operation == FakeUpstream.Content);
    }

    [Fact]
    public async Task Downloads_continue_after_a_restart_and_never_exceed_their_number()
    {
        var updates = Enumerable.Range(0, 12).SelectMany(i =>
        {
            var part = FakeUpdate.Software(Guid.NewGuid(), $"Part {i}", [new FakeFile($"part{i}.cab", FakeCatalog.Content(2_000, 100 + i))], prerequisites: [X64]);
            return new[] { part, FakeUpdate.Bundle(Guid.NewGuid(), $"Update {i}", $"{9100000 + i}", ProductA, FakeCatalog.Security, [part]) };
        }).ToList();
        await using var test = await UpstreamServer.StartAsync(updates: [.. Standard(), .. updates]);
        await test.SelectAsync();
        await test.SyncAsync();
        await test.Server.ChangeAsync<ContentSettings>(s => s with { ParallelDownloads = 3 });
        test.Upstream.Fail(FakeUpstream.Content, FakeFault.Hang, 3);
        var wanted = updates.Where(u => u.Children.Count > 0).Select(u => u.Identity.UpdateId).ToArray();
        await test.ApproveAsync(wanted);
        await UpstreamServer.UntilAsync(() => Task.FromResult(test.Upstream.Requests.Count(r => r.Operation == FakeUpstream.Content) == 3));
        await Task.Delay(400);
        Assert.Equal(3, test.Upstream.Requests.Count(r => r.Operation == FakeUpstream.Content));
        await test.RestartAsync();
        foreach (var id in wanted) await test.WaitAsync(id, ContentState.Ready);
        Assert.Equal(15, test.Upstream.Requests.Count(r => r.Operation == FakeUpstream.Content)); // jede genau einmal, dazu die drei vor dem Neustart
    }

    [Theory]
    [InlineData(0, 0, 13, true)]
    [InlineData(20, 6, 22, true)]
    [InlineData(20, 6, 5, true)]
    [InlineData(20, 6, 6, false)]
    [InlineData(8, 17, 8, true)]
    [InlineData(8, 17, 17, false)]
    public void The_window_may_cross_midnight(int from, int until, int hour, bool open) =>
        Assert.Equal(open, LoadWindow.IsOpen(new ContentSettings { FromHour = from, UntilHour = until }, new DateTimeOffset(2026, 12, 30, hour, 30, 0, TimeSpan.Zero), TimeZoneInfo.Utc));

    [Fact]
    public async Task The_bandwidth_is_shared_by_all_downloads()
    {
        var limit = new BandwidthLimit { MegabitsPerSecond = 8 }; // 1 MB je Sekunde
        var started = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => { for (var i = 0; i < 5; i++) await limit.WaitAsync(25_000, default); }));
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 450, 2000);
        limit.MegabitsPerSecond = 0;
        Assert.True(limit.WaitAsync(int.MaxValue, default).IsCompleted);
    }

    private static Task<long> StampAsync(UpstreamServer test) => test.Server.Db.ReadAsync(r => test.Server.Get<IStamps>().GetAsync(r, ContentTopics.Stamp));
}
