// SPDX-License-Identifier: MIT
using Vorrat.Core.Catalog;
using Vorrat.Upstream.Tests.Fakes;
using static Vorrat.Upstream.Tests.Fakes.FakeCatalog;

namespace Vorrat.Tests.Catalog;

/// <summary>Was sich aus Voraussetzungen, Bündeln und Ersetzungen ergibt.</summary>
public sealed class GraphTests
{
    [Fact]
    public async Task A_selection_brings_members_and_prerequisites_first()
    {
        await using var server = await VorratFixture.StartAsync();
        await server.AddUpdatesAsync([.. Standard().Reverse()]); // Bündel vor ihren Teilen
        var graph = await server.Get<ICatalog>().GraphAsync();
        var bundle = graph.Find(BundleA)!;
        var closure = graph.Close([bundle]);

        Assert.Equal(new[] { BundleA, ChildA, X64, ProductA, Company, FakeCatalog.Security }.Order(), closure.Nodes.Select(n => n.UpdateId).Order());
        var order = closure.Nodes.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        Assert.All(closure.Nodes, n => Assert.All(n.Prerequisites.Concat(n.Bundles).SelectMany(g => g.AnyOf), needed => Assert.True(order[needed] < order[n], $"{needed} vor {n}")));
        Assert.Equal([ChildA], closure.Nodes.Where(closure.IsBundleMember).Select(n => n.UpdateId));
        Assert.False(closure.Contains(graph.Find(ChildB)!));

        Assert.True(bundle.IsLeaf);
        Assert.False(graph.Find(X64)!.IsLeaf);
        Assert.False(graph.Find(Company)!.IsLeaf);
        Assert.Equal([BundleA, BundleB], graph.Offerable.Select(n => n.UpdateId).Order()); // Teile und Kategorien nie
    }

    [Fact]
    public async Task An_update_with_something_missing_or_encrypted_is_not_offered()
    {
        await using var server = await VorratFixture.StartAsync();
        var part = CatalogTests.Software(1);
        var locked = CatalogTests.Software(2);
        locked = locked with { Xml = locked.Xml.Replace("PatchingType=\"SelfContained\"", "PatchingType=\"SelfContained\" IsEncrypted=\"true\"", StringComparison.Ordinal) };
        var unknownProduct = new Guid("a0000000-0000-4000-8000-000000000099");
        FakeUpdate Bundle(int number, Guid product, FakeUpdate child) => FakeUpdate.Bundle(new Guid($"b1000000-0000-4000-8000-{number:d12}"), $"Bundle {number}", "1", product, FakeCatalog.Security, [child]);
        FakeUpdate missingPart = Bundle(1, ProductA, part), missingProduct = Bundle(2, unknownProduct, locked), encrypted = Bundle(3, ProductA, locked);
        await server.AddUpdatesAsync([.. CatalogTests.Categories(), missingPart, missingProduct, locked, encrypted]);

        var graph = await server.Get<ICatalog>().GraphAsync();
        Assert.Empty(graph.Offerable);
        Assert.Equal([part.Identity], graph.MissingMembers);
        Assert.Equal((false, false, true), (graph.Find(missingPart.Identity)!.IsComplete, graph.Find(missingProduct.Identity)!.IsComplete, graph.Find(encrypted.Identity)!.IsComplete));

        await server.AddUpdatesAsync(part); // nachgeholt
        graph = await server.Get<ICatalog>().GraphAsync();
        Assert.Empty(graph.MissingMembers);
        Assert.Equal([missingPart.Identity], graph.Offerable.Select(n => n.Identity));
    }

    [Fact]
    public async Task Superseding_reaches_across_withdrawn_updates_but_not_from_them()
    {
        await using var server = await VorratFixture.StartAsync();
        var part = CatalogTests.Software(1);
        Guid Id(int number) => new($"b2000000-0000-4000-8000-{number:d12}");
        FakeUpdate Bundle(int number, params Guid[] supersedes) => FakeUpdate.Bundle(Id(number), $"Bundle {number}", "1", ProductA, FakeCatalog.Security, [part], supersedes: supersedes);
        await server.AddUpdatesAsync([.. CatalogTests.Categories(), part, Bundle(1), Bundle(2, Id(1)).Expired()]);
        Assert.False((await server.Get<ICatalog>().GraphAsync()).Find(Id(1))!.IsSuperseded); // der Ersatz ist zurückgezogen

        await server.AddUpdatesAsync(Bundle(3, Id(2)));
        var graph = await server.Get<ICatalog>().GraphAsync();
        Assert.True(graph.Find(Id(1))!.IsSuperseded);
        Assert.False(graph.Find(Id(3))!.IsSuperseded);
        Assert.Equal([Id(2)], graph.Find(Id(1))!.SupersededBy.Select(n => n.UpdateId));
    }
}
