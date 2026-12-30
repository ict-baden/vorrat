// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Data;
using Vorrat.Core.Demo;
using Vorrat.Core.Reports;

namespace Vorrat.Tests.Demo;

/// <summary>Die Beispieldaten hängen am Datum: Sie müssen an jedem Tag dieselbe Geschichte ergeben.</summary>
public sealed class DemoTests
{
    public static TheoryData<string, string> Days()
    {
        string[] days =
        [
            "2026-12-30T15:00:00Z",
            "2027-01-01T00:05:00Z",
            "2027-01-24T23:30:00Z", // zwölf Tage nach dem zweiten Dienstag
            "2027-01-25T02:10:00Z",
            "2027-02-20T09:00:00Z",
            "2027-03-28T01:30:00Z", // Nacht der Zeitumstellung
            "2027-07-11T12:00:00Z",
            "2027-10-31T00:40:00Z",
            "2028-02-29T21:00:00Z",
        ];
        var data = new TheoryData<string, string>();
        foreach (var day in days) foreach (var language in new[] { "de", "en" }) data.Add(day, language);
        return data;
    }

    [Theory]
    [MemberData(nameof(Days))]
    public async Task The_story_is_the_same_on_every_day(string today, string language)
    {
        var time = new ShiftedTime(DateTimeOffset.Parse(today, System.Globalization.CultureInfo.InvariantCulture));
        await using var server = await StartAsync(language, time);
        var status = await server.Get<ReportService>().StatusAsync(server.System);
        Assert.Equal((120, 2), (status.Total.Computers, status.Attention.ComputersUnassigned));
        Assert.InRange(status.Total.Percent!.Value, 60, 95);
        Assert.InRange(status.Total.Failed, 4, 6);
        Assert.InRange(status.Total.Silent, 3, 5);
        Assert.InRange(status.Attention.UpdatesToDecide, 2, 8);
        var rollouts = (await server.Get<RolloutService>().ListAsync(server.System, new ListQuery())).Items;
        Assert.InRange(rollouts.Count, 2, 4);
        Assert.Equal((RolloutState.Paused, RolloutPause.TooManyFailed, Core.Computers.Wave.Pilot), (rollouts[0].State, rollouts[0].PausedReason, rollouts[0].Wave));
        Assert.All(rollouts.Skip(1), r => Assert.Equal(RolloutState.Finished, r.State));
        var days = await server.Get<ReportService>().TrendAsync(server.System, 90);
        Assert.InRange(days.Count, 88, 90);
        Assert.InRange(days.Average(d => d.Total.Percent!.Value), 70, 97);
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE at > @now", new { now = time.GetUtcNow() })));
        // Bleibt so, auch wenn die Aufgaben des Servers laufen.
        await server.RunAsync("approvals.advance");
        await server.RunAsync("reports.standings");
        Assert.Equal(status.Total, (await server.Get<ReportService>().StatusAsync(server.System)).Total);
    }

    /// <summary>Namen, Bemerkungen und Titel kommen aus der Sprachdatei: Kein Wort einer anderen Sprache steht in der Datenbank, und die Geschichte bleibt dieselbe.</summary>
    [Theory]
    [InlineData("en", "Filling line 1", "FILL1-HMI03", "Monthly updates December 2026", "2026-12 Cumulative Update for Windows 11")]
    [InlineData("de", "Abfüllung 1", "ABF1-HMI03", "Monatsupdates Dezember 2026", "2026-12 Kumulatives Update für Windows 11")]
    [InlineData("es", "Envasado 1", "ENV1-HMI03", "Actualizaciones mensuales, diciembre de 2026", "2026-12 Actualización acumulativa para Windows 11")]
    [InlineData("fr", "Remplissage 1", "REMP1-HMI03", "Mises à jour mensuelles, décembre 2026", "2026-12 Mise à jour cumulative pour Windows 11")]
    [InlineData("zh-Hans", "灌装线 1", "FILL1-HMI03", "2026年12月月度更新", "2026-12 适用于 Windows 11")]
    public async Task The_demo_speaks_its_language(string language, string group, string computer, string rollout, string update)
    {
        await using var server = await StartAsync(language, new ShiftedTime(DateTimeOffset.Parse("2026-12-30T15:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computers c JOIN computer_groups g ON g.id = c.group_id WHERE c.name = @computer AND g.name = @group", new { computer, group })));
        Assert.Equal(rollout, (await server.Get<RolloutService>().ListAsync(server.System, new ListQuery())).Items[0].Name);
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(DISTINCT u.update_id) FROM catalog_texts t JOIN catalog_updates u ON u.revision_id = t.revision_id WHERE u.kb = '5990200' AND u.is_deployable = 1 AND t.language = @language AND t.title LIKE @title", new { language, title = update + "%" })));
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computers WHERE LENGTH(name) > 15"))); // mehr erlaubt Windows nicht

        var texts = server.Get<ITexts>();
        var spoken = await SpokenAsync(server);
        foreach (var other in ProductInfo.Languages.Where(l => l != language))
        {
            foreach (var key in new[] { "plant", "sister", "headOffice.comment", "group.test", "group.line1", "group.office.description", "team.maintenance", "client.description", "rule.definitions", "rule.edge", "comment.urgent", "comment.preview", "blackout.stocktaking", "blackout.order", "reason.space", "reason.spare", "note.server", "alert", "alert.space", "model.panel" })
            {
                var (own, foreign) = (texts.Get(language, "demo." + key), texts.Get(other, "demo." + key));
                Assert.Contains(own, spoken);
                if (!own.Contains(foreign, StringComparison.Ordinal)) Assert.DoesNotContain(foreign, spoken);
            }
        }
        if (language == "en") Assert.DoesNotMatch("[äöüßÄÖÜ]", spoken);
    }

    private static Task<VorratFixture> StartAsync(string language, TimeProvider time) =>
        VorratFixture.StartEmptyAsync(configure: o => o with { Demo = true, DemoLanguage = language }, services: s => s.AddSingleton<TimeProvider>(new DemoTime(time)));

    /// <summary>Alles, was in Spalten mit Text steht, außer dem Katalog, der seine Titel in jeder Sprache hat.</summary>
    private static Task<string> SpokenAsync(VorratFixture server) => server.Db.ReadAsync(async r =>
    {
        var all = new System.Text.StringBuilder();
        foreach (var table in await r.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'catalog_%'"))
        {
            foreach (var column in await r.QueryAsync<string>("SELECT name FROM pragma_table_info(@table) WHERE type = 'TEXT'", new { table }))
            {
                foreach (var text in await r.QueryAsync<string>($"SELECT DISTINCT \"{column}\" FROM \"{table}\" WHERE \"{column}\" IS NOT NULL")) all.AppendLine(text);
            }
        }
        return all.ToString();
    });
}
