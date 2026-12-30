// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Demo;

/// <summary>Beispielkonten je mitgelieferter Rolle, zwei Gruppen und ein API-Zugang.</summary>
public sealed class SecurityDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 0;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var (db, texts) = (context.Get<Db>(), context.Texts);
        var roles = (await db.ReadAsync(r => r.QueryAsync<Row>("SELECT id, built_in AS name FROM security_roles WHERE built_in IS NOT NULL"), ct)).ToDictionary(r => r.Name, r => r.Id);
        var users = context.Get<UserService>();
        foreach (var (name, displayName, role, description) in new[]
        {
            (DemoAccounts.Administrator, "Anna Berger", BuiltInRoles.Administrator, texts["user.it"]),
            (DemoAccounts.Approver, "Frank Seidel", BuiltInRoles.Approver, texts["team.it"]),
            (DemoAccounts.Caretaker, "Lena Hoffmann", BuiltInRoles.Caretaker, texts["team.maintenance"]),
            (DemoAccounts.Viewer, "Viktor Kaiser", BuiltInRoles.Viewer, texts["user.management"]),
        })
        {
            var user = await users.CreateAsync(context.System, new UserCreate
            {
                UserName = name, DisplayName = displayName, Description = description, Email = $"{name}@example.com", Password = DemoAccounts.Password, PasswordChangeRequired = false, RoleIds = [roles[role]],
            }, ct);
            context.UserIds[name] = user.Id;
        }
        var groups = context.Get<GroupService>();
        foreach (var (key, members) in new[]
        {
            ("maintenance", new[] { DemoAccounts.Caretaker, DemoAccounts.Viewer }),
            ("it", [DemoAccounts.Administrator, DemoAccounts.Approver]),
        })
        {
            var group = await groups.CreateAsync(context.System, new GroupInput { Name = texts["team." + key], Email = texts[$"team.{key}.mail"], MemberIds = new Optional<IReadOnlyList<string>>([.. members.Select(m => context.UserIds[m])], true) }, ct);
            context.GroupIds[key] = group.Id;
        }
        await context.Get<ApiClientService>().CreateAsync(context.System, new ApiClientInput
        {
            Name = texts["client"], Description = texts["client.description"], Contact = texts["team.it.mail"],
            AllowedNetworks = new Optional<IReadOnlyList<string>>(["127.0.0.1"], true), RoleIds = new Optional<IReadOnlyList<string>>([roles[BuiltInRoles.Viewer]], true),
        }, ct);
        await db.WriteAsync(tx => context.Get<ISettings>().UpdateAsync<GeneralSettings>(tx, context.System.Actor, s => s with
        {
            InstanceName = texts["plant"], DefaultLanguage = texts.Language, TimeZone = "Europe/Berlin", EnvironmentKind = EnvironmentKind.Test, EnvironmentName = "Demo", EnvironmentColor = "#c77700",
        }), ct);
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
