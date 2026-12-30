// SPDX-License-Identifier: MIT
using System.Text;
using Vorrat.Api;
using Vorrat.Core;
using Vorrat.Core.Computers;
using Vorrat.Core.Security;

namespace Vorrat.Tests.Computers;

/// <summary>Assistent „Rechner anbinden“: Adressen, Skripte, Rechte.</summary>
public sealed class ConnectApiTests
{
    [Fact]
    public async Task The_scripts_carry_address_group_schedule_and_authority()
    {
        await using var server = await VorratFixture.StartAsync(configure: o => o with { ClientUrls = ["https://*:8531"], ClientHttps = new ClientHttpsOptions { Names = ["updates.example"] } });
        var manager = await server.SignInWithAsync(Permissions.ComputersManage);
        var info = (await manager.GetAsync("/connect").Ok()).Json;
        Assert.Equal(("https://updates.example:8531", true, false), ((string)info["addresses"]![0]!["url"]!, (bool)info["addresses"]![0]!["encrypted"]!, (bool)info["addresses"]![0]!["local"]!));
        Assert.Equal(("server", "updates.example"), ((string)info["assignment"]!, (string)info["certificate"]!["names"]![0]!));

        var files = (await manager.PostAsync("/connect/files", new { server = "https://updates.example:8531/", groupId = ComputerGroup.TestId, mode = "automatic", day = "sunday", hour = 4 }).Ok()).Json;
        var script = (string)files["script"]!["text"]!;
        Assert.Contains("'WUServer' -PropertyType String -Value 'https://updates.example:8531'", script);
        Assert.Contains("'TargetGroup' -PropertyType String -Value 'Test'", script);
        Assert.Contains("'ScheduledInstallDay' -PropertyType DWord -Value 1", script);
        Assert.Contains("X509Certificate2", script);
        Assert.Contains("FindByThumbprint", (string)files["undoScript"]!["text"]!);
        // die Datei hat die Kodierung, die Windows erwartet
        Assert.Equal([0xFF, 0xFE], Convert.FromBase64String((string)files["registry"]!["content"]!)[..2]);
        Assert.Equal(script, Encoding.UTF8.GetString(Convert.FromBase64String((string)files["script"]!["content"]!)[3..]));
        Assert.NotEmpty(Convert.FromBase64String((string)files["authority"]!["content"]!));
        Assert.Equal(6, files["policies"]!.AsArray().Count);

        // ohne Verschlüsselung keine Zertifizierungsstelle, ohne Gruppe keine Richtlinie dafür
        var plain = (await manager.PostAsync("/connect/files", new { server = "http://updates.example:8530", mode = "notify" }).Ok()).Json;
        Assert.Null(plain["authority"]);
        Assert.DoesNotContain("X509Certificate2", (string)plain["script"]!["text"]!);
        Assert.DoesNotContain(plain["policies"]!.AsArray(), p => (string)p!["id"]! == "targetGroup");
    }

    /// <summary>Ohne eigene Uhrzeit passt der Zeitplan zu den Wartungsfenstern der Gruppe; mit eigener sagt der Server, was daran nicht passt.</summary>
    [Fact]
    public async Task The_schedule_follows_the_maintenance_window_of_the_group()
    {
        await using var server = await VorratFixture.StartAsync();
        var manager = await server.SignInWithAsync(Permissions.ComputersManage, Permissions.ComputersView);
        await manager.PostAsync("/maintenance/windows", new { groupId = ComputerGroup.ProductionId, days = new[] { "saturday" }, start = "22:00", durationMinutes = 480 }).Ok(System.Net.HttpStatusCode.Created);
        var files = await FilesAsync(new { server = "http://updates.example:8530", groupId = ComputerGroup.ProductionId });
        var script = (string)files["script"]!["text"]!;
        Assert.Equal(("automatic", "sunday", 1, 2, true), Schedule(files)); // Samstag 22 Uhr, zwei Stunden suchen, eine laden
        foreach (var line in new[] { "'ScheduledInstallDay' -PropertyType DWord -Value 1 ", "'ScheduledInstallTime' -PropertyType DWord -Value 1 ", "'DetectionFrequency' -PropertyType DWord -Value 2 ", "'AlwaysAutoRebootAtScheduledTime' -PropertyType DWord -Value 1 " }) Assert.Contains(line, script);
        Assert.Empty(files["warnings"]!.AsArray());
        Assert.Equal(["intranetServer", "noInternetLocations", "updateSource", "targetGroup", "detectionFrequency", "automaticUpdates", "restartAtOnce", "restartDespiteUsers", "missedInstallation"], files["policies"]!.AsArray().Select(p => (string)p!["id"]!));
        var install = (await manager.GetAsync("/maintenance").Ok()).Json["groups"]!.AsArray().Single(g => (string)g!["group"]!["id"]! == ComputerGroup.ProductionId)!["install"]!;
        Assert.Equal(("sunday", 1, 2), ((string)install["day"]!, (int)install["hour"]!, (int)install["searchHours"]!));

        // Drei Uhr nachmittags: Es wird, wie verlangt, aber mit Warnung und ohne erzwungenen Neustart.
        files = await FilesAsync(new { server = "http://updates.example:8530", groupId = ComputerGroup.ProductionId, day = (string?)null, hour = 15 });
        Assert.Equal(("automatic", null, 15, 2, false), Schedule(files));
        Assert.Equal(["approvals.schedule.outside"], files["warnings"]!.AsArray().Select(w => (string)w!["key"]!));
        Assert.DoesNotContain("'AlwaysAutoRebootAtScheduledTime' -PropertyType", (string)files["script"]!["text"]!);

        files = await FilesAsync(new { server = "http://updates.example:8530", groupId = ComputerGroup.TestId }); // ohne Fenster
        Assert.Equal(("automatic", null, 3, 4, false), Schedule(files));
        files = await FilesAsync(new { server = "http://updates.example:8530", groupId = ComputerGroup.ProductionId, mode = "notify" });
        Assert.Equal(("notify", null, null, 2, false), Schedule(files));

        async Task<System.Text.Json.Nodes.JsonNode> FilesAsync(object input) => (await manager.PostAsync("/connect/files", input).Ok()).Json;
        static (string?, string?, int?, int, bool) Schedule(System.Text.Json.Nodes.JsonNode files) =>
            files["schedule"] is var s ? ((string?)s!["mode"], (string?)s["day"], (int?)s["hour"], (int)s["searchHours"]!, (bool)s["withinWindow"]!) : default;
    }

    [Fact]
    public async Task Bad_input_is_named_and_viewers_get_nothing()
    {
        await using var server = await VorratFixture.StartAsync();
        var manager = await server.SignInWithAsync(Permissions.ComputersManage);
        foreach (var address in new[] { "ftp://updates.example", "https://updates.example/pfad", "https://a:b@updates.example", "updates" })
        {
            Assert.Contains("common.urlInvalid", (await manager.PostAsync("/connect/files", new { server = address })).FieldErrors("server"));
        }
        Assert.Contains("common.required", (await manager.PostAsync("/connect/files", new { server = " " })).FieldErrors("server"));
        Assert.Contains("common.outOfRange", (await manager.PostAsync("/connect/files", new { server = "http://a.example:8530", hour = 24 })).FieldErrors("hour"));
        Assert.Contains("common.unknownReference", (await manager.PostAsync("/connect/files", new { server = "http://a.example:8530", groupId = Ids.New() })).FieldErrors("groupId"));
        var viewer = await server.SignInWithAsync(Permissions.ComputersView);
        await viewer.GetAsync("/connect").Fails(CommonErrors.Forbidden);
        await viewer.PostAsync("/connect/files", new { server = "http://a.example:8530" }).Fails(CommonErrors.Forbidden);
    }

    [Fact]
    public void Suggested_addresses_prefer_names_the_certificate_knows()
    {
        Assert.Equal(["https://updates.example:8531", "https://192.0.2.5:8531"], ConnectApi.Addresses(["https://*:8531"], ["updates.example", "192.0.2.5", "*.example"], "verwaltung.example").Select(a => a.Url));
        Assert.Equal(["https://updates.example:8531", "http://verwaltung.example:8530"], ConnectApi.Addresses(["http://*:8530", "https://*:8531"], ["updates.example"], "verwaltung.example").Select(a => a.Url));
        Assert.Equal([("http://192.0.2.7:8530", false), ("http://127.0.0.1:8530", true)], ConnectApi.Addresses(["http://127.0.0.1:8530", "http://192.0.2.7:8530"], [], null).Select(a => (a.Url, a.Local)));
        Assert.Empty(ConnectApi.Addresses([], ["updates.example"], null));
    }
}
