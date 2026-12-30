// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Vorrat.Core;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Protocol;

namespace Vorrat.Tests;

// Nachbauten der Module im Speicher, damit jedes für sich geprüft werden kann. Einsetzen mit
// VorratFixture.StartAsync(kind, services: s => s.AddSingleton<IContentFiles>(files)); der zuletzt angemeldete Dienst gilt.

/// <summary>Update-Dateien ohne Laden: Angefordertes ist <c>queued</c>, bis der Test <see cref="Finish"/> aufruft.</summary>
public sealed class FakeContentFiles(Func<ICatalog> catalog) : IContentFiles
{
    private readonly ConcurrentDictionary<string, (ContentDescription File, ContentState State, DateTimeOffset? At, string? Path)> _files = new(StringComparer.Ordinal);

    /// <summary>Angeforderte Updates in der Reihenfolge der Aufrufe.</summary>
    public ConcurrentQueue<Guid> Requested { get; } = new();

    /// <summary>Alle angeforderten Dateien sind da.</summary>
    public void Finish(DateTimeOffset at)
    {
        foreach (var (key, file) in _files) _files[key] = file with { State = ContentState.Ready, At = file.At ?? at };
    }

    /// <summary>Setzt den Zustand einer angeforderten Datei.</summary>
    public void Set(string sha256, ContentState state, DateTimeOffset? at = null) => _files[sha256] = _files[sha256] with { State = state, At = at };

    public async Task<ContentRequestResult> RequestAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds)
    {
        var graph = await catalog().GraphAsync(tx);
        var files = await FilesAsync(updateIds.Select(graph.Find).OfType<CatalogNode>(), graph, ids => catalog().FilesAsync(tx, ids));
        foreach (var id in updateIds) Requested.Enqueue(id);
        foreach (var file in files) _files.TryAdd(file.Sha256, (file, ContentState.Queued, null, null));
        return new ContentRequestResult(files.Count, files.Sum(f => f.Size), files.Where(f => _files[f.Sha256].State != ContentState.Ready).Sum(f => f.Size));
    }

    public async Task<IReadOnlyDictionary<Guid, UpdateContentState>> StatesAsync(IReadOnlyCollection<Guid> updateIds, CancellationToken ct = default)
    {
        var graph = await catalog().GraphAsync(ct);
        var result = new Dictionary<Guid, UpdateContentState>();
        foreach (var node in updateIds.Distinct().Select(graph.Find).OfType<CatalogNode>())
        {
            var files = (await FilesAsync([node], graph, ids => catalog().FilesAsync(ids, ct))).Select(f => _files.TryGetValue(f.Sha256, out var known) ? known : (File: f, State: ContentState.Missing, At: (DateTimeOffset?)null, Path: (string?)null)).ToList();
            var state = files.All(f => f.State == ContentState.Ready) ? ContentState.Ready
                : new[] { ContentState.Failed, ContentState.Missing, ContentState.Loading, ContentState.Queued }.First(s => files.Any(f => f.State == s));
            result[node.UpdateId] = new UpdateContentState(state, files.Where(f => f.State == ContentState.Ready).Sum(f => f.File.Size), files.Sum(f => f.File.Size), state == ContentState.Ready ? files.Max(f => f.At) : null);
        }
        return result;
    }

    public Task<IReadOnlyDictionary<string, ContentState>> FileStatesAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, ContentState>>(sha256.Where(_files.ContainsKey).ToDictionary(s => s, s => _files[s].State));

    public Task<ReadyFile?> FindAsync(string sha1, CancellationToken ct = default) =>
        Task.FromResult(_files.Values.Where(f => f.File.Sha1 == sha1 && f.State == ContentState.Ready).Select(f => new ReadyFile(f.File, f.Path ?? "")).FirstOrDefault());

    public Task<IReadOnlyList<ReadyFile>> ReadyAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ReadyFile>>([.. sha256.Where(s => _files.TryGetValue(s, out var f) && f.State == ContentState.Ready).Select(s => new ReadyFile(_files[s].File, _files[s].Path ?? ""))]);

    public async Task AddAsync(ContentDescription file, Stream content, CancellationToken ct = default)
    {
        using var memory = new MemoryStream();
        await content.CopyToAsync(memory, ct);
        if (Convert.ToHexStringLower(SHA256.HashData(memory.ToArray())) != file.Sha256) throw ContentErrors.Corrupt.Error();
        var path = Path.Combine(Path.GetTempPath(), "vorrat-tests", file.Sha256);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, memory.ToArray(), ct);
        _files[file.Sha256] = (file, ContentState.Ready, DateTimeOffset.UtcNow, path);
    }

    public Task<ContentSpace> SpaceAsync(CancellationToken ct = default) => Task.FromResult(new ContentSpace(
        _files.Values.Where(f => f.State == ContentState.Ready).Sum(f => f.File.Size), _files.Values.Where(f => f.State != ContentState.Ready).Sum(f => f.File.Size), 500L << 30, 20L << 30));

    private static async Task<IReadOnlyList<ContentDescription>> FilesAsync(IEnumerable<CatalogNode> nodes, CatalogGraph graph, Func<IReadOnlyCollection<int>, Task<IReadOnlyList<CatalogFile>>> read)
    {
        var roots = nodes.ToHashSet();
        var closure = graph.Close(roots);
        var files = await read([.. closure.Nodes.Where(n => roots.Contains(n) || closure.IsBundleMember(n)).Select(n => n.RevisionId)]);
        return [.. files.Where(f => f is { Sha256: not null, IsEncrypted: false }).DistinctBy(f => f.Sha256).Select(f => new ContentDescription(f.Sha256!, f.Sha1, f.Size, f.Name))];
    }
}

/// <summary>Rechner im Speicher. Die Gruppen stehen auch in der Datenbank, wenn der Test sie dort braucht (Fremdschlüssel der Freigaben): <see cref="SaveGroupsAsync"/>.</summary>
public sealed class FakeComputers : IComputers
{
    private readonly ConcurrentDictionary<string, (string ClientId, ComputerSummary Computer, bool Registered)> _computers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ComputerId, Guid UpdateId), ComputerUpdateState> _states = new();

    /// <summary>Gruppen; „Nicht zugeordnet“ gibt es immer.</summary>
    public List<ComputerGroup> Groups { get; } = [new(ComputerGroup.UnassignedId, "Unassigned", ComputerGroup.UnassignedNameKey, null, 1_000_000, 0)];

    /// <summary>Ausgewertete Sendungen: Rechner und verlangte Updates.</summary>
    public ConcurrentQueue<(string ComputerId, IReadOnlyList<ReportingEvent> Events, IReadOnlyCollection<Guid> Offered)> Reports { get; } = new();

    /// <summary>Neue Rechner werden abgewiesen.</summary>
    public bool Full { get; set; }

    /// <summary>Legt eine Gruppe an.</summary>
    public ComputerGroup AddGroup(string name, Wave? wave)
    {
        var group = new ComputerGroup(Ids.New(), name, null, wave, Groups.Count, 0);
        Groups.Insert(Groups.Count - 1, group);
        return group;
    }

    /// <summary>Legt einen Rechner an, der sich gerade vollständig gemeldet hat.</summary>
    public string AddComputer(string name, string groupId, DateTimeOffset now)
    {
        var id = Ids.New();
        _computers[id] = (Guid.NewGuid().ToString(), new ComputerSummary(id, name, groupId, now, now, now), true);
        return id;
    }

    /// <summary>Setzt den Zustand eines Updates auf einem Rechner.</summary>
    public void Set(string computerId, Guid updateId, UpdateState state, DateTimeOffset at, int? hresult = null) =>
        _states[(computerId, updateId)] = new ComputerUpdateState(computerId, _computers[computerId].Computer.GroupId, updateId, state, hresult, at);

    /// <summary>Schreibt die Gruppen in die Datenbank des Testservers. Die mitgelieferten (Test, Pilot, Produktion) verschwinden, damit genau diese dort stehen.</summary>
    public Task SaveGroupsAsync(VorratFixture server) => server.Db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("DELETE FROM computer_groups WHERE id IN (@TestId, @PilotId, @ProductionId)", new { ComputerGroup.TestId, ComputerGroup.PilotId, ComputerGroup.ProductionId });
        await tx.ExecuteAsync(
            "INSERT INTO computer_groups (id, name, name_key, wave, position, built_in, created_at, updated_at, version) VALUES (@Id, @Name, @key, @wave, @Position, 0, 0, 0, 1) ON CONFLICT (id) DO NOTHING",
            Groups.Where(g => g.Id != ComputerGroup.UnassignedId).Select(g => new { g.Id, g.Name, key = NameKey.Of(g.Name), wave = g.Wave is { } w ? EnumText.Of(w) : null, g.Position }));
    });

    public Task<ComputerIdentity?> IdentifyAsync(ComputerHello hello, CancellationToken ct = default)
    {
        var (id, known) = _computers.Where(c => c.Value.ClientId == hello.ClientId).Select(c => (c.Key, c.Value)).FirstOrDefault();
        if (id is not null) return Task.FromResult<ComputerIdentity?>(new ComputerIdentity(id, known.Computer.GroupId, known.Registered));
        if (Full) return Task.FromResult<ComputerIdentity?>(null);
        id = Ids.New();
        var now = DateTimeOffset.UtcNow;
        _computers[id] = (hello.ClientId, new ComputerSummary(id, hello.Name, ComputerGroup.UnassignedId, now, now, null), false);
        return Task.FromResult<ComputerIdentity?>(new ComputerIdentity(id, ComputerGroup.UnassignedId, false));
    }

    public Task<ComputerIdentity?> FindAsync(string computerId, CancellationToken ct = default) =>
        Task.FromResult(_computers.TryGetValue(computerId, out var c) ? new ComputerIdentity(computerId, c.Computer.GroupId, c.Registered) : null);

    public Task RegisterAsync(string computerId, ComputerInfo info, CancellationToken ct = default)
    {
        _computers[computerId] = _computers[computerId] with { Registered = true };
        return Task.CompletedTask;
    }

    public Task SeenAsync(string computerId, string? address, WindowsVersions? windows, CancellationToken ct = default) => Task.CompletedTask;

    public Task ReportAsync(string computerId, DateTimeOffset clientTime, IReadOnlyList<ReportingEvent> events, IReadOnlyCollection<Guid> offered, CancellationToken ct = default)
    {
        Reports.Enqueue((computerId, events, offered));
        foreach (var update in ComputerReport.From(events).WithOffered(offered).Where(u => u.State != UpdateState.Unknown)) Set(computerId, update.UpdateId, update.State, update.Time, update.HResult);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ComputerGroup>> GroupsAsync(DbSession session) => GroupsAsync();

    public Task<IReadOnlyList<ComputerGroup>> GroupsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ComputerGroup>>([.. Groups.OrderBy(g => g.Position).Select(g => g with { Computers = _computers.Values.Count(c => c.Computer.GroupId == g.Id) })]);

    public Task<IReadOnlyList<UpdateGroupCounts>> CountsAsync(DbSession session, IReadOnlyCollection<Guid> updateIds) => Task.FromResult<IReadOnlyList<UpdateGroupCounts>>(
    [
        .. from update in updateIds
           from computers in _computers.Values.GroupBy(c => c.Computer.GroupId)
           select new UpdateGroupCounts(update, computers.Key, UpdateStateCounts.Of(computers.Select(c => _states.TryGetValue((c.Computer.Id, update), out var s) ? s.State : UpdateState.Unknown))),
    ]);

    public Task<IReadOnlyDictionary<string, ComputerCounts>> ComputerCountsAsync(DbSession session, IReadOnlyDictionary<Guid, DateTimeOffset> updates, string? groupId = null) => Task.FromResult<IReadOnlyDictionary<string, ComputerCounts>>(
        _computers.Where(c => groupId is null || c.Value.Computer.GroupId == groupId).ToDictionary(c => c.Key, c => new ComputerCounts(UpdateStateCounts.Of(updates.Keys.Select(u => _states.TryGetValue((c.Key, u), out var s) ? s.State : UpdateState.Unknown)), 0)));

    public Task<IReadOnlySet<Guid>> NeededAsync(DbSession session) => Task.FromResult<IReadOnlySet<Guid>>(
        _states.Values.Where(s => s.State is UpdateState.Needed or UpdateState.Downloaded or UpdateState.InstalledPendingRestart or UpdateState.Failed).Select(s => s.UpdateId).ToHashSet());

    public Task<IReadOnlyList<ComputerSummary>> ListAsync(DbSession session, string? groupId = null) =>
        Task.FromResult<IReadOnlyList<ComputerSummary>>([.. _computers.Values.Select(c => c.Computer).Where(c => groupId is null || c.GroupId == groupId).OrderBy(c => c.Id, StringComparer.Ordinal)]);

    public async IAsyncEnumerable<ComputerUpdateState> StatesAsync(DbSession session, IReadOnlyCollection<Guid> updateIds, string? groupId = null)
    {
        await Task.CompletedTask;
        foreach (var state in _states.Values.Where(s => updateIds.Contains(s.UpdateId) && (groupId is null || s.GroupId == groupId)).OrderBy(s => s.ComputerId, StringComparer.Ordinal)) yield return state;
    }
}

/// <summary>Freigaben im Speicher: ohne Wartungsfenster, Wellen und Ablehnungen über das hinaus, was der Test einträgt.</summary>
public sealed class FakeApprovals(Func<ICatalog> catalog) : IApprovals
{
    private readonly ConcurrentDictionary<(string GroupId, Guid UpdateId), (DecisionReason Reason, DateTimeOffset? Deadline, DateTimeOffset Since)> _decisions = new();
    private readonly ConcurrentDictionary<Guid, bool> _declined = new();
    private long _stamp = 1;

    /// <summary>Nächster Wechsel, z. B. das Ende eines Fensters.</summary>
    public DateTimeOffset? ValidUntil { get; set; }

    /// <summary>Entscheidet für eine Gruppe.</summary>
    public void Set(string groupId, Guid updateId, DecisionReason reason, DateTimeOffset since, DateTimeOffset? deadline = null)
    {
        _decisions[(groupId, updateId)] = (reason, deadline, since);
        Interlocked.Increment(ref _stamp);
    }

    /// <summary>Lehnt für alle Gruppen ab.</summary>
    public void Decline(Guid updateId)
    {
        _declined[updateId] = true;
        Interlocked.Increment(ref _stamp);
    }

    public async Task<GroupDecisions> DecideAsync(string groupId, CancellationToken ct = default)
    {
        var graph = await catalog().GraphAsync(ct);
        var updates = new Dictionary<Guid, UpdateDecision>();
        foreach (var node in graph.Offerable.Where(n => !_declined.ContainsKey(n.UpdateId)))
        {
            if (_decisions.TryGetValue((groupId, node.UpdateId), out var d)) updates[node.UpdateId] = new UpdateDecision(node, d.Reason, d.Reason == DecisionReason.Approved ? d.Deadline : null, d.Since);
            else if (!node.IsSuperseded) updates[node.UpdateId] = new UpdateDecision(node, DecisionReason.Undecided, null, node.ImportedAt);
        }
        return new GroupDecisions { GroupId = groupId, Stamp = Interlocked.Read(ref _stamp), Graph = graph, ValidUntil = ValidUntil, WindowOpen = true, NextWindowAt = null, Updates = updates };
    }

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> UndecidedAsync(DbSession session, string groupId) =>
        (await DecideAsync(groupId)).Updates.Values.Where(d => d.Reason == DecisionReason.Undecided).ToDictionary(d => d.Update.UpdateId, d => d.Since);

    public Task<IReadOnlyDictionary<Guid, DateTimeOffset>> ApprovedAsync(DbSession session, string groupId) => Task.FromResult<IReadOnlyDictionary<Guid, DateTimeOffset>>(
        _decisions.Where(d => d.Key.GroupId == groupId && !_declined.ContainsKey(d.Key.UpdateId) && d.Value.Reason is DecisionReason.Approved or DecisionReason.WaitingForWindow or DecisionReason.Paused).ToDictionary(d => d.Key.UpdateId, d => d.Value.Since));
}
