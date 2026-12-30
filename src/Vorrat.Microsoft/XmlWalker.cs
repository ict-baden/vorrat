// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Text;
using System.Xml;

namespace Vorrat.Upstream;

/// <summary>
/// Vorwärtslauf durch fremdes XML ohne Baum: ohne DTD und fremde Verweise, mit Grenzen für Länge, Tiefe, Zahl und einzelne Werte. Verstöße und
/// beschädigtes XML ergeben <see cref="XmlException"/>.
/// </summary>
internal sealed class XmlWalker : IDisposable
{
    private readonly int _maxDepth, _maxElements, _maxValue;
    private readonly CancellationToken _ct;
    private readonly char[] _chunk = new char[1024];
    private int _elements, _nodes;

    public XmlWalker(TextReader text, long maxCharacters, int maxElements, int maxDepth, int maxValue, CancellationToken ct)
    {
        (_maxElements, _maxDepth, _maxValue, _ct) = (maxElements, maxDepth, maxValue, ct);
        Reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, MaxCharactersInDocument = maxCharacters, MaxCharactersFromEntities = maxCharacters,
        });
    }

    /// <summary>Steht beim Aufruf eines Kindes auf dessen Anfang.</summary>
    public XmlReader Reader { get; }

    /// <summary>Geht zum Wurzelelement.</summary>
    public void MoveToRoot()
    {
        while (Reader.NodeType != XmlNodeType.Element)
        {
            if (!Read()) throw new XmlException("Kein Element.");
        }
    }

    /// <summary>Liest den Rest, damit auch Fehler am Ende auffallen.</summary>
    public void Finish()
    {
        while (Read()) { }
    }

    /// <summary>Ruft <paramref name="child"/> für jedes direkte Kind auf. Es darf sein Element ganz, teilweise oder gar nicht lesen.</summary>
    public void Children(Action child)
    {
        if (Reader.IsEmptyElement) return;
        var depth = Reader.Depth;
        while (Read())
        {
            if (Reader.Depth == depth) return; // Endmarke des Elements
            if (Reader.NodeType == XmlNodeType.Element && Reader.Depth == depth + 1) child();
        }
    }

    /// <summary>Text des Elements ohne den seiner Kinder.</summary>
    public string Text(int? maxLength = null)
    {
        if (Reader.IsEmptyElement) return "";
        var depth = Reader.Depth;
        var text = new StringBuilder();
        while (Read() && Reader.Depth > depth)
        {
            if (Reader.Depth != depth + 1 || Reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)) continue;
            for (int count; (count = Reader.ReadValueChunk(_chunk, 0, _chunk.Length)) > 0;)
            {
                if (text.Length + count > (maxLength ?? _maxValue)) throw new XmlException("Ein Text ist zu lang.");
                text.Append(_chunk, 0, count);
            }
        }
        return text.ToString();
    }

    /// <summary>Inhalt des Elements aus Base64, ohne Umweg über eine Zeichenkette: Gepackte Metadaten sind mehrere Megabyte lang.</summary>
    public byte[] Base64()
    {
        if (Reader.IsEmptyElement) return [];
        var depth = Reader.Depth;
        using var encoded = new MemoryStream();
        var bytes = new byte[_chunk.Length];
        while (Read() && Reader.Depth > depth)
        {
            if (Reader.Depth != depth + 1 || Reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA)) continue;
            for (int count; (count = Reader.ReadValueChunk(_chunk, 0, _chunk.Length)) > 0;)
            {
                if (Ascii.FromUtf16(_chunk.AsSpan(0, count), bytes, out var written) != OperationStatus.Done) throw new XmlException("Ungültiges Base64.");
                encoded.Write(bytes, 0, written);
            }
        }
        var data = encoded.GetBuffer().AsSpan(0, (int)encoded.Length);
        return System.Buffers.Text.Base64.DecodeFromUtf8InPlace(data, out var length) == OperationStatus.Done ? data[..length].ToArray() : throw new XmlException("Ungültiges Base64.");
    }

    /// <summary>Attribut des Elements; <c>null</c>, wenn es fehlt.</summary>
    public string? Attribute(string name)
    {
        var value = Reader.GetAttribute(name);
        return value is null || value.Length <= _maxValue ? value : throw new XmlException($"{name} ist zu lang.");
    }

    public void Dispose() => Reader.Dispose();

    private bool Read()
    {
        if (++_nodes % 4096 == 0) _ct.ThrowIfCancellationRequested();
        if (!Reader.Read()) return false;
        if (Reader.NodeType != XmlNodeType.Element) return true;
        if (Reader.Depth >= _maxDepth) throw new XmlException($"Mehr als {_maxDepth} Ebenen.");
        if (++_elements > _maxElements) throw new XmlException($"Mehr als {_maxElements} Elemente.");
        return true;
    }
}
