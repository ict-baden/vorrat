// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Tests.Computers;

namespace Vorrat.Tests.Approvals;

/// <summary>Ein Server mit echtem Katalog, echten Rechnern und Freigaben; nur das Laden der Dateien steuert der Test.</summary>
internal sealed class ApprovalScene : IAsyncDisposable
{
    private ApprovalScene(VorratFixture server, FakeContentFiles files) => (Server, Files) = (server, files);

    public VorratFixture Server { get; }

    public FakeContentFiles Files { get; }

    public ApprovalService Approvals => Server.Get<ApprovalService>();

    public RolloutService Rollouts => Server.Get<RolloutService>();

    public DateTimeOffset Now => Server.Time.GetUtcNow();

    /// <summary>Startet mit so vielen Updates. Ohne Angabe ist es Mittwoch, der 13. Mai 2026, 12 Uhr UTC.</summary>
    public static async Task<ApprovalScene> StartAsync(DatabaseKind kind, int updates = 3, DateTimeOffset? now = null)
    {
        VorratFixture? server = null;
        var files = new FakeContentFiles(() => server!.Get<ICatalog>());
        server = await VorratFixture.StartAsync(kind, services: s => s.AddSingleton<IContentFiles>(files), time: new ShiftedTime(now ?? new DateTimeOffset(2026, 5, 13, 12, 0, 0, TimeSpan.Zero)));
        if (updates > 0) await server.AddUpdatesAsync(ComputerData.Updates(1, updates));
        return new ApprovalScene(server, files);
    }

    /// <summary>Gibt Updates für Gruppen frei; ohne Gruppen für alle.</summary>
    public Task<ApprovalResult> ApproveAsync(int[] updates, params string[] groups) =>
        Approvals.ApproveAsync(Server.System, new ApprovalInput { UpdateIds = [.. updates.Select(ComputerData.Update)], GroupIds = groups.Length == 0 ? null : groups, AllGroups = groups.Length == 0 });

    /// <summary>Entscheidung zu einem Update; <c>null</c>, wenn die Gruppe nichts davon erfährt.</summary>
    public async Task<UpdateDecision?> DecisionAsync(int update, string groupId) => (await Server.Get<IApprovals>().DecideAsync(groupId)).Updates.GetValueOrDefault(ComputerData.Update(update));

    /// <summary>Begründung zu einem Update.</summary>
    public async Task<DecisionReason?> ReasonAsync(int update, string groupId) => (await DecisionAsync(update, groupId))?.Reason;

    /// <summary>Lässt Zeit vergehen und führt danach die Aufgabe aus, die sonst jede Minute läuft.</summary>
    public Task AdvanceAsync(double hours = 0)
    {
        Server.Time.Advance(TimeSpan.FromHours(hours));
        return Server.RunAsync("approvals.advance");
    }

    /// <summary>Beginnt eine Verteilung.</summary>
    public async Task<string> StartRolloutAsync(int[] updates, int percent = 80, int maxFailed = 0, params RolloutWavePlan[] waves) => await Rollouts.StartAsync(Server.System, new RolloutInput
    {
        Name = "Mai", UpdateIds = [.. updates.Select(ComputerData.Update)], Plan = new RolloutPlan { MinInstalledPercent = percent, MaxFailed = maxFailed, Waves = waves.Length == 0 ? RolloutPlan.DefaultWaves : waves },
    });

    public Task<RolloutDetail> RolloutAsync(string id) => Rollouts.GetAsync(Server.System, id, "de");

    /// <summary>Zahl der Betriebsereignisse einer Art.</summary>
    public async Task<long> EventsAsync(string type) => await Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM operational_events WHERE type = @type", new { type }));

    /// <summary>Legt Rechner in einer Gruppe an.</summary>
    public async Task<string[]> AddComputersAsync(string groupId, int count)
    {
        var ids = new string[count];
        for (var n = 0; n < count; n++) ids[n] = await Server.AddComputerAsync($"PC-{groupId[^1]}-{n}", groupId);
        return ids;
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}
