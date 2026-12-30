// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.Extensions.Logging;
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Security;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Transfer;

/// <summary>Wie viel ein Paket enthält.</summary>
public enum ExportContent
{
    /// <summary>Alle freigegebenen Updates mit allem, was dazugehört.</summary>
    All,

    /// <summary>
    /// Davon nur, was der Empfänger noch nicht hat: nach seiner Bestandsliste und den Paketen, die seither für ihn ausgegeben wurden. Ohne Bestandsliste also alles, was seit
    /// dem letzten Paket dazukam.
    /// </summary>
    Missing,
}

/// <summary>Auftrag für ein Paket.</summary>
public sealed record ExportInput
{
    /// <summary>Empfänger; nötig für <see cref="ExportContent.Missing"/>.</summary>
    public string? PeerId { get; init; }

    /// <summary>Umfang.</summary>
    public ExportContent Content { get; init; }

    /// <summary>Weitere Inhalte, z. B. <c>approvals</c>.</summary>
    public IReadOnlyList<string>? Sources { get; init; }

    /// <summary>Größte Datei in Bytes; <c>null</c>: eine einzige. Auf FAT32 gelten höchstens 4 GiB.</summary>
    public long? PartBytes { get; init; }

    /// <summary>Ordner auf dem Server (<see cref="TransferSettings.Folders"/>); <c>null</c>: zum Herunterladen.</summary>
    public string? Folder { get; init; }

    /// <summary>
    /// Nur für die Befehlszeile: jeder vorhandene Ordner. Wer dort arbeitet, liest den Datenordner samt Hauptschlüssel; die Liste erlaubter Ordner schützt vor Angaben aus dem Netz. Kommt
    /// nie aus einer Anfrage, weil JSON nur öffentliche Felder füllt.
    /// </summary>
    internal bool AnyFolder { get; init; }
}

/// <summary>Umfang eines Pakets vor dem Ausgeben.</summary>
/// <param name="Contents">Inhalt.</param>
/// <param name="PackageBytes">Größe des Pakets.</param>
/// <param name="Parts">Zahl der Dateien.</param>
/// <param name="PartBytes">Größte Datei, wie sie gelten wird.</param>
/// <param name="LeftOutBytes">Update-Dateien, die der Empfänger schon hat.</param>
/// <param name="MissingFiles">Update-Dateien, die auf diesem Server noch fehlen; solange beginnt kein Paket.</param>
/// <param name="FreeBytes">Freier Platz im Ordner, falls bekannt.</param>
public sealed record ExportEstimate(PackageContents Contents, long PackageBytes, long Parts, long? PartBytes, long LeftOutBytes, int MissingFiles, long? FreeBytes);

/// <summary>
/// Gibt Pakete aus. Beim Anlegen entsteht nur das unterschriebene Verzeichnis; alles andere steht damit Byte für Byte fest. Deshalb lässt sich ein Paket ohne
/// Zwischenablage herunterladen, an jeder Stelle fortsetzen und in beliebige Teile schneiden.
/// </summary>
internal sealed class ExportService(
    Db db, IAuditLog audit, Operations.IEventHub events, IContentStore store, TransferIdentity identity, PeerService peers, PackageService packages, TransferFolders folders, TransferJobs jobs,
    ICatalog catalog, IContentFiles files, IEnumerable<IContentUsage> usages, Clock clock, ILogger<ExportService> log)
{
    /// <summary>Rechnet aus, was ein Auftrag bedeutet.</summary>
    public async Task<ExportEstimate> EstimateAsync(IAccess access, ExportInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferExport);
        var target = await TargetAsync(input, ct);
        var plan = await PlanAsync(access, input, ct);
        var manifest = Manifest(plan, new TransferParty(new string('x', 40), new string('0', 47)), Ids.New(clock.Now), 1_000_000, target.PartBytes);
        // Kopf mit einer Unterschrift üblicher Länge; auf ganze Blöcke gerundet stimmt die Größe fast immer genau.
        var layout = PackageLayout.Of(Tar.Span(TransferFormat.Write(manifest).Length) + Tar.Span(72) + Tar.Span(178), manifest);
        return new ExportEstimate(PackageContents.Of(manifest), layout.TotalBytes, layout.PartCount(target.PartBytes), target.PartBytes, plan.LeftOutBytes, plan.MissingFiles, target.Free);
    }

    /// <summary>Legt ein Paket an und beginnt, es in den Ordner zu schreiben; ohne Ordner steht es sofort zum Herunterladen bereit.</summary>
    public async Task<TransferPackage> StartAsync(IAccess access, ExportInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferExport);
        var target = await TargetAsync(input, ct);
        if (target.Folder is null) return await packages.GetAsync(access, (await CreateAsync(access, input, target, null, ct)).Id, ct);
        var id = await jobs.StartAsync(async lease =>
        {
            var row = await CreateAsync(access, input, target, lease, ct);
            return (row.Id, job => WriteAsync(job, row));
        }, ct);
        return await packages.GetAsync(access, id, ct);
    }

    /// <summary>Schreibt ein unterbrochenes oder abgebrochenes Paket weiter; fertige Teile und was sicher auf dem Datenträger steht, bleiben.</summary>
    public async Task<TransferPackage> ResumeAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferExport);
        var row = await packages.RequireAsync(access, id, ct);
        if (!PackageService.View(row, null).Resumable) throw CommonErrors.Changed.Error();
        await folders.ResolveAsync(Path.GetDirectoryName(row.Location), ct);
        await jobs.StartAsync(async lease =>
        {
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                await tx.ExecuteOneAsync("UPDATE transfer_packages SET state = 'running', phase = 'writing', finished_at = NULL, error = NULL WHERE id = @id AND state IN ('failed', 'cancelled')", new { id });
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "package.resumed") { Target = Target(row) });
            }, ct);
            return (id, job => WriteAsync(job, row));
        }, ct);
        return await packages.GetAsync(access, id, ct);
    }

    /// <summary>Bricht das Schreiben ab.</summary>
    public Task<TransferPackage> CancelAsync(IAccess access, string id, CancellationToken ct = default) =>
        packages.CancelAsync(access, id, (tx, row) => audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "package.cancelled") { Target = Target(row) }), ct);

    /// <summary>Ein Teil zum Herunterladen; der Strom lässt sich positionieren, abgerissene Downloads gehen also weiter.</summary>
    public async Task<(string Name, Stream Content)> OpenPartAsync(IAccess access, string id, int number, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferExport);
        var row = await packages.RequireAsync(access, id, ct);
        if (!row.IsExport || row.State != "succeeded") throw CommonErrors.NotFound.Error();
        var manifest = await ManifestAsync(row, ct);
        var parts = PackageService.PartsOf(row, manifest);
        if (number < 1 || number > parts.Count) throw CommonErrors.NotFound.Error();
        return (parts[number - 1].Name, new SegmentStream(await SegmentsAsync(row, manifest, ct), (number - 1) * parts[0].Size, parts[number - 1].Size));
    }

    private async Task<(string? Folder, long? PartBytes, long? Free)> TargetAsync(ExportInput input, CancellationToken ct)
    {
        var validation = new Validation();
        if (input.PartBytes is { } size) validation.Range("partBytes", size, TransferFormat.MinPart, TransferFormat.MaxContent);
        if (input.Content == ExportContent.Missing && string.IsNullOrEmpty(input.PeerId)) validation.Add("peerId", "common.required");
        foreach (var name in input.Sources ?? [])
        {
            if (packages.Sources.All(s => s.Name != name)) validation.Add("sources", "transfer.sourceUnknown", ("name", name));
        }
        validation.ThrowIfInvalid();
        if (string.IsNullOrEmpty(input.Folder)) return (null, input.PartBytes, null);
        var folder = await folders.ResolveAsync(input.Folder, ct, input.AnyFolder);
        if (!Directory.Exists(folder)) throw TransferErrors.FolderUnavailable.Error();
        var disk = TransferFolders.Disk(folder);
        return (folder, disk.MaxFile is { } most ? Math.Min(input.PartBytes ?? most, most) : input.PartBytes, disk.Free);
    }

    /// <summary>Stellt zusammen, was hineingehört.</summary>
    private async Task<Plan> PlanAsync(IAccess access, ExportInput input, CancellationToken ct)
    {
        var receiver = string.IsNullOrEmpty(input.PeerId) ? null : await peers.GetAsync(access, input.PeerId, ct);
        var known = receiver is null ? new KnownContents(new HashSet<UpdateIdentity>(), new HashSet<string>()) : await peers.KnownAsync(receiver.Id, ct);
        var approved = await db.ReadAsync(async r =>
        {
            var ids = new HashSet<Guid>();
            foreach (var usage in usages) ids.UnionWith(await usage.WantedAsync(r));
            return ids;
        }, ct);
        var graph = await catalog.GraphAsync(ct);
        var roots = approved.Select(graph.Find).OfType<CatalogNode>().Where(n => n.IsOfferable).OrderBy(n => n.RevisionId).ToList();
        var closure = graph.Close(roots);
        // Was Microsoft inzwischen zurückgezogen hat, muss der Empfänger auch erfahren, sonst verteilt er es weiter. Dafür genügt die Beschreibung.
        var withdrawn = known.Revisions.Select(r => r.UpdateId).Distinct().Select(graph.Find).OfType<CatalogNode>().Where(n => n.IsExpired && !known.Revisions.Contains(n.Identity) && !closure.Contains(n));
        var leaveOut = input.Content == ExportContent.Missing;
        var included = closure.Nodes.Where(n => !leaveOut || !known.Revisions.Contains(n.Identity)).Concat(withdrawn).ToList();

        var own = roots.ToHashSet();
        var needed = (await catalog.FilesAsync([.. closure.Nodes.Where(n => own.Contains(n) || closure.IsBundleMember(n)).Select(n => n.RevisionId)], ct))
            .Where(f => f is { Sha256: not null, IsEncrypted: false }).DistinctBy(f => f.Sha256).OrderBy(f => f.Sha256, StringComparer.Ordinal).ToList();
        var contents = needed.Where(f => !leaveOut || !known.Files.Contains(f.Sha256!)).ToList();
        var states = await files.FileStatesAsync([.. contents.Select(f => f.Sha256!)], ct);

        var extra = new List<(string, byte[])>();
        foreach (var source in packages.Sources.Where(s => !s.Optional || input.Sources?.Contains(s.Name) == true))
        {
            if (await source.ExportAsync(access, new TransferScope([.. roots.Select(r => r.UpdateId)]), ct) is not { } bytes) continue;
            if (bytes.Length > ITransferSource.MaxBytes) throw CommonErrors.TooLarge.Error();
            extra.Add((source.Name, bytes));
        }
        return new Plan
        {
            Receiver = receiver, Updates = [.. roots.Select(r => r.UpdateId)], Sources = extra,
            Files =
            [
                .. extra.Select(s => new PackageFile(s.Item1 + ".json", s.Item2.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s.Item2)))),
                .. await MetadataAsync(included, ct),
                .. contents.Select(f => PackageManifest.Content(f.Sha256!, f.Size)),
            ],
            Assumed = new PackageBase([.. closure.Nodes.Where(n => leaveOut && known.Revisions.Contains(n.Identity)).Select(n => n.Identity.ToString())], [.. needed.Where(f => leaveOut && known.Files.Contains(f.Sha256!)).Select(f => f.Sha256!)]),
            LeftOutBytes = needed.Sum(f => f.Size) - contents.Sum(f => f.Size), MissingFiles = contents.Count(f => states.GetValueOrDefault(f.Sha256!) != ContentState.Ready),
        };
    }

    /// <summary>
    /// Größe und Prüfsumme der Metadaten stehen schon im Inhaltsspeicher. Sie dort zu lesen, erspart das Entpacken von mehreren hundert Megabyte für jede Schätzung.
    /// </summary>
    private async Task<IReadOnlyList<PackageFile>> MetadataAsync(List<CatalogNode> nodes, CancellationToken ct)
    {
        var found = new Dictionary<int, StoredRow>();
        foreach (var part in nodes.Select(n => n.RevisionId).Chunk(5000))
        {
            foreach (var row in await db.ReadAsync(r => r.QueryAsync<StoredRow>("SELECT c.revision_id, c.content_sha256, s.size FROM catalog_contents c JOIN content s ON s.sha256 = c.content_sha256 WHERE c.part = @part AND c.revision_id {INTS ids}",
                new { part = FragmentStore.Metadata, ids = JsonList.OfNumbers(part) }), ct)) found[row.RevisionId] = row;
        }
        return [.. nodes.Select(n => found.TryGetValue(n.RevisionId, out var s) ? PackageManifest.Metadata(n.Identity, s.Size, s.ContentSha256) : throw CommonErrors.Changed.Error())];
    }

    private PackageManifest Manifest(Plan plan, TransferParty sender, string id, long counter, long? partBytes) => new()
    {
        Format = "vorrat-" + TransferFormat.PackageKind, Version = TransferFormat.Version, CreatedAt = clock.Now, Sender = sender, Id = id, Counter = counter,
        Receiver = plan.Receiver is { } r ? new TransferParty(r.Name, r.Fingerprint) : null, PartBytes = partBytes, Updates = plan.Updates, Assumed = plan.Assumed, Files = plan.Files,
    };

    private async Task<PackageRow> CreateAsync(IAccess access, ExportInput input, (string? Folder, long? PartBytes, long? Free) target, ILease? lease, CancellationToken ct)
    {
        var plan = await PlanAsync(access, input, ct);
        if (plan.MissingFiles > 0) throw TransferErrors.FilesMissing.With(("count", plan.MissingFiles));
        if (plan.Files.Count == 0) throw TransferErrors.NothingToSend.Error();
        if (plan.Files.Count > TransferFormat.MaxFiles) throw CommonErrors.TooLarge.Error();
        var sender = await identity.PartyAsync(access.Actor, ct);
        var counter = await identity.NextCounterAsync(access.Actor, ct);
        var id = Ids.New(clock.Now);
        var manifest = Manifest(plan, sender, id, counter, target.PartBytes);
        var document = await identity.SignAsync(access.Actor, TransferFormat.PackageKind, TransferFormat.Write(manifest), manifest.CreatedAt, ct);
        var layout = PackageLayout.Of(document.Head().Length, manifest);
        if (layout.PartCount(target.PartBytes) > TransferFormat.MaxParts) throw new Validation().Add("partBytes", "transfer.tooManyParts", ("max", TransferFormat.MaxParts)).ToException();
        if (target.Free is { } free && free < layout.TotalBytes) throw TransferFolders.Full(layout.TotalBytes, free);

        var name = string.Create(CultureInfo.InvariantCulture, $"vorrat-{TransferFormat.Slug(sender.Name)}-{counter:000000}");
        var location = target.Folder is null ? null : Path.Combine(target.Folder, name);
        if (location is not null && (Directory.Exists(location) || File.Exists(location))) location += "-" + id[^6..]; // nie in etwas Fremdes schreiben
        var row = new PackageRow
        {
            Id = id, Direction = "export", State = location is null ? "succeeded" : "running", Phase = location is null ? null : EnumText.Of(TransferPhase.Writing), PeerId = plan.Receiver?.Id, PeerName = plan.Receiver?.Name, Counter = counter,
            Location = location, RequestedBy = access.Actor.ToRef().ToColumn(), StartedAt = clock.Now, FinishedAt = location is null ? clock.Now : null, DoneBytes = location is null ? layout.TotalBytes : 0, TotalBytes = layout.TotalBytes,
            SummaryText = VorratJson.Write(new PackageSummary { Name = name, Contents = PackageContents.Of(manifest), PackageBytes = layout.TotalBytes }),
        };
        var stored = plan.Sources.Select(s => (s.Name, Content: store.Prepare(s.Bytes))).Append((TransferFormat.PackageJson, store.Prepare(document.Json))).Append((TransferFormat.PackageSignature, store.Prepare(document.Signature))).ToList();
        await db.WriteAsync(async tx =>
        {
            if (lease is not null) await lease.AssertHeldAsync(tx);
            await PackageRow.InsertAsync(tx, row);
            foreach (var (part, bytes) in stored) await tx.ExecuteAsync("INSERT INTO transfer_contents (package_id, name, content_sha256) VALUES (@id, @part, @sha)", new { id, part, sha = await store.PutAsync(tx, bytes) });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "package.exported") { Target = Target(row), Details = new { number = counter, recipient = plan.Receiver?.Name, count = manifest.Updates.Count, bytes = layout.TotalBytes } });
            events.PublishAfter(tx, TransferTopics.Transfer, new { package = id });
        }, ct);
        return row;
    }

    private async Task WriteAsync(TransferJob job, PackageRow row)
    {
        var folder = row.Location!;
        var manifest = await ManifestAsync(row, job.Ct);
        await using var source = new SegmentStream(await SegmentsAsync(row, manifest, job.Ct));
        if (TransferFolders.IsLink(folder)) throw TransferErrors.FolderUnavailable.Error();
        Directory.CreateDirectory(folder);
        var buffer = new byte[1024 * 1024];
        long start = 0;
        foreach (var part in PackageService.PartsOf(row, manifest))
        {
            var final = Path.Combine(folder, part.Name);
            var end = start + part.Size;
            if (row.DoneBytes < end || !TransferFolders.IsPlainFile(final) || new FileInfo(final).Length != part.Size)
            {
                var temp = final + ".tmp";
                if (TransferFolders.IsLink(final) || TransferFolders.IsLink(temp)) throw TransferErrors.FolderUnavailable.Error();
                await using (var target = new FileStream(temp, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.Read, BufferSize = 0, Options = FileOptions.Asynchronous }))
                {
                    // Nur was als gesichert vermerkt ist, zählt: Dahinter kann nach einem Stromausfall Beliebiges stehen.
                    var keep = Math.Clamp(Math.Min(row.DoneBytes - start, target.Length), 0, part.Size);
                    target.SetLength(keep);
                    target.Position = keep;
                    source.Position = start + keep;
                    while (target.Position < part.Size)
                    {
                        var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, part.Size - target.Position)), job.Ct);
                        try
                        {
                            await target.WriteAsync(buffer.AsMemory(0, read), job.Ct);
                            if (!job.IsDue) continue;
                            target.Flush(flushToDisk: true); // erst sichern, dann vermerken
                        }
                        catch (IOException) when (TransferFolders.Disk(folder).Free < buffer.Length)
                        {
                            throw TransferFolders.Full(row.TotalBytes - start - target.Position, 0);
                        }
                        await job.SaveAsync(start + target.Position, null);
                    }
                    target.Flush(flushToDisk: true);
                }
                File.Move(temp, final, overwrite: true);
            }
            start = end;
            await job.SaveAsync(start, null);
        }
        var finished = await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE transfer_packages SET state = 'succeeded', phase = NULL, finished_at = @now WHERE id = @Id AND state = 'running'", new { row.Id, now = clock.Now }), job.Ct);
        if (finished == 0) throw new TransferCancelledException();
        log.LogInformation("Paket {Name} geschrieben: {Folder}, {Bytes} Bytes.", PackageService.NameOf(row), folder, row.TotalBytes);
    }

    private async Task<PackageManifest> ManifestAsync(PackageRow row, CancellationToken ct) =>
        PackageManifest.Parse(await packages.ContentAsync(row.Id, TransferFormat.PackageJson, ct) ?? throw CommonErrors.NotFound.Error());

    /// <summary>Alle Abschnitte des Archivs, beschrieben durch das gespeicherte Verzeichnis.</summary>
    private async Task<IReadOnlyList<Segment>> SegmentsAsync(PackageRow row, PackageManifest manifest, CancellationToken ct)
    {
        var json = (await packages.ContentAsync(row.Id, TransferFormat.PackageJson, ct))!;
        var signature = await packages.ContentAsync(row.Id, TransferFormat.PackageSignature, ct) ?? throw CommonErrors.NotFound.Error();
        var time = manifest.CreatedAt.ToUnixTimeSeconds();
        var key = await identity.PublicKeyAsync(Actor.System(), ct);
        var graph = await catalog.GraphAsync(ct);
        var ready = (await files.ReadyAsync([.. manifest.Files.Where(f => PackageManifest.KindOf(f) == PackageFileKind.Content).Select(f => f.Sha256)], ct)).ToDictionary(f => f.File.Sha256, f => f.Path, StringComparer.Ordinal);
        var segments = new List<Segment> { Segment.Of(new SignedDocument(TransferFormat.PackageKind, json, signature, key, time).Head()) };
        var missing = 0;
        foreach (var file in manifest.Files)
        {
            segments.Add(Segment.Of(Tar.Header(file.Name, file.Size, time)));
            switch (PackageManifest.KindOf(file))
            {
                case PackageFileKind.Metadata when graph.Find(PackageManifest.IdentityOf(file)!.Value) is { RevisionId: var number }:
                    segments.Add(new Segment(file.Size, async token => new MemoryStream(await catalog.MetadataAsync(number, token) ?? throw TransferErrors.FilesMissing.With(("count", 1)), writable: false)));
                    break;
                case PackageFileKind.Content when ready.TryGetValue(file.Sha256, out var path):
                    segments.Add(Segment.OfFile(path, file.Size));
                    break;
                case PackageFileKind.Source:
                    segments.Add(new Segment(file.Size, async token => new MemoryStream(await packages.ContentAsync(row.Id, file.Name[..^5], token) ?? throw CommonErrors.NotFound.Error(), writable: false)));
                    break;
                default:
                    missing++; // seit dem Anlegen aufgeräumt
                    break;
            }
            segments.Add(Segment.Of(new byte[Tar.Padding(file.Size)]));
        }
        if (missing > 0) throw TransferErrors.FilesMissing.With(("count", missing));
        segments.Add(Segment.Of(Tar.End));
        return segments;
    }

    private static AuditTarget Target(PackageRow row) => new("transferPackage", row.Id, PackageService.NameOf(row));

    /// <summary>Ergebnis der Zusammenstellung.</summary>
    private sealed record Plan
    {
        public required TransferPeer? Receiver { get; init; }

        public required IReadOnlyList<Guid> Updates { get; init; }

        public required IReadOnlyList<(string Name, byte[] Bytes)> Sources { get; init; }

        public required IReadOnlyList<PackageFile> Files { get; init; }

        public required PackageBase Assumed { get; init; }

        public required long LeftOutBytes { get; init; }

        public required int MissingFiles { get; init; }
    }

    private sealed class StoredRow
    {
        public int RevisionId { get; set; }
        public string ContentSha256 { get; set; } = "";
        public long Size { get; set; }
    }
}
