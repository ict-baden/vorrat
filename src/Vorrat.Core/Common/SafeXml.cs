// SPDX-License-Identifier: MIT
using System.Xml;
using System.Xml.Linq;

namespace Vorrat.Core;

/// <summary>
/// Liest XML, das von außen kommt: ohne DTD, ohne fremde Verweise und mit begrenzter Tiefe. Die Tiefe steht fest, bevor ein Baum entsteht: Der
/// Aufwand dafür wächst mit ihrem Quadrat und lässt sich nicht abbrechen, und sehr tiefe Bäume ließen den Stapel überlaufen.
/// </summary>
public static class SafeXml
{
    /// <summary>Wurzelelement; wirft <see cref="XmlException"/>, wenn der Text kein XML oder zu tief verschachtelt ist.</summary>
    /// <param name="content">Inhalt.</param>
    /// <param name="maxDepth">So viele Elemente dürfen ineinander stehen.</param>
    /// <param name="maxCharacters">Längster Text; 0 ohne Grenze.</param>
    /// <param name="ct">Abbruch.</param>
    public static XElement Load(byte[] content, int maxDepth, long maxCharacters, CancellationToken ct)
    {
        using (var probe = Open(content, maxCharacters))
        {
            for (var nodes = 0; probe.Read(); nodes++)
            {
                if (probe.NodeType == XmlNodeType.Element && probe.Depth >= maxDepth) throw new XmlException($"depth > {maxDepth}");
                if (nodes % 1024 == 0) ct.ThrowIfCancellationRequested();
            }
        }
        ct.ThrowIfCancellationRequested();
        using var reader = Open(content, maxCharacters);
        return XElement.Load(reader);
    }

    private static XmlReader Open(byte[] content, long maxCharacters) => XmlReader.Create(new MemoryStream(content), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, MaxCharactersInDocument = maxCharacters, MaxCharactersFromEntities = 1024,
    });
}
