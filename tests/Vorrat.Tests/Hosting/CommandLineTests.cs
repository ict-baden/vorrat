// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Vorrat.Commands;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Demo;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using Vorrat.Core.Transfer;
using Vorrat.Hosting;
using Vorrat.Tests.Sync;
using Vorrat.Tests.Transfer;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Tests.Hosting;

/// <summary>Befehle der Konsole, mit dem echten Programm in eigenen Prozessen.</summary>
public sealed class CommandLineTests
{
    [Fact]
    public async Task Help_version_and_wrong_calls()
    {
        Assert.Contains("reset-password", (await RunAsync(0, null, "--help")).Output);
        Assert.Contains(ProductInfo.Version, (await RunAsync(0, null, "--version")).Output);
        Assert.Contains("--gibtesnicht", (await RunAsync(2, null, "--gibtesnicht")).Error);
        Assert.Contains("fliegen", (await RunAsync(2, null, "fliegen")).Error);
        using var folder = new TempFolder();
        Assert.Contains("keine Datenbank", (await RunAsync(1, null, "audit", "verify", "--data", folder.Path)).Error);
        Assert.Contains("--days", (await RunAsync(2, null, "audit", "verify", "--data", folder.Path, "--days", "3")).Error);
        Assert.Contains("pg_dump", (await RunAsync(1, null, "backup", "--data", folder.Path, "--database", "postgresql")).Error);
        Assert.Contains("127.0.0.1", (await RunAsync(1, null, "--demo", "--urls", "http://*:0")).Error);
        Assert.Contains("zh-Hans", (await RunAsync(2, null, "--demo", "--language", "tlh")).Error);
        Assert.Contains("--language", (await RunAsync(2, null, "--info", "--data", folder.Path, "--language", "en")).Error);
    }

    [Fact]
    public async Task Reset_verify_backup_and_restore()
    {
        await using var server = await VorratFixture.StartAsync();
        await server.CreateUserAsync("lena");
        var data = server.Options.DataFolder;

        // im laufenden Betrieb
        Assert.Contains("In Ordnung", (await RunAsync(0, null, "audit", "verify", "--data", data)).Output);
        var output = (await RunAsync(0, null, "admin", "reset-password", "--data", data, "--generate")).Output;
        var password = output.Split('\n').Single(l => l.StartsWith("Kennwort: ", StringComparison.Ordinal))[10..].Trim();
        await server.SignInAsync("admin", password);
        await RunAsync(0, "Von-Der-Konsole-7\n", "admin", "reset-password", "lena", "--data", data);
        await server.SignInAsync("lena", "Von-Der-Konsole-7");
        Assert.Contains("password", (await RunAsync(1, "kurz\n", "admin", "reset-password", "lena", "--data", data)).Error);
        Assert.Contains("admin", (await RunAsync(1, "Von-Der-Konsole-7\n", "admin", "reset-password", "niemand", "--data", data)).Error);
        var file = Path.Combine(data, "sicherung.zip");
        await RunAsync(0, null, "backup", "--output", file, "--data", data);
        Assert.Contains("läuft noch", (await RunAsync(1, null, "restore", file, "--data", data)).Error);
        await server.CreateUserAsync("spaeter");

        await server.StopAsync();
        Assert.Contains("Zurückgespielt", (await RunAsync(0, null, "restore", file, "--data", data)).Output);
        await server.RestartAsync();
        var names = (await server.Get<UserService>().ListAsync(server.System, new ListQuery())).Items.Select(u => u.UserName);
        Assert.Equal(["admin", "lena"], names.Order());
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'backup.restored'")));

        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE audit_log SET action = 'x' WHERE number = 2"));
        Assert.Contains("Eintrag 2", (await RunAsync(1, null, "audit", "verify", "--data", data)).Error);
    }

    [Fact]
    public async Task A_sync_is_done_by_the_running_server_and_reported_with_its_result()
    {
        await using var scene = await UpstreamServer.StartAsync();
        var data = scene.Server.Options.DataFolder;
        Assert.Contains("VOR-2503", (await RunAsync(1, null, "sync", "--data", data)).Error); // noch nichts ausgewählt
        Assert.Contains("Fertig: 0 neue Updates", (await RunAsync(0, null, "sync", "--categories", "--data", data)).Output);
        await scene.SelectAsync();
        Assert.Contains("Fertig: 2 neue Updates", (await RunAsync(0, null, "sync", "--data", data)).Output);
        scene.Upstream.Fail("GetRevisionIdList", FakeFault.Http(503), 20);
        Assert.Contains("VOR-2512", (await RunAsync(1, null, "sync", "--data", data)).Error);
        Assert.Contains("gescheitert", (await RunAsync(3, null, "status", "--data", data)).Output);
        await scene.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline });
        Assert.Contains("VOR-2502", (await RunAsync(1, null, "sync", "--data", data)).Error);
        await scene.Server.StopAsync();
        Assert.Contains("Der Server läuft nicht", (await RunAsync(1, null, "sync", "--data", data)).Error);
        var status = JsonNode.Parse((await RunAsync(4, null, "status", "--json", "--data", data)).Output)!;
        Assert.Equal(("critical", false, "offline"), ((string)status["state"]!, (bool)status["server"]!["running"]!, (string)status["sync"]!["mode"]!));
    }

    [Fact]
    public async Task Packages_travel_from_the_console_of_one_server_to_the_other()
    {
        await using var office = await TransferServer.StartAsync("Büro");
        await using var plant = await TransferServer.StartAsync("Werk");
        await office.AddAsync([.. FakeCatalog.Standard()]);
        await office.Server.Get<ApprovalService>().ApproveAsync(office.System, new ApprovalInput { UpdateIds = [FakeCatalog.BundleA, FakeCatalog.BundleB], GroupIds = [ComputerGroup.TestId] });
        var (from, to) = (office.Server.Options.DataFolder, plant.Server.Options.DataFolder);
        using var carrier = new TempFolder(); // steht in keiner Einstellung
        await RunAsync(2, null, "export", carrier.Path, "--missing", "--data", from);
        Assert.Contains("Werk", (await RunAsync(1, null, "export", carrier.Path, "--peer", "Werk", "--data", from)).Error);
        await office.Peers.AddAsync(office.System, (await plant.Server.Get<TransferIdentity>().CardAsync(plant.System)).Bytes);
        await RunAsync(0, null, "export", carrier.Path, "--peer", "werk", "--approvals", "--data", from); // der Server läuft nebenher
        var package = Assert.Single(Directory.GetDirectories(carrier.Path));

        await plant.Server.StopAsync(); // Einlesen geht auch ohne laufenden Server
        var refused = await RunAsync(1, null, "import", package, "--data", to);
        Assert.Contains("VOR-6002", refused.Error);
        Assert.Contains("nicht bestätigt", refused.Output);
        var fingerprint = (await office.Server.Get<TransferIdentity>().GetAsync(office.System)).Fingerprint;
        Assert.Contains("stimmt nicht", (await RunAsync(1, null, "import", package, "--trust", new string('1', 40), "--data", to)).Error);
        Assert.Contains("lässt sich einlesen", (await RunAsync(0, null, "import", package, "--check", "--trust", fingerprint, "--data", to)).Output);
        var imported = (await RunAsync(0, null, "import", package, "--data", to)).Output;
        Assert.Contains("Eingelesen: 2 neue Updates", imported);
        Assert.Contains("Freigaben", imported); // nur ein Vorschlag, solange es für diesen Absender niemand erlaubt hat
        Assert.Contains("VOR-6003", (await RunAsync(1, null, "import", package, "--data", to)).Error); // noch einmal dasselbe
        await plant.RestartAsync();
        Assert.Equal(2, (await plant.Server.Get<ICatalog>().GraphAsync()).Nodes.Count(n => n.IsDeployable));
        Assert.Equal(ContentState.Ready, (await plant.Server.Get<IContentFiles>().StatesAsync([FakeCatalog.BundleA]))[FakeCatalog.BundleA].State);
        Assert.Equal(0L, await plant.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM leases WHERE name = 'transfer.job' AND expires_at > 0")));
    }

    [Fact]
    public async Task A_certificate_is_created_once()
    {
        using var folder = new TempFolder();
        await RunAsync(0, null, "certificate", "create", "--data", folder.Path, "--name", "updates.example", "--name", "10.0.0.4", "--days", "10");
        Assert.True(File.Exists(folder.File(CertificateHolder.DefaultFile)));
        Assert.Contains("schon ein Zertifikat", (await RunAsync(1, null, "certificate", "create", "--data", folder.Path)).Error);
        Assert.Contains("weder Rechnername", (await RunAsync(1, null, "certificate", "create", "--data", folder.Path, "--name", "a b")).Error);
    }

    [Fact]
    public async Task The_certificate_for_windows_computers_opens_the_listener()
    {
        using var folder = new TempFolder();
        Assert.Contains("keiner", (await RunAsync(0, null, "--info", "--data", folder.Path)).Output);
        Assert.Contains("--name", (await RunAsync(2, null, "certificate", "client", "--data", folder.Path)).Error);
        Assert.Contains("ca.crt", (await RunAsync(0, null, "certificate", "client", "--data", folder.Path, "--name", "updates.example")).Output);
        Assert.Contains("https://*:8531", (await RunAsync(0, null, "--info", "--data", folder.Path)).Output);
        Assert.Contains("keiner", (await RunAsync(0, null, "--info", "--data", folder.Path, "--client-urls", "none")).Output);
    }

    [Fact]
    public async Task The_demo_starts_with_the_accounts_it_prints()
    {
        using var folder = new TempFolder();
        using var process = Start("--demo", "--language", "en", "--urls", "http://127.0.0.1:0", "--data", folder.Path);
        try
        {
            string? address = null;
            var text = new StringBuilder();
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                text.AppendLine(line);
                if (line.StartsWith("Demo: ", StringComparison.Ordinal)) address = line.Split(' ')[1];
                if (line.Contains(DemoAccounts.Viewer, StringComparison.Ordinal)) break;
            }
            Assert.NotNull(address);
            Assert.Contains("Password for all accounts: " + DemoAccounts.Password, text.ToString());
            using var client = new HttpClient { BaseAddress = new Uri(address!) };
            client.DefaultRequestHeaders.Add("X-Vorrat", "1");
            foreach (var name in new[] { DemoAccounts.Administrator, DemoAccounts.Approver, DemoAccounts.Caretaker, DemoAccounts.Viewer })
            {
                using var response = await client.PostAsJsonAsync("/api/v1/session", new { userName = name, password = DemoAccounts.Password }, limit.Token);
                response.EnsureSuccessStatusCode();
                Assert.NotEmpty((await response.Content.ReadFromJsonAsync<JsonObject>(limit.Token))!["permissions"]!.AsArray());
            }
            Assert.True((bool)(await client.GetFromJsonAsync<JsonObject>("/api/v1/info", limit.Token))!["demo"]!);

            Assert.Equal("Plant South", (string)(await client.GetFromJsonAsync<JsonObject>("/api/v1/info", limit.Token))!["instanceName"]!);

            // Das erfundene Werk: aktuelle und rückständige Rechner, eine angehaltene Verteilung mit Grund, drei Monate Verlauf, Abgleich und Paket.
            (await client.PostAsJsonAsync("/api/v1/session", new { userName = DemoAccounts.Administrator, password = DemoAccounts.Password }, limit.Token)).EnsureSuccessStatusCode();
            async Task<JsonNode> Get(string path) => (await client.GetFromJsonAsync<JsonNode>("/api/v1/" + path, limit.Token))!;
            var status = await Get("reports/status");
            Assert.Equal(120, (int)status["total"]!["computers"]!);
            Assert.All(new[] { "current", "behind", "failed", "silent" }, s => Assert.True((int)status["total"]![s]! > 0, s));
            Assert.InRange((int)status["total"]!["percent"]!, 60, 95);
            var stopped = Assert.Single((await Get("rollouts?filter.state=paused"))["items"]!.AsArray())!;
            Assert.Equal(("pilot", "tooManyFailed"), ((string)stopped["wave"]!, (string)stopped["pausedReason"]!));
            Assert.InRange((await Get("reports/trend"))["items"]!.AsArray().Count, 85, 90);
            Assert.InRange((int)(await Get("updates"))["total"]!, 50, 65);
            Assert.Equal(["export", "import"], (await Get("transfer/packages"))["items"]!.AsArray().Select(p => (string)p!["direction"]!).Order());
            Assert.True((bool)(await (await client.PostAsync("/api/v1/audit/verify", null, limit.Token)).Content.ReadFromJsonAsync<JsonNode>(limit.Token))!["ok"]!);

            // Nach außen geht nichts, auch nicht auf Verlangen.
            Assert.Contains("VOR-2502", await (await client.PostAsJsonAsync("/api/v1/sync/runs", new { scope = "full" }, limit.Token)).Content.ReadAsStringAsync(limit.Token));
            Assert.Throws<IOException>(() => new VorratOptions { Demo = true, DataFolder = folder.Path }.RequireReachable("mail.example.com"));
            new VorratOptions { Demo = true, DataFolder = folder.Path }.RequireReachable("127.0.0.1");
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [Fact]
    public void Generated_passwords_satisfy_every_rule()
    {
        var strict = new PasswordSettings { MinLength = 20, RequireDigit = true, RequireMixedCase = true, RequireSymbol = true };
        for (var i = 0; i < 50; i++)
        {
            var validation = new Validation();
            PasswordRules.Check(validation, "password", CommandLine.GeneratePassword(), "admin", strict);
            Assert.True(validation.Ok);
        }
    }

    [Fact]
    public void Service_definitions_quote_paths()
    {
        var create = CommandLine.Service.WindowsCommands(@"C:\Program Files\Vorrat\vorrat.exe", @"D:\Meine Daten")[0];
        Assert.Contains(@"""C:\Program Files\Vorrat\vorrat.exe"" --data ""D:\Meine Daten""", create);
        Assert.Contains(@"NT SERVICE\ictbaden-vorrat", create);
        var unit = CommandLine.Service.UnitText("/opt/vorrat/vorrat", "/srv/meine daten", "updates");
        Assert.Contains("ExecStart=/opt/vorrat/vorrat --data \"/srv/meine daten\"\n", unit);
        Assert.Contains("User=updates", unit);
        Assert.Contains("\nTimeoutStartSec=infinity\n", unit); // sonst bricht systemd eine lange Aktualisierung der Datenbank ab
        Assert.Throws<ConfigurationException>(() => CommandLine.Service.UnitText("/opt/vorrat/vorrat", "/srv/daten", null));
        Assert.Contains("DynamicUser=yes", CommandLine.Service.UnitText("/opt/vorrat/vorrat", DataFolder.DefaultPath(), null));
    }

    [Fact]
    public void The_packaged_unit_matches_the_one_of_the_command()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Vorrat.slnx"))) folder = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar))!;
        static string[] Lines(IEnumerable<string> unit) => [.. unit.Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("ExecStart=", StringComparison.Ordinal))];
        var packaged = File.ReadAllLines(Path.Combine(folder, "packaging", "ictbaden-vorrat.service"));
        Assert.Equal(Lines(CommandLine.Service.UnitText("/opt/ictbaden/vorrat/vorrat", DataFolder.DefaultPath(), null).Split('\n')), Lines(packaged));
        Assert.Contains("ExecStart=/opt/ictbaden/vorrat/vorrat --data /var/lib/ictbaden/vorrat", packaged);
    }

    private static async Task<(string Output, string Error)> RunAsync(int exitCode, string? input, params string[] arguments)
    {
        using var process = Start(arguments);
        if (input is not null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        var result = (await output, await error);
        Assert.True(process.ExitCode == exitCode, $"{string.Join(' ', arguments)}: Rückgabe {process.ExitCode} statt {exitCode}\n{result.Item1}\n{result.Item2}");
        return result;
    }

    private static Process Start(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), UseShellExecute = false };
        start.ArgumentList.Add(typeof(CommandLine).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in Configuration.EnvironmentNames) start.Environment.Remove(name);
        return Process.Start(start)!;
    }
}
