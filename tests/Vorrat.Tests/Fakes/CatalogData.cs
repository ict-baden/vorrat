// SPDX-License-Identifier: MIT
using System.Text;
using Vorrat.Core;
using Vorrat.Core.Catalog;
using Vorrat.Upstream;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Tests;

/// <summary>
/// Füllt den Katalog eines Testservers mit erfundenen Updates. Der Katalog selbst ist überall der echte; nur Module, die es noch nicht gibt oder die ein Test
/// steuern will, ersetzt ein Nachbau aus diesem Ordner.
/// </summary>
public static class CatalogData
{
    /// <summary>Nimmt Updates auf und veröffentlicht sie, zum Beispiel <c>await server.AddUpdatesAsync([.. FakeCatalog.Standard()])</c>.</summary>
    public static async Task<CatalogImportResult> AddUpdatesAsync(this VorratFixture server, params IReadOnlyList<FakeUpdate> updates)
    {
        var writer = server.Get<ICatalogWriter>();
        var result = await writer.ImportAsync(Actor.System(), updates.AsSources());
        await writer.PublishAsync(Actor.System());
        return result;
    }

    /// <summary>Updates als Quelle für <see cref="ICatalogWriter.ImportAsync"/>, mit erfundenen Adressen der Dateien.</summary>
    public static async IAsyncEnumerable<CatalogSource> AsSources(this IEnumerable<FakeUpdate> updates)
    {
        foreach (var update in updates) yield return update.AsSource();
        await Task.CompletedTask;
    }

    /// <summary>Ein Update als Quelle.</summary>
    public static CatalogSource AsSource(this FakeUpdate update) => new(update.Identity, update.XmlBytes, [.. update.Files.Select(f => new UpstreamFileUrl(f.Sha1, new Uri($"http://download.windowsupdate.com/d/{f.Name}")))]);

    /// <summary>Dasselbe Update als höhere Revision.</summary>
    public static FakeUpdate Revised(this FakeUpdate update, int revision) => update with
    {
        Identity = update.Identity with { Revision = revision },
        Xml = ReplaceFirst(update.Xml, $"RevisionNumber=\"{update.Identity.Revision}\"", $"RevisionNumber=\"{revision}\""),
    };

    /// <summary>Dasselbe Update, von Microsoft zurückgezogen.</summary>
    public static FakeUpdate Expired(this FakeUpdate update) => update with { Xml = ReplaceFirst(update.Xml, "PublicationState=\"Published\"", "PublicationState=\"Expired\"") };

    private static string ReplaceFirst(string text, string old, string value)
    {
        var at = text.IndexOf(old, StringComparison.Ordinal);
        return at < 0 ? throw new InvalidOperationException($"„{old}“ kommt nicht vor.") : new StringBuilder(text).Replace(old, value, at, old.Length).ToString();
    }
}
