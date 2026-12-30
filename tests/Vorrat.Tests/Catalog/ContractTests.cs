// SPDX-License-Identifier: MIT
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Sync;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Catalog;

/// <summary>Was die gemeinsamen Verträge selbst zusagen, bevor es die Module gibt.</summary>
public sealed class ContractTests
{
    [Theory]
    [InlineData("setup.EXE", "/Content/09/C0C7778FAD39D9AA69CB6BC3E1FA4A48C91CBD09.exe")]
    [InlineData("name", "/Content/09/C0C7778FAD39D9AA69CB6BC3E1FA4A48C91CBD09")]
    [InlineData("x.a b%", "/Content/09/C0C7778FAD39D9AA69CB6BC3E1FA4A48C91CBD09")]
    public void File_addresses_can_be_read_back_and_take_only_harmless_extensions(string name, string expected)
    {
        const string Sha1 = "c0c7778fad39d9aa69cb6bc3e1fa4a48c91cbd09";
        var path = ContentAddress.PathOf(Sha1, name);
        Assert.Equal(expected, path);
        Assert.Equal(Sha1, ContentAddress.Sha1Of(path.Split('/')[^1]));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("c0c7778fad39d9aa69cb6bc3e1fa4a48c91cbd0g.exe")]
    [InlineData("c0c7778fad39d9aa69cb6bc3e1fa4a48c91cbd0900.exe")]
    [InlineData("")]
    public void Other_file_names_are_no_address(string name) => Assert.Null(ContentAddress.Sha1Of(name));

    [DbTheory]
    public async Task An_update_has_at_most_one_decision_per_group_and_they_go_with_the_group(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var computers = new FakeComputers();
        var group = computers.AddGroup("Linie 1", Wave.Test);
        await computers.SaveGroupsAsync(server);
        Task Approve(string? groupId, ApprovalAction action) => server.Db.WriteAsync(tx => tx.ExecuteAsync(
            "INSERT INTO approvals (id, update_id, group_id, action, created_at, updated_at) VALUES (@id, 'u', @groupId, @action, 0, 0)", new { id = Ids.New(), groupId, action = EnumText.Of(action) }));

        await Approve(group.Id, ApprovalAction.Install);
        await Approve(ComputerGroup.UnassignedId, ApprovalAction.DetectOnly);
        await Approve(null, ApprovalAction.Declined);
        await Approve(group.Id, ApprovalAction.DetectOnly).Throws(CommonErrors.Changed);
        await Approve(null, ApprovalAction.Declined).Throws(CommonErrors.Changed);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM computer_groups WHERE id = @Id", new { group.Id }));
        Assert.Equal(2L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM approvals")));
    }

    [Fact]
    public async Task The_stored_proxy_password_does_not_go_to_another_proxy()
    {
        await using var server = await VorratFixture.StartAsync();
        var admin = await server.SignInAsync();
        await server.ChangeAsync<UpstreamSettings>(s => s with { ProxyUrl = "http://proxy.example:3128", ProxyUser = "vorrat", ProxyPassword = "geheim" });
        var section = (await admin.GetAsync("/settings/sync.connection").Ok()).Json;
        var version = (int)section["version"]!;
        Assert.DoesNotContain("geheim", section.ToJsonString());
        var refused = await admin.PutAsync("/settings/sync.connection", new { version, value = new { proxyUrl = "http://boese.example:3128" } }).Fails(CommonErrors.Invalid);
        Assert.NotEmpty(refused.FieldErrors("value.proxyPassword"));
        await admin.PutAsync("/settings/sync.connection", new { version, value = new { mode = "offline" } }).Ok();
        Assert.Equal((OperatingMode.Offline, "geheim"), await server.Get<ISettings>().GetAsync<UpstreamSettings>() is var saved ? (saved.Mode, saved.ProxyPassword) : default);
    }

    [Fact]
    public async Task The_replicas_follow_their_contracts()
    {
        await using var server = await VorratFixture.StartAsync();
        await server.AddUpdatesAsync([.. Standard()]);
        var files = new FakeContentFiles(server.Get<ICatalog>);
        var requested = await server.Db.WriteAsync(tx => files.RequestAsync(tx, [BundleA]));
        Assert.Equal((1, 200_000L, 200_000L), (requested.Files, requested.Bytes, requested.OpenBytes));
        var states = await files.StatesAsync([BundleA, BundleB]);
        Assert.Equal((ContentState.Queued, ContentState.Missing), (states[BundleA].State, states[BundleB].State));
        files.Finish(DateTimeOffset.UtcNow);
        Assert.Equal(ContentState.Ready, (await files.StatesAsync([BundleA]))[BundleA].State);

        var approvals = new FakeApprovals(server.Get<ICatalog>);
        approvals.Set("g", BundleA, DecisionReason.Approved, DateTimeOffset.UtcNow);
        approvals.Decline(BundleB);
        Assert.Equal([BundleA], (await approvals.DecideAsync("g")).Updates.Values.Where(u => u.Install).Select(u => u.Update.UpdateId));
        Assert.DoesNotContain(BundleB, (await approvals.DecideAsync("other")).Updates.Keys);
    }
}
