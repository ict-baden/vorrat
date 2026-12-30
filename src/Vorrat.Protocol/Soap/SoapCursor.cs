// SPDX-License-Identifier: MIT
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Xml;

namespace Vorrat.Protocol;

/// <summary>
/// Liest eine Anfrage in einem Zug von vorn nach hinten. Jeder Schritt zählt gegen die Grenzen, auch in übergangenen Teilen. Unbekannte Elemente
/// werden übergangen, weil neuere Windows-Fassungen welche mitschicken; doppelte bekannte Elemente und falsche Werte sind ein Fehler.
/// Jede Lesemethode beginnt auf dem Anfang eines Elements und endet hinter seinem Ende.
/// </summary>
internal sealed class SoapCursor(XmlReader reader, ProtocolLimits limits)
{
    private const string SchemaInstance = "http://www.w3.org/2001/XMLSchema-instance";
    private int _elements;

    public string Namespace { get; set; } = "";
    public WindowsOperation? Operation { get; set; }
    public string Path { get; private set; } = "";
    public XmlNodeType NodeType => reader.NodeType;
    public bool IsAt(string name, string ns) => reader.NodeType == XmlNodeType.Element && reader.LocalName == name && reader.NamespaceURI == ns;

    /// <summary>Nächster Knoten, mit Prüfung von Tiefe und Zahl.</summary>
    public bool Advance()
    {
        if (!reader.Read()) return false;
        if (reader.NodeType != XmlNodeType.Element) return true;
        if (reader.Depth >= limits.MaxDepth) throw new ProtocolException(400, $"Mehr als {limits.MaxDepth} Ebenen");
        if (++_elements > limits.MaxElements) throw new ProtocolException(400, $"Mehr als {limits.MaxElements} Elemente");
        return true;
    }

    public ProtocolException Invalid(string? name = null) => new(ClientFaultCode.InvalidParameters, name ?? Path, Operation);

    /// <summary>Ruft <paramref name="read"/> mit Name und Namensraum für jedes Kindelement auf; es muss das Element lesen oder übergehen.</summary>
    public void Each(Action<string, string> read)
    {
        var outer = Path;
        if (reader.IsEmptyElement) { Advance(); return; }
        Advance();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType == XmlNodeType.SignificantWhitespace) { Advance(); continue; }
            if (reader.NodeType != XmlNodeType.Element) throw Invalid();
            Path = reader.LocalName;
            read(reader.LocalName, reader.NamespaceURI);
            Path = outer;
        }
        Advance();
    }

    /// <summary>Liest die Kindelemente im Namensraum des Dienstes. <paramref name="take"/> liest ein bekanntes Element und gibt <c>true</c> zurück oder lässt es stehen.</summary>
    public void Children(Func<string, bool> take, bool repeats = false)
    {
        HashSet<string>? seen = repeats ? null : new(StringComparer.Ordinal);
        Each((name, ns) =>
        {
            if (ns != Namespace || !take(name)) Skip();
            else if (seen is not null && !seen.Add(name)) throw Invalid();
        });
    }

    public void Skip()
    {
        var depth = reader.Depth;
        if (reader.IsEmptyElement) { Advance(); return; }
        while (Advance() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth)) { }
        Advance();
    }

    public bool IsNil() => reader.GetAttribute("nil", SchemaInstance) is "true" or "1";

    public string? Text(int? max = null)
    {
        if (IsNil()) { Skip(); return null; }
        if (reader.IsEmptyElement) { Advance(); return ""; }
        var limit = max ?? limits.MaxTextLength;
        var (text, more) = ("", (StringBuilder?)null);
        Advance();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)) throw Invalid();
            var part = reader.Value;
            if ((more?.Length ?? text.Length) + part.Length > limit) throw Invalid();
            if (text.Length == 0 && more is null) text = part;
            else (more ??= new StringBuilder(text)).Append(part);
            Advance();
        }
        Advance();
        return more?.ToString() ?? text;
    }

    public string LongText() => Text(limits.MaxLongTextLength) ?? "";

    public int Int() => int.TryParse(Value(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : throw Invalid();

    public bool Bool() => Value() switch { "true" or "1" => true, "false" or "0" => false, _ => throw Invalid() };

    public Guid Guid() => System.Guid.TryParseExact(Value(), "D", out var value) ? value : throw Invalid();

    /// <summary>Zeitpunkt. Ohne Angabe der Zeitzone gilt UTC, so schreiben ältere Rechner (MS-WUSP 4).</summary>
    public DateTimeOffset Time()
    {
        try
        {
            var value = XmlConvert.ToDateTime(Value(), XmlDateTimeSerializationMode.RoundtripKind);
            return new DateTimeOffset(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());
        }
        catch (Exception e) when (e is FormatException or ArgumentException or OverflowException) { throw Invalid(); }
    }

    public byte[] Bytes(int max)
    {
        var text = Text(checked(max * 2 + 64));
        if (text is null) return [];
        var buffer = new byte[Base64.GetMaxDecodedFromUtf8Length(text.Length)];
        if (!Convert.TryFromBase64String(text, buffer, out var length) || length > max) throw Invalid();
        return buffer.AsSpan(0, length).ToArray();
    }

    public List<T> List<T>(string item, int max, Func<T> read)
    {
        var (list, owner) = (new List<T>(), Path);
        Children(name =>
        {
            if (name != item) return false;
            if (list.Count >= max) throw Invalid(owner);
            list.Add(read());
            return true;
        }, repeats: true);
        return list;
    }

    private string Value() => (Text(128) ?? "").Trim();
}
