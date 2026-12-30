// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Vorrat.Core.Computers;
using Vorrat.Tests.Serving;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.EndToEnd;

/// <summary>Der Weg eines Updates von Microsoft bis auf einen Rechner im abgeschotteten Netz, über echte Verbindungen und nur mit dem, was auch Menschen und Windows benutzen.</summary>
public sealed class PlantTests
{
    [Fact]
    public async Task An_update_travels_from_microsoft_through_the_waves_and_on_a_carrier_into_the_plant()
    {
        await using var microsoft = await FakeUpstream.StartAsync();
        await using var nobody = await FakeUpstream.StartAsync(); // hierhin zeigt der Server ohne Netz; gerufen werden darf es nie
        await using var office = await RealServer.StartAsync("Office", microsoft.Address);
        await using var plant = await RealServer.StartAsync("Plant", nobody.Address);
        await plant.SettingAsync("sync.connection", new { mode = "offline" });

        // Abgleich: erst die Auswahl, dann die Updates.
        await SyncAsync(office, "categories");
        var selection = await office.GetAsync("sync/selection");
        await office.PutAsync("sync/selection", new { version = (int)selection["version"]!, products = new[] { ProductA, ProductB }, classifications = new[] { FakeCatalog.Security, Updates } });
        var run = await SyncAsync(office, "full");
        Assert.Equal(2, (int)run["newUpdates"]!);

        // Zwei Rechner melden sich und werden zugeordnet.
        var (test, pilot) = (Fitting(office.Computer("TEST-01")), Fitting(office.Computer("PILOT-01")));
        foreach (var computer in new[] { test, pilot })
        {
            Assert.Equal([BundleA], (await computer.ScanAsync()).DetectOnly);
            await computer.ReportAsync();
        }
        await AssignAsync(office, "TEST-01", ComputerGroup.TestId);
        await AssignAsync(office, "PILOT-01", ComputerGroup.PilotId);

        // Verteilung: Die Dateien kommen von selbst, zuerst ist nur die Testgruppe an der Reihe.
        var rollout = await office.PostAsync("rollouts", new { updateIds = new[] { BundleA }, plan = new { waves = new[] { new { wave = "test", waitHours = 24 }, new { wave = "pilot", waitHours = 24 } }, minInstalledPercent = 100 } });
        var path = $"rollouts/{rollout["id"]}";
        await office.UntilAsync($"updates/{BundleA}", u => (string?)u["content"]?["state"] == "ready");
        Assert.Empty((await pilot.ScanAsync()).Install);
        await office.PassAsync(TimeSpan.FromHours(23));
        await InstallAsync(test);
        Assert.Equal("test", (string)(await office.GetAsync(path))["wave"]!);
        await office.PassAsync(TimeSpan.FromHours(2));
        await office.UntilAsync(path, r => (string)r["wave"]! == "pilot");
        await InstallAsync(pilot);
        var status = await office.GetAsync("reports/status");
        Assert.Equal((2, 2, 100), ((int)status["total"]!["computers"]!, (int)status["total"]!["current"]!, (int)status["total"]!["percent"]!));
        await office.PassAsync(TimeSpan.FromHours(25));
        await office.UntilAsync(path, r => (string)r["state"]! == "finished");
        await office.PostAsync("approvals", new { updateIds = new[] { BundleA }, groupIds = new[] { ComputerGroup.ProductionId } });

        // Auf den Datenträger und ins Werk. Der Fingerabdruck wird verglichen, die Freigaben gelten dort ohne Rückfrage.
        var package = await office.PostAsync("transfer/exports", new { content = "all", sources = new[] { "approvals" }, folder = Path.GetFullPath(office.Carrier) });
        package = await office.UntilAsync($"transfer/packages/{package["id"]}", p => (string)p["state"]! != "running");
        Assert.Equal("succeeded", (string)package["state"]!);
        var carried = Path.Combine(Path.GetFullPath(plant.Carrier), Path.GetFileName((string)package["location"]!));
        Directory.Move((string)package["location"]!, carried);
        var sender = await plant.UploadAsync("transfer/peers", await office.DownloadAsync("transfer/identity/file"));
        Assert.Equal((string)(await office.GetAsync("transfer"))["identity"]!["fingerprint"]!, (string)sender["fingerprint"]!);
        sender = await plant.PostAsync($"transfer/peers/{sender["id"]}/trust", new { fingerprint = (string)sender["fingerprint"]! });
        await plant.PatchAsync($"transfer/peers/{sender["id"]}", new { acceptApprovals = true, version = (int)sender["version"]! });
        var import = await plant.PostAsync("transfer/imports", new { location = carried });
        import = await plant.UntilAsync($"transfer/packages/{import["id"]}", p => (string)p["state"]! != "running");
        Assert.True((string)import["state"]! == "succeeded", import.ToJsonString());
        Assert.Equal(1, (int)import["newUpdates"]!);

        // Ein Rechner im Werk bekommt das Update vom Server ohne Netz.
        var machine = Fitting(plant.Computer("LINIE-01"));
        Assert.Empty((await machine.ScanAsync()).Install);
        await AssignAsync(plant, "LINIE-01", ComputerGroup.ProductionId);
        await InstallAsync(machine);
        Assert.Equal(100, (int)(await plant.GetAsync("reports/status"))["total"]!["percent"]!);
        var decision = Assert.Single((await plant.GetAsync($"reports/evidence?group={ComputerGroup.ProductionId}&from={DateTime.UtcNow:yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(1):yyyy-MM-dd}"))["decisions"]!.AsArray())!;
        Assert.Equal(("install", "Office"), ((string)decision["action"]!, (string)decision["actor"]!["name"]!));

        Assert.Empty(nobody.Requests);
        await plant.PostAsync("audit/verify");
        Assert.All(new[] { test, pilot, machine }, c => Assert.DoesNotContain(c.Calls, call => call.Contains("InternalServerError", StringComparison.Ordinal)));
    }

    private static WindowsClientSimulator Fitting(WindowsClientSimulator computer)
    {
        computer.Installed.UnionWith([Company, ProductA, FakeCatalog.Security, X64]);
        return computer;
    }

    private static async Task<JsonNode> SyncAsync(RealServer server, string scope)
    {
        var run = await server.PostAsync("sync/runs", new { scope });
        run = await server.UntilAsync($"sync/runs/{run["id"]}", r => (string)r["state"]! != "running");
        Assert.True((string)run["state"]! == "succeeded", run.ToJsonString());
        return run;
    }

    private static async Task AssignAsync(RealServer server, string name, string groupId)
    {
        var computer = Assert.Single((await server.GetAsync($"computers?filter.name={name}"))["items"]!.AsArray())!;
        await server.PostAsync("computers/assign", new { ids = new[] { (string)computer["id"]! }, groupId });
    }

    private static async Task InstallAsync(WindowsClientSimulator computer)
    {
        Assert.Equal([BundleA], (await computer.ScanAsync()).Install);
        Assert.Equal(1, await computer.DownloadAsync(BundleA));
        computer.Install(BundleA);
        await computer.ReportAsync([computer.Event(183, BundleA)]);
        Assert.Empty((await computer.ScanAsync()).Install);
    }
}
