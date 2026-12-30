// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Security.Cryptography;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Core.Serving;

/// <summary>
/// Kennung dieses Servers in den Cookies. Sie gehört zur Datenbank, nicht zum Hauptschlüssel: Mit einer neuen Datenbank beginnen die Nummern der Revisionen von
/// vorn, und die Rechner müssen ihre alten vergessen (<c>ServerChanged</c>), auch wenn der Schlüssel derselbe blieb.
/// </summary>
internal sealed class ServerIdentity(Db db, Clock clock) : IStartupStep
{
    private const string Name = "serving.serverId";
    private byte[]? _id;

    /// <summary>Acht Bytes.</summary>
    public ReadOnlySpan<byte> Id => _id ?? throw new InvalidOperationException("Der Server ist noch nicht gestartet.");

    public async Task RunAsync(CancellationToken ct)
    {
        var text = await db.ReadAsync(r => ServerValues.GetAsync(r, Name), ct) ?? await db.WriteAsync(async tx =>
        {
            if (await ServerValues.GetAsync(tx, Name) is { } other) return other; // ein anderer Knoten war schneller
            var id = Ids.New();
            await ServerValues.SetAsync(tx, Name, id, clock);
            return id;
        }, ct);
        _id = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(text))[..8];
    }
}

/// <summary>Art eines Cookies.</summary>
internal enum CookieKind : byte
{
    /// <summary>Aus <c>GetAuthorizationCookie</c>, nur für <c>GetCookie</c>.</summary>
    Authorization = 1,

    /// <summary>Aus <c>GetCookie</c>, für alles Weitere.</summary>
    Session = 2,
}

/// <summary>Inhalt eines Cookies.</summary>
/// <param name="Kind">Art.</param>
/// <param name="ComputerId">Rechner.</param>
/// <param name="Expires">Ablauf.</param>
internal sealed record ServingCookie(CookieKind Kind, string ComputerId, DateTimeOffset Expires)
{
    /// <summary>Stand der Einstellungen, die der Rechner hat.</summary>
    public DateTimeOffset Config { get; init; }

    /// <summary>Protokollfassung des Rechners.</summary>
    public Version Protocol { get; init; } = new(1, 0);

    /// <summary>Stand der Freigaben, die der Rechner kennt (<see cref="PlanState.Fingerprint"/>); 0 ohne.</summary>
    public ulong Seen { get; init; }

    /// <summary>
    /// Stand des letzten Abgleichs, den er zu Ende gebracht hat; 0 ohne. Was seither dazukam, hat er noch nicht geprüft: Fehlt es in seiner Meldung, heißt das
    /// nicht „passt nicht“.
    /// </summary>
    public ulong Finished { get; init; }
}

/// <summary>Ergebnis der Prüfung eines Cookies.</summary>
internal enum CookieState
{
    /// <summary>Echt; der Ablauf ist nicht geprüft.</summary>
    Valid,

    /// <summary>Kein Cookie von Vorrat, verändert oder von der falschen Art.</summary>
    Invalid,

    /// <summary>Von einem anderen Vorrat-Server oder aus einer früheren Datenbank.</summary>
    OtherServer,
}

/// <summary>
/// Siegelt Cookies mit einem Schlüssel, der aus dem Hauptschlüssel entsteht (HMAC-SHA-256). Sie sind lesbar, aber nicht fälschbar; Geheimes steht nicht darin.
/// </summary>
internal sealed class CookieSealer(MasterKey master, ServerIdentity server)
{
    private const int Length = 4 + 8 + 1 + 16 + 8 + 8 + 2 + 2 + 8 + 8; // Marke, Server, Art, Rechner, Ablauf, Einstellungen, Protokoll, Stände
    private const int SealLength = 32;
    private readonly byte[] _key = master.Derive("serving.cookie");

    /// <summary>Erstellt den Inhalt eines Cookies.</summary>
    public byte[] Seal(ServingCookie cookie)
    {
        var data = new byte[Length + SealLength];
        var span = data.AsSpan();
        "VOR1"u8.CopyTo(span);
        server.Id.CopyTo(span[4..]);
        span[12] = (byte)cookie.Kind;
        Convert.FromHexString(cookie.ComputerId).CopyTo(span[13..]);
        BinaryPrimitives.WriteInt64LittleEndian(span[29..], cookie.Expires.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64LittleEndian(span[37..], cookie.Config.ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt16LittleEndian(span[45..], (ushort)Math.Clamp(cookie.Protocol.Major, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(span[47..], (ushort)Math.Clamp(cookie.Protocol.Minor, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt64LittleEndian(span[49..], cookie.Seen);
        BinaryPrimitives.WriteUInt64LittleEndian(span[57..], cookie.Finished);
        HMACSHA256.HashData(_key, span[..Length], span[Length..]);
        return data;
    }

    /// <summary>Prüft und liest ein Cookie.</summary>
    public CookieState Open(CookieKind kind, ReadOnlySpan<byte> data, out ServingCookie? cookie)
    {
        cookie = null;
        if (data.Length != Length + SealLength || !data.StartsWith("VOR1"u8)) return CookieState.Invalid;
        if (!data.Slice(4, 8).SequenceEqual(server.Id)) return CookieState.OtherServer; // dessen Schlüssel ist hier nicht bekannt, das Siegel also nicht prüfbar
        Span<byte> seal = stackalloc byte[SealLength];
        HMACSHA256.HashData(_key, data[..Length], seal);
        if (!CryptographicOperations.FixedTimeEquals(seal, data[Length..]) || data[12] != (byte)kind) return CookieState.Invalid;
        cookie = new ServingCookie(kind, Convert.ToHexStringLower(data.Slice(13, 16)), DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(data[29..])))
        {
            Config = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64LittleEndian(data[37..])),
            Protocol = new Version(BinaryPrimitives.ReadUInt16LittleEndian(data[45..]), BinaryPrimitives.ReadUInt16LittleEndian(data[47..])),
            Seen = BinaryPrimitives.ReadUInt64LittleEndian(data[49..]),
            Finished = BinaryPrimitives.ReadUInt64LittleEndian(data[57..]),
        };
        return CookieState.Valid;
    }
}
