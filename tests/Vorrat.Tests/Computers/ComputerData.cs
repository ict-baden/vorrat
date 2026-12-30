// SPDX-License-Identifier: MIT
using Vorrat.Core.Computers;
using Vorrat.Core.Data;
using Vorrat.Protocol;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Tests.Computers;

/// <summary>Meldet erfundene Rechner und ihre Zustände über den echten Weg, so wie es der Windows-Zugang täte.</summary>
internal static class ComputerData
{
    /// <summary>Kennung eines erfundenen Updates.</summary>
    public static Guid Update(int number) => new($"b3000000-0000-4000-8000-{number:d12}");

    /// <summary>Erfundene, eigenständig verteilbare Updates, bei Bedarf eines als Nachfolger.</summary>
    public static IReadOnlyList<FakeUpdate> Updates(int from, int count, IReadOnlyList<Guid>? supersedes = null, string severity = "Critical", Guid? product = null, Guid? classification = null)
    {
        var part = FakeUpdate.Software(FakeCatalog.ChildA, "Child A", [new FakeFile("windows-kb9000001-x64.cab", FakeCatalog.Content(2000, 1))], prerequisites: [FakeCatalog.X64]);
        return
        [
            .. FakeCatalog.Standard().Where(u => u.IsCategory), part,
            .. Enumerable.Range(from, count).Select(n => FakeUpdate.Bundle(Update(n), $"Update {n}", $"{9100000 + n}", product ?? FakeCatalog.ProductA, classification ?? FakeCatalog.Security, [part], supersedes: supersedes, severity: severity)),
        ];
    }

    /// <summary>Meldet einen Rechner an und liefert seine Kennung.</summary>
    public static async Task<string> AddComputerAsync(this VorratFixture server, string name, string? groupId = null, string? clientId = null)
    {
        var id = (await server.Get<IComputers>().IdentifyAsync(new ComputerHello(clientId ?? Guid.NewGuid().ToString(), name, null, "192.0.2.10")))!.Id;
        await server.Get<IComputers>().RegisterAsync(id, new ComputerInfo { DnsName = name, ClientVersion = new Version(1512, 2611, 3032, 0) });
        if (groupId is not null) await server.Get<ComputerService>().AssignAsync(server.System, [id], groupId);
        return id;
    }

    /// <summary>Vollständige Zustandsmeldung: Was nicht genannt ist, aber angeboten war, passt nicht.</summary>
    public static Task ReportAsync(this VorratFixture server, string computerId, IReadOnlyCollection<Guid> offered, Guid[]? needed = null, Guid[]? installed = null, Guid[]? pending = null, Guid[]? failed = null, Guid[]? downloaded = null)
    {
        static string List(string tag, Guid[]? ids) => $"{tag}={string.Join(';', ids ?? [])}";
        var now = server.Time.GetUtcNow();
        return server.Get<IComputers>().ReportAsync(computerId, now, [Event(156, now, null, 0, List("U", needed), List("V", installed), List("W", pending), List("g", failed), List("h", downloaded), "G=1512.2611.3032.0")], offered);
    }

    /// <summary>Ein Ereignis zu einem Update.</summary>
    public static ReportingEvent Event(int id, DateTimeOffset time, Guid? update = null, int hresult = 0, params string[] misc) => new()
    {
        InstanceId = Guid.NewGuid(), NamespaceId = 1, EventId = id, Time = time, HResult = hresult, MiscData = misc, Update = update is { } u ? new UpdateIdentity(u, 200) : null,
    };

    /// <summary>Zustand eines Updates auf einem Rechner; <c>null</c>, wenn nichts bekannt ist.</summary>
    public static async Task<ComputerUpdateState?> StateAsync(this VorratFixture server, string computerId, Guid update) => await server.Db.ReadAsync(async r =>
    {
        await foreach (var state in server.Get<IComputers>().StatesAsync(r, [update]))
        {
            if (state.ComputerId == computerId) return state;
        }
        return null;
    });
}
