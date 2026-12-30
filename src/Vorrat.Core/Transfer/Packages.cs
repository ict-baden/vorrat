// SPDX-License-Identifier: MIT
using Vorrat.Core.Catalog;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Transfer;

/// <summary>Umfang eines Pakets.</summary>
public sealed record PackageContents
{
    /// <summary>Verlangte Updates.</summary>
    public required int Updates { get; init; }

    /// <summary>Mitgegebene Beschreibungen (Metadaten): Updates, Teile, Voraussetzungen, Kategorien.</summary>
    public required int Revisions { get; init; }

    /// <summary>Update-Dateien.</summary>
    public required int Files { get; init; }

    /// <summary>Größe der Update-Dateien.</summary>
    public required long FileBytes { get; init; }

    /// <summary>Weitere Inhalte, z. B. <c>approvals</c>. Texte: <c>transfer.source.&lt;Name&gt;</c>.</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>Beschreibungen und Dateien, die das Paket beim Empfänger voraussetzt.</summary>
    public required int Assumed { get; init; }

    internal static PackageContents Of(PackageManifest manifest)
    {
        var kinds = manifest.Files.ToLookup(PackageManifest.KindOf);
        return new PackageContents
        {
            Updates = manifest.Updates.Count, Revisions = kinds[PackageFileKind.Metadata].Count(), Files = kinds[PackageFileKind.Content].Count(), FileBytes = kinds[PackageFileKind.Content].Sum(f => f.Size),
            Sources = [.. kinds[PackageFileKind.Source].Select(f => f.Name[..^5])], Assumed = manifest.Assumed.Revisions.Count + manifest.Assumed.Files.Count,
        };
    }
}

/// <summary>Spalte <c>summary</c>.</summary>
internal sealed record PackageSummary
{
    public required string Name { get; init; }

    public required PackageContents Contents { get; init; }

    public long PackageBytes { get; init; }

    /// <summary>Neue Updates beim Einlesen.</summary>
    public int? NewUpdates { get; init; }

    public IReadOnlyList<LocalizedText> Notes { get; init; } = [];
}

/// <summary>Ein Teil eines Pakets.</summary>
/// <param name="Number">Nummer ab 1.</param>
/// <param name="Name">Dateiname.</param>
/// <param name="Size">Größe.</param>
public sealed record PackagePart(int Number, string Name, long Size);

/// <summary>Ein ausgegebenes oder eingelesenes Paket.</summary>
public sealed record TransferPackage
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name; zugleich Beginn der Dateinamen.</summary>
    public required string Name { get; init; }

    /// <summary>Richtung.</summary>
    public required TransferDirection Direction { get; init; }

    /// <summary>Zustand.</summary>
    public required TransferState State { get; init; }

    /// <summary>Abschnitt; nur solange es läuft.</summary>
    public TransferPhase? Phase { get; init; }

    /// <summary>Der andere Server.</summary>
    public NamedRef? Peer { get; init; }

    /// <summary>Nummer beim Absender.</summary>
    public long? Counter { get; init; }

    /// <summary>Ordner auf dem Server; <c>null</c> beim Herunterladen und Hochladen.</summary>
    public string? Location { get; init; }

    /// <summary>Wer es veranlasst hat.</summary>
    public PrincipalRef? RequestedBy { get; init; }

    /// <summary>Beginn.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Ende.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Erledigte Bytes; beim Einlesen zählt jedes Byte zweimal, einmal beim Prüfen und einmal beim Übernehmen.</summary>
    public required long DoneBytes { get; init; }

    /// <summary>Bytes insgesamt.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>Größe des Pakets.</summary>
    public required long PackageBytes { get; init; }

    /// <summary>Umfang.</summary>
    public required PackageContents Contents { get; init; }

    /// <summary>Beim Einlesen neu hinzugekommene Updates.</summary>
    public int? NewUpdates { get; init; }

    /// <summary>Hinweise.</summary>
    public required IReadOnlyList<LocalizedText> Notes { get; init; }

    /// <summary>Warum es scheiterte.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Das Schreiben in den Ordner lässt sich fortsetzen.</summary>
    public required bool Resumable { get; init; }

    /// <summary>Teile; nur in der Einzelansicht eines ausgegebenen Pakets.</summary>
    public IReadOnlyList<PackagePart>? Parts { get; init; }
}

/// <summary>Begleitschein zum Drucken und Abzeichnen.</summary>
public sealed record PackageNote
{
    /// <summary>Kennung des Pakets.</summary>
    public required string PackageId { get; init; }

    /// <summary>Name des Pakets.</summary>
    public required string Name { get; init; }

    /// <summary>Nummer beim Absender.</summary>
    public required long Counter { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Absender mit Fingerabdruck.</summary>
    public required TransferParty Sender { get; init; }

    /// <summary>Empfänger, falls bestimmt.</summary>
    public TransferParty? Receiver { get; init; }

    /// <summary>SHA-256 von <c>paket.json</c>: Damit ist das ganze Paket eindeutig benannt.</summary>
    public required string Checksum { get; init; }

    /// <summary>Umfang.</summary>
    public required PackageContents Contents { get; init; }

    /// <summary>Verlangte Updates.</summary>
    public required IReadOnlyList<PackageNoteUpdate> Updates { get; init; }

    /// <summary>Dateien auf dem Datenträger.</summary>
    public required IReadOnlyList<PackagePart> Parts { get; init; }

    /// <summary>Summe der Größen.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>Felder für Unterschriften. Texte: <c>transfer.signature.&lt;Wert&gt;</c>.</summary>
    public IReadOnlyList<string> Signatures { get; init; } = ["created", "carried", "imported"];
}

/// <summary>Ein Update auf dem Begleitschein.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Title">Titel; <c>null</c>, wenn es nicht mehr im Katalog ist.</param>
/// <param name="Kb">Artikelnummer.</param>
/// <param name="Severity">Schweregrad.</param>
public sealed record PackageNoteUpdate(Guid Id, string? Title, string? Kb, string? Severity);

/// <summary>Zustand eines Vorschlags aus einem Paket.</summary>
public enum SuggestionState
{
    /// <summary>Übernommen.</summary>
    Applied,

    /// <summary>Wartet auf eine Entscheidung.</summary>
    Suggested,

    /// <summary>Ein neueres Paket brachte einen neuen Vorschlag.</summary>
    Outdated,
}

/// <summary>Inhalt eines weiteren Moduls aus einem Paket.</summary>
/// <param name="Source">Quelle, z. B. <c>approvals</c>.</param>
/// <param name="State">Zustand.</param>
/// <param name="Lines">Beschreibung.</param>
public sealed record PackageSuggestion(string Source, SuggestionState State, IReadOnlyList<LocalizedText> Lines);

/// <summary>Verlauf der Übergaben, Begleitschein, Abbruch, Vorschläge.</summary>
internal sealed class PackageService(Db db, IContentStore content, IEventHub events, ICatalog catalog, IEnumerable<ITransferSource> sources, Clock clock)
{
    private const string Columns = "p.id, p.direction, p.state, p.phase, p.peer_id, p.peer_name, p.counter, p.location, p.requested_by, p.started_at, p.finished_at, p.done_bytes, p.total_bytes, p.summary AS summary_text, p.error";

    private static readonly ListDefinition List = new ListDefinition(Columns, "transfer_packages p", "p.id")
        .Time("startedAt", "p.started_at").Token("direction", "p.direction").Token("state", "p.state").Token("peer", "p.peer_id").Number("counter", "p.counter", nullable: true).DefaultSort("-startedAt");

    /// <summary>Weitere Inhalte, die ein Paket mitnehmen kann.</summary>
    public IReadOnlyList<ITransferSource> Sources { get; } = [.. sources.OrderBy(s => s.Name, StringComparer.Ordinal)];

    public async Task<Page<TransferPackage>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.TransferExport)) access.Require(Permissions.TransferImport);
        var visible = new[] { TransferDirection.Export, TransferDirection.Import }.Where(d => access.Has(PermissionOf(d))).Select(EnumText.Of);
        return (await db.ReadAsync(r => List.PageAsync<PackageRow>(r, query, "p.direction {IN visible}", new { visible = JsonList.Of(visible) }), ct)).Select(p => View(p, null));
    }

    public async Task<TransferPackage> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        var row = await RequireAsync(access, id, ct);
        return View(row, row.IsExport ? await PartsAsync(row, ct) : null);
    }

    /// <summary>Zeile, die der Aufrufer sehen darf.</summary>
    public async Task<PackageRow> RequireAsync(IAccess access, string id, CancellationToken ct)
    {
        if (!access.Has(Permissions.TransferExport)) access.Require(Permissions.TransferImport);
        var row = await db.ReadAsync(r => FindAsync(r, id), ct) ?? throw CommonErrors.NotFound.Error();
        return access.Has(PermissionOf(EnumText.Parse<TransferDirection>(row.Direction))) ? row : throw CommonErrors.NotFound.Error();
    }

    public async Task<PackageNote> NoteAsync(IAccess access, string id, string language, CancellationToken ct = default)
    {
        var row = await RequireAsync(access, id, ct);
        var json = await ContentAsync(id, TransferFormat.PackageJson, ct) ?? throw CommonErrors.NotFound.Error();
        var manifest = PackageManifest.Parse(json);
        var titles = await catalog.SummariesAsync(manifest.Updates, language, ct);
        return new PackageNote
        {
            PackageId = manifest.Id, Name = NameOf(row), Counter = manifest.Counter, CreatedAt = manifest.CreatedAt, Sender = manifest.Sender, Receiver = manifest.Receiver,
            Checksum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(json)), Contents = PackageContents.Of(manifest),
            Updates = [.. manifest.Updates.Select(u => titles.TryGetValue(u, out var t) ? new PackageNoteUpdate(u, t.Title, t.Kb, t.Severity) : new PackageNoteUpdate(u, null, null, null)).OrderBy(u => u.Title is null).ThenBy(u => u.Title, StringComparer.CurrentCulture)],
            Parts = PartsOf(row, manifest), TotalBytes = row.Summary.PackageBytes,
        };
    }

    /// <summary>
    /// Bricht einen laufenden Vorgang ab. Er merkt es innerhalb einer Sekunde. Sobald Updates in den Katalog gehen, ist es dafür zu spät: Dieser Abschnitt dauert nur
    /// kurz und soll nicht halb stehen bleiben.
    /// </summary>
    public async Task<TransferPackage> CancelAsync(IAccess access, string id, Func<DbTx, PackageRow, Task> record, CancellationToken ct = default)
    {
        await RequireAsync(access, id, ct);
        return View(await db.WriteAsync(async tx =>
        {
            var row = (await FindAsync(tx, id))!;
            if (await tx.ExecuteAsync("UPDATE transfer_packages SET state = 'cancelled', phase = NULL, finished_at = @now WHERE id = @id AND state = 'running' AND (phase IS NULL OR phase <> 'finishing')", new { id, now = clock.Now }) == 0) throw CommonErrors.Changed.Error();
            await record(tx, row);
            events.PublishAfter(tx, TransferTopics.Transfer, new { package = id });
            return (await FindAsync(tx, id))!;
        }, ct), null);
    }

    /// <summary>Weitere Inhalte eines eingelesenen Pakets: übernommene und solche, über die noch jemand entscheiden muss.</summary>
    public async Task<IReadOnlyList<PackageSuggestion>> SuggestionsAsync(IAccess access, string id, CancellationToken ct = default)
    {
        await RequireAsync(access, id, ct);
        var rows = await db.ReadAsync(r => r.QueryAsync<ContentRow>("SELECT name, content_sha256, state FROM transfer_contents WHERE package_id = @id AND state IS NOT NULL ORDER BY name", new { id }), ct);
        var sender = await db.ReadAsync(r => SenderAsync(r, id), ct);
        var result = new List<PackageSuggestion>();
        foreach (var row in rows)
        {
            var open = row.State == EnumText.Of(SuggestionState.Suggested);
            var lines = Sources.FirstOrDefault(s => s.Name == row.Name) is { } source && await content.GetAsync(row.ContentSha256, ct) is { } bytes ? await source.DescribeAsync(access, open ? sender : null, bytes, ct) : [];
            result.Add(new PackageSuggestion(row.Name, EnumText.Parse<SuggestionState>(row.State!), lines));
        }
        return result;
    }

    /// <summary>Übernimmt einen Vorschlag mit den Rechten des Aufrufers; die prüft die Quelle.</summary>
    public async Task<IReadOnlyList<LocalizedText>> ApplyAsync(IAccess access, string id, string name, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        await RequireAsync(access, id, ct);
        var source = Sources.FirstOrDefault(s => s.Name == name) ?? throw CommonErrors.NotFound.Error();
        return await db.WriteAsync(async tx =>
        {
            var row = await tx.FirstAsync<ContentRow>("SELECT name, content_sha256, state FROM transfer_contents WHERE package_id = @id AND name = @name AND state IS NOT NULL", new { id, name }) ?? throw CommonErrors.NotFound.Error();
            // Der Absender muss noch bestätigt sein: Wem das Vertrauen entzogen ist, dessen Vorschläge gelten nicht mehr.
            if (row.State != EnumText.Of(SuggestionState.Suggested) || await SenderAsync(tx, id) is not { } sender) throw CommonErrors.Changed.Error();
            await tx.ExecuteOneAsync("UPDATE transfer_contents SET state = 'applied' WHERE package_id = @id AND name = @name AND state = 'suggested'", new { id, name });
            var notes = await source.ImportAsync(tx, access, sender, await content.GetAsync(tx, row.ContentSha256) ?? throw CommonErrors.NotFound.Error());
            events.PublishAfter(tx, TransferTopics.Transfer, new { package = id });
            return notes;
        }, ct);
    }

    /// <summary>Absender eines eingelesenen Pakets, solange er bestätigt ist.</summary>
    private static Task<TransferSender?> SenderAsync(DbSession session, string id) =>
        session.FirstAsync<TransferSender>("SELECT s.fingerprint, s.name FROM transfer_packages p JOIN transfer_peers s ON s.id = p.peer_id WHERE p.id = @id AND s.trusted_at IS NOT NULL", new { id });

    /// <summary>Aufbewahrter Teil eines Pakets.</summary>
    public async Task<byte[]?> ContentAsync(string id, string name, CancellationToken ct) =>
        await db.ReadAsync(r => r.ScalarAsync<string>("SELECT content_sha256 FROM transfer_contents WHERE package_id = @id AND name = @name", new { id, name }), ct) is { } sha ? await content.GetAsync(sha, ct) : null;

    public static Task<PackageRow?> FindAsync(DbSession session, string id) => session.FirstAsync<PackageRow>($"SELECT {Columns} FROM transfer_packages p WHERE p.id = @id", new { id });

    public static IReadOnlyList<PackagePart> PartsOf(PackageRow row, PackageManifest manifest)
    {
        var size = manifest.PartBytes ?? long.MaxValue;
        var total = row.Summary.PackageBytes;
        var count = (int)((total - 1) / size + 1);
        return [.. Enumerable.Range(1, count).Select(n => new PackagePart(n, TransferFormat.PartName(NameOf(row), n, count), n < count ? size : total - (count - 1) * size))];
    }

    public static string NameOf(PackageRow row) => row.Summary.Name;

    private async Task<IReadOnlyList<PackagePart>?> PartsAsync(PackageRow row, CancellationToken ct) =>
        await ContentAsync(row.Id, TransferFormat.PackageJson, ct) is { } json ? PartsOf(row, PackageManifest.Parse(json)) : null;

    private static string PermissionOf(TransferDirection direction) => direction == TransferDirection.Export ? Permissions.TransferExport : Permissions.TransferImport;

    public static TransferPackage View(PackageRow row, IReadOnlyList<PackagePart>? parts)
    {
        var state = EnumText.Parse<TransferState>(row.State);
        return new TransferPackage
        {
            Id = row.Id, Name = NameOf(row), Direction = EnumText.Parse<TransferDirection>(row.Direction), State = state, Phase = row.Phase is null ? null : EnumText.Parse<TransferPhase>(row.Phase),
            Peer = row.PeerName is null ? null : new NamedRef(row.PeerId ?? "", row.PeerName), Counter = row.Counter, Location = row.Location, RequestedBy = PrincipalRef.FromColumn(row.RequestedBy),
            StartedAt = row.StartedAt, FinishedAt = row.FinishedAt, DoneBytes = row.DoneBytes, TotalBytes = row.TotalBytes, PackageBytes = row.Summary.PackageBytes, Contents = row.Summary.Contents, NewUpdates = row.Summary.NewUpdates,
            Notes = row.Summary.Notes, Error = VorratJson.Read<ErrorInfo>(row.Error), Resumable = row is { IsExport: true, Location: not null } && state is TransferState.Failed or TransferState.Cancelled, Parts = parts,
        };
    }

    private sealed class ContentRow
    {
        public string Name { get; set; } = "";
        public string ContentSha256 { get; set; } = "";
        public string? State { get; set; }
    }
}

/// <summary>Zeile aus <c>transfer_packages</c>.</summary>
internal sealed class PackageRow
{
    private PackageSummary? _summary;

    public string Id { get; set; } = "";
    public string Direction { get; set; } = "";
    public string State { get; set; } = "";
    public string? Phase { get; set; }
    public string? PeerId { get; set; }
    public string? PeerName { get; set; }
    public long? Counter { get; set; }
    public string? Location { get; set; }
    public string? RequestedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public long DoneBytes { get; set; }
    public long TotalBytes { get; set; }
    public string? Error { get; set; }

    /// <summary>Spalte als Text; gelesen über <see cref="Summary"/>.</summary>
    public string SummaryText { get; set; } = "";

    public PackageSummary Summary => _summary ??= VorratJson.Read<PackageSummary>(SummaryText)!;

    public bool IsExport => Direction == "export";

    /// <summary>Legt die Zeile an.</summary>
    public static Task InsertAsync(DbTx tx, PackageRow row) => tx.ExecuteAsync(
        """
        INSERT INTO transfer_packages (id, direction, state, phase, peer_id, peer_name, counter, location, requested_by, started_at, finished_at, done_bytes, total_bytes, summary)
        VALUES (@Id, @Direction, @State, @Phase, @PeerId, @PeerName, @Counter, @Location, @RequestedBy, @StartedAt, @FinishedAt, @DoneBytes, @TotalBytes, @SummaryText)
        """, row);
}
