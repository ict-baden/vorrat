// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Catalog;

/// <summary>Suche, Filter, Einzelansicht und Kategorien über die API.</summary>
public sealed class UpdateApiTests
{
    [DbTheory]
    public async Task Updates_are_found_by_text_article_product_severity_and_date(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Standard(), FakeUpdate.Bundle(new Guid("b0000000-0000-4000-8000-000000000003"), "2026-02 Cumulative Update for Example OS 1 (KB9000003)", "9000003", ProductA, FakeCatalog.Security, [Standard().Single(u => u.Identity.UpdateId == ChildA)], supersedes: [BundleA])]);
        var client = await server.SignInWithAsync(Permissions.UpdatesView);

        async Task<string[]> Find(string query) => [.. (await client.GetAsync("/updates?sort=kb&" + query).Ok())["items"]!.AsArray().Select(i => (string)i!["kb"]!)];
        Assert.Equal(["9000001", "9000002", "9000003"], await Find("")); // Teile und Kategorien stehen nicht in der Liste
        Assert.Equal(["9000001", "9000003"], await Find("q=cumulative"));
        Assert.Equal(["9000002"], await Find("q=kb9000002"));
        Assert.Equal(["9000002"], await Find($"filter.product={ProductB}"));
        Assert.Equal(["9000001", "9000003"], await Find($"filter.classification={FakeCatalog.Security}"));
        Assert.Equal(["9000002"], await Find("filter.severity=low"));
        Assert.Equal(["9000001"], await Find("filter.superseded=true"));
        Assert.Empty(await Find("filter.expired=true"));
        Assert.Empty(await Find("filter.createdAt=>=2026-02-01"));
        await client.GetAsync("/updates?filter.unknown=1").Fails(CommonErrors.BadRequest);

        var first = (await client.GetAsync("/updates?sort=-urgency&limit=1&language=de").Ok()).Json;
        Assert.Equal(3, (int)first["total"]!);
        var item = first["items"]![0]!;
        Assert.EndsWith("(deutsch)", (string)item["title"]!);
        Assert.Equal(("critical", "canRequestReboot", 200_000L, true), ((string)item["severity"]!, (string)item["reboot"]!, (long)item["size"]!, (bool)item["deployable"]!)); // Größe und Neustart kommen aus den Teilen
        Assert.Equal("Example OS 1 DE", (string)item["products"]![0]!["name"]!);
        Assert.Equal(("undecided", null), ((string)item["approvals"]!["summary"]!, item["computers"])); // Rechner nur mit eigenem Recht
    }

    [DbTheory]
    public async Task The_detail_view_shows_text_files_relations_and_older_revisions(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var next = new Guid("b0000000-0000-4000-8000-000000000003");
        var child = Standard().Single(u => u.Identity.UpdateId == ChildA);
        var bundle = Standard().Single(u => u.Identity.UpdateId == BundleA);
        bundle = bundle with { Xml = bundle.Xml.Replace("<upd:Description>Install this update.</upd:Description>", "<upd:Description>Install this update.</upd:Description><upd:MoreInfoUrl>javascript:alert(1)</upd:MoreInfoUrl><upd:SupportUrl>https://support.example/kb</upd:SupportUrl>", StringComparison.Ordinal) };
        await server.AddUpdatesAsync([.. Standard().Where(u => u.Identity.UpdateId != BundleA), bundle, bundle.Revised(201), FakeUpdate.Bundle(next, "Next", "9000003", ProductA, FakeCatalog.Security, [child], supersedes: [BundleA])]);
        var client = await server.SignInWithAsync(Permissions.UpdatesView);

        var detail = (await client.GetAsync($"/updates/{BundleA}?language=en").Ok()).Json;
        Assert.Equal((201, "Install this update.", true), ((int)detail["revision"]!, (string)detail["description"]!, (bool)detail["superseded"]!));
        Assert.Null(detail["moreInfoUrl"]); // fremder Text: nur http und https werden zu Verweisen
        Assert.Equal("https://support.example/kb", (string)detail["supportUrl"]!);
        var file = Assert.Single(detail["files"]!.AsArray())!;
        Assert.Equal((child.Files[0].Sha256, "payload"), ((string)file["sha256"]!, (string)file["kind"]!));
        Assert.Equal(next.ToString(), (string)Assert.Single(detail["supersededBy"]!.AsArray())!["id"]!);
        Assert.Equal([201, 200], detail["revisions"]!.AsArray().Select(r => (int)r!["revision"]!));
        Assert.Equal(BundleA.ToString(), (string)Assert.Single((await client.GetAsync($"/updates/{next}").Ok())["supersedes"]!.AsArray())!["id"]!);

        Assert.Equal(200, (int)(await client.GetAsync($"/updates/{BundleA}?revision=200").Ok())["revision"]!);
        Assert.Equal("Installieren Sie dieses Update.", (string)(await client.GetAsync($"/updates/{BundleA}?language=de-AT").Ok())["description"]!);
        await client.GetAsync($"/updates/{BundleA}?revision=7").Fails(CommonErrors.NotFound);
        await client.GetAsync("/updates/x").Fails(CommonErrors.NotFound);
        await client.GetAsync($"/updates/{BundleA}?language=xx").Fails(CommonErrors.BadRequest);
    }

    [Fact]
    public async Task Categories_are_a_tree_with_the_number_of_updates()
    {
        await using var server = await VorratFixture.StartAsync();
        var client = await server.SignInWithAsync(Permissions.SyncManage); // wer auswählt, muss keine Updates sehen dürfen
        Assert.Equal(0, (int)(await client.GetAsync("/catalog").Ok())["updates"]!);
        await server.AddUpdatesAsync([.. Standard()]);

        var categories = (await client.GetAsync("/catalog/categories?language=de").Ok()).Json;
        JsonNode Product(Guid id) => categories["products"]!.AsArray().Single(p => (string)p!["id"]! == id.ToString())!;
        Assert.Equal((Company.ToString(), "Example OS 1 DE", 1, "product"), ((string)Product(ProductA)["parentId"]!, (string)Product(ProductA)["name"]!, (int)Product(ProductA)["updates"]!, (string)Product(ProductA)["kind"]!));
        Assert.Null(Product(Company)["parentId"]);
        Assert.Equal(2, categories["classifications"]!.AsArray().Count);
        Assert.Equal((2, 2), ((int)(await client.GetAsync("/catalog").Ok())["updates"]!, (int)(await client.GetAsync("/catalog").Ok())["products"]!));
        await client.GetAsync("/updates").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Other_modules_add_filters_and_fields(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind, services: s => s.AddSingleton<IUpdateExtension, Extension>());
        await server.AddUpdatesAsync([.. Standard()]);
        var client = await server.SignInWithAsync(Permissions.UpdatesView);
        var item = Assert.Single((await client.GetAsync("/updates?filter.member=" + ChildB).Ok())["items"]!.AsArray())!;
        Assert.Equal((BundleB.ToString(), 3), ((string)item["id"]!, (int)item["computers"]!["counts"]!["needed"]!));
        Assert.Equal("approved", (string)(await client.GetAsync($"/updates/{BundleB}").Ok())["approvals"]!["summary"]!);
    }

    private sealed class Extension : IUpdateExtension
    {
        public IReadOnlyList<UpdateFilter> Filters => [new("member", "EXISTS (SELECT 1 FROM catalog_bundles b WHERE b.revision_id = u.revision_id AND b.update_id {0})")];

        public Task AddAsync(IAccess access, IReadOnlyList<UpdateListItem> items, CancellationToken ct)
        {
            foreach (var item in items) item.Computers = new UpdateComputers(new UpdateStateCounts(3, 0, 0, 0, 0, 0, 0));
            return Task.CompletedTask;
        }

        public Task AddAsync(IAccess access, UpdateDetail update, CancellationToken ct)
        {
            update.Approvals = new UpdateApprovals(ApprovalSummary.Approved, 1);
            return Task.CompletedTask;
        }
    }
}
