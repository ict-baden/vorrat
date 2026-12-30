// SPDX-License-Identifier: MIT
using System.Collections.Frozen;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Upstream.Metadata;

namespace Vorrat.Core.Sync;

/// <summary>Produkt oder Klassifikation zur Auswahl. Einträge mit <c>kind</c> = <c>category</c> (Hersteller, Produktfamilie) gliedern nur.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name in der Sprache des Lesers.</param>
/// <param name="Kind">Art.</param>
/// <param name="ParentId">Übergeordneter Eintrag.</param>
/// <param name="Updates">Verteilbare Updates im Katalog.</param>
/// <param name="Selected">Ausgewählt.</param>
/// <param name="Suggested">Für die erste Einrichtung empfohlen.</param>
/// <param name="Synced">Ausgewählt und schon einmal vollständig abgeglichen.</param>
public sealed record SyncCategory(Guid Id, string Name, UpdateKind Kind, Guid? ParentId, int Updates, bool Selected, bool Suggested, bool Synced);

/// <summary>Auswahl für den Abgleich. Leere Listen heißen: Die Kategorien sind noch nicht geladen (Lauf mit <see cref="SyncScope.Categories"/>).</summary>
/// <param name="Version">Fassung zum Ändern.</param>
/// <param name="Configured">Mindestens ein Produkt und eine Klassifikation sind ausgewählt.</param>
/// <param name="Products">Produkte und ihre Gliederung.</param>
/// <param name="Classifications">Klassifikationen, ohne Treiber: Die verteilt Vorrat nicht.</param>
public sealed record SyncSelection(int Version, bool Configured, IReadOnlyList<SyncCategory> Products, IReadOnlyList<SyncCategory> Classifications);

/// <summary>Neue Auswahl; sie ersetzt die bisherige.</summary>
public sealed record SyncSelectionInput
{
    /// <summary>Fassung (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Produkte.</summary>
    public IReadOnlyList<Guid>? Products { get; init; }

    /// <summary>Klassifikationen.</summary>
    public IReadOnlyList<Guid>? Classifications { get; init; }
}

/// <summary>Auswahl der Produkte und Klassifikationen.</summary>
internal sealed class SyncSelectionService(Db db, IStamps stamps, IAuditLog audit, IEventHub events, ICatalog catalog, Clock clock)
{
    private const string Product = "product", Classification = "classification";

    /// <summary>
    /// Vorschlag für die erste Einrichtung: die Windows-Fassungen, die noch Updates bekommen, und der mitgelieferte Virenschutz. Nach Kennung, denn unter
    /// ähnlichen Namen führt Microsoft Dutzende Einträge für Treiber, Sprachpakete und Setup.
    /// </summary>
    internal static readonly FrozenSet<Guid> Suggested = new Guid[]
    {
        new("72e7624a-5b00-45d2-b92f-e561c0a6a160"), // Windows 11
        new("a3c2375d-0c8a-42f9-bce0-28333e198407"), // Windows 10
        new("b3c75dc1-155f-4be4-b015-3f1a91758e52"), // Windows 10, version 1903 and later
        new("d2085b71-5f1f-43a9-880d-ed159016d5c6"), // Windows 10 LTSB
        new("569e8e8f-c6cd-42c8-92a3-efbb20a0f6f5"), // Windows Server 2016
        new("f702a48c-919b-45d6-9aef-ca4248d50397"), // Windows Server 2019
        new("71718f13-7324-4b0f-8f9e-2ca9dc978e53"), // Microsoft Server operating system-21H2 (Windows Server 2022)
        new("b256987d-4693-4c87-955d-dbb9341205eb"), // Microsoft Server Operating System-24H2 (Windows Server 2025)
        new("8c3fcc84-7410-4a95-8b89-a166a0190486"), // Microsoft Defender Antivirus
        KnownClassifications.SecurityUpdates, KnownClassifications.CriticalUpdates, KnownClassifications.DefinitionUpdates, KnownClassifications.UpdateRollups,
    }.ToFrozenSet();

    public async Task<SyncSelection> GetAsync(IAccess access, string? language, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        var categories = await catalog.CategoriesAsync(language ?? "", ct);
        var (version, rows) = await db.ReadAsync(async r => ((int)await stamps.GetAsync(r, SyncTopics.SelectionStamp), await LoadAsync(r)), ct);
        var selected = rows.ToDictionary(r => Guid.Parse(r.CategoryId));
        return new SyncSelection(version, rows.Select(r => r.Kind).Distinct().Count() == 2, [.. categories.Products.Select(Item)], [.. categories.Classifications.Where(c => c.Id != KnownClassifications.Drivers).Select(Item)]);

        SyncCategory Item(CatalogCategory c)
        {
            var row = selected.GetValueOrDefault(c.Id);
            return new SyncCategory(c.Id, c.Name, c.Kind, c.ParentId, c.Updates, row is not null, Suggested.Contains(c.Id), row?.SyncedAt is not null);
        }
    }

    public async Task SaveAsync(IAccess access, SyncSelectionInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.SyncManage);
        var validation = new Validation();
        if (input.Products is null) validation.Add("products", "common.required");
        if (input.Classifications is null) validation.Add("classifications", "common.required");
        validation.ThrowIfInvalid();
        var known = await catalog.CategoriesAsync("en", ct);
        await db.WriteAsync(async tx =>
        {
            if (await stamps.BumpAsync(tx, SyncTopics.SelectionStamp) is var next && next != version + 1L) throw CommonErrors.Changed.With(("version", next - 1));
            var unknown = new Validation();
            var before = (await LoadAsync(tx)).ToDictionary(r => Guid.Parse(r.CategoryId), r => r.Kind);
            var after = new Dictionary<Guid, string>();
            Choose("products", input.Products!, Product, known.Products.Where(p => p.Kind == UpdateKind.Product));
            Choose("classifications", input.Classifications!, Classification, known.Classifications.Where(c => c.Id != KnownClassifications.Drivers));
            unknown.ThrowIfInvalid();

            var names = known.Products.Concat(known.Classifications).ToDictionary(c => c.Id, c => c.Name);
            var changes = new AuditChanges().Add("products", Names(before, Product), Names(after, Product)).Add("classifications", Names(before, Classification), Names(after, Classification));
            if (!changes.Any) return;
            // Was bleibt, behält „synced_at“; Neues und Wiedergekehrtes verlangt der nächste Lauf vollständig.
            await tx.ExecuteAsync("DELETE FROM sync_selection WHERE category_id {IN ids}", new { ids = UpdateIds.List(before.Keys.Except(after.Keys)) });
            await tx.ExecuteAsync("INSERT INTO sync_selection (category_id, kind, added_at, added_by) VALUES (@id, @kind, @now, @by)",
                after.Where(a => !before.ContainsKey(a.Key)).Select(a => new { id = UpdateIds.Text(a.Key), kind = a.Value, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() }));
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("sync", "sync.selectionUpdated") { Changes = changes.Items });
            events.PublishAfter(tx, SyncTopics.Sync, new { selection = next });

            void Choose(string field, IReadOnlyList<Guid> ids, string kind, IEnumerable<CatalogCategory> allowed)
            {
                var choice = allowed.Select(c => c.Id).Concat(before.Where(b => b.Value == kind).Select(b => b.Key)).ToHashSet(); // Ausgewähltes darf bleiben, auch wenn Microsoft es nicht mehr führt
                foreach (var id in ids.Distinct())
                {
                    if (choice.Contains(id)) after[id] = kind;
                    else unknown.Add(field, "sync.unknownCategory", ("id", id));
                }
            }

            IReadOnlyList<string> Names(Dictionary<Guid, string> chosen, string kind) => [.. chosen.Where(c => c.Value == kind).Select(c => names.GetValueOrDefault(c.Key, UpdateIds.Text(c.Key))).Order(StringComparer.Ordinal)];
        }, ct);
    }

    private static Task<IReadOnlyList<Row>> LoadAsync(DbSession session) => session.QueryAsync<Row>("SELECT category_id, kind, synced_at FROM sync_selection");

    /// <summary>Auswahl für einen Lauf: Produkte, Klassifikationen und was davon neu ist.</summary>
    internal static async Task<Upstream.UpstreamFilter> FilterAsync(DbSession session)
    {
        var rows = await LoadAsync(session);
        return new Upstream.UpstreamFilter(Of(r => r.Kind == Product), Of(r => r.Kind == Classification)) { AddedSinceAnchor = Of(r => r.SyncedAt is null) };

        IReadOnlyList<Guid> Of(Func<Row, bool> which) => [.. rows.Where(which).Select(r => Guid.Parse(r.CategoryId))];
    }

    private sealed class Row
    {
        public string CategoryId { get; set; } = "";
        public string Kind { get; set; } = "";
        public DateTimeOffset? SyncedAt { get; set; }
    }
}
