// SPDX-License-Identifier: MIT
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Sync;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Serving;

/// <summary>Der ganze Weg mit allen echten Modulen: Rechner meldet sich, wird zugeordnet, bekommt eine Freigabe, lädt, installiert und meldet es.</summary>
public sealed class EndToEndTests
{
    [DbTheory]
    public async Task From_the_first_contact_to_the_reported_installation(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline }); // Dateien kommen von Hand, nichts wird geladen
        await server.ChangeAsync<ContentSettings>(s => s with { MinFreeGigabytes = 1 }); // der Ordner der Tests liegt oft auf einem kleinen Datenträger
        await server.AddUpdatesAsync([.. Standard()]);
        var client = new WindowsClientSimulator(server.WindowsSide("10.0.0.1"), "PLATZ-01");
        client.Installed.UnionWith([Company, ProductA, FakeCatalog.Security, X64]);

        Assert.Equal([BundleA], (await client.ScanAsync()).DetectOnly);
        await client.ReportAsync();
        async Task<UpdateState?> StateAsync(Guid update) => await server.Db.ReadAsync(async r =>
        {
            await foreach (var state in server.Get<IComputers>().StatesAsync(r, [update])) return state.State;
            return (UpdateState?)null;
        });
        Assert.Equal((UpdateState.Needed, UpdateState.NotApplicable), (await StateAsync(BundleA), await StateAsync(BundleB)));

        var group = await server.Get<ComputerGroupService>().CreateAsync(server.System, new ComputerGroupInput { Name = "Linie 1" });
        await server.Get<ApprovalService>().ApproveAsync(server.System, new ApprovalInput { UpdateIds = [BundleA], GroupIds = [group.Id] });
        Assert.Empty((await client.ScanAsync()).Install); // noch nicht in der Gruppe
        var computer = Assert.Single(await server.Db.ReadAsync(r => server.Get<IComputers>().ListAsync(r)));
        await server.Get<ComputerService>().AssignAsync(server.System, [computer.Id], group.Id);
        Assert.Empty((await client.ScanAsync()).Install); // die Datei fehlt noch
        var file = Standard().Single(u => u.Identity.UpdateId == ChildA).Files.Single();
        await server.Get<IContentFiles>().AddAsync(new ContentDescription(file.Sha256, file.Sha1, file.Content.Length, file.Name), new MemoryStream(file.Content));

        Assert.Equal([BundleA], (await client.ScanAsync()).Install);
        Assert.Equal(1, await client.DownloadAsync(BundleA));
        client.Install(BundleA);
        await client.ReportAsync([client.Event(183, BundleA)]);
        Assert.Equal(UpdateState.Installed, await StateAsync(BundleA));

        await server.Get<ApprovalService>().DeclineAsync(server.System, new DecisionInput { UpdateIds = [BundleA] });
        await client.ScanAsync();
        Assert.Null(client.Find(BundleA));
        Assert.DoesNotContain(client.Calls, c => c.Contains('!'));
    }
}
