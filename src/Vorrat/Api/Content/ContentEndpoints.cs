// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Headers;
using Microsoft.Net.Http.Headers;
using Vorrat.Core.Content;

namespace Vorrat.Api;

/// <summary>
/// Update-Dateien für Windows: GET und HEAD unter <c>/Content/…</c> mit Teilabruf, auch mehrerer Abschnitte auf einmal. Windows holt aus großen Updates oft nur die
/// Teile, die ihm fehlen. Die Länge steht immer fest, denn BITS verlangt Antworten ohne <c>chunked</c>.
/// </summary>
internal sealed class ContentEndpoints : IClientEndpointModule
{
    public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapMethods(ContentAddress.Prefix + "{folder}/{file}", [HttpMethods.Get, HttpMethods.Head], SendAsync).DisableRequestTimeout(); // ein großes Update dauert Stunden

    private static async Task SendAsync(string folder, string file, HttpContext context, ContentDelivery delivery, ILogger<ContentEndpoints> log)
    {
        var ct = context.RequestAborted;
        var response = context.Response;
        // Aus der Adresse zählt nur die Prüfsumme; der Pfad auf dem Server entsteht aus dem Eintrag in der Datenbank.
        var found = ContentAddress.Sha1Of(file) is { } sha1 && folder.Equals(sha1[^2..], StringComparison.OrdinalIgnoreCase) ? await delivery.FindAsync(sha1, ct) : null;
        if (found is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(found.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogError("Update-Datei {Path} ist nicht lesbar: {Message}", found.Path, ex.Message);
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        using (handle)
        {
            if (RandomAccess.GetLength(handle) != found.Size)
            {
                log.LogError("Update-Datei {Path} hat eine falsche Größe.", found.Path);
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var tag = new EntityTagHeaderValue($"\"{found.Sha256}\"");
            var modified = DateTimeOffset.FromUnixTimeSeconds(found.ReadyAt.ToUnixTimeSeconds()); // der Kopf kennt nur ganze Sekunden
            var headers = response.GetTypedHeaders();
            headers.ETag = tag;
            headers.LastModified = modified;
            response.Headers.AcceptRanges = "bytes";

            var request = context.Request.GetTypedHeaders();
            if (Condition(request, tag, modified) is { } status)
            {
                response.StatusCode = status;
                return;
            }
            var ranges = HttpMethods.IsGet(context.Request.Method) && Matches(request.IfRange, tag, modified) ? ByteRanges.Read(request.Range, found.Size) : null; // Abschnitte gibt es nur bei GET
            if (ranges is { Count: 0 })
            {
                response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                headers.ContentRange = new ContentRangeHeaderValue(found.Size);
                return;
            }
            response.ContentType = ByteRanges.FileType;
            if (ranges is null)
            {
                response.ContentLength = found.Size;
                if (HttpMethods.IsGet(context.Request.Method)) await CopyAsync(handle, response, 0, found.Size, ct);
                return;
            }
            response.StatusCode = StatusCodes.Status206PartialContent;
            if (ranges is [var single])
            {
                headers.ContentRange = new ContentRangeHeaderValue(single.From, single.To, found.Size);
                response.ContentLength = single.Length;
                await CopyAsync(handle, response, single.From, single.Length, ct);
                return;
            }
            var parts = ranges.Select(r => (Range: r, Head: ByteRanges.PartHead(r, found.Size))).ToList();
            response.ContentType = ByteRanges.MultipartType;
            response.ContentLength = parts.Sum(p => p.Head.Length + p.Range.Length) + ByteRanges.End.Length;
            foreach (var (range, head) in parts)
            {
                await response.BodyWriter.WriteAsync(head, ct);
                await CopyAsync(handle, response, range.From, range.Length, ct);
            }
            await response.BodyWriter.WriteAsync(ByteRanges.End, ct);
        }
    }

    /// <summary>Bedingungen nach RFC 9110, 13.2.2; <c>null</c>, wenn die Datei verlangt ist.</summary>
    private static int? Condition(RequestHeaders request, EntityTagHeaderValue tag, DateTimeOffset modified)
    {
        if (request.IfMatch.Count > 0)
        {
            if (!request.IfMatch.Any(m => m.Equals(EntityTagHeaderValue.Any) || m.Compare(tag, useStrongComparison: true))) return StatusCodes.Status412PreconditionFailed;
        }
        else if (request.IfUnmodifiedSince < modified) return StatusCodes.Status412PreconditionFailed;
        if (request.IfNoneMatch.Count > 0) return request.IfNoneMatch.Any(m => m.Equals(EntityTagHeaderValue.Any) || m.Compare(tag, useStrongComparison: false)) ? StatusCodes.Status304NotModified : null;
        return request.IfModifiedSince >= modified ? StatusCodes.Status304NotModified : null;
    }

    /// <summary><c>If-Range</c>: Der Rechner hat schon einen Teil genau dieser Datei. Sonst bekommt er sie ganz.</summary>
    private static bool Matches(RangeConditionHeaderValue? condition, EntityTagHeaderValue tag, DateTimeOffset modified) =>
        condition is null || (condition.EntityTag is { } known ? known.Compare(tag, useStrongComparison: true) : condition.LastModified == modified);

    /// <summary>Liest von der Datei unmittelbar in den Sendepuffer der Verbindung, ohne eigenen Zwischenpuffer.</summary>
    private static async Task CopyAsync(Microsoft.Win32.SafeHandles.SafeFileHandle file, HttpResponse response, long from, long length, CancellationToken ct)
    {
        const int Chunk = 64 * 1024;
        var writer = response.BodyWriter;
        for (var end = from + length; from < end;)
        {
            var memory = writer.GetMemory((int)Math.Min(Chunk, end - from));
            var read = await RandomAccess.ReadAsync(file, memory[..(int)Math.Min(memory.Length, end - from)], from, ct);
            if (read == 0) throw new IOException("Die Update-Datei ist kürzer als angegeben."); // die Verbindung bricht ab, statt Falsches zu Ende zu schicken
            writer.Advance(read);
            from += read;
            if ((await writer.FlushAsync(ct)).IsCompleted) return;
        }
    }
}

/// <summary>Abschnitt einer Datei, beide Enden eingeschlossen.</summary>
internal readonly record struct ByteRange(long From, long To)
{
    /// <summary>Bytes.</summary>
    public long Length => To - From + 1;
}

/// <summary>Kopf <c>Range</c> und mehrteilige Antworten (RFC 9110, 14).</summary>
internal static class ByteRanges
{
    /// <summary>Inhaltstyp der Dateien.</summary>
    public const string FileType = "application/octet-stream";

    /// <summary>Fest: Die Teile sind durch ihre Länge bestimmt, und die Dateien sind signierte Pakete von Microsoft.</summary>
    private const string Boundary = "vorrat-7f3a9c41d2e84b6097b5";

    /// <summary>Inhaltstyp einer Antwort mit mehreren Abschnitten.</summary>
    public const string MultipartType = "multipart/byteranges; boundary=" + Boundary;

    /// <summary>Schluss einer Antwort mit mehreren Abschnitten.</summary>
    public static ReadOnlyMemory<byte> End { get; } = Encoding.ASCII.GetBytes($"\r\n--{Boundary}--\r\n");

    /// <summary>
    /// Verlangte Abschnitte in der verlangten Reihenfolge. <c>null</c>: keine oder unverständliche Angabe, es gilt die ganze Datei. Leer: Nichts davon gibt es, oder zusammen
    /// wäre es mehr als die ganze Datei; mit überlappenden Abschnitten ließe sich der Server sonst zu beliebig viel Arbeit bringen.
    /// </summary>
    public static IReadOnlyList<ByteRange>? Read(RangeHeaderValue? header, long size)
    {
        if (header is null || !header.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || header.Ranges.Count == 0) return null;
        var ranges = new List<ByteRange>();
        long total = 0;
        foreach (var item in header.Ranges)
        {
            var from = item.From ?? size - Math.Min(item.To!.Value, size); // „-500“: die letzten 500 Bytes
            var to = item.From is null ? size - 1 : Math.Min(item.To ?? size - 1, size - 1);
            if (from > to) continue; // hinter dem Ende
            ranges.Add(new ByteRange(from, to));
            if ((total += to - from + 1) > size) return [];
        }
        return ranges;
    }

    /// <summary>Kopf vor einem Abschnitt.</summary>
    public static byte[] PartHead(ByteRange range, long size) =>
        Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\r\n--{Boundary}\r\nContent-Type: {FileType}\r\nContent-Range: bytes {range.From}-{range.To}/{size}\r\n\r\n"));
}
