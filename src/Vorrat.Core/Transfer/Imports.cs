// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Transfer;

/// <summary>Woher ein Paket kommt: genau eine der Angaben.</summary>
public sealed record ImportInput
{
    /// <summary>Datei, einer der Teile oder ausgepackter Ordner unter einem erlaubten Ordner.</summary>
    public string? Location { get; init; }

    /// <summary>Vollständiger Upload.</summary>
    public string? UploadId { get; init; }

    /// <summary>Nur für die Befehlszeile, siehe <see cref="ExportInput.AnyFolder"/>.</summary>
    internal bool AnyFolder { get; init; }
}

/// <summary>Was in einem Paket steht, bevor etwas geprüft oder übernommen ist. Nur die Unterschrift stimmt schon.</summary>
public sealed record PackagePreview
{
    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Absender; steht jetzt in der Liste der anderen Server, bestätigt oder nicht.</summary>
    public required TransferPeer Sender { get; init; }

    /// <summary>Für wen es bestimmt ist.</summary>
    public TransferParty? Receiver { get; init; }

    /// <summary>Nummer beim Absender.</summary>
    public required long Counter { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Umfang.</summary>
    public required PackageContents Contents { get; init; }

    /// <summary>Größe.</summary>
    public required long PackageBytes { get; init; }

    /// <summary>Was dem Einlesen entgegensteht; leer, wenn es beginnen kann.</summary>
    public required IReadOnlyList<ErrorInfo> Problems { get; init; }
}

/// <summary>
/// Liest Pakete ein. Reihenfolge: Unterschrift, Absender, Nummer, Vollständigkeit, Platz; dann jede einzelne Prüfsumme. Erst wenn alles stimmt, kommen die Dateien, zuletzt
/// die Updates. Gültig wird alles zusammen in einer Transaktion mit der Nummer des Pakets.
/// </summary>
internal sealed class ImportService(
    Db db, IAuditLog audit, IEventHub events, IEventLog eventLog, IContentStore store, IAccessFactory accesses, TransferIdentity identity, PeerService peers, PackageService packages, TransferFolders folders, TransferUploads uploads, TransferJobs jobs,
    ICatalog catalog, ICatalogWriter writer, IContentFiles files, ContentRelease release, ISettings settings, Clock clock, ILogger<ImportService> log)
{
    /// <summary>Zeigt, was ein Paket enthält, und trägt einen neuen Absender unbestätigt ein.</summary>
    public async Task<PackagePreview> InspectAsync(IAccess access, ImportInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        var opened = await OpenAsync(access, input, ct);
        var manifest = opened.Package.Manifest;
        return new PackagePreview
        {
            Name = opened.Package.Name, Sender = await peers.GetAsync(access, opened.Peer.Id, ct), Receiver = manifest.Receiver, Counter = manifest.Counter, CreatedAt = manifest.CreatedAt, Contents = PackageContents.Of(manifest),
            PackageBytes = opened.Package.TotalBytes, Problems = [.. opened.Problems.Select(p => p.ToInfo())],
        };
    }

    /// <summary>Beginnt das Einlesen im Hintergrund. Das erste Hindernis aus <see cref="PackagePreview.Problems"/> ist hier ein Fehler.</summary>
    public async Task<TransferPackage> StartAsync(IAccess access, ImportInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        Opened opened;
        try
        {
            opened = await OpenAsync(access, input, ct);
            if (opened.Problems.FirstOrDefault() is { } problem) throw problem;
        }
        catch (ApiException ex) when (IsRejection(ex))
        {
            await db.WriteAsync(tx => RejectedAsync(tx, access.Actor, NameOf(input), null, ex), ct);
            throw;
        }
        var id = await jobs.StartAsync(async lease =>
        {
            var package = opened.Package;
            var row = new PackageRow
            {
                Id = Ids.New(clock.Now), Direction = "import", State = "running", Phase = EnumText.Of(TransferPhase.Verifying), PeerId = opened.Peer.Id, PeerName = opened.Peer.Name, Counter = package.Manifest.Counter,
                Location = input.UploadId is null ? opened.Location : null, RequestedBy = access.Actor.ToRef().ToColumn(), StartedAt = clock.Now, TotalBytes = 2 * package.Manifest.Files.Sum(f => f.Size),
                SummaryText = VorratJson.Write(new PackageSummary { Name = package.Name, Contents = PackageContents.Of(package.Manifest), PackageBytes = package.TotalBytes }),
            };
            var (json, signature) = (store.Prepare(package.Document.Json), store.Prepare(package.Document.Signature));
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                await PackageRow.InsertAsync(tx, row);
                foreach (var (name, bytes) in new[] { (TransferFormat.PackageJson, json), (TransferFormat.PackageSignature, signature) })
                {
                    await tx.ExecuteAsync("INSERT INTO transfer_contents (package_id, name, content_sha256) VALUES (@Id, @name, @sha)", new { row.Id, name, sha = await store.PutAsync(tx, bytes) });
                }
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "package.importStarted") { Target = new AuditTarget("transferPackage", row.Id, package.Name), Details = new { number = row.Counter, source = opened.Peer.Name } });
                events.PublishAfter(tx, TransferTopics.Transfer, new { package = row.Id });
            }, ct);
            return (row.Id, job => RunAsync(job, access.Actor, opened, row, input.UploadId));
        }, ct);
        return await packages.GetAsync(access, id, ct);
    }

    /// <summary>Bricht das Einlesen ab, solange noch nichts gültig wird.</summary>
    public Task<TransferPackage> CancelAsync(IAccess access, string id, CancellationToken ct = default) =>
        packages.CancelAsync(access, id, (tx, row) => audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "package.cancelled") { Target = new AuditTarget("transferPackage", id, PackageService.NameOf(row)) }), ct);

    /// <summary>Öffnet ein Paket, prüft die Unterschrift und sammelt alles, was sich ohne langes Lesen sagen lässt.</summary>
    private async Task<Opened> OpenAsync(IAccess access, ImportInput input, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(input.Location) == string.IsNullOrEmpty(input.UploadId)) throw new Validation().Add("location", "common.required").ToException();
        var location = input.UploadId is { Length: > 0 } upload ? uploads.Complete(access, upload) : await folders.ResolveAsync(input.Location, ct, input.AnyFolder);
        var package = await PackageReader.OpenAsync(location, ct);
        var manifest = package.Manifest;
        var peer = await peers.RegisterAsync(access, package.Document, manifest.Sender.Name, ct);

        var problems = new List<ApiException>();
        if (peer.TrustedAt is null) problems.Add(TransferErrors.SenderUnknown.With(("name", peer.Name), ("fingerprint", peer.Fingerprint)));
        if (manifest.Counter <= peer.LastCounter) problems.Add(TransferErrors.Outdated.With(("counter", manifest.Counter), ("last", peer.LastCounter)));
        if (package.Missing.Count > 0) problems.Add(TransferErrors.Incomplete.With(("missing", package.Missing)));
        var (absent, dispensable) = await AbsentAsync(manifest, ct);
        if (absent > 0) problems.Add(TransferErrors.BaseMissing.With(("count", absent)));
        var contents = manifest.Files.Where(f => PackageManifest.KindOf(f) == PackageFileKind.Content).ToList();
        var states = await files.FileStatesAsync([.. contents.Select(f => f.Sha256)], ct);
        var space = await files.SpaceAsync(ct);
        if (contents.Where(f => states.GetValueOrDefault(f.Sha256) != ContentState.Ready).Sum(f => f.Size) > space.FreeBytes - space.ReservedBytes) problems.Add(ContentErrors.DiskFull.Error());
        return new Opened(location, package, peer, problems, dispensable);
    }

    /// <summary>
    /// Zahl der Revisionen und Dateien, die das Paket voraussetzt und die hier fehlen. <c>Dispensable</c>: Dateien, die dieser Server ohne Netz selbst gelöscht hat, weil ihre
    /// Updates hier abgelehnt oder ersetzt sind. Der Absender weiß davon nichts, und ihretwegen soll nicht jedes weitere Paket scheitern.
    /// </summary>
    private async Task<(int Count, int Dispensable)> AbsentAsync(PackageManifest manifest, CancellationToken ct)
    {
        var graph = await catalog.GraphAsync(ct);
        var states = await files.FileStatesAsync(manifest.Assumed.Files, ct);
        var revisions = manifest.Assumed.Revisions.Count(r => !TransferFormat.TryIdentity(r, out var one) || graph.Find(one) is null);
        var absent = manifest.Assumed.Files.Where(f => states.GetValueOrDefault(f) != ContentState.Ready).ToList();
        if (absent.Count == 0 || (await settings.GetAsync<UpstreamSettings>(ct)).Mode != OperatingMode.Offline) return (revisions + absent.Count, 0);
        var known = (await KnownAsync(manifest, ct)).Select(f => f.Sha256).ToHashSet(StringComparer.Ordinal);
        var used = await db.ReadAsync(async r => (await release.NeededAsync(r)).Keys.Concat((await release.KeptAsync(r)).Keys).ToHashSet(StringComparer.Ordinal), ct);
        var dispensable = absent.Count(f => known.Contains(f) && !used.Contains(f));
        return (revisions + absent.Count - dispensable, dispensable);
    }

    private async Task RunAsync(TransferJob job, Actor actor, Opened opened, PackageRow row, string? uploadId)
    {
        var package = opened.Package;
        var manifest = package.Manifest;
        long done = 0;
        try
        {
            var descriptions = await package.VerifyAsync(() => KnownAsync(manifest, job.Ct), Read, job.Ct);

            await job.SaveAsync(done, TransferPhase.Copying);
            foreach (var index in package.OfKind(PackageFileKind.Content))
            {
                var file = manifest.Files[index];
                if ((await files.FileStatesAsync([file.Sha256], job.Ct)).GetValueOrDefault(file.Sha256) != ContentState.Ready)
                {
                    try
                    {
                        await using var content = new ReportingStream(package.Open(index), Read);
                        await files.AddAsync(descriptions[file.Sha256], content, job.Ct);
                    }
                    catch (ApiException ex) when (ex.Code == ContentErrors.Corrupt.Code)
                    {
                        throw package.Corrupt(index); // seit der Prüfung verändert
                    }
                }
                else await Read(file.Size);
            }

            // Zuletzt, weil schon aufgenommene Revisionen nach einem Neustart sichtbar wären. Von hier an lässt sich nichts mehr abbrechen.
            var extra = new List<(string Name, byte[] Bytes)>();
            foreach (var index in package.OfKind(PackageFileKind.Source)) extra.Add((manifest.Files[index].Name[..^5], await package.BytesAsync(index, job.Ct)));
            await job.SaveAsync(done, TransferPhase.Finishing);
            var result = await writer.ImportAsync(actor, MetadataAsync(package, job.Ct), (tx, _) => job.Lease.AssertHeldAsync(tx), job.Ct);
            await FinishAsync(job, actor, opened, row, result, extra);
        }
        catch (ApiException ex) when (IsRejection(ex))
        {
            await db.WriteAsync(tx => RejectedAsync(tx, actor, package.Name, row.Id, ex), CancellationToken.None);
            throw;
        }
        if (uploadId is null) return;
        try
        {
            uploads.Remove(uploadId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Der eingelesene Upload {Id} ließ sich nicht löschen: {Message}", uploadId, ex.Message); // das erledigt später das Aufräumen
        }

        Task Read(long bytes)
        {
            done += bytes;
            return job.ProgressAsync(done);
        }
    }

    /// <summary>Beschreibungen der Dateien aus Revisionen, die das Paket nur voraussetzt.</summary>
    private async Task<IReadOnlyList<ContentDescription>> KnownAsync(PackageManifest manifest, CancellationToken ct)
    {
        var graph = await catalog.GraphAsync(ct);
        var numbers = manifest.Assumed.Revisions.Select(r => TransferFormat.TryIdentity(r, out var one) ? graph.Find(one) : null).OfType<CatalogNode>().Select(n => n.RevisionId).ToList();
        return [.. (await catalog.FilesAsync(numbers, ct)).Where(f => f is { Sha256: not null, IsEncrypted: false }).Select(f => new ContentDescription(f.Sha256!, f.Sha1, f.Size, f.Name))];
    }

    private static async IAsyncEnumerable<CatalogSource> MetadataAsync(PackageReader package, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var index in package.OfKind(PackageFileKind.Metadata)) yield return new CatalogSource(package.IdentityOf(index), await package.BytesAsync(index, ct), []);
    }

    /// <summary>Macht alles zusammen gültig: Katalog, Nummer des Pakets, Freigaben, Verlauf. Oder nichts davon.</summary>
    private async Task FinishAsync(TransferJob job, Actor actor, Opened opened, PackageRow row, CatalogImportResult result, IReadOnlyList<(string Name, byte[] Bytes)> extra)
    {
        var manifest = opened.Package.Manifest;
        var own = (await identity.PartyAsync(actor, job.Ct)).Fingerprint;
        var stored = extra.Select(e => (e.Name, e.Bytes, Content: store.Prepare(e.Bytes))).ToList();
        await db.WriteAsync(async tx =>
        {
            await job.Lease.AssertHeldAsync(tx);
            var notes = new List<LocalizedText>();
            if (manifest.Receiver is { } receiver && receiver.Fingerprint != own) notes.Add(new LocalizedText("transfer.note.otherReceiver", new Dictionary<string, object?> { ["name"] = TransferFormat.CleanName(receiver.Name) }));
            if (opened.Dispensable > 0) notes.Add(new LocalizedText("transfer.note.filesGone", new Dictionary<string, object?> { ["count"] = opened.Dispensable }));
            if (result.Rejected.Count > 0) notes.Add(new LocalizedText("transfer.note.rejected", new Dictionary<string, object?> { ["count"] = result.Rejected.Count }));

            // Das Vertrauen kann inzwischen zurückgenommen, die Nummer von einem anderen Knoten vergeben sein.
            await tx.ExecuteOneAsync("UPDATE transfer_peers SET last_counter = @Counter, updated_at = @now WHERE id = @Id AND trusted_at IS NOT NULL AND last_counter < @Counter", new { manifest.Counter, opened.Peer.Id, now = clock.Now });
            await writer.PublishAsync(tx, actor);
            await files.RequestAsync(tx, manifest.Updates);

            var sender = new TransferSender(opened.Peer.Fingerprint, opened.Peer.Name);
            var accept = await tx.ScalarAsync<bool>("SELECT accept_approvals FROM transfer_peers WHERE id = @Id", new { opened.Peer.Id });
            foreach (var (name, bytes, content) in stored)
            {
                if (packages.Sources.FirstOrDefault(s => s.Name == name) is not { } source)
                {
                    notes.Add(new LocalizedText("transfer.note.unknownSource", new Dictionary<string, object?> { ["name"] = name }));
                    continue;
                }
                var apply = accept || !source.Optional;
                await tx.ExecuteAsync("UPDATE transfer_contents SET state = 'outdated' WHERE state = 'suggested' AND name = @name AND package_id IN (SELECT p.id FROM transfer_packages p WHERE p.peer_id = @peer)", new { name, peer = opened.Peer.Id });
                await tx.ExecuteAsync("INSERT INTO transfer_contents (package_id, name, content_sha256, state) VALUES (@Id, @name, @sha, @state)",
                    new { row.Id, name, sha = await store.PutAsync(tx, content), state = EnumText.Of(apply ? SuggestionState.Applied : SuggestionState.Suggested) });
                // Die Erlaubnis hat jemand mit dem Recht zum Freigeben im Voraus erteilt. Wer das Paket nur einlegt, braucht es deshalb nicht selbst.
                if (apply)
                {
                    notes.AddRange(await source.ImportAsync(tx, accesses.System(opened.Peer.Name), sender, bytes));
                    continue;
                }
                notes.Add(new LocalizedText("transfer.note.suggested", new Dictionary<string, object?> { ["source"] = new LocalizedText($"transfer.source.{name}") }));
                notes.AddRange(await source.CompareAsync(tx, sender, bytes));
            }

            var summary = row.Summary with { NewUpdates = result.NewUpdates, Notes = notes };
            await tx.ExecuteOneAsync("UPDATE transfer_packages SET state = 'succeeded', phase = NULL, finished_at = @now, done_bytes = total_bytes, summary = @summary WHERE id = @Id AND state = 'running'", new { row.Id, now = clock.Now, summary = VorratJson.Write(summary) });
            await eventLog.AppendAsync(tx, new OperationalEvent("transfer", TransferTopics.Imported, EventSeverity.Info)
            {
                Args = new Dictionary<string, object?> { ["sender"] = opened.Peer.Name, ["counter"] = manifest.Counter, ["count"] = result.NewUpdates }, Actor = actor.ToRef(), Subject = new EventSubject("transferPackage", row.Id, opened.Package.Name),
            });
            await audit.AppendAsync(tx, actor, new AuditEntry("transfer", "package.imported")
            {
                Target = new AuditTarget("transferPackage", row.Id, opened.Package.Name), Details = new { number = manifest.Counter, source = opened.Peer.Name, count = result.Added },
            });
        }, job.Ct);
        log.LogInformation("Paket {Name} eingelesen: {Added} Revisionen, davon {New} neue Updates.", opened.Package.Name, result.Added, result.NewUpdates);
    }

    /// <summary>Ein Paket, mit dem etwas nicht stimmt; im Unterschied zu fehlenden Teilen oder einem noch unbekannten Absender.</summary>
    private static bool IsRejection(ApiException ex) =>
        ex.Code == TransferErrors.SignatureInvalid.Code || ex.Code == TransferErrors.FileCorrupt.Code || ex.Code == TransferErrors.Unreadable.Code || ex.Code == TransferErrors.Outdated.Code;

    private async Task RejectedAsync(DbTx tx, Actor actor, string name, string? id, ApiException error)
    {
        await eventLog.AppendAsync(tx, new OperationalEvent("transfer", TransferTopics.Rejected, EventSeverity.Warning)
        {
            Args = new Dictionary<string, object?> { ["file"] = name }, Error = error.ToInfo(), Actor = actor.ToRef(), Subject = new EventSubject("transferPackage", id, name),
        });
        await audit.AppendAsync(tx, actor, new AuditEntry("transfer", "package.rejected") { Target = new AuditTarget("transferPackage", id, name), Details = new { error = error.Code }, Success = false });
    }

    private static string NameOf(ImportInput input) => TransferFormat.CleanName(input.Location is { Length: > 0 } location ? Path.GetFileName(Path.TrimEndingDirectorySeparator(location)) : input.UploadId);

    private sealed record Opened(string Location, PackageReader Package, PeerService.PeerRow Peer, IReadOnlyList<ApiException> Problems, int Dispensable);

    /// <summary>Meldet beim Lesen, wie weit es ist. Fehler des Datenträgers macht er kenntlich, sonst hielte sie der Empfänger für seine eigenen.</summary>
    private sealed class ReportingStream(Stream inner, Func<long, Task> report) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read;
            try
            {
                read = await inner.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw TransferErrors.FolderUnavailable.Error();
            }
            await report(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Nur asynchron lesen.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
