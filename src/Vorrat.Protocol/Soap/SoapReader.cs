// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;

namespace Vorrat.Protocol;

/// <summary>
/// Liest Anfragen der Windows-Rechner: SOAP 1.1, UTF-8, unkomprimiert. Alles, was nicht stimmt, ergibt eine <see cref="ProtocolException"/> mit dem
/// Status und, wo Windows damit etwas anfangen kann, dem SOAP-Fault.
/// </summary>
public static class SoapReader
{
    private const string Envelope = "http://schemas.xmlsoap.org/soap/envelope/";

    /// <summary>Liest eine Anfrage aus einem Datenstrom, mit Grenze für Größe und Dauer.</summary>
    /// <param name="service">Dienst, an den die Anfrage ging.</param>
    /// <param name="soapAction">Kopf <c>SOAPAction</c>.</param>
    /// <param name="contentType">Kopf <c>Content-Type</c>.</param>
    /// <param name="contentEncoding">Kopf <c>Content-Encoding</c>; gepackte Anfragen werden mit 415 abgelehnt.</param>
    /// <param name="contentLength">Kopf <c>Content-Length</c>, wenn vorhanden: Zu große Anfragen scheitern dann, bevor etwas gelesen wird.</param>
    /// <param name="body">Inhalt.</param>
    /// <param name="limits">Grenzen.</param>
    /// <param name="ct">Abbruch.</param>
    public static async Task<ProtocolRequest> ReadAsync(WindowsService service, string? soapAction, string? contentType, string? contentEncoding, long? contentLength, Stream body, ProtocolLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= ProtocolLimits.Default;
        CheckHeaders(contentType, contentEncoding);
        var max = limits.BodyBytes(Operation(service, soapAction)); // steht fest, bevor etwas gelesen wird
        if (contentLength > max) throw TooLarge(max);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.ReadTimeout);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(contentLength ?? 0, 16 * 1024, 256 * 1024));
        try
        {
            var length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var read = await body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0) break;
                length += read;
                if (length > max) throw TooLarge(max);
            }
            return Read(service, soapAction, contentType, contentEncoding, buffer.AsMemory(0, length), limits);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProtocolException(408, "Anfrage kam zu langsam"); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Liest eine Anfrage aus dem Speicher.</summary>
    /// <param name="service">Dienst, an den die Anfrage ging.</param>
    /// <param name="soapAction">Kopf <c>SOAPAction</c>.</param>
    /// <param name="contentType">Kopf <c>Content-Type</c>.</param>
    /// <param name="contentEncoding">Kopf <c>Content-Encoding</c>.</param>
    /// <param name="body">Inhalt. Das Ergebnis verweist nicht darauf.</param>
    /// <param name="limits">Grenzen.</param>
    public static ProtocolRequest Read(WindowsService service, string? soapAction, string? contentType, string? contentEncoding, ReadOnlyMemory<byte> body, ProtocolLimits? limits = null)
    {
        limits ??= ProtocolLimits.Default;
        CheckHeaders(contentType, contentEncoding);
        if (body.Length > limits.MaxBodyBytes) throw TooLarge(limits.MaxBodyBytes);
        var operation = Operation(service, soapAction);
        try
        {
            using var text = new StreamReader(Open(SkipMark(body)), new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false);
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, IgnoreWhitespace = true,
                MaxCharactersInDocument = limits.MaxBodyBytes, MaxCharactersFromEntities = 1024,
            });
            return ReadEnvelope(new SoapCursor(reader, limits), operation, limits);
        }
        catch (Exception e) when (e is XmlException or DecoderFallbackException) { throw new ProtocolException(400, "Kein lesbares XML", e); }
    }

    private static WindowsOperation Operation(WindowsService service, string? soapAction) => WindowsOperations.Find(service, soapAction) ?? throw new ProtocolException(ClientFaultCode.InvalidParameters, "SOAPAction");

    private static ProtocolException TooLarge(int max) => new(413, $"Anfrage größer als {max} Bytes");

    private static ReadOnlyMemory<byte> SkipMark(ReadOnlyMemory<byte> body) => body.Span.StartsWith(Encoding.UTF8.Preamble) ? body[3..] : body;

    private static MemoryStream Open(ReadOnlyMemory<byte> body) => MemoryMarshal.TryGetArray(body, out var part) ? new MemoryStream(part.Array!, part.Offset, part.Count, writable: false) : new MemoryStream(body.ToArray(), writable: false);

    private static void CheckHeaders(string? contentType, string? contentEncoding)
    {
        if (!string.IsNullOrWhiteSpace(contentEncoding) && !contentEncoding.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase)) throw new ProtocolException(415, "Gepackte Anfragen werden nicht angenommen");
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type) || !"text/xml".Equals(type.MediaType, StringComparison.OrdinalIgnoreCase)) throw new ProtocolException(415, "Erwartet wird text/xml");
        if (type.CharSet is { } charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)) throw new ProtocolException(415, "Erwartet wird UTF-8");
    }

    private static ProtocolRequest ReadEnvelope(SoapCursor cursor, WindowsOperation operation, ProtocolLimits limits)
    {
        while (cursor.NodeType is XmlNodeType.None or XmlNodeType.XmlDeclaration) if (!cursor.Advance()) break;
        if (!cursor.IsAt("Envelope", Envelope)) throw new ProtocolException(400, "Kein SOAP-1.1-Umschlag");
        cursor.Namespace = Envelope;
        cursor.Operation = operation;
        ProtocolRequest? request = null;
        cursor.Children(part =>
        {
            if (part != "Body") return false; // Kopfzeilen (soap:Header) kennt das Protokoll nicht
            cursor.Each((name, ns) =>
            {
                if (request is not null || name != operation.ToString() || ns != operation.Namespace()) throw cursor.Invalid("Body");
                cursor.Namespace = ns;
                request = new RequestParser(cursor, limits).Read(operation);
                cursor.Namespace = Envelope;
            });
            return true;
        });
        while (cursor.Advance()) { }
        return request ?? throw cursor.Invalid("Body");
    }
}
