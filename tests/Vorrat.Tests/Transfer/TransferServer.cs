// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using Vorrat.Core.Transfer;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Tests.Transfer;

/// <summary>Ein Server für Übergaben: ohne Verbindung nach außen, mit einem erlaubten Ordner und Freigaben, die der Test bestimmt.</summary>
public sealed class TransferServer : IAsyncDisposable, IContentUsage
{
    private TransferServer(string folder) => Folder = folder;

    /// <summary>Der Server.</summary>
    public VorratFixture Server { get; private set; } = null!;

    /// <summary>Erlaubter Ordner, wie ein Datenträger.</summary>
    public string Folder { get; }

    /// <summary>Freigegebene Updates.</summary>
    public HashSet<Guid> Approved { get; } = [];

    /// <summary>Hält das Übernehmen von Dateien an, bis der Test es freigibt.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Das Übernehmen hat begonnen.</summary>
    public TaskCompletionSource Copying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Weiterer Inhalt.</summary>
    public FakeSource Source { get; } = new();

    internal ExportService Exports => Server.Get<ExportService>();

    internal ImportService Imports => Server.Get<ImportService>();

    internal PeerService Peers => Server.Get<PeerService>();

    internal PackageService Packages => Server.Get<PackageService>();

    public IAccess System => Server.System;

    public static async Task<TransferServer> StartAsync(string name, DatabaseKind kind = DatabaseKind.Sqlite)
    {
        var folder = Path.Combine(Path.GetTempPath(), "vorrat-tests", "carrier-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var result = new TransferServer(folder);
        result.Server = await VorratFixture.StartAsync(kind, services: result.Register);
        await result.Server.ChangeAsync<UpstreamSettings>(s => s with { Mode = OperatingMode.Offline });
        await result.Server.ChangeAsync<ContentSettings>(s => s with { MinFreeGigabytes = 1 }); // Baurechner haben oft weniger als die Vorgabe frei
        await result.Server.ChangeAsync<TransferSettings>(s => s with { Folders = [folder] });
        await result.Server.ChangeAsync<GeneralSettings>(s => s with { InstanceName = name });
        return result;
    }

    public Task RestartAsync() => Server.RestartAsync(services: Register);

    /// <summary>Nimmt Updates auf, legt ihre Dateien ab und gibt die Bündel frei.</summary>
    public async Task AddAsync(params IReadOnlyList<FakeUpdate> updates)
    {
        await Server.AddUpdatesAsync(updates);
        foreach (var file in updates.SelectMany(u => u.Files)) await Server.Get<IContentFiles>().AddAsync(new ContentDescription(file.Sha256, file.Sha1, file.Content.Length, file.Name), new MemoryStream(file.Content));
        Approved.UnionWith(updates.Where(u => u.Children.Count > 0).Select(u => u.Identity.UpdateId));
    }

    /// <summary>Gibt ein Paket in den Ordner aus und wartet, bis es fertig ist.</summary>
    public async Task<TransferPackage> ExportAsync(ExportInput? input = null)
    {
        var started = await Exports.StartAsync(System, (input ?? new ExportInput()) with { Folder = Folder });
        var package = await FinishedAsync(started.Id);
        Assert.True(package.State == TransferState.Succeeded, package.Error?.ToString());
        return package;
    }

    /// <summary>Liest ein Paket ein und wartet auf das Ende.</summary>
    public async Task<TransferPackage> ImportAsync(string location) => await FinishedAsync((await Imports.StartAsync(System, new ImportInput { Location = location })).Id);

    public async Task<TransferPackage> FinishedAsync(string id)
    {
        for (var i = 0; i < 600; i++)
        {
            await Server.Get<TransferJobs>().WaitAsync(id);
            if (await Packages.GetAsync(System, id) is { State: not TransferState.Running } done) return done;
            await Task.Delay(50);
        }
        throw new TimeoutException("Die Übergabe wird nicht fertig.");
    }

    /// <summary>Bringt alles aus dem Ordner eines anderen Servers hierher, wie auf einem Datenträger.</summary>
    public string Carry(TransferPackage package)
    {
        var target = Path.Combine(Folder, Path.GetFileName(package.Location)!);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(package.Location!)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        return target;
    }

    /// <summary>Trägt einen anderen Server mit seiner Schlüsseldatei ein und bestätigt ihn.</summary>
    public async Task<TransferPeer> TrustAsync(TransferServer other)
    {
        var peer = await Peers.AddAsync(System, (await other.Server.Get<TransferIdentity>().CardAsync(other.System)).Bytes);
        return await Peers.TrustAsync(System, peer.Id, new TrustInput(peer.Fingerprint));
    }

    /// <summary>Alles, was ein abgewiesenes oder abgebrochenes Paket nicht verändern darf.</summary>
    public async Task<string> VisibleAsync()
    {
        var graph = await Server.Get<ICatalog>().GraphAsync();
        return await Server.Db.ReadAsync(async r => string.Join('|', graph.Stamp, graph.Nodes.Count, await r.ScalarAsync<long>("SELECT COUNT(*) FROM catalog_updates"), await r.ScalarAsync<long>("SELECT COALESCE(SUM(last_counter), 0) FROM transfer_peers"), Source.Imported.Count));
    }

    public Task<IReadOnlyCollection<Guid>> WantedAsync(DbSession session) => Task.FromResult<IReadOnlyCollection<Guid>>([.. Approved]);

    public async ValueTask DisposeAsync()
    {
        Hold?.TrySetResult();
        await Server.DisposeAsync();
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    private void Register(IServiceCollection services)
    {
        services.AddSingleton<IContentUsage>(this);
        services.AddSingleton<ITransferSource>(Source);
        // Der echte Speicher, nur mit einer Stelle zum Anhalten.
        var real = services.Last(s => s.ServiceType == typeof(IContentFiles));
        services.AddSingleton<IContentFiles>(sp => new HeldFiles((IContentFiles)(real.ImplementationInstance ?? real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)), this));
    }

    private sealed class HeldFiles(IContentFiles inner, TransferServer owner) : IContentFiles
    {
        public async Task AddAsync(ContentDescription file, Stream content, CancellationToken ct = default)
        {
            owner.Copying.TrySetResult();
            if (owner.Hold is { } hold) await hold.Task.WaitAsync(ct);
            await inner.AddAsync(file, content, ct);
        }

        public Task<ContentRequestResult> RequestAsync(DbTx tx, IReadOnlyCollection<Guid> updateIds) => inner.RequestAsync(tx, updateIds);

        public Task<IReadOnlyDictionary<Guid, UpdateContentState>> StatesAsync(IReadOnlyCollection<Guid> updateIds, CancellationToken ct = default) => inner.StatesAsync(updateIds, ct);

        public Task<IReadOnlyDictionary<string, ContentState>> FileStatesAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default) => inner.FileStatesAsync(sha256, ct);

        public Task<ReadyFile?> FindAsync(string sha1, CancellationToken ct = default) => inner.FindAsync(sha1, ct);

        public Task<IReadOnlyList<ReadyFile>> ReadyAsync(IReadOnlyCollection<string> sha256, CancellationToken ct = default) => inner.ReadyAsync(sha256, ct);

        public Task<ContentSpace> SpaceAsync(CancellationToken ct = default) => inner.SpaceAsync(ct);
    }
}

/// <summary>Inhalt eines erfundenen Moduls im Paket, auf Wunsch mit einem Fehler beim Übernehmen.</summary>
public sealed class FakeSource : ITransferSource
{
    public string Name => "notes";

    public bool Optional => true;

    /// <summary>Was ausgegeben wird.</summary>
    public byte[] Content { get; set; } = "{\"text\":\"a\"}"u8.ToArray();

    /// <summary>Übernommene Inhalte und wer handelte.</summary>
    public List<(string Text, Actor Actor)> Imported { get; } = [];

    /// <summary>Scheitert beim Übernehmen.</summary>
    public bool Fails { get; set; }

    public Task<byte[]?> ExportAsync(IAccess access, TransferScope scope, CancellationToken ct) => Task.FromResult<byte[]?>(Content);

    public Task<IReadOnlyList<LocalizedText>> ImportAsync(DbTx tx, IAccess access, TransferSender sender, byte[] content)
    {
        access.Require(Permissions.UpdatesApprove);
        if (Fails) throw CommonErrors.Changed.Error();
        tx.AfterCommit(() => Imported.Add((global::System.Text.Encoding.UTF8.GetString(content), access.Actor)));
        return Task.FromResult<IReadOnlyList<LocalizedText>>([]);
    }

    public Task<IReadOnlyList<LocalizedText>> DescribeAsync(IAccess access, TransferSender? sender, byte[] content, CancellationToken ct) => Task.FromResult<IReadOnlyList<LocalizedText>>([new LocalizedText("transfer.source.approvals")]);
}
