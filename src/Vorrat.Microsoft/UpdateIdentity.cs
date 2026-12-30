// SPDX-License-Identifier: MIT
namespace Vorrat.Upstream;

/// <summary>Ein Update in einer bestimmten Revision, wie Microsoft es benennt.</summary>
/// <param name="UpdateId">Kennung des Updates; bleibt über alle Revisionen gleich.</param>
/// <param name="Revision">Nummer der Revision.</param>
public readonly record struct UpdateIdentity(Guid UpdateId, int Revision)
{
    /// <summary>Kennung und Revision, getrennt durch einen Punkt.</summary>
    public override string ToString() => $"{UpdateId:D}.{Revision}";
}
