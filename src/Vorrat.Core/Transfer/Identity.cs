// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Vorrat.Core.Audit;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Transfer;

/// <summary>Dieser Server als Absender.</summary>
/// <param name="Name">Name der Installation.</param>
/// <param name="Fingerprint">Fingerabdruck: acht Gruppen zu fünf Ziffern, zum Vergleichen am Telefon.</param>
/// <param name="PublicKey">Öffentlicher Schlüssel (PEM).</param>
/// <param name="LastCounter">Zähler des letzten ausgegebenen Pakets.</param>
/// <param name="CreatedAt">Schlüssel angelegt.</param>
public sealed record TransferIdentityView(string Name, string Fingerprint, string PublicKey, long LastCounter, DateTimeOffset CreatedAt);

/// <summary>Schlüsselpaar dieses Servers. Es entsteht beim ersten Gebrauch; der private Teil liegt nur verschlüsselt in der Datenbank.</summary>
internal sealed class TransferIdentity(Db db, ISecretProtector secrets, ISettings settings, IAuditLog audit, Clock clock)
{
    /// <summary>Zweck der Verschlüsselung.</summary>
    public const string Purpose = "transfer.identity";

    private const string RowId = "self"; // genau eine Zeile, auch wenn zwei Knoten zugleich beginnen

    public async Task<TransferIdentityView> GetAsync(IAccess access, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.TransferExport)) access.Require(Permissions.TransferImport);
        var row = await RowAsync(access.Actor, ct);
        return new TransferIdentityView(await NameAsync(ct), row.Fingerprint, TransferKey.Pem(Convert.FromBase64String(row.PublicKey)), row.Counter, row.CreatedAt);
    }

    /// <summary>Angaben über diesen Server als Datei, damit ein anderer ihn als Absender eintragen kann.</summary>
    public async Task<(string FileName, byte[] Bytes)> CardAsync(IAccess access, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.TransferExport)) access.Require(Permissions.TransferImport);
        var sender = await PartyAsync(access.Actor, ct);
        var card = new SenderCard { Format = "vorrat-" + TransferFormat.CardKind, Version = TransferFormat.Version, CreatedAt = clock.Now, Sender = sender };
        return ($"vorrat-{TransferFormat.CardKind}-{TransferFormat.Slug(sender.Name)}{TransferFormat.Extension}", (await SignAsync(access.Actor, TransferFormat.CardKind, TransferFormat.Write(card), card.CreatedAt, ct)).File());
    }

    /// <summary>Name und Fingerabdruck für eigene Dokumente.</summary>
    public async Task<TransferParty> PartyAsync(Actor actor, CancellationToken ct) => new(await NameAsync(ct), (await RowAsync(actor, ct)).Fingerprint);

    public async Task<byte[]> PublicKeyAsync(Actor actor, CancellationToken ct) => Convert.FromBase64String((await RowAsync(actor, ct)).PublicKey);

    public async Task<SignedDocument> SignAsync(Actor actor, string kind, byte[] json, DateTimeOffset at, CancellationToken ct)
    {
        if (json.Length > TransferFormat.MaxDocument) throw CommonErrors.TooLarge.Error();
        var row = await RowAsync(actor, ct);
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(secrets.Unprotect(Purpose, row.Secret)), out _);
        return new SignedDocument(kind, json, key.SignData(json, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), Convert.FromBase64String(row.PublicKey), at.ToUnixTimeSeconds());
    }

    /// <summary>
    /// Vergibt die nächste Nummer. Scheitert danach das Ausgeben, bleibt eine Lücke; das schadet nicht, denn der Empfänger verlangt nur steigende Nummern.
    /// </summary>
    public async Task<long> NextCounterAsync(Actor actor, CancellationToken ct)
    {
        await RowAsync(actor, ct);
        return await db.WriteAsync(tx => tx.ScalarAsync<long>("UPDATE transfer_identity SET counter = counter + 1 WHERE id = @RowId RETURNING counter", new { RowId }), ct);
    }

    private async Task<string> NameAsync(CancellationToken ct) => TransferFormat.CleanName((await settings.GetAsync<GeneralSettings>(ct)).InstanceName);

    private async Task<Row> RowAsync(Actor actor, CancellationToken ct)
    {
        if (await db.ReadAsync(LoadAsync, ct) is { } known) return known;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var secret = secrets.Protect(Purpose, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        var fingerprint = TransferKey.Fingerprint(publicKey);
        return await db.WriteAsync(async tx =>
        {
            var created = await tx.ExecuteAsync("INSERT INTO transfer_identity (id, public_key, fingerprint, secret, counter, created_at) VALUES (@RowId, @key, @fingerprint, @secret, 0, @now) ON CONFLICT (id) DO NOTHING",
                new { RowId, key = Convert.ToBase64String(publicKey), fingerprint, secret, now = clock.Now });
            if (created == 1) await audit.AppendAsync(tx, actor, new AuditEntry("transfer", "transferIdentity.created") { Details = new { key = fingerprint } });
            return (await LoadAsync(tx))!;
        }, ct);
    }

    private static Task<Row?> LoadAsync(DbSession session) => session.FirstAsync<Row>("SELECT public_key, fingerprint, secret, counter, created_at FROM transfer_identity WHERE id = @RowId", new { RowId });

    private sealed class Row
    {
        public string PublicKey { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public string Secret { get; set; } = "";
        public long Counter { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }
}
