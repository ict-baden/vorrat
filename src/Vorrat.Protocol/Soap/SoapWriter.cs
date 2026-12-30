// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Xml;

namespace Vorrat.Protocol;

/// <summary>
/// Schreibt Antworten an die Windows-Rechner. Die Reihenfolge der Elemente ist die des Schemas (MS-WUSP 6): Windows liest streng danach und
/// verwirft sonst die ganze Antwort. Rückgabe immer als <see cref="ContentType"/>.
/// </summary>
public static class SoapWriter
{
    /// <summary>Kopf <c>Content-Type</c> der Antworten.</summary>
    public const string ContentType = "text/xml; charset=utf-8";

    private const string Envelope = "http://schemas.xmlsoap.org/soap/envelope/";

    /// <summary>Schreibt eine Antwort in den Speicher.</summary>
    /// <param name="response">Antwort.</param>
    public static ReadOnlyMemory<byte> ToBytes(ProtocolResponse response)
    {
        using var stream = new MemoryStream();
        Write(stream, response);
        return Content(stream);
    }

    /// <summary>Schreibt einen Fehler in den Speicher. Dazu gehört der Status 500.</summary>
    /// <param name="fault">Fehler.</param>
    public static ReadOnlyMemory<byte> ToBytes(ClientFault fault)
    {
        using var stream = new MemoryStream();
        Write(stream, fault);
        return Content(stream);
    }

    /// <summary>Schreibt eine Antwort in einen Datenstrom; für sehr große Antworten, etwa in eine Datei.</summary>
    /// <param name="output">Ziel; bleibt offen.</param>
    /// <param name="response">Antwort.</param>
    public static void Write(Stream output, ProtocolResponse response) => WriteBody(output, writer =>
    {
        writer.WriteStartElement(response.Operation + "Response", response.Operation.Namespace());
        new ResponseBody(writer).Write(response);
        writer.WriteEndElement();
    });

    /// <summary>Schreibt einen Fehler nach MS-WUSP 2.2.2.4 in einen Datenstrom.</summary>
    /// <param name="output">Ziel; bleibt offen.</param>
    /// <param name="fault">Fehler.</param>
    public static void Write(Stream output, ClientFault fault) => WriteBody(output, writer =>
    {
        var server = fault.Code is ClientFaultCode.InternalServerError or ClientFaultCode.ServerBusy;
        writer.WriteStartElement("Fault", Envelope);
        writer.WriteElementString("faultcode", server ? "soap:Server" : "soap:Client");
        writer.WriteElementString("faultstring", fault.Code.ToString());
        writer.WriteStartElement("detail");
        writer.WriteElementString("ErrorCode", fault.Code.ToString());
        writer.WriteElementString("Message", fault.Message ?? "");
        writer.WriteElementString("ID", fault.Id.ToString("D"));
        if (fault.Operation is { } operation) writer.WriteElementString("Method", $"\"{operation.Action()}\""); // mit Anführungszeichen, wie im Beispiel der Spezifikation
        writer.WriteEndElement();
        writer.WriteEndElement();
    });

    private static ReadOnlyMemory<byte> Content(MemoryStream stream) => stream.GetBuffer().AsMemory(0, (int)stream.Length);

    private static void WriteBody(Stream output, Action<XmlWriter> body)
    {
        using var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false, NewLineHandling = NewLineHandling.Entitize });
        writer.WriteStartDocument();
        writer.WriteStartElement("soap", "Envelope", Envelope);
        writer.WriteStartElement("Body", Envelope);
        body(writer);
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    /// <summary>Schreibt den Inhalt der einzelnen Antworten.</summary>
    private sealed class ResponseBody(XmlWriter writer)
    {
        public void Write(ProtocolResponse response)
        {
            switch (response)
            {
                case GetConfigResponse(var config): Config("GetConfigResult", config); break;
                case GetConfig2Response(var config): Config("GetConfig2Result", config); break;
                case GetAuthorizationCookieResponse(var cookie):
                    Element("GetAuthorizationCookieResult", () =>
                    {
                        Text("PlugInId", cookie.PlugInId);
                        Bytes("CookieData", cookie.Data);
                    });
                    break;
                case GetCookieResponse(var cookie): Cookie("GetCookieResult", cookie); break;
                case RegisterComputerResponse: break;
                case StartCategoryScanResponse(var preferred, var unknown):
                    List("preferredCategoryIds", preferred, id => Text("guid", id.ToString("D")));
                    List("requestedCategoryIdsInError", unknown, id => Text("guid", id.ToString("D")));
                    break;
                case SyncUpdatesResponse sync: Element("SyncUpdatesResult", () => Sync(sync)); break;
                case RefreshCacheResponse(var results):
                    List("RefreshCacheResult", results, result => Element("RefreshCacheResult", () =>
                    {
                        Int("RevisionID", result.RevisionId);
                        Element("GlobalID", () =>
                        {
                            Text("UpdateID", result.Update.UpdateId.ToString("D"));
                            Int("RevisionNumber", result.Update.RevisionNumber);
                        });
                        Bool("IsLeaf", result.IsLeaf);
                        Deployment(result.Deployment);
                    }));
                    break;
                case GetExtendedUpdateInfoResponse(var updates, var locations, var gone):
                    Element("GetExtendedUpdateInfoResult", () =>
                    {
                        List("Updates", updates, update => Element("Update", () =>
                        {
                            Int("ID", update.RevisionId);
                            Text("Xml", update.Xml);
                        }));
                        Locations(locations);
                        if (gone.Count > 0) Ints("OutOfScopeRevisionIDs", gone);
                    });
                    break;
                case GetExtendedUpdateInfo2Response:
                    Element("GetExtendedUpdateInfo2Result", () => { foreach (var name in (string[])["Updates", "FileLocations", "FileDecryptionData"]) Element(name, () => { }); });
                    break;
                case GetFileLocationsResponse(var locations, var cookie):
                    Element("GetFileLocationsResult", () =>
                    {
                        Locations(locations);
                        Cookie("NewCookie", cookie);
                    });
                    break;
                case ReportEventBatchResponse(var accepted): Bool("ReportEventBatchResult", accepted); break;
                case ReportEventBatch2Response(var accepted): Bool("ReportEventBatch2Result", accepted); break;
                default: throw new ArgumentException($"Unbekannte Antwort {response.GetType().Name}", nameof(response));
            }
        }

        private void Config(string name, ServerConfig config) => Element(name, () =>
        {
            Time("LastChange", config.LastChange);
            Bool("IsRegistrationRequired", config.IsRegistrationRequired);
            List("AuthInfo", config.AuthPlugIns, plugIn => Element("AuthPlugInInfo", () =>
            {
                Text("PlugInID", plugIn.PlugInId);
                Text("ServiceUrl", plugIn.ServiceUrl);
                Text("Parameter", "");
            }));
            if (config.AllowedEventIds.Count > 0) Ints("AllowedEventIds", config.AllowedEventIds);
            List("Properties", config.Properties, property => Element("ConfigurationProperty", () =>
            {
                Text("Name", property.Key);
                Text("Value", property.Value);
            }));
        });

        private void Sync(SyncUpdatesResponse sync)
        {
            List("NewUpdates", sync.NewUpdates, Update);
            if (sync.OutOfScopeRevisionIds.Count > 0) Ints("OutOfScopeRevisionIDs", sync.OutOfScopeRevisionIds);
            if (sync.ChangedUpdates.Count > 0) List("ChangedUpdates", sync.ChangedUpdates, Update);
            Bool("Truncated", sync.Truncated);
            Cookie("NewCookie", sync.NewCookie);
            if (sync.DeployedOutOfScopeRevisionIds is { } deployed) Ints("DeployedOutOfScopeRevisionIds", deployed);
            if (sync.DriverSyncNotNeeded is { } notNeeded) Bool("DriverSyncNotNeeded", notNeeded);
        }

        private void Update(UpdateInfo update) => Element("UpdateInfo", () =>
        {
            Int("ID", update.RevisionId);
            Deployment(update.Deployment);
            Bool("IsLeaf", update.IsLeaf);
            if (update.CoreXml is { } xml) Text("Xml", xml);
        });

        private void Deployment(Deployment deployment) => Element("Deployment", () =>
        {
            Int("ID", deployment.Id);
            Text("Action", deployment.Action.ToString());
            if (deployment.Deadline is { } deadline) Time("Deadline", deadline);
            Bool("IsAssigned", deployment.IsAssigned);
            Text("LastChangeTime", deployment.LastChange.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (!deployment.Version18) return;
            Text("AutoSelect", "0");
            Text("AutoDownload", "0");
            Text("SupersedenceBehavior", "0");
        });

        private void Locations(IReadOnlyList<FileLocation> locations) => List("FileLocations", locations, location => Element("FileLocation", () =>
        {
            Bytes("FileDigest", location.Sha1);
            Text("Url", location.Url);
        }));

        private void Cookie(string name, ClientCookie cookie) => Element(name, () =>
        {
            Time("Expiration", cookie.Expiration);
            Bytes("EncryptedData", cookie.Data);
        });

        private void Element(string name, Action content)
        {
            writer.WriteStartElement(name);
            content();
            writer.WriteEndElement();
        }

        private void List<T>(string name, IReadOnlyList<T> items, Action<T> write) => Element(name, () => { foreach (var item in items) write(item); });

        private void Ints(string name, IReadOnlyList<int> values) => List(name, values, value => Int("int", value));

        private void Text(string name, string value) => writer.WriteElementString(name, value);

        private void Int(string name, int value) => Text(name, value.ToString(CultureInfo.InvariantCulture));

        private void Bool(string name, bool value) => Text(name, value ? "true" : "false");

        private void Bytes(string name, ReadOnlyMemory<byte> value) => Text(name, Convert.ToBase64String(value.Span));

        private void Time(string name, DateTimeOffset value) => Text(name, value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));
    }
}
