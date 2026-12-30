// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml.Linq;

namespace Vorrat.Protocol.Tests;

/// <summary>Hilfen zum Bauen von Anfragen und Lesen von Antworten.</summary>
internal static class Soap
{
    public const string ContentType = "text/xml; charset=utf-8";
    public const string Cookie = "<cookie><Expiration>2027-01-04T13:02:39Z</Expiration><EncryptedData>AQID</EncryptedData></cookie>";

    /// <summary>Datei aus <c>Data</c>: bereinigter Mitschnitt eines Windows 11 26H2.</summary>
    public static string Data(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", name + ".xml"));

    public static string Action(WindowsOperation operation) => $"\"{operation.Action()}\"";

    public static string Envelope(WindowsOperation operation, string content) =>
        $"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><{operation} xmlns="{operation.Namespace()}">{content}</{operation}></s:Body></s:Envelope>""";

    public static ProtocolRequest Read(WindowsOperation operation, string xml, ProtocolLimits? limits = null) =>
        SoapReader.Read(operation.Service(), Action(operation), ContentType, null, Encoding.UTF8.GetBytes(xml), limits);

    public static T Read<T>(WindowsOperation operation, string content, ProtocolLimits? limits = null) where T : ProtocolRequest => Assert.IsType<T>(Read(operation, Envelope(operation, content), limits));

    public static T Capture<T>(WindowsOperation operation, string name) where T : ProtocolRequest => Assert.IsType<T>(Read(operation, Data(name)));

    /// <summary>Ablehnung mit SOAP-Fault.</summary>
    public static ClientFault Fault(WindowsOperation operation, string content, ProtocolLimits? limits = null)
    {
        var error = Assert.Throws<ProtocolException>(() => Read(operation, Envelope(operation, content), limits));
        Assert.Equal(500, error.HttpStatus);
        Assert.Equal(operation, error.Fault!.Operation);
        return error.Fault;
    }

    public static string Text(ProtocolResponse response) => Encoding.UTF8.GetString(SoapWriter.ToBytes(response).Span);

    public static XElement Body(ProtocolResponse response) => Body(Text(response));

    public static XElement Body(string xml) => XElement.Parse(xml).Elements().Single().Elements().Single();
}
