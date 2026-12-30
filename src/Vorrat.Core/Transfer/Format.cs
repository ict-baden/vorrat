// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vorrat.Core.Data;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Transfer;

/// <summary>Feste Namen und Grenzen des Paketformats (docs/transfer-format.md).</summary>
internal static partial class TransferFormat
{
    public const int Version = 1;
    public const string Extension = ".vorrat";
    public const string PackageKind = "paket";
    public const string InventoryKind = "bestand";
    public const string CardKind = "absender";
    public const string PackageJson = PackageKind + ".json";
    public const string PackageSignature = PackageKind + ".sig";
    public const string KeyFile = "absender.pem";
    public const string MetadataFolder = "metadaten/";
    public const string ContentFolder = "dateien/";

    /// <summary>Größtes unterschriebenes Verzeichnis: Es liegt beim Prüfen im Speicher.</summary>
    public const int MaxDocument = 32 * 1024 * 1024;

    public const int MaxFiles = 100_000;

    /// <summary>Größtes Update-XML; die größten echten haben rund 90 MB.</summary>
    public const long MaxMetadata = 256L * 1024 * 1024;

    public const long MaxContent = 1L << 40;

    public const int MaxParts = 999;

    /// <summary>Kleinster Teil.</summary>
    public const long MinPart = 1024 * 1024;

    /// <summary>Größte Datei auf FAT32.</summary>
    public const long Fat32Limit = uint.MaxValue;

    private static readonly JsonSerializerOptions Json = Options();

    /// <summary>Verzeichnis als Text: alle Dateien am Ende, jede in einer eigenen Zeile, damit sich die Liste auch ohne besonderes Programm prüfen lässt.</summary>
    public static byte[] Write(PackageManifest manifest)
    {
        var head = JsonSerializer.Serialize(manifest with { Files = [] }, Json);
        var text = new StringBuilder(head, 0, head.Length - "[]}".Length, head.Length + manifest.Files.Count * 170).Append("[\n");
        for (var i = 0; i < manifest.Files.Count; i++) text.Append(JsonSerializer.Serialize(manifest.Files[i], Json)).Append(i + 1 < manifest.Files.Count ? ",\n" : "\n");
        return Encoding.UTF8.GetBytes(text.Append("]}\n").ToString());
    }

    public static byte[] Write<T>(T document) => JsonSerializer.SerializeToUtf8Bytes(document, Json);

    /// <summary>Liest ein Verzeichnis und prüft Fassung und Aufbau; alles Falsche ergibt <see cref="TransferErrors.Unreadable"/>.</summary>
    public static T Read<T>(byte[] json, string kind) where T : TransferDocument
    {
        try
        {
            var document = JsonSerializer.Deserialize<T>(json, Json);
            if (document is not null && document.Format == "vorrat-" + kind && document.Version == Version && document.CreatedAt.ToUnixTimeSeconds() is >= 0 and < 1L << 33) return document;
        }
        catch (JsonException)
        {
            // unten einheitlich gemeldet
        }
        throw TransferErrors.Unreadable.Error();
    }

    public static bool TryIdentity(string? text, out UpdateIdentity identity)
    {
        identity = default;
        if (text is not { Length: > 37 and <= 47 } || text[36] != '.' || !Guid.TryParseExact(text[..36], "D", out var id) || !int.TryParse(text[37..], NumberStyles.None, CultureInfo.InvariantCulture, out var revision)) return false;
        identity = new UpdateIdentity(id, revision);
        return identity.ToString() == text; // nur eine Schreibweise, sonst gäbe es denselben Eintrag doppelt
    }

    public static bool IsSha256(string? text) => text is { Length: 64 } && text.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>Name aus einem fremden Paket oder für einen Dateinamen: kurz und ohne Steuerzeichen.</summary>
    public static string CleanName(string? text)
    {
        var clean = new string([.. (text ?? "").Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)]).Trim();
        return clean.Length == 0 ? "?" : Operations.TextLimit.Cut(clean, 100)!;
    }

    /// <summary>Teil eines Dateinamens: nur Kleinbuchstaben, Ziffern und Striche.</summary>
    public static string Slug(string name)
    {
        var text = SlugPattern().Replace(name.ToLowerInvariant().Replace("ä", "ae", StringComparison.Ordinal).Replace("ö", "oe", StringComparison.Ordinal).Replace("ü", "ue", StringComparison.Ordinal).Replace("ß", "ss", StringComparison.Ordinal), "-");
        text = (text.Length > 30 ? text[..30] : text).Trim('-');
        return text.Length == 0 ? "server" : text;
    }

    /// <summary>Namen der Teile; ein einzelner trägt keine Nummer.</summary>
    public static string PartName(string name, int number, int count) => count == 1 ? name + Extension : string.Create(CultureInfo.InvariantCulture, $"{name}.{number:000}{Extension}");

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugPattern();

    /// <summary>Dateiname eines Pakets: Name und bei mehreren Teilen die Nummer.</summary>
    [GeneratedRegex(@"^(?<name>[A-Za-z0-9][A-Za-z0-9._ ()-]{0,100}?)(\.(?<number>[0-9]{3}))?\.vorrat$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex PartPattern();

    /// <summary>Inhalt eines weiteren Moduls.</summary>
    [GeneratedRegex(@"^(?<name>[a-z][A-Za-z0-9]{0,39})\.json$", RegexOptions.CultureInvariant)]
    public static partial Regex SourcePattern();

    private static JsonSerializerOptions Options()
    {
        var options = new JsonSerializerOptions(VorratJson.Column) { RespectNullableAnnotations = true, AllowDuplicateProperties = false, MaxDepth = 8 };
        options.MakeReadOnly();
        return options;
    }
}

/// <summary>Was jedes unterschriebene Dokument enthält. <see cref="Format"/> ist mit unterschrieben: Eine Bestandsliste lässt sich nie als Paket ausgeben.</summary>
internal abstract record TransferDocument
{
    [System.Text.Json.Serialization.JsonPropertyOrder(-10)]
    public required string Format { get; init; }

    [System.Text.Json.Serialization.JsonPropertyOrder(-9)]
    public required int Version { get; init; }

    [System.Text.Json.Serialization.JsonPropertyOrder(-8)]
    public required DateTimeOffset CreatedAt { get; init; }

    [System.Text.Json.Serialization.JsonPropertyOrder(-7)]
    public required TransferParty Sender { get; init; }
}

/// <summary>Ein Server in einem Paket.</summary>
/// <param name="Name">Sein Name.</param>
/// <param name="Fingerprint">Fingerabdruck seines Schlüssels.</param>
public sealed record TransferParty(string Name, string Fingerprint);

/// <summary>Angaben eines Servers über sich selbst.</summary>
internal sealed record SenderCard : TransferDocument;

/// <summary>Bestandsliste des Empfängers.</summary>
internal sealed record Inventory : TransferDocument
{
    /// <summary>Vorhandene Revisionen als <c>Kennung.Revision</c>.</summary>
    public required IReadOnlyList<string> Revisions { get; init; }

    /// <summary>Vorhandene Dateien (SHA-256).</summary>
    public required IReadOnlyList<string> Files { get; init; }
}

/// <summary>Was ein Paket beim Empfänger voraussetzt.</summary>
internal sealed record PackageBase(IReadOnlyList<string> Revisions, IReadOnlyList<string> Files);

/// <summary>Eine Datei im Paket.</summary>
internal sealed record PackageFile(string Name, long Size, string Sha256);

/// <summary>Art einer Datei im Paket; folgt aus ihrem Namen.</summary>
internal enum PackageFileKind
{
    Source,
    Metadata,
    Content,
}

/// <summary>Inhalt von <c>paket.json</c>.</summary>
internal sealed record PackageManifest : TransferDocument
{
    public required string Id { get; init; }

    public required long Counter { get; init; }

    public TransferParty? Receiver { get; init; }

    /// <summary>Größe eines Teils; <c>null</c> bei einer einzigen Datei.</summary>
    public long? PartBytes { get; init; }

    /// <summary>Verlangte Updates.</summary>
    public required IReadOnlyList<Guid> Updates { get; init; }

    public required PackageBase Assumed { get; init; }

    /// <summary>Dateien in ihrer Reihenfolge im Archiv. Muss die letzte Eigenschaft sein, siehe <see cref="TransferFormat.Write(PackageManifest)"/>.</summary>
    [System.Text.Json.Serialization.JsonPropertyOrder(100)]
    public required IReadOnlyList<PackageFile> Files { get; init; }

    /// <summary>Liest das Verzeichnis eines fremden Pakets. Danach sind alle Namen eindeutig, aus der erlaubten Form und alle Größen in ihren Grenzen.</summary>
    public static PackageManifest Parse(byte[] json)
    {
        var manifest = TransferFormat.Read<PackageManifest>(json, TransferFormat.PackageKind);
        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        var ok = Ids.IsValid(manifest.Id) && manifest.Counter is > 0 and < 1L << 53 && manifest.PartBytes is null or >= TransferFormat.MinPart
            && manifest.Files.Count <= TransferFormat.MaxFiles && manifest.Updates.Count <= TransferFormat.MaxFiles
            && manifest.Assumed.Revisions.Count <= TransferFormat.MaxFiles && manifest.Assumed.Files.Count <= TransferFormat.MaxFiles
            && manifest.Assumed.Revisions.All(r => TransferFormat.TryIdentity(r, out _)) && manifest.Assumed.Files.All(TransferFormat.IsSha256);
        foreach (var file in manifest.Files)
        {
            if (!ok) break;
            ok = file is { Name: not null } && TransferFormat.IsSha256(file.Sha256) && names.Add(file.Name) && file.Size >= 0 && file.Size <= MaxSize(file) && (total += file.Size) <= TransferFormat.MaxContent * 16;
        }
        return ok ? manifest : throw TransferErrors.Unreadable.Error();
    }

    /// <summary>Art einer Datei; <c>null</c>, wenn der Name keine der drei erlaubten Formen hat.</summary>
    public static PackageFileKind? KindOf(PackageFile file) => file.Name switch
    {
        _ when file.Name.StartsWith(TransferFormat.MetadataFolder, StringComparison.Ordinal) => IdentityOf(file) is null ? null : PackageFileKind.Metadata,
        _ when file.Name.StartsWith(TransferFormat.ContentFolder, StringComparison.Ordinal) => file.Name.AsSpan(TransferFormat.ContentFolder.Length).SequenceEqual(file.Sha256) ? PackageFileKind.Content : null,
        TransferFormat.PackageJson or TransferFormat.InventoryKind + ".json" or TransferFormat.CardKind + ".json" => null,
        _ => TransferFormat.SourcePattern().IsMatch(file.Name) ? PackageFileKind.Source : null,
    };

    public static UpdateIdentity? IdentityOf(PackageFile file) =>
        file.Name.EndsWith(".xml", StringComparison.Ordinal) && file.Name.Length > TransferFormat.MetadataFolder.Length + 4 && TransferFormat.TryIdentity(file.Name[TransferFormat.MetadataFolder.Length..^4], out var identity) ? identity : null;

    public static PackageFile Metadata(UpdateIdentity identity, long size, string sha256) => new($"{TransferFormat.MetadataFolder}{identity}.xml", size, sha256);

    public static PackageFile Content(string sha256, long size) => new(TransferFormat.ContentFolder + sha256, size, sha256);

    private static long MaxSize(PackageFile file) => KindOf(file) switch
    {
        PackageFileKind.Source => ITransferSource.MaxBytes,
        PackageFileKind.Metadata => TransferFormat.MaxMetadata,
        PackageFileKind.Content => TransferFormat.MaxContent,
        _ => -1,
    };
}

/// <summary>Lage aller Dateien im Archiv. Sie folgt allein aus dem unterschriebenen Verzeichnis, nicht aus dem Archiv selbst.</summary>
internal sealed class PackageLayout
{
    private PackageLayout(long[] offsets, long total)
    {
        Offsets = offsets;
        TotalBytes = total;
    }

    /// <summary>Beginn des Inhalts je Datei; davor steht ihr Kopfblock.</summary>
    public IReadOnlyList<long> Offsets { get; }

    /// <summary>Größe des ganzen Archivs.</summary>
    public long TotalBytes { get; }

    public static PackageLayout Of(long headBytes, PackageManifest manifest)
    {
        var offsets = new long[manifest.Files.Count];
        var at = headBytes;
        for (var i = 0; i < offsets.Length; i++)
        {
            offsets[i] = at + Tar.Block;
            at = checked(at + Tar.Span(manifest.Files[i].Size));
        }
        return new PackageLayout(offsets, at + Tar.End.Length);
    }

    /// <summary>Zahl der Teile.</summary>
    public long PartCount(long? partBytes) => partBytes is not { } size ? 1 : (TotalBytes + size - 1) / size;

    /// <summary>Anfang und Länge eines Teils, gezählt ab 1.</summary>
    public (long Start, long Length) Part(int number, long? partBytes)
    {
        var size = partBytes ?? TotalBytes;
        var start = (number - 1) * size;
        return (start, Math.Min(size, TotalBytes - start));
    }
}

/// <summary>Öffentlicher Schlüssel eines Servers (ECDSA P-256).</summary>
internal static class TransferKey
{
    /// <summary>Beginn jedes SubjectPublicKeyInfo auf P-256; dahinter stehen 64 Byte Punkt.</summary>
    private static ReadOnlySpan<byte> Prefix => [0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01, 0x06, 0x08, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04];

    /// <summary>
    /// Fingerabdruck: die ersten 16 Byte des SHA-256 als acht Zahlen mit fünf Ziffern. Zahlen lassen sich am Telefon in jeder Sprache vorlesen und nicht
    /// verwechseln wie „B“ und „D“.
    /// </summary>
    public static string Fingerprint(ReadOnlySpan<byte> publicKey)
    {
        var hash = SHA256.HashData(publicKey);
        return string.Join(' ', Enumerable.Range(0, 8).Select(i => BinaryPrimitives.ReadUInt16BigEndian(hash.AsSpan(2 * i)).ToString("00000", CultureInfo.InvariantCulture)));
    }

    public static string Pem(byte[] publicKey) => PemEncoding.WriteString("PUBLIC KEY", publicKey) + "\n";

    /// <summary>Liest <c>absender.pem</c>; nur P-256 in genau der Schreibweise von <see cref="Pem"/>.</summary>
    public static byte[]? Parse(byte[] pem)
    {
        var text = Encoding.ASCII.GetString(pem);
        if (!PemEncoding.TryFind(text, out var fields) || !text[fields.Label].Equals("PUBLIC KEY", StringComparison.Ordinal)) return null;
        var key = new byte[fields.DecodedDataLength];
        if (!Convert.TryFromBase64String(text[fields.Base64Data], key, out var length) || length != Prefix.Length + 64 || !key.AsSpan().StartsWith(Prefix)) return null;
        return Pem(key) == text ? key : null;
    }

    public static bool Verify(byte[] publicKey, byte[] document, byte[] signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(document, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false; // Punkt nicht auf der Kurve oder Unterschrift ohne Form
        }
    }
}

/// <summary>Ein unterschriebenes Dokument mit seinem Schlüssel: der Anfang jedes Pakets, zugleich eine ganze Datei bei Bestandsliste und Absenderangaben.</summary>
internal sealed record SignedDocument(string Kind, byte[] Json, byte[] Signature, byte[] PublicKey, long UnixSeconds)
{
    private const int MaxSignature = 80;
    private const int MaxKey = 400;

    /// <summary>Drei Einträge am Anfang des Archivs.</summary>
    public byte[] Head()
    {
        var output = new MemoryStream();
        foreach (var (name, bytes) in new[] { (Kind + ".json", Json), (Kind + ".sig", Signature), (TransferFormat.KeyFile, Encoding.ASCII.GetBytes(TransferKey.Pem(PublicKey))) })
        {
            output.Write(Tar.Header(name, bytes.Length, UnixSeconds));
            output.Write(bytes);
            output.Write(new byte[Tar.Padding(bytes.Length)]);
        }
        return output.ToArray();
    }

    /// <summary>Ganze Datei ohne weiteren Inhalt.</summary>
    public byte[] File() => [.. Head(), .. Tar.End];

    public string Fingerprint => TransferKey.Fingerprint(PublicKey);

    /// <summary>Liest den Anfang und prüft die Unterschrift mit dem beiliegenden Schlüssel. Wem der Schlüssel gehört, ist damit noch nicht gesagt.</summary>
    public static async Task<SignedDocument> ReadAsync(Stream stream, IReadOnlyList<string> kinds, CancellationToken ct)
    {
        var (name, json, time) = await EntryAsync(stream, TransferFormat.MaxDocument, ct);
        var kind = kinds.FirstOrDefault(k => name == k + ".json") ?? throw TransferErrors.Unreadable.Error();
        var (signatureName, signature, _) = await EntryAsync(stream, MaxSignature, ct);
        var (keyName, pem, _) = await EntryAsync(stream, MaxKey, ct);
        if (signatureName != kind + ".sig" || keyName != TransferFormat.KeyFile) throw TransferErrors.Unreadable.Error();
        return Verified(kind, json, signature, pem, time);
    }

    public static SignedDocument Verified(string kind, byte[] json, byte[] signature, byte[] pem, long time)
    {
        var key = TransferKey.Parse(pem) ?? throw TransferErrors.Unreadable.Error();
        return TransferKey.Verify(key, json, signature) ? new SignedDocument(kind, json, signature, key, time) : throw TransferErrors.SignatureInvalid.Error();
    }

    /// <summary>Der Absender im Dokument muss der Besitzer des Schlüssels sein.</summary>
    public T Checked<T>(T document) where T : TransferDocument => document.Sender.Fingerprint == Fingerprint ? document : throw TransferErrors.SignatureInvalid.Error();

    private static async Task<(string Name, byte[] Bytes, long Time)> EntryAsync(Stream stream, long max, CancellationToken ct)
    {
        var header = new byte[Tar.Block];
        await stream.ReadExactlyAsync(header, ct);
        if (Tar.Read(header) is not { } entry || entry.Size > max || entry.Size == 0) throw TransferErrors.Unreadable.Error();
        var bytes = new byte[entry.Size + Tar.Padding(entry.Size)];
        await stream.ReadExactlyAsync(bytes, ct);
        return (entry.Name, bytes[..(int)entry.Size], entry.UnixSeconds);
    }
}
