// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Vorrat.Upstream;

/// <summary>Fehler einer einzelnen Anfrage, mit dem, was <see cref="UpstreamClient"/> zum Entscheiden braucht.</summary>
internal sealed class SoapCallException(UpstreamError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public UpstreamError Error { get; } = error;

    /// <summary>Ein weiterer Versuch kann helfen.</summary>
    public bool IsTransient { get; init; }

    /// <summary>Fehlercode nach MS-WSUSSS 2.2.9.3.</summary>
    public string? Code { get; init; }

    /// <summary>Vom Server gewünschte Wartezeit.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Die Antwort war größer als erlaubt; weniger auf einmal zu verlangen kann helfen.</summary>
    public bool IsTooLarge { get; init; }

    /// <summary>
    /// Revisionen, die der Server laut Fehlertext nicht kennt. Fehlt eine einzige, verweigert Microsofts Dienst das ganze Paket mit
    /// <c>InternalServerError</c> und zählt die fehlenden nur im Text auf.
    /// </summary>
    public IReadOnlyList<UpdateIdentity> MissingRevisions { get; init; } = [];
}

/// <summary>SOAP 1.1 über HTTP: eine Anfrage senden, die Antwort begrenzt lesen, Fehlermeldungen des Servers erkennen.</summary>
internal sealed partial class SoapChannel(HttpClient http, UpstreamOptions options)
{
    private const string Envelope = "http://schemas.xmlsoap.org/soap/envelope/";
    private const int MaxFaultText = 2000;

    private long _received;

    /// <summary>Bisher empfangene Bytes.</summary>
    public long ReceivedBytes => Interlocked.Read(ref _received);

    /// <summary>Ruft eine Operation auf. <paramref name="read"/> bekommt den Leser auf dem Element der Antwort.</summary>
    /// <exception cref="SoapCallException">Jeder Fehler außer dem Abbruch durch den Aufrufer.</exception>
    public async Task<T> CallAsync<T>(Uri address, string ns, string operation, Action<XmlWriter> body, Func<XmlWalker, T> read, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = Content(ns, operation, body) };
            request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{ns}/{operation}\"");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.InternalServerError)) throw StatusError(response);

            using var content = await ReadLimitedAsync(response, timeout.Token).ConfigureAwait(false);
            // MU antwortet in UTF-8; eine Marke für UTF-16 würde erkannt
            using var walker = new XmlWalker(new StreamReader(content, Encoding.UTF8), options.MaxResponseBytes, maxElements: 32_000_000, maxDepth: 32, maxValue: 65_536, timeout.Token);
            try
            {
                return Read(walker, operation, read);
            }
            catch (Exception ex) when (ex is XmlException or FormatException or OverflowException)
            {
                // Ein Proxy oder ein überlasteter Server antwortet gern mit einer Webseite.
                throw new SoapCallException(response.StatusCode == HttpStatusCode.OK ? UpstreamError.InvalidResponse : UpstreamError.ServerBusy, $"Antwort auf {operation} ist nicht lesbar (HTTP {(int)response.StatusCode}): {ex.Message}", ex) { IsTransient = true };
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SoapCallException(UpstreamError.Unreachable, $"{operation}: keine vollständige Antwort innerhalb von {options.RequestTimeout.TotalSeconds:0} Sekunden.", ex) { IsTransient = true };
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            throw new SoapCallException(UpstreamError.Tls, $"TLS-Verbindung zu {address.Host} gescheitert: {ex.InnerException.Message}", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new SoapCallException(UpstreamError.Unreachable, $"{address.Host} ist nicht erreichbar: {ex.Message}", ex) { IsTransient = true };
        }
    }

    private static ByteArrayContent Content(string ns, string operation, Action<XmlWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            xml.WriteStartElement("s", "Envelope", Envelope);
            xml.WriteStartElement("Body", Envelope);
            xml.WriteStartElement(operation, ns);
            body(xml);
            xml.WriteEndDocument();
        }
        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("text/xml", "utf-8");
        return content;
    }

    private async Task<MemoryStream> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var announced = response.Content.Headers.ContentLength;
        if (announced > options.MaxResponseBytes) throw TooLarge();
        var result = new MemoryStream((int)Math.Min(announced ?? 65536, 1 << 20));
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[81920];
        for (int read; (read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
        {
            if (result.Length + read > options.MaxResponseBytes) throw TooLarge();
            result.Write(buffer, 0, read);
            Interlocked.Add(ref _received, read);
        }
        result.Position = 0;
        return result;

        SoapCallException TooLarge() => new(UpstreamError.InvalidResponse, $"Antwort ist größer als {options.MaxResponseBytes} Bytes.") { IsTooLarge = true };
    }

    private static T Read<T>(XmlWalker walker, string operation, Func<XmlWalker, T> read)
    {
        walker.MoveToRoot();
        if (walker.Reader.LocalName != "Envelope") throw new XmlException("Kein SOAP-Umschlag.");
        var found = false;
        T result = default!;
        walker.Children(() =>
        {
            if (walker.Reader.LocalName != "Body") return;
            walker.Children(() =>
            {
                if (walker.Reader.LocalName == "Fault") throw ReadFault(walker, operation);
                if (found || walker.Reader.LocalName != operation + "Response") return;
                result = read(walker);
                found = true;
            });
        });
        walker.Finish();
        return found ? result : throw new XmlException("Die Antwort fehlt.");
    }

    private static SoapCallException ReadFault(XmlWalker walker, string operation)
    {
        string? code = null, text = null, message = null;
        walker.Children(() =>
        {
            if (walker.Reader.LocalName == "faultstring") text = walker.Text();
            else if (walker.Reader.LocalName == "detail") walker.Children(Detail);
        });
        var missing = message is null ? [] : FindMissing(message);
        var detail = message ?? text ?? "ohne Begründung";
        if (detail.Length > MaxFaultText) detail = detail[..MaxFaultText];
        var (error, transient) = code switch
        {
            "InvalidCookie" or "CookieExpired" or "InvalidAuthorizationCookie" or "RegistrationRequired" => (UpstreamError.Unauthorized, false),
            "IncompatibleProtocolVersion" => (UpstreamError.IncompatibleProtocol, false),
            "InvalidParameters" or "FileDigestsMissing" or "ServerChanged" => (UpstreamError.Rejected, false),
            _ => (UpstreamError.ServerBusy, true), // ServerBusy, InternalServerError und Fehler ohne Code
        };
        return new SoapCallException(error, $"{operation}: {code ?? "Fehler"} – {detail}") { Code = code, IsTransient = transient && missing.Count == 0, MissingRevisions = missing };

        void Detail()
        {
            // Die Spezifikation stellt die Angaben direkt hierher, Microsofts Dienst schachtelt sie in ein zweites detail.
            if (walker.Reader.LocalName == "detail") walker.Children(Detail);
            else if (walker.Reader.LocalName == "ErrorCode") code = walker.Text().Trim();
            else if (walker.Reader.LocalName == "Message") message = walker.Text();
        }
    }

    private static List<UpdateIdentity> FindMissing(string message)
    {
        var at = message.IndexOf("Missing Revisions:", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return [];
        var missing = new List<UpdateIdentity>();
        foreach (var match in Revision().EnumerateMatches(message.AsSpan(at)))
        {
            var item = message.AsSpan(at + match.Index, match.Length);
            if (int.TryParse(item[37..], NumberStyles.None, CultureInfo.InvariantCulture, out var revision)) missing.Add(new UpdateIdentity(Guid.Parse(item[..36]), revision));
        }
        return missing;
    }

    [GeneratedRegex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\\.[0-9]{1,9}", RegexOptions.CultureInvariant)]
    private static partial Regex Revision();

    private static SoapCallException StatusError(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var message = $"Der Server antwortet mit HTTP {status}.";
        if (status is 408 or 429 or >= 500)
        {
            var after = response.Headers.RetryAfter is { } header ? header.Delta ?? (header.Date - DateTimeOffset.UtcNow) : null;
            return new SoapCallException(UpstreamError.ServerBusy, message) { IsTransient = true, RetryAfter = after };
        }
        return status == 407
            ? new SoapCallException(UpstreamError.Unreachable, "Der Proxy verlangt eine Anmeldung.")
            : new SoapCallException(UpstreamError.Rejected, message);
    }
}
