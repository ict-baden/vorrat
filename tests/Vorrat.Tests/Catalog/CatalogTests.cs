// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Tests.Catalog;

/// <summary>Aufnahme in den Katalog: Nummern, Revisionen, Veröffentlichung, Aufräumen.</summary>
public sealed class CatalogTests
{
    private static readonly Actor Someone = Actor.System("Test");

    [DbTheory]
    public async Task Numbers_survive_removal_and_are_never_given_to_another_update(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Standard()]);
        var before = await NumbersAsync(server);

        var gone = await server.Db.WriteAsync(tx => server.Get<ICatalogWriter>().RemoveAsync(tx, Someone, [BundleA, ChildA, BundleB]));
        Assert.Equal(3, gone);
        Assert.Null((await server.Get<ICatalog>().GraphAsync()).Find(BundleA));

        var stranger = Software(7);
        await server.AddUpdatesAsync(stranger);
        await server.RestartAsync();
        await server.AddUpdatesAsync([.. Standard()]); // Neuabgleich ohne Anker
        var after = await NumbersAsync(server);

        Assert.All(before, b => Assert.Equal(b.Value, after[b.Key]));
        Assert.True(after[stranger.Identity] > before.Values.Max());
        Assert.Equal(after.Count, after.Values.Distinct().Count());
    }

    [DbTheory]
    public async Task Numbers_issued_after_a_backup_are_not_given_out_again_when_it_is_restored(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync(Software(1));
        await server.Db.WriteAsync(async tx =>
        {
            foreach (var cleanup in server.Get<IEnumerable<IRestoreCleanup>>()) await cleanup.RunAsync(tx, default);
        });
        await server.AddUpdatesAsync(Software(2));
        var numbers = await NumbersAsync(server);
        Assert.True(numbers[Software(2).Identity] - numbers[Software(1).Identity] > 100_000);
    }

    [DbTheory]
    public async Task Simultaneous_imports_give_every_revision_exactly_one_number(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var updates = Enumerable.Range(0, 60).Select(Software).ToList();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => server.Get<ICatalogWriter>().ImportAsync(Someone, updates.Skip(i * 10).Take(30).AsSources()))));
        Assert.Equal(60, results.Sum(r => r.Added));
        Assert.Equal(60, results.Sum(r => r.Known));
        await server.Get<ICatalogWriter>().PublishAsync(Someone);
        var numbers = await NumbersAsync(server);
        Assert.Equal(60, numbers.Values.Distinct().Count());
        Assert.Equal(60L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM catalog_revisions")));
    }

    [DbTheory]
    public async Task The_highest_revision_counts_whatever_the_order_and_bundles_keep_the_one_they_name(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var child = Software(1);
        var bundle = FakeUpdate.Bundle(BundleA, "Bundle", "9000001", ProductA, FakeCatalog.Security, [child]);
        await server.AddUpdatesAsync([.. Categories(), child.Revised(202), bundle, child, child.Revised(201)]);

        var graph = await server.Get<ICatalog>().GraphAsync();
        Assert.Equal(202, graph.Find(child.Identity.UpdateId)!.Identity.Revision);
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM catalog_updates WHERE is_latest = 1 AND update_id = @id", new { id = UpdateIds.Text(child.Identity.UpdateId) })));
        Assert.Equal(200, Assert.Single(Assert.Single(graph.Find(BundleA)!.Bundles).AnyOf).Identity.Revision);
        Assert.True(graph.Find(BundleA)!.IsOfferable);
    }

    [DbTheory]
    public async Task Importing_again_changes_nothing_but_the_addresses(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Standard()]);
        var graph = await server.Get<ICatalog>().GraphAsync();
        var source = Standard().Single(u => u.Identity.UpdateId == ChildA).AsSource();
        var moved = source with { Urls = [source.Urls[0] with { Url = new Uri("http://download.windowsupdate.com/moved/file.cab") }] };

        var result = await server.Get<ICatalogWriter>().ImportAsync(Someone, Sources(moved, moved));
        Assert.Equal((0, 2), (result.Added, result.Known));
        Assert.Same(graph, await server.Get<ICatalog>().GraphAsync());
        var file = Assert.Single(await server.Get<ICatalog>().FilesAsync([graph.Find(ChildA)!.RevisionId]));
        Assert.Equal("http://download.windowsupdate.com/moved/file.cab", file.Url);
        Assert.Empty(await server.Get<ICatalog>().MissingAsync([source.Identity]));
        Assert.Single(await server.Get<ICatalog>().MissingAsync([source.Identity, source.Identity with { Revision = 999 }]));
    }

    [DbTheory]
    public async Task An_interrupted_import_leaves_the_published_state_and_can_be_repeated(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Standard()]);
        var newer = Standard().Single(u => u.Identity.UpdateId == BundleA).Revised(201).Expired();
        var writer = server.Get<ICatalogWriter>();

        // Die Transaktion der Portion scheitert, zum Beispiel weil das Alleinrecht verloren ging.
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.ImportAsync(Someone, Sources(newer.AsSource()), (_, _) => throw new InvalidOperationException()));
        Assert.Single(await server.Get<ICatalog>().MissingAsync([newer.Identity]));

        // Aufgenommen, aber nicht veröffentlicht: Rechner und Freigaben sehen weiter die alte Revision.
        await writer.ImportAsync(Someone, Sources(newer.AsSource()));
        Assert.Equal(200, (await server.Get<ICatalog>().GraphAsync()).Find(BundleA)!.Identity.Revision);

        await writer.PublishAsync(Someone);
        var node = (await server.Get<ICatalog>().GraphAsync()).Find(BundleA)!;
        Assert.Equal((201, true, false), (node.Identity.Revision, node.IsExpired, node.IsOfferable));
    }

    [Fact]
    public async Task Unreadable_or_mislabelled_updates_do_not_stop_the_others()
    {
        await using var server = await VorratFixture.StartAsync();
        var good = Software(1).AsSource();
        var broken = Software(2).AsSource() with { Xml = Encoding.Unicode.GetBytes("<Update") };
        var swapped = Software(3).AsSource() with { Identity = Software(4).Identity };
        var result = await server.Get<ICatalogWriter>().ImportAsync(Someone, Sources(broken, good, swapped));
        Assert.Equal(1, result.Added);
        Assert.Equal([broken.Identity, swapped.Identity], result.Rejected.Select(r => r.Identity).OrderBy(i => i.UpdateId));
        Assert.Equal(2, (await server.Get<ICatalog>().MissingAsync([broken.Identity, good.Identity, swapped.Identity])).Count);
    }

    [DbTheory]
    public async Task Parts_for_computers_match_the_original_also_for_withdrawn_members(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        var child = Software(1).Expired();
        await server.AddUpdatesAsync([.. Categories(), child, FakeUpdate.Bundle(BundleA, "Bundle", "9000001", ProductA, FakeCatalog.Security, [child])]);
        var catalog = server.Get<ICatalog>();
        var graph = await catalog.GraphAsync();
        Assert.True(graph.Find(BundleA)!.IsOfferable); // Zurückgezogenes bleibt als Teil gültig
        var number = graph.Find(child.Identity)!.RevisionId;

        var expected = UpdateFragments.Create(child.Xml);
        for (var i = 0; i < 2; i++) // erst berechnet, dann aus dem Speicher
        {
            Assert.Equal(expected.Core, (await catalog.CoreAsync([number, 4711]))[number]);
            var extended = (await catalog.ExtendedAsync([number, 4711]))[number];
            Assert.Equal((expected.Extended, expected.Identity), (extended.Extended, extended.Identity));
            Assert.Equal(expected.BestLocalized(["de-DE"]), extended.BestLocalized(["de-DE"]));
        }
        Assert.Equal(child.XmlBytes, await catalog.MetadataAsync(number));
        Assert.Null(await catalog.MetadataAsync(4711));
    }

    [DbTheory]
    public async Task Cleanup_removes_only_withdrawn_updates_nobody_needs(DatabaseKind kind)
    {
        var used = Software(3).Expired();
        await using var server = await VorratFixture.StartAsync(kind, services: s => s.AddSingleton<ICatalogUsage>(new Usage(used.Identity.UpdateId)));
        FakeUpdate kept = Software(1).Expired(), dropped = Software(2).Expired(), current = Software(4);
        var bundle = FakeUpdate.Bundle(BundleA, "Bundle", "9000001", ProductA, FakeCatalog.Security, [kept]);
        var oldBundle = FakeUpdate.Bundle(BundleB, "Old bundle", "9000002", ProductA, FakeCatalog.Security, [kept, dropped]).Expired();
        await server.AddUpdatesAsync([.. Categories(), kept, dropped, used, current, bundle, oldBundle]);

        await server.RunAsync("catalog.cleanup");
        Assert.NotNull((await server.Get<ICatalog>().GraphAsync()).Find(BundleB)); // Schonfrist

        server.Time.Advance(CatalogCleanupTask.Grace + TimeSpan.FromHours(1));
        await server.RunAsync("catalog.cleanup");
        var graph = await server.Get<ICatalog>().GraphAsync();
        Assert.Null(graph.Find(BundleB));
        Assert.Null(graph.Find(dropped.Identity));
        Assert.All(new[] { kept, used, current, bundle }, u => Assert.NotNull(graph.Find(u.Identity)));
        // Microsoft nennt Bekanntes immer wieder; Entferntes soll dann nicht zurückkommen.
        Assert.Empty(await server.Get<ICatalog>().MissingAsync([dropped.Identity]));
        Assert.Equal(2, await server.Get<IContentStore>().CleanupAsync(TimeSpan.Zero));
    }

    [DbTheory]
    public async Task Import_and_publishing_are_in_the_audit_log(DatabaseKind kind)
    {
        await using var server = await VorratFixture.StartAsync(kind);
        await server.AddUpdatesAsync([.. Standard()]);
        await server.Get<ICatalogWriter>().ImportAsync(Someone, Standard().AsSources()); // nichts Neues: kein Eintrag
        var actions = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log WHERE area = 'catalog' ORDER BY number"));
        Assert.Equal(["updates.imported", "catalog.published"], actions);
    }

    internal static FakeUpdate Software(int number) => FakeUpdate.Software(new Guid($"c1000000-0000-4000-8000-{number:d12}"), $"Part {number}", [new FakeFile($"part-{number}.cab", Content(1000 + number, number))]);

    internal static IEnumerable<FakeUpdate> Categories() => Standard().Where(u => u.IsCategory);

    internal static async IAsyncEnumerable<CatalogSource> Sources(params CatalogSource[] sources)
    {
        foreach (var source in sources) yield return source;
        await Task.CompletedTask;
    }

    private static async Task<Dictionary<UpdateIdentity, int>> NumbersAsync(VorratFixture server) =>
        (await server.Get<ICatalog>().GraphAsync()).Nodes.ToDictionary(n => n.Identity, n => n.RevisionId);

    private sealed class Usage(Guid used) : ICatalogUsage
    {
        public Task<IReadOnlyCollection<Guid>> InUseAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds) => Task.FromResult<IReadOnlyCollection<Guid>>([.. updateIds.Where(id => id == used)]);
    }
}
