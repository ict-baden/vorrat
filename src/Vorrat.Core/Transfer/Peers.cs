// SPDX-License-Identifier: MIT
using Vorrat.Core.Audit;
using Vorrat.Core.Catalog;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Transfer;

/// <summary>Ein anderer Server, als Absender oder Empfänger von Paketen.</summary>
public sealed record TransferPeer
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name; zuerst der, den er selbst nennt.</summary>
    public required string Name { get; init; }

    /// <summary>Fingerabdruck seines Schlüssels.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Als Absender bestätigt: Seine Pakete werden eingelesen.</summary>
    public required bool Trusted { get; init; }

    /// <summary>Wann bestätigt.</summary>
    public DateTimeOffset? TrustedAt { get; init; }

    /// <summary>Von wem.</summary>
    public PrincipalRef? TrustedBy { get; init; }

    /// <summary>Freigaben aus seinen Paketen gelten ohne Rückfrage; sonst sind sie Vorschläge.</summary>
    public required bool AcceptApprovals { get; init; }

    /// <summary>Nummer des letzten von ihm eingelesenen Pakets; 0 ohne.</summary>
    public required long LastImported { get; init; }

    /// <summary>Nummer des letzten für ihn ausgegebenen Pakets; <c>null</c> ohne.</summary>
    public long? LastExported { get; init; }

    /// <summary>Stand seiner Bestandsliste, nach seiner Uhr.</summary>
    public DateTimeOffset? InventoryAt { get; init; }

    /// <summary>Eingetragen.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung für Änderungen.</summary>
    public required int Version { get; init; }
}

/// <summary>Änderung eines anderen Servers.</summary>
public sealed record TransferPeerUpdate
{
    /// <summary>Neuer Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Freigaben ohne Rückfrage übernehmen; verlangt zusätzlich die Rechte zum Freigeben und Ablehnen.</summary>
    public Optional<bool> AcceptApprovals { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Bestätigung eines Absenders.</summary>
/// <param name="Fingerprint">Der verglichene Fingerabdruck; Leerzeichen zählen nicht.</param>
public sealed record TrustInput(string? Fingerprint);

/// <summary>Was ein Empfänger schon hat.</summary>
internal sealed record KnownContents(IReadOnlySet<UpdateIdentity> Revisions, IReadOnlySet<string> Files);

/// <summary>Andere Server: eintragen, bestätigen, Vertrauen zurücknehmen; dazu Bestandslisten in beide Richtungen.</summary>
internal sealed class PeerService(Db db, IAuditLog audit, IEventHub events, IContentStore content, TransferIdentity identity, ICatalog catalog, IContentFiles files, Clock clock)
{
    private const string Select = """
        SELECT p.id, p.name, p.public_key, p.fingerprint, p.trusted_at, p.trusted_by, p.last_counter, p.inventory_sha256, p.inventory_at, p.inventory_received_at, p.accept_approvals, p.created_at, p.version,
            (SELECT MAX(o.counter) FROM transfer_packages o WHERE o.peer_id = p.id AND o.direction = 'export' AND o.state = 'succeeded') AS last_exported
        FROM transfer_peers p
        """;

    public async Task<IReadOnlyList<TransferPeer>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        RequireAny(access);
        return [.. (await db.ReadAsync(r => r.QueryAsync<PeerRow>($"{Select} ORDER BY p.name, p.id"), ct)).Select(View)];
    }

    public async Task<TransferPeer> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        RequireAny(access);
        return View(await db.ReadAsync(r => FindAsync(r, id), ct) ?? throw CommonErrors.NotFound.Error());
    }

    /// <summary>
    /// Nimmt eine Datei eines anderen Servers an: Absenderangaben oder Bestandsliste. Trägt ihn ein, falls er neu ist, aber bestätigt ihn nicht. Eine Bestandsliste ersetzt
    /// die vorige, wenn sie neuer ist; unterschrieben hat sie derselbe Schlüssel.
    /// </summary>
    public async Task<TransferPeer> AddAsync(IAccess access, byte[] file, CancellationToken ct = default)
    {
        RequireAny(access);
        SignedDocument document;
        try
        {
            document = await SignedDocument.ReadAsync(new MemoryStream(file, writable: false), [TransferFormat.CardKind, TransferFormat.InventoryKind], ct);
        }
        catch (EndOfStreamException)
        {
            throw TransferErrors.Unreadable.Error();
        }
        var inventory = document.Kind == TransferFormat.InventoryKind ? document.Checked(TransferFormat.Read<Inventory>(document.Json, document.Kind)) : null;
        if (inventory is not null && !(inventory.Revisions.All(r => TransferFormat.TryIdentity(r, out _)) && inventory.Files.All(TransferFormat.IsSha256))) throw TransferErrors.Unreadable.Error();
        var sender = inventory?.Sender ?? document.Checked(TransferFormat.Read<SenderCard>(document.Json, document.Kind)).Sender;
        var stored = inventory is null ? null : content.Prepare(document.Json);
        return View(await db.WriteAsync(async tx =>
        {
            var (peer, isNew) = await EnsureAsync(tx, document.PublicKey, sender.Name);
            if (stored is not null)
            {
                if (peer.InventoryAt >= inventory!.CreatedAt) throw TransferErrors.InventoryOutdated.Error();
                await tx.ExecuteOneAsync("UPDATE transfer_peers SET inventory_sha256 = @sha, inventory_at = @at, inventory_received_at = @now, updated_at = @now, version = version + 1 WHERE id = @Id",
                    new { peer.Id, sha = await content.PutAsync(tx, stored), at = inventory.CreatedAt, now = clock.Now });
            }
            if (isNew || stored is not null)
            {
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", isNew ? "transferPeer.created" : "transferPeer.updated") { Target = Target(peer), Details = new { key = peer.Fingerprint, count = inventory?.Files.Count } });
                Changed(tx, peer.Id);
            }
            return (await FindAsync(tx, peer.Id))!;
        }, ct));
    }

    /// <summary>Bestätigt einen Absender, nachdem jemand den Fingerabdruck mit der Anzeige auf dem anderen Server verglichen hat.</summary>
    public async Task<TransferPeer> TrustAsync(IAccess access, string id, TrustInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        return View(await db.WriteAsync(async tx =>
        {
            var peer = await FindAsync(tx, id) ?? throw CommonErrors.NotFound.Error();
            if (Digits(input.Fingerprint) != Digits(peer.Fingerprint)) throw new Validation().Add("fingerprint", string.IsNullOrWhiteSpace(input.Fingerprint) ? "common.required" : "transfer.fingerprintWrong").ToException();
            if (peer.TrustedAt is not null) return peer;
            await tx.ExecuteOneAsync("UPDATE transfer_peers SET trusted_at = @now, trusted_by = @by, updated_at = @now, version = version + 1 WHERE id = @id", new { id, now = clock.Now, by = access.Actor.ToRef().ToColumn() });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "transferPeer.trusted") { Target = Target(peer), Details = new { key = peer.Fingerprint } });
            Changed(tx, id);
            return (await FindAsync(tx, id))!;
        }, ct));
    }

    /// <summary>
    /// Nimmt das Vertrauen zurück, auch die Erlaubnis für Freigaben. Schon Übernommenes bleibt; ein gerade laufendes Einlesen wird nicht mehr gültig.
    /// </summary>
    public async Task<TransferPeer> RevokeAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        return View(await db.WriteAsync(async tx =>
        {
            var peer = await FindAsync(tx, id) ?? throw CommonErrors.NotFound.Error();
            if (peer.TrustedAt is null) return peer;
            await tx.ExecuteOneAsync("UPDATE transfer_peers SET trusted_at = NULL, trusted_by = NULL, accept_approvals = 0, updated_at = @now, version = version + 1 WHERE id = @id", new { id, now = clock.Now });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "transferPeer.revoked") { Target = Target(peer), Details = new { key = peer.Fingerprint } });
            Changed(tx, id);
            return (await FindAsync(tx, id))!;
        }, ct));
    }

    public async Task<TransferPeer> UpdateAsync(IAccess access, string id, TransferPeerUpdate input, int version, CancellationToken ct = default)
    {
        if (input.AcceptApprovals.HasValue)
        {
            // Wer das einschaltet, gibt im Voraus frei und lehnt im Voraus ab. Das Recht zum Einlesen allein darf dazu nicht reichen.
            access.Require(Permissions.TransferImport);
            access.Require(Permissions.UpdatesApprove);
            access.Require(Permissions.UpdatesDecline);
        }
        RequireAny(access);
        var validation = new Validation();
        var name = input.Name.HasValue ? validation.Required("name", input.Name.Value, 100) : null;
        validation.ThrowIfInvalid();
        return View(await db.WriteAsync(async tx =>
        {
            var peer = await FindAsync(tx, id) ?? throw CommonErrors.NotFound.Error();
            if (peer.Version != version) throw CommonErrors.Changed.With(("version", peer.Version));
            var accept = input.AcceptApprovals.Or(peer.AcceptApprovals);
            if (accept && peer.TrustedAt is null) throw new Validation().Add("acceptApprovals", "transfer.trustFirst").ToException();
            var changes = new AuditChanges().Add("name", peer.Name, name ?? peer.Name).Add("acceptApprovals", peer.AcceptApprovals, accept);
            if (!changes.Any) return peer;
            await tx.ExecuteOneAsync("UPDATE transfer_peers SET name = @name, accept_approvals = @accept, updated_at = @now, version = version + 1 WHERE id = @id AND version = @version", new { id, version, name = name ?? peer.Name, accept, now = clock.Now });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "transferPeer.updated") { Target = Target(peer), Changes = changes.Items });
            Changed(tx, id);
            return (await FindAsync(tx, id))!;
        }, ct));
    }

    /// <summary>
    /// Entfernt einen Server. Bestätigte erst nach dem Zurücknehmen: Mit der Zeile verschwindet auch die Nummer des letzten Pakets, und ein später neu bestätigter
    /// Absender könnte alte Pakete noch einmal schicken.
    /// </summary>
    public async Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        await db.WriteAsync(async tx =>
        {
            var peer = await FindAsync(tx, id) ?? throw CommonErrors.NotFound.Error();
            if (peer.Version != version) throw CommonErrors.Changed.With(("version", peer.Version));
            if (peer.TrustedAt is not null) throw CommonErrors.InUse.Error();
            await tx.ExecuteOneAsync("DELETE FROM transfer_peers WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "transferPeer.deleted") { Target = Target(peer), Details = new { key = peer.Fingerprint } });
            Changed(tx, id);
        }, ct);
    }

    /// <summary>Bestandsliste dieses Servers: gültige und ältere Revisionen und alle vollständigen Dateien.</summary>
    public async Task<(string FileName, byte[] Bytes)> InventoryAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.TransferImport);
        var graph = await catalog.GraphAsync(ct);
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in graph.Nodes.Select(n => n.RevisionId).Chunk(5000)) all.UnionWith((await catalog.FilesAsync(part, ct)).Where(f => f.Sha256 is not null).Select(f => f.Sha256!));
        var ready = new List<string>();
        foreach (var part in all.Chunk(5000)) ready.AddRange((await files.FileStatesAsync(part, ct)).Where(f => f.Value == ContentState.Ready).Select(f => f.Key));
        var inventory = new Inventory
        {
            Format = "vorrat-" + TransferFormat.InventoryKind, Version = TransferFormat.Version, CreatedAt = clock.Now, Sender = await identity.PartyAsync(access.Actor, ct),
            Revisions = [.. graph.Nodes.Select(n => n.Identity.ToString()).Order(StringComparer.Ordinal)], Files = [.. ready.Order(StringComparer.Ordinal)],
        };
        var document = await identity.SignAsync(access.Actor, TransferFormat.InventoryKind, TransferFormat.Write(inventory), inventory.CreatedAt, ct);
        return ($"vorrat-{TransferFormat.InventoryKind}-{TransferFormat.Slug(inventory.Sender.Name)}{TransferFormat.Extension}", document.File());
    }

    /// <summary>
    /// Was der Empfänger hat: seine Bestandsliste und alles, was seit ihrem Eintreffen für ihn ausgegeben wurde. Kam ein solches Paket nie an, weist er das nächste mit
    /// <see cref="TransferErrors.BaseMissing"/> ab.
    /// </summary>
    public async Task<KnownContents> KnownAsync(string peerId, CancellationToken ct)
    {
        var revisions = new HashSet<UpdateIdentity>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var (peer, sent) = await db.ReadAsync(async r =>
        {
            var peer = await FindAsync(r, peerId) ?? throw CommonErrors.NotFound.Error();
            return (peer, await r.QueryAsync<string>(
                """
                SELECT c.content_sha256 FROM transfer_packages p JOIN transfer_contents c ON c.package_id = p.id AND c.name = @name
                WHERE p.peer_id = @peerId AND p.direction = 'export' AND p.state = 'succeeded' AND p.started_at > @since
                """, new { peerId, name = TransferFormat.PackageJson, since = peer.InventoryReceivedAt ?? DateTimeOffset.UnixEpoch }));
        }, ct);
        if (peer.InventorySha256 is not null && await content.GetAsync(peer.InventorySha256, ct) is { } list)
        {
            var inventory = TransferFormat.Read<Inventory>(list, TransferFormat.InventoryKind);
            Add(inventory.Revisions, inventory.Files);
        }
        foreach (var sha in sent)
        {
            if (await content.GetAsync(sha, ct) is not { } json) continue;
            var manifest = PackageManifest.Parse(json);
            Add(manifest.Assumed.Revisions, manifest.Assumed.Files);
            revisions.UnionWith(manifest.Files.Select(PackageManifest.IdentityOf).OfType<UpdateIdentity>());
            known.UnionWith(manifest.Files.Where(f => PackageManifest.KindOf(f) == PackageFileKind.Content).Select(f => f.Sha256));
        }
        return new KnownContents(revisions, known);

        void Add(IEnumerable<string> identities, IEnumerable<string> hashes)
        {
            foreach (var text in identities)
            {
                if (TransferFormat.TryIdentity(text, out var one)) revisions.Add(one);
            }
            known.UnionWith(hashes);
        }
    }

    /// <summary>Server zu einem Schlüssel; legt ihn unbestätigt an, wenn er neu ist.</summary>
    public async Task<(PeerRow Peer, bool IsNew)> EnsureAsync(DbTx tx, byte[] publicKey, string name)
    {
        var key = Convert.ToBase64String(publicKey);
        var fingerprint = TransferKey.Fingerprint(publicKey);
        var created = await tx.ExecuteAsync(
            """
            INSERT INTO transfer_peers (id, name, public_key, fingerprint, last_counter, created_at, updated_at, version) VALUES (@id, @name, @key, @fingerprint, 0, @now, @now, 1)
            ON CONFLICT (fingerprint) DO NOTHING
            """, new { id = Ids.New(clock.Now), name = TransferFormat.CleanName(name), key, fingerprint, now = clock.Now });
        var peer = await tx.FirstAsync<PeerRow>($"{Select} WHERE p.fingerprint = @fingerprint", new { fingerprint });
        // Der Fingerabdruck ist gekürzt; vertraut wird immer dem ganzen Schlüssel.
        return peer!.PublicKey == key ? (peer, created == 1) : throw TransferErrors.SignatureInvalid.Error();
    }

    /// <summary>Trägt den Absender eines Pakets ein, damit ihn jemand bestätigen kann.</summary>
    public Task<PeerRow> RegisterAsync(IAccess access, SignedDocument document, string name, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        var (peer, isNew) = await EnsureAsync(tx, document.PublicKey, name);
        if (!isNew) return peer;
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("transfer", "transferPeer.created") { Target = Target(peer), Details = new { key = peer.Fingerprint } });
        Changed(tx, peer.Id);
        return peer;
    }, ct);

    public static Task<PeerRow?> FindAsync(DbSession session, string id) => session.FirstAsync<PeerRow>($"{Select} WHERE p.id = @id", new { id });

    private void Changed(DbTx tx, string id) => events.PublishAfter(tx, TransferTopics.Transfer, new { peer = id });

    private static AuditTarget Target(PeerRow peer) => new("transferPeer", peer.Id, peer.Name);

    private static string Digits(string? text) => new([.. (text ?? "").Where(char.IsAsciiDigit)]);

    private static void RequireAny(IAccess access)
    {
        if (!access.Has(Permissions.TransferExport)) access.Require(Permissions.TransferImport);
    }

    private static TransferPeer View(PeerRow p) => new()
    {
        Id = p.Id, Name = p.Name, Fingerprint = p.Fingerprint, Trusted = p.TrustedAt is not null, TrustedAt = p.TrustedAt, TrustedBy = PrincipalRef.FromColumn(p.TrustedBy), AcceptApprovals = p.AcceptApprovals,
        LastImported = p.LastCounter, LastExported = p.LastExported, InventoryAt = p.InventoryAt, CreatedAt = p.CreatedAt, Version = p.Version,
    };

    internal sealed class PeerRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string PublicKey { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public DateTimeOffset? TrustedAt { get; set; }
        public string? TrustedBy { get; set; }
        public long LastCounter { get; set; }
        public string? InventorySha256 { get; set; }
        public DateTimeOffset? InventoryAt { get; set; }
        public DateTimeOffset? InventoryReceivedAt { get; set; }
        public bool AcceptApprovals { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public int Version { get; set; }
        public long? LastExported { get; set; }
    }
}
