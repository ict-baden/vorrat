// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Data;
using Vorrat.Core.Security;

namespace Vorrat.Core.Computers;

/// <summary>Gruppe von Rechnern in der API.</summary>
public sealed record ComputerGroupItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel statt des Namens, solange niemand eine mitgelieferte Gruppe umbenannt hat.</summary>
    public string? NameKey { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Welle; <c>null</c>: nimmt nicht an Verteilungen teil.</summary>
    public Wave? Wave { get; init; }

    /// <summary>Reihenfolge in Listen.</summary>
    public required int Position { get; init; }

    /// <summary>Die Gruppe für neue Rechner; nicht löschbar.</summary>
    public required bool BuiltIn { get; init; }

    /// <summary>Zahl der Rechner.</summary>
    public required int Computers { get; init; }

    /// <summary>Angelegt; <c>null</c> bei mitgelieferten.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Geändert; <c>null</c>, wenn noch nie.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Gruppe; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record ComputerGroupInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Welle.</summary>
    public Optional<Wave?> Wave { get; init; }

    /// <summary>Reihenfolge in Listen; ohne Angabe ans Ende.</summary>
    public Optional<int> Position { get; init; }
}

/// <summary>Gruppen von Rechnern verwalten.</summary>
internal sealed class ComputerGroupService(Db db, IStamps stamps, IAuditLog audit, IEnumerable<IComputerGroupUsage> usages, ComputerNotifier notifier, Clock clock)
{
    private const string Select = "SELECT g.*, (SELECT COUNT(*) FROM computers c WHERE c.group_id = g.id) AS computers FROM computer_groups g";

    public async Task<IReadOnlyList<ComputerGroupItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        return [.. (await db.ReadAsync(r => r.QueryAsync<GroupRow>($"{Select} ORDER BY g.position, g.name_key, g.id"), ct)).Select(Item)];
    }

    public async Task<ComputerGroupItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersView);
        return Item(await db.ReadAsync(r => LoadAsync(r, id, null), ct));
    }

    public async Task<ComputerGroupItem> CreateAsync(IAccess access, ComputerGroupInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        var group = Apply(new GroupRow { Id = Ids.New() }, input);
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, ComputerTopics.GroupStamp);
            await RequireFreeNameAsync(tx, group);
            if (!input.Position.HasValue) group.Position = await tx.ScalarAsync<int>("SELECT COALESCE(MAX(position), 0) + 1 FROM computer_groups WHERE built_in = 0");
            await tx.ExecuteAsync(
                """
                INSERT INTO computer_groups (id, name, name_key, description, wave, position, built_in, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Wave, @Position, 0, @now, @by, @now, @by, 1)
                """, new { group.Id, group.Name, nameKey = NameKey.Of(group.Name), group.Description, group.Wave, group.Position, now = clock.Now, by = access.Actor.ToRef().ToColumn() });
            var changes = new AuditChanges().Add("name", null, group.Name).Add("description", null, group.Description).Add("wave", null, group.Wave);
            await RecordAsync(tx, access, "computerGroup.created", group, changes);
            return Item(await LoadAsync(tx, group.Id, null));
        }, ct);
    }

    public async Task<ComputerGroupItem> UpdateAsync(IAccess access, string id, ComputerGroupInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, ComputerTopics.GroupStamp);
            var old = await LoadAsync(tx, id, version);
            var group = Apply(await LoadAsync(tx, id, version), input);
            if (group.BuiltIn && group.Wave is not null) throw ComputerErrors.GroupFixed.Error();
            if (group.Name != old.Name)
            {
                await RequireFreeNameAsync(tx, group);
                group.TextKey = null;
            }
            var changes = new AuditChanges().Add("name", old.Name, group.Name).Add("description", old.Description, group.Description).Add("wave", old.Wave, group.Wave).Add("position", old.Position, group.Position);
            if (!changes.Any) return Item(old);
            await tx.ExecuteOneAsync(
                """
                UPDATE computer_groups SET name = @Name, name_key = @nameKey, text_key = @TextKey, description = @Description, wave = @Wave, position = @Position, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """, new { group.Id, group.Name, nameKey = NameKey.Of(group.Name), group.TextKey, group.Description, group.Wave, group.Position, now = clock.Now, by = access.Actor.ToRef().ToColumn(), old.Version });
            await RecordAsync(tx, access, "computerGroup.updated", group, changes);
            return Item(await LoadAsync(tx, id, null));
        }, ct);
    }

    /// <summary>Löscht eine Gruppe samt ihren Freigaben und Wartungsfenstern; ihre Rechner kommen nach <paramref name="moveTo"/>, ohne Angabe zu „Nicht zugeordnet“.</summary>
    public async Task DeleteAsync(IAccess access, string id, string? moveTo, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ComputersManage);
        await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, ComputerTopics.GroupStamp);
            var group = await LoadAsync(tx, id, version);
            if (group.BuiltIn) throw ComputerErrors.GroupFixed.Error();
            var target = await RequireAsync(tx, moveTo ?? ComputerGroup.UnassignedId, "moveTo", not: id);
            foreach (var usage in usages)
            {
                if (await usage.InRolloutAsync(tx, group.ToGroup())) throw ComputerErrors.GroupInRollout.Error();
            }
            await tx.ExecuteAsync("UPDATE computers SET group_id = @target, grouped_at = @now, updated_at = @now, version = version + 1 WHERE group_id = @id", new { target = target.Id, id, now = clock.Now });
            await tx.ExecuteOneAsync("DELETE FROM computer_groups WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("computers", "computerGroup.deleted") { Target = new AuditTarget("computerGroup", id, group.Name), Details = new { count = group.Computers, movedTo = target.Name } });
            notifier.GroupAfter(tx, id);
        }, ct);
    }

    /// <summary>Gruppe, die es geben muss; sonst ein Fehler am Feld. Sie bleibt bis zum Ende der Transaktion bestehen.</summary>
    internal static async Task<GroupRow> RequireAsync(DbTx tx, string? id, string field, string? not = null) =>
        (id is null || id == not ? null : await tx.FirstAsync<GroupRow>("SELECT * FROM computer_groups WHERE id = @id {SHARE}", new { id })) ?? throw new Validation().Add(field, id is null ? "common.required" : "common.unknownValue").ToException();

    private static async Task<GroupRow> LoadAsync(DbSession session, string id, int? version)
    {
        var group = await session.FirstAsync<GroupRow>($"{Select} WHERE g.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || group.Version == version ? group : throw CommonErrors.Changed.With(("version", group.Version));
    }

    private static async Task RequireFreeNameAsync(DbTx tx, GroupRow group)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM computer_groups WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(group.Name), group.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private static GroupRow Apply(GroupRow group, ComputerGroupInput input)
    {
        var validation = new Validation();
        if (input.Name.HasValue || group.Name.Length == 0) group.Name = validation.Required("name", input.Name.Value, 100);
        if (group.Name.Contains(';')) validation.Add("name", "computers.groupNameSemicolon"); // trennt in der Richtlinie von Windows mehrere Gruppen
        if (input.Description.HasValue) group.Description = validation.Text("description", input.Description.Value, 1000, multiline: true);
        if (input.Wave.HasValue) group.Wave = input.Wave.Value is { } wave ? EnumText.Of(wave) : null;
        if (input.Position.HasValue && !group.BuiltIn) group.Position = (int)validation.Range("position", input.Position.Value, 0, 999_999); // „Nicht zugeordnet“ bleibt zuletzt
        validation.ThrowIfInvalid();
        return group;
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, GroupRow group, AuditChanges changes)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("computers", action) { Target = new AuditTarget("computerGroup", group.Id, group.Name), Changes = changes.Items });
        notifier.GroupAfter(tx, group.Id);
    }

    private static ComputerGroupItem Item(GroupRow g) => new()
    {
        Id = g.Id, Name = g.Name, NameKey = g.TextKey, Description = g.Description, Wave = g.WaveValue, Position = g.Position, BuiltIn = g.BuiltIn, Computers = g.Computers,
        CreatedAt = g.CreatedAt == DateTimeOffset.UnixEpoch ? null : g.CreatedAt, UpdatedAt = g.UpdatedAt == DateTimeOffset.UnixEpoch ? null : g.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(g.UpdatedBy), Version = g.Version,
    };
}
