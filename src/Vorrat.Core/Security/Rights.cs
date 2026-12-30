// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Vorrat.Core.Data;

namespace Vorrat.Core.Security;

/// <summary>Eine wirksame Rolle.</summary>
internal sealed record RoleRights(string Id, string Name, bool IsAdministrator, IReadOnlySet<string> Permissions);

/// <summary>Wirksame Rechte eines Kontos: Vereinigung über seine Rollen. Unveränderlich, gilt für einen Stand der Datenbank.</summary>
internal sealed class EffectiveRights(IReadOnlyList<RoleRights> roles, IReadOnlyList<string> groupIds)
{
    private readonly HashSet<string> _permissions = [.. roles.SelectMany(r => r.Permissions)];

    public static readonly EffectiveRights None = new([], []);

    public IReadOnlyList<RoleRights> Roles => roles;

    public IReadOnlyList<string> GroupIds => groupIds;

    public bool IsAdministrator { get; } = roles.Any(r => r.IsAdministrator);

    public bool Has(string permission) => IsAdministrator || _permissions.Contains(permission);

    public IReadOnlyList<string> PermissionList() => [.. Permissions.All.Select(p => p.Key).Where(Has)];

    /// <summary>Was diesen Rechten zu den anderen fehlt (leer = umfasst alles).</summary>
    public IReadOnlyList<string> Missing(EffectiveRights other)
    {
        if (IsAdministrator) return [];
        return other.IsAdministrator ? ["administrator"] : [.. other._permissions.Where(p => !Has(p)).Order(StringComparer.Ordinal)];
    }
}

/// <summary>Rechte eines Handelnden, siehe <see cref="IAccess"/>.</summary>
internal sealed class Access(Actor actor, EffectiveRights rights, bool system = false) : IAccess
{
    public Actor Actor => actor;

    public EffectiveRights Rights => rights;

    public bool IsAdministrator => system || rights.IsAdministrator;

    public IReadOnlyList<string> RoleIds { get; } = [.. rights.Roles.Select(r => r.Id)];

    public IReadOnlyList<string> GroupIds => rights.GroupIds;

    public bool Has(string permission) => system || rights.Has(permission);

    public void Require(string permission)
    {
        if (Has(permission)) return;
        if (actor.Kind == ActorKind.Anonymous) throw SecurityErrors.SignInRequired.Error();
        throw CommonErrors.Forbidden.With(("permission", permission));
    }
}

/// <summary>
/// Lädt wirksame Rechte und hält sie je Konto, solange sich Konten und Rollen nicht geändert haben. Der Stand kommt bei jeder Anfrage aus
/// der Datenbank; eine Änderung wirkt deshalb sofort und auf allen Knoten.
/// </summary>
internal sealed class RightsLoader
{
    /// <summary>Stand aller Tabellen, aus denen Rechte folgen.</summary>
    public const string Stamp = "security.rights";

    private const int MaxEntries = 5000;
    private readonly ConcurrentDictionary<string, (long Version, EffectiveRights Rights)> _rights = new(StringComparer.Ordinal);

    /// <summary>Spalte für Abfragen, die den Stand gleich mitlesen.</summary>
    public const string VersionColumn = $"(SELECT value FROM stamps WHERE name = '{Stamp}') AS rights_stamp";

    public static async Task<long> VersionAsync(DbSession session) => await session.ScalarAsync<long?>("SELECT value FROM stamps WHERE name = @Stamp", new { Stamp }) ?? 0;

    public async Task<EffectiveRights> LoadAsync(DbSession session, PrincipalKind kind, string id, long version)
    {
        var key = $"{kind}:{id}";
        if (_rights.TryGetValue(key, out var cached) && cached.Version == version) return cached.Rights;
        var rights = await LoadFreshAsync(session, kind, id);
        if (_rights.Count >= MaxEntries) _rights.Clear();
        _rights[key] = (version, rights);
        return rights;
    }

    /// <summary>Rechte aus dem Stand der laufenden Sitzung, ohne Zwischenspeicher (innerhalb von Transaktionen).</summary>
    public static async Task<EffectiveRights> LoadFreshAsync(DbSession session, PrincipalKind kind, string id)
    {
        var groupIds = kind == PrincipalKind.User
            ? await session.QueryAsync<string>(
                "SELECT m.group_id FROM security_group_members m JOIN security_groups g ON g.id = m.group_id WHERE m.user_id = @id AND g.status = 'active' ORDER BY m.group_id", new { id })
            : [];
        var roleIds = await session.QueryAsync<string>(
            """
            SELECT DISTINCT m.role_id FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
            WHERE r.status = 'active' AND ((m.member_kind = @kind AND m.member_id = @id) OR (m.member_kind = 'group' AND m.member_id {IN groups}))
            """,
            new { kind = EnumText.Of(kind), id, groups = JsonList.Of(groupIds) });
        return new EffectiveRights(await RolesAsync(session, roleIds), groupIds);
    }

    /// <summary>Rechte, die eine Menge von Rollen zusammen gibt.</summary>
    public static async Task<EffectiveRights> OfRolesAsync(DbSession session, IReadOnlyCollection<string> roleIds) => new(await RolesAsync(session, roleIds), []);

    private static async Task<IReadOnlyList<RoleRights>> RolesAsync(DbSession session, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return [];
        var args = new { ids = JsonList.Of(ids) };
        var roles = await session.QueryAsync<RoleRow>("SELECT id, name, built_in FROM security_roles WHERE id {IN ids} ORDER BY id", args);
        var permissions = (await session.QueryAsync<PermissionRow>("SELECT role_id, permission FROM security_role_permissions WHERE role_id {IN ids}", args)).ToLookup(p => p.RoleId, p => p.Permission);
        return [.. roles.Select(r => new RoleRights(r.Id, r.Name, r.BuiltIn == BuiltInRoles.Administrator, permissions[r.Id].ToHashSet(StringComparer.Ordinal)))];
    }

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? BuiltIn { get; set; }
    }

    private sealed class PermissionRow
    {
        public string RoleId { get; set; } = "";
        public string Permission { get; set; } = "";
    }
}

/// <summary>Arten von Konten in den Rollenmitgliedern.</summary>
public enum PrincipalKind
{
    /// <summary>Benutzer.</summary>
    User,

    /// <summary>Gruppe.</summary>
    Group,

    /// <summary>API-Zugang.</summary>
    ApiClient,
}

/// <summary>Kennzeichen der mitgelieferten Rollen.</summary>
public static class BuiltInRoles
{
    /// <summary>Alle Rechte, unveränderlich.</summary>
    public const string Administrator = "administrator";

    /// <summary>Gibt Updates frei oder lehnt sie ab.</summary>
    public const string Approver = "approver";

    /// <summary>Betreut Rechner und Gruppen.</summary>
    public const string Caretaker = "caretaker";

    /// <summary>Sieht zu.</summary>
    public const string Viewer = "viewer";

    /// <summary>Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<string> All { get; } = [Administrator, Approver, Caretaker, Viewer];
}
