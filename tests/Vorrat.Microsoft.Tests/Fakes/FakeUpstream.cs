// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Vorrat.Upstream.Tests.Fakes;

/// <summary>Eine Störung, die der Nachbau statt einer richtigen Antwort liefert.</summary>
public sealed record FakeFault
{
    private FakeFault(string kind) => Kind = kind;

    internal string Kind { get; }

    internal int Status { get; private init; }

    internal string? Code { get; private init; }

    internal int After { get; private init; }

    /// <summary>SOAP-Fehler mit einem Code nach MS-WSUSSS 2.2.9.3.</summary>
    public static FakeFault Soap(string code) => new("soap") { Code = code };

    /// <summary>Nackte HTTP-Antwort.</summary>
    public static FakeFault Http(int status) => new("http") { Status = status };

    /// <summary>Eine Webseite mit HTTP 200, wie von einem Proxy.</summary>
    public static FakeFault Webpage { get; } = new("webpage");

    /// <summary>Verbindung bricht nach so vielen Bytes ab. Bei SOAP-Anfragen immer sofort.</summary>
    public static FakeFault Abort(int afterBytes = 0) => new("abort") { After = afterBytes };

    /// <summary>Der Server schweigt.</summary>
    public static FakeFault Hang { get; } = new("hang");

    /// <summary>Eine Antwort ohne Ende.</summary>
    public static FakeFault Endless { get; } = new("endless");
}

/// <summary>
/// Nachbau von Microsofts Abgleichdienst (MS-WSUSSS) auf 127.0.0.1 mit erfundenen Daten: Anmeldung, Listen mit Anker und Filter, Metadaten in
/// Paketen, Dateien mit Teilabruf, dazu bestellbare Störungen. Ein Test braucht damit nie das Netz.
/// </summary>
public sealed class FakeUpstream : IAsyncDisposable
{
    /// <summary>Dieser Vorgang steht für den Abruf von Dateien in <see cref="Fail"/>.</summary>
    public const string Content = "Content";

    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/", Sync = "http://www.microsoft.com/SoftwareDistribution";

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (FakeUpdate Update, int Sequence)> _updates = [];
    private readonly ConcurrentDictionary<string, ConcurrentQueue<FakeFault>> _faults = new();
    private readonly ConcurrentQueue<(string Operation, string Body)> _requests = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly WebApplication _app;
    private int _sequence, _cookieGeneration, _anchorGeneration;

    private FakeUpstream(WebApplication app) => _app = app;

    /// <summary>Adresse, für <see cref="UpstreamOptions.BaseAddress"/>.</summary>
    public Uri Address { get; private set; } = null!;

    /// <summary>Höchstzahl der Updates je Anfrage. Mehr ergibt <c>InvalidParameters</c>.</summary>
    public int MaxUpdatesPerRequest { get; set; } = 5;

    /// <summary>Gültigkeit neuer Cookies laut Angabe im Cookie.</summary>
    public TimeSpan CookieLifetime { get; set; } = TimeSpan.FromHours(4);

    /// <summary>Liefert je Anfrage höchstens so viele Updates und lässt den Rest wortlos weg.</summary>
    public int DeliverAtMost { get; set; } = int.MaxValue;

    /// <summary>Verfahren für gepackte Metadaten; <c>null</c> schickt sie ungepackt.</summary>
    public FakeCompression? Compression { get; set; } = FakeCompression.Lzx;

    /// <summary>Nennt unbekannte Revisionen im Fehlertext, wie Microsofts Dienst. Sonst kommt nur der Fehler.</summary>
    public bool NamesMissingRevisions { get; set; } = true;

    /// <summary>Pfad des Anmeldedienstes, wie ihn der Server nennt.</summary>
    public string AuthServiceUrl { get; set; } = "DssAuthWebService/DssAuthWebService.asmx";

    /// <summary>Beantwortet Teilabrufe von Dateien. Sonst kommt immer die ganze Datei.</summary>
    public bool SupportsRanges { get; set; } = true;

    /// <summary>Leitet jeden Abruf einer Datei erst dorthin weiter; <c>{0}</c> steht für den Pfad.</summary>
    public string? RedirectContentTo { get; set; }

    /// <summary>Verändert den Inhalt gelieferter Dateien.</summary>
    public Func<byte[], byte[]>? TamperContent { get; set; }

    /// <summary>Alle Anfragen in der Reihenfolge des Eingangs. Bei Dateien steht im Text der verlangte Abschnitt.</summary>
    public IReadOnlyList<(string Operation, string Body)> Requests => [.. _requests];

    /// <summary>Startet den Dienst auf einem freien Port.</summary>
    public static async Task<FakeUpstream> StartAsync(IEnumerable<FakeUpdate>? updates = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        var app = builder.Build();
        var server = new FakeUpstream(app);
        app.MapPost("/ServerSyncWebService/ServerSyncWebService.asmx", server.SoapAsync);
        app.MapPost("/DssAuthWebService/DssAuthWebService.asmx", server.SoapAsync);
        app.MapGet("/content/{sha1}/{name}", server.ContentAsync);
        server.Publish([.. updates ?? FakeCatalog.Standard()]);
        await app.StartAsync();
        server.Address = new Uri(app.Urls.First());
        return server;
    }

    /// <summary>Veröffentlicht neue Updates oder Revisionen; die frühere Revision verschwindet aus den Listen. Jeder Aufruf ist ein neuer Zeitpunkt.</summary>
    public void Publish(params FakeUpdate[] updates)
    {
        lock (_gate)
        {
            _sequence++;
            foreach (var update in updates) _updates[update.Identity.UpdateId] = (update, _sequence);
        }
    }

    /// <summary>Die nächsten <paramref name="times"/> Aufrufe von <paramref name="operation"/> (Name der SOAP-Operation oder <see cref="Content"/>) scheitern.</summary>
    public void Fail(string operation, FakeFault fault, int times = 1)
    {
        for (var i = 0; i < times; i++) _faults.GetOrAdd(operation, _ => new()).Enqueue(fault);
    }

    /// <summary>Alle ausgegebenen Cookies werden ungültig.</summary>
    public void ExpireCookies() => Interlocked.Increment(ref _cookieGeneration);

    /// <summary>Alle ausgegebenen Anker werden ungültig, wie nach dem Neuaufbau eines Servers.</summary>
    public void ForgetAnchors() => Interlocked.Increment(ref _anchorGeneration);

    /// <summary>Adresse einer Datei auf diesem Server.</summary>
    public Uri UrlOf(FakeFile file) => new(Address, $"content/{file.Sha1}/{file.Name}");

    /// <summary>Beendet den Dienst.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _app.DisposeAsync();
        _stopping.Dispose();
    }

    private async Task SoapAsync(HttpContext http)
    {
        var text = await new StreamReader(http.Request.Body).ReadToEndAsync(http.RequestAborted);
        var call = XElement.Parse(text).Element(Soap + "Body")!.Elements().Single();
        var operation = call.Name.LocalName;
        _requests.Enqueue((operation, text));
        if (http.Request.Headers["SOAPAction"] != $"\"{call.Name.NamespaceName}/{operation}\"" || http.Request.ContentType != "text/xml; charset=utf-8")
        {
            http.Response.StatusCode = 415;
            return;
        }
        if (Next(operation) is { } fault)
        {
            await DisturbAsync(http, fault, default);
            return;
        }

        try
        {
            await WriteAsync(http, 200, new XElement(call.Name.Namespace + (operation + "Response"), Answer(operation, call)));
        }
        catch (FaultException ex)
        {
            await WriteAsync(http, 500, SoapFault(ex.Code, ex.Message));
        }
    }

    private XElement Answer(string operation, XElement call)
    {
        var ns = call.Name.Namespace;
        if (operation is not ("GetAuthConfig" or "GetAuthorizationCookie" or "GetCookie")) CheckCookie(call);
        return new XElement(ns + (operation + "Result"), operation switch
        {
            "GetAuthConfig" => [new XElement(ns + "LastChange", "2026-01-01T00:00:00Z"), new XElement(ns + "AuthInfo", new XElement(ns + "AuthPlugInInfo", new XElement(ns + "PlugInID", "DssTargeting"), new XElement(ns + "ServiceUrl", AuthServiceUrl)))],
            "GetAuthorizationCookie" => Authorize(call),
            "GetCookie" => Login(call),
            "GetConfigData" =>
            [
                new XElement(ns + "CatalogOnlySync", "true"), new XElement(ns + "LazySync", "false"), new XElement(ns + "ServerHostsPsfFiles", "false"),
                new XElement(ns + "MaxNumberOfUpdatesPerRequest", MaxUpdatesPerRequest), new XElement(ns + "NewConfigAnchor", "1,2026-01-01 00:00:00.000"), new XElement(ns + "ProtocolVersion", "1.20"),
            ],
            "GetRevisionIdList" => Revisions(call.Element(ns + "filter")!),
            "GetUpdateData" => UpdateData(call.Element(ns + "updateIds")!),
            _ => throw new FaultException("InternalServerError", operation),
        });
    }

    private static object[] Authorize(XElement call)
    {
        var ns = call.Name.Namespace;
        if (string.IsNullOrEmpty((string?)call.Element(ns + "accountName")) || !Guid.TryParse((string?)call.Element(ns + "accountGuid"), out _)) throw new FaultException("InvalidParameters", "accountName");
        return [new XElement(ns + "PlugInId", "DssTargeting"), new XElement(ns + "CookieData", Encode("auth"))];
    }

    private object[] Login(XElement call)
    {
        var ns = call.Name.Namespace;
        if ((string?)call.Element(ns + "authCookies")?.Element(ns + "AuthorizationCookie")?.Element(ns + "CookieData") != Encode("auth")) throw new FaultException("InvalidAuthorizationCookie", "authCookies");
        if (((string?)call.Element(ns + "protocolVersion"))?.StartsWith("1.", StringComparison.Ordinal) != true) throw new FaultException("IncompatibleProtocolVersion", "protocolVersion");
        return [new XElement(ns + "Expiration", (DateTime.UtcNow + CookieLifetime).ToString("O", CultureInfo.InvariantCulture)), new XElement(ns + "EncryptedData", Encode($"cookie{_cookieGeneration}"))];
    }

    private void CheckCookie(XElement call)
    {
        if ((string?)call.Element(Sync + "cookie")?.Element(Sync + "EncryptedData") != Encode($"cookie{_cookieGeneration}")) throw new FaultException("InvalidCookie", "cookie");
    }

    private object[] Revisions(XElement filter)
    {
        var anchor = 0;
        if ((string?)filter.Element(Sync + "Anchor") is { Length: > 0 } text)
        {
            var parts = text.Split(',');
            if (parts.Length != 3 || !int.TryParse(parts[0], out anchor)) throw new FaultException("InvalidParameters", "filter.Anchor");
            if (parts[1] != _anchorGeneration.ToString(CultureInfo.InvariantCulture)) throw new FaultException("ServerChanged", "filter.Anchor");
        }
        var categories = (bool)filter.Element(Sync + "GetConfig")!;
        var products = Selection("Categories");
        var classifications = Selection("Classifications");

        lock (_gate)
        {
            var found = new HashSet<UpdateIdentity>();
            foreach (var (update, sequence) in _updates.Values.OrderBy(u => u.Sequence))
            {
                if (categories)
                {
                    if (update.IsCategory && sequence > anchor) found.Add(update.Identity);
                    continue;
                }
                if (update.Classification is not { } classification || !classifications.TryGetValue(classification, out var classificationDelta)) continue;
                var product = update.Products.Where(products.ContainsKey).ToList();
                if (product.Count == 0) continue;
                if (sequence <= anchor && classificationDelta && product.All(p => products[p])) continue;
                found.UnionWith(update.Children);
                found.Add(update.Identity);
            }
            return
            [
                new XElement(Sync + "Anchor", $"{_sequence},{_anchorGeneration},2026-01-01 00:00:00.000"),
                new XElement(Sync + "NewRevisions", found.Select(i => new XElement(Sync + "UpdateIdentity", Id(i)))),
            ];
        }

        Dictionary<Guid, bool> Selection(string name) => filter.Element(Sync + name)?.Elements().ToDictionary(e => (Guid)e.Element(Sync + "Id")!, e => (bool)e.Element(Sync + "Delta")!) ?? [];
    }

    private object[] UpdateData(XElement ids)
    {
        var wanted = ids.Elements().Select(e => new UpdateIdentity((Guid)e.Element(Sync + "UpdateID")!, (int)e.Element(Sync + "RevisionNumber")!)).ToList();
        if (wanted.Count == 0 || wanted.Count > MaxUpdatesPerRequest) throw new FaultException("InvalidParameters", "updateIds");

        var found = new List<FakeUpdate>();
        var missing = new List<UpdateIdentity>();
        lock (_gate)
        {
            foreach (var id in wanted)
            {
                if (_updates.TryGetValue(id.UpdateId, out var entry) && entry.Update.Identity == id) found.Add(entry.Update);
                else missing.Add(id);
            }
        }
        if (missing.Count != 0) throw new FaultException("InternalServerError", NamesMissingRevisions ? $"Missing results error: GetUpdateData could not return all requested Update Ids.  Requested {wanted.Count} returned {found.Count}. Missing Revisions: {string.Join(", ", missing)}" : "Missing results error");

        found = [.. found.Take(DeliverAtMost)];
        return
        [
            new XElement(Sync + "updates", found.Select(u => new XElement(Sync + "ServerSyncUpdateData",
                new XElement(Sync + "Id", Id(u.Identity)),
                Compression is { } packed ? new XElement(Sync + "XmlUpdateBlobCompressed", Convert.ToBase64String(CabinetWriter.Single(u.XmlBytes, packed))) : new XElement(Sync + "XmlUpdateBlob", u.Xml),
                u.Files.Count == 0 ? null : new XElement(Sync + "FileDigestList", u.Files.Select(f => new XElement(Sync + "base64Binary", Digest(f))))))),
            new XElement(Sync + "fileUrls", found.SelectMany(u => u.Files).Select(f => new XElement(Sync + "ServerSyncUrlData", new XElement(Sync + "FileDigest", Digest(f)), new XElement(Sync + "MUUrl", UrlOf(f))))),
        ];
    }

    private async Task ContentAsync(HttpContext http, string sha1, string name)
    {
        _requests.Enqueue((Content, http.Request.Headers.Range.ToString()));
        if (RedirectContentTo is { } target && !http.Request.Query.ContainsKey("redirected"))
        {
            http.Response.Redirect(string.Format(CultureInfo.InvariantCulture, target, $"content/{sha1}/{name}?redirected=1"));
            return;
        }
        FakeFile? file;
        lock (_gate) file = _updates.Values.SelectMany(u => u.Update.Files).FirstOrDefault(f => f.Sha1 == sha1);
        if (file is null)
        {
            http.Response.StatusCode = 404;
            return;
        }

        var data = TamperContent?.Invoke(file.Content) ?? file.Content;
        var from = 0;
        if (SupportsRanges && http.Request.GetTypedHeaders().Range?.Ranges.SingleOrDefault()?.From is { } start)
        {
            if (start >= data.Length)
            {
                http.Response.StatusCode = 416;
                return;
            }
            from = (int)start;
            http.Response.StatusCode = 206;
            http.Response.Headers.ContentRange = $"bytes {from}-{data.Length - 1}/{data.Length}";
        }
        if (Next(Content) is { } fault)
        {
            await DisturbAsync(http, fault, data.AsMemory(from));
            return;
        }
        http.Response.ContentLength = data.Length - from;
        await http.Response.Body.WriteAsync(data.AsMemory(from), http.RequestAborted);
    }

    private FakeFault? Next(string operation) => _faults.TryGetValue(operation, out var queue) && queue.TryDequeue(out var fault) ? fault : null;

    private async Task DisturbAsync(HttpContext http, FakeFault fault, ReadOnlyMemory<byte> data)
    {
        switch (fault.Kind)
        {
            case "soap":
                await WriteAsync(http, 500, SoapFault(fault.Code!, "Bestellte Störung"));
                break;
            case "http":
                http.Response.Headers.ContentRange = default;
                http.Response.StatusCode = fault.Status;
                break;
            case "webpage":
                http.Response.ContentType = "text/html";
                await http.Response.WriteAsync("<html><body><p>Zugriff gesperrt</body></html>");
                break;
            case "abort":
                http.Response.ContentLength = Math.Max(data.Length, 1000);
                await http.Response.Body.WriteAsync(data[..Math.Min(fault.After, data.Length)]);
                await http.Response.Body.FlushAsync();
                await Task.Delay(50); // sonst verwirft der Abbruch, was noch unterwegs ist
                http.Abort();
                break;
            case "hang":
            case "endless":
                using (var end = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, _stopping.Token))
                {
                    try
                    {
                        if (fault.Kind == "hang") await Task.Delay(Timeout.Infinite, end.Token);
                        var filler = Encoding.ASCII.GetBytes(new string(' ', 8192));
                        while (true) await http.Response.Body.WriteAsync(filler, end.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        http.Abort();
                    }
                }
                break;
        }
    }

    private static XElement SoapFault(string code, string message) => new(Soap + "Fault", new XElement("faultcode", "s:Server"), new XElement("faultstring", $"Fault occurred {code}"),
        // zweimal detail, genau wie bei Microsoft
        new XElement("detail", new XElement("detail", new XElement("ErrorCode", code), new XElement("Id", Guid.NewGuid()), new XElement("Message", message))));

    private static async Task WriteAsync(HttpContext http, int status, XElement body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/xml; charset=utf-8";
        using var buffer = new MemoryStream();
        await using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = true, Async = true, CheckCharacters = false }))
            await new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap), new XElement(Soap + "Body", body)).WriteToAsync(xml, CancellationToken.None);
        await http.Response.Body.WriteAsync(buffer.ToArray());
    }

    private static object[] Id(UpdateIdentity id) => [new XElement(Sync + "UpdateID", id.UpdateId), new XElement(Sync + "RevisionNumber", id.Revision)];

    private static string Digest(FakeFile file) => Convert.ToBase64String(Convert.FromHexString(file.Sha1));

    private static string Encode(string text) => Convert.ToBase64String(Encoding.ASCII.GetBytes(text));

    private sealed class FaultException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
