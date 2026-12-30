// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Vorrat.Core.Catalog;
using Vorrat.Upstream.Metadata;
using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;

namespace Vorrat.Core.Demo;

/// <summary>Womit ein Beispielrechner arbeitet.</summary>
[Flags]
internal enum DemoSystem
{
    /// <summary>Windows 11.</summary>
    Windows11 = 1,

    /// <summary>Windows 10 LTSC, wie es in Bediengeräten steckt.</summary>
    Ltsc = 2,

    /// <summary>Windows Server 2022.</summary>
    Server = 4,

    /// <summary>Alle.</summary>
    All = Windows11 | Ltsc | Server,
}

/// <summary>Ein Beispielupdate.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Series">Reihe: Das jüngste einer Reihe ersetzt alle früheren.</param>
/// <param name="Number">Stelle in der Reihe, aufsteigend.</param>
/// <param name="CreatedAt">Erschienen.</param>
/// <param name="Systems">Passt auf diese Rechner.</param>
/// <param name="Title">Titel für Ereignisse, in der Sprache der Demo.</param>
/// <param name="Sources">Update und Teil für den Katalog.</param>
internal sealed record DemoUpdate(Guid Id, string Series, int Number, DateTimeOffset CreatedAt, DemoSystem Systems, string Title, IReadOnlyList<CatalogSource> Sources)
{
    /// <summary>Verlangt einen Neustart.</summary>
    public bool Restarts { get; init; }
}

/// <summary>
/// Ein erfundener Katalog in Form und Benennung wie der echte. KB-Nummern, Builds, Größen und Prüfsummen sind ausgedacht; Dateien dazu gibt es nicht. Produkte und Klassifikationen
/// tragen ihre echten Kennungen, damit Vorschläge und Regeln sich verhalten wie im Betrieb.
/// </summary>
internal static class DemoCatalog
{
    public const string Windows11 = "windows11", Ltsc = "ltsc", Server = "server", Framework = "framework", Removal = "removal", Edge = "edge", Preview = "preview", Runtime = "runtime", Platform = "platform", Definitions = "definitions",
        Stack = "stack", Other = "security";

    private static readonly XNamespace Upd = "http://schemas.microsoft.com/msus/2002/12/Update", Cat = "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/Category", Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static readonly Guid Company = new("56309036-4c77-4dd9-951a-99ee9c246a94"), Windows = new("6964aab4-c5b5-43bd-a17d-ffb4346a8e1d"), Tools = new("48ce8c86-6850-4f68-8e9d-7dc8535ced60"), X64 = IdOf("x64");

    public static readonly Guid ProductWindows11 = new("72e7624a-5b00-45d2-b92f-e561c0a6a160"), ProductLtsc = new("d2085b71-5f1f-43a9-880d-ed159016d5c6"), ProductServer = new("71718f13-7324-4b0f-8f9e-2ca9dc978e53"),
        ProductDefender = new("8c3fcc84-7410-4a95-8b89-a166a0190486"), ProductEdge = new("69010383-ff55-4227-bd6c-d91c26f2643b"), ProductRuntime = new("64ccdfc7-8e8c-4404-a572-a3daf7dff673");

    /// <summary>Erfundene Artikelnummern liegen weit hinter den bisher vergebenen.</summary>
    private const int FirstKb = 5990100;

    /// <summary>Hersteller, Produkte, Klassifikationen und eine Regel, auch solche ohne Updates.</summary>
    public static IReadOnlyList<CatalogSource> Categories(DemoTexts texts, DateTimeOffset at)
    {
        return
        [
            Category(Company, "Company", Same("Microsoft"), null, at),
            Category(Windows, "ProductFamily", Same("Windows"), Company, at), Category(Tools, "ProductFamily", texts.All("category.tools"), Company, at),
            Product(ProductWindows11, "Windows 11"), Product(ProductLtsc, "Windows 10 LTSB"), Product(ProductServer, "Microsoft Server operating system-21H2"), Product(ProductDefender, "Microsoft Defender Antivirus"), Product(ProductEdge, "Microsoft Edge"),
            Product(ProductRuntime, ".NET 8.0", Tools), Product(new Guid("7dbb976d-6fa6-4365-9158-9d04dce7e981"), ".NET 10.0", Tools), Product(new Guid("f702a48c-919b-45d6-9aef-ca4248d50397"), "Windows Server 2019"),
            Product(new Guid("b256987d-4693-4c87-955d-dbb9341205eb"), "Microsoft Server Operating System-24H2"), Product(new Guid("b3c75dc1-155f-4be4-b015-3f1a91758e52"), "Windows 10, version 1903 and later"),
            Kind(KnownClassifications.SecurityUpdates, "security"), Kind(KnownClassifications.CriticalUpdates, "critical"), Kind(KnownClassifications.DefinitionUpdates, "definitions"), Kind(KnownClassifications.UpdateRollups, "rollups"),
            Kind(KnownClassifications.Updates, "updates"), Kind(KnownClassifications.Upgrades, "upgrades"), Kind(KnownClassifications.FeaturePacks, "featurePacks"),
            Source(X64, 100, Xml(X64, 100, at, "Detectoid", [new XAttribute("ExplicitlyDeployable", "false"), new XAttribute("DetectoidType", "Architecture")], Same("x64"), null)),
        ];

        CatalogSource Kind(Guid id, string key) => Category(id, "UpdateClassification", texts.All("category." + key), null, new DateTimeOffset(2024, 1, 9, 18, 0, 0, TimeSpan.Zero));
    }

    /// <summary>Erscheinungstage der monatlichen Updates, der jüngste zuerst: der zweite Dienstag, zuletzt vor mindestens zwölf Tagen.</summary>
    public static IReadOnlyList<DateTimeOffset> Releases(DateTimeOffset now, int count)
    {
        var result = new List<DateTimeOffset>();
        for (var month = new DateTimeOffset(now.Year, now.Month, 1, 18, 0, 0, TimeSpan.Zero); result.Count < count; month = month.AddMonths(-1))
        {
            var day = month.AddDays(((int)DayOfWeek.Tuesday - (int)month.DayOfWeek + 7) % 7 + 7);
            if (day <= now.AddDays(-12)) result.Add(day);
        }
        return result;
    }

    /// <summary>Alles, was in diesen Monaten erschien, dazu der Virenschutz der letzten drei Tage. Titel und Beschreibung stehen unter <c>demo.update.*</c>, im Wortlaut von Microsoft.</summary>
    public static IReadOnlyList<DemoUpdate> Updates(DemoTexts texts, DateTimeOffset now, IReadOnlyList<DateTimeOffset> releases)
    {
        var list = new List<DemoUpdate>();
        for (var n = 0; n < releases.Count; n++)
        {
            var at = releases[releases.Count - 1 - n];
            var month = at.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var kb = FirstKb + n * 20;
            var recent = releases.Count - 1 - n;
            Add(Windows11, DemoSystem.Windows11, ProductWindows11, KnownClassifications.SecurityUpdates, "Critical", kb, 3_620 + 41 * n, true, "windows.text", build: $"26200.{7100 + 190 * n}");
            Add(Ltsc, DemoSystem.Ltsc, ProductLtsc, KnownClassifications.SecurityUpdates, "Critical", kb + 1, 742 + 9 * n, true, "windows.text");
            Add(Server, DemoSystem.Server, ProductServer, KnownClassifications.SecurityUpdates, "Critical", kb + 2, 418 + 6 * n, true, "windows.text");
            Add(Framework, DemoSystem.Windows11, ProductWindows11, KnownClassifications.SecurityUpdates, "Important", kb + 3, 112 + n, true, "windows.text");
            Add(Removal, DemoSystem.All, ProductWindows11, KnownClassifications.UpdateRollups, null, 890830, 76, false, "removal.text", version: $"5.{130 + n}");
            Add(Edge, DemoSystem.Windows11 | DemoSystem.Server, ProductEdge, KnownClassifications.SecurityUpdates, "Important", null, 189 + n, false, "edge.text", version: $"{142 + n}", build: $"{142 + n}.0.{3595 + 55 * n}.{53 + 7 * n}");
            if (recent < 4) Add(Platform, DemoSystem.All, ProductDefender, KnownClassifications.DefinitionUpdates, null, 4052623, 21, false, "platform.text", version: $"4.18.{25100 + 10 * n}.{3 + n}");
            if (recent < 3) Add(Runtime, DemoSystem.Windows11, ProductRuntime, KnownClassifications.SecurityUpdates, "Important", kb + 4, 58, false, "runtime.text", version: $"{20 + n}");
            if (recent < 2)
            {
                Add(Preview, DemoSystem.Windows11, ProductWindows11, KnownClassifications.Updates, null, kb + 5, 3_655 + 41 * n, true, "windows.text", build: $"26200.{7180 + 190 * n}", days: 9, supersedes: false);
                Add(Stack, DemoSystem.Ltsc, ProductLtsc, KnownClassifications.CriticalUpdates, "Critical", kb + 6, 15, false, "stack.text");
            }

            void Add(string series, DemoSystem systems, Guid product, Guid classification, string? severity, int? article, int megabytes, bool restarts, string description, string version = "", string build = "", int days = 0, bool supersedes = true) =>
                list.Add(Update(texts, series, n, at.AddDays(days), systems, product, classification, severity, article, megabytes, restarts, [("month", month), ("kb", $"{article}"), ("version", version), ("build", build)], description, supersedes ? list : []));
        }

        list.Add(Update(texts, Other, 0, releases[0].AddDays(1), DemoSystem.Windows11, ProductWindows11, KnownClassifications.Updates, null, 5007651, 12, false, [("version", "10.0.29510.1001")], "security.text", []));
        for (var n = 0; n < 9; n++)
        {
            list.Add(Update(texts, Definitions, n, now.AddHours(-68 + 8 * n), DemoSystem.All, ProductDefender, KnownClassifications.DefinitionUpdates, null, 2267602, 138, false, [("version", $"1.449.{210 + 13 * n}.0")], "definitions.text", list));
        }
        return list;
    }

    /// <summary>Dasselbe Update als zurückgezogene Revision.</summary>
    public static CatalogSource Withdrawn(DemoUpdate update)
    {
        var bundle = update.Sources[^1];
        var xml = Encoding.Unicode.GetString(bundle.Xml.Span).Replace("PublicationState=\"Published\"", "PublicationState=\"Expired\"", StringComparison.Ordinal).Replace($"RevisionNumber=\"{bundle.Identity.Revision}\"", $"RevisionNumber=\"{bundle.Identity.Revision + 1}\"", StringComparison.Ordinal);
        return new CatalogSource(bundle.Identity with { Revision = bundle.Identity.Revision + 1 }, Encoding.Unicode.GetBytes(xml), []);
    }

    /// <summary>Feste Kennung zu einem Namen.</summary>
    public static Guid IdOf(string name)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("vorrat-demo:" + name)).AsSpan(0, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    private static DemoUpdate Update(DemoTexts texts, string series, int number, DateTimeOffset at, DemoSystem systems, Guid product, Guid classification, string? severity, int? kb, int megabytes, bool restarts,
        (string Name, string Value)[] values, string about, IReadOnlyList<DemoUpdate> earlier)
    {
        const int Revision = 200;
        var (titles, descriptions) = (texts.All("update." + series, values), texts.All("update." + about));
        var (id, part) = (IdOf($"{series}/{number}"), IdOf($"{series}/{number}/part"));
        var size = megabytes * 1024L * 1024 + number * 7_919;
        var file = $"{(kb is { } k ? $"windows-kb{k}" : series)}-x64_{number}.cab";
        var (sha1, sha256) = (SHA1.HashData(Encoding.UTF8.GetBytes(file + series)), SHA256.HashData(Encoding.UTF8.GetBytes(file + series)));
        var child = Xml(part, Revision, at, "Software", [new XAttribute("Handler", "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/Cbs"), new XElement(Upd + "InstallationBehavior", new XAttribute("RebootBehavior", restarts ? "CanRequestReboot" : "NeverReboots"))],
            titles, null, new XElement(Upd + "Relationships", new XElement(Upd + "Prerequisites", Id(X64))),
            new XElement(Upd + "Files", new XElement(Upd + "File", new XAttribute("Digest", Convert.ToBase64String(sha1)), new XAttribute("DigestAlgorithm", "SHA1"), new XAttribute("FileName", file), new XAttribute("Size", size),
                new XAttribute("Modified", Time(at)), new XAttribute("PatchingType", "SelfContained"), new XElement(Upd + "AdditionalDigest", new XAttribute("Algorithm", "SHA256"), Convert.ToBase64String(sha256)))));
        var older = earlier.Where(u => u.Series == series).Select(u => Id(u.Id)).ToList();
        var bundle = Xml(id, Revision, at, "Software",
            [new XAttribute("ExplicitlyDeployable", "true"), severity is null ? null : new XAttribute("MsrcSeverity", severity), new XElement(Upd + "SupportUrl", "https://support.microsoft.com/help"), kb is null ? null : new XElement(Upd + "KBArticleID", kb)],
            titles, descriptions,
            new XElement(Upd + "Relationships", new XElement(Upd + "Prerequisites", Group(product), Group(classification)), older.Count == 0 ? null : new XElement(Upd + "SupersededUpdates", older),
                new XElement(Upd + "BundledUpdates", new XElement(Upd + "AtLeastOne", Id(part, Revision)))));
        var url = new Upstream.UpstreamFileUrl(Convert.ToHexStringLower(sha1), new Uri($"http://download.windowsupdate.com/d/demo/{file}"));
        return new DemoUpdate(id, series, number, at, systems, titles[texts.Language], [Source(part, Revision, child) with { Urls = [url] }, Source(id, Revision, bundle)]) { Restarts = restarts };
    }

    /// <summary>Eigennamen heißen in jeder Sprache gleich.</summary>
    private static Dictionary<string, string> Same(string name) => new() { ["en"] = name };

    private static CatalogSource Product(Guid id, string title, Guid? family = null) => Category(id, "Product", Same(title), family ?? Windows, new DateTimeOffset(2024, 1, 9, 18, 0, 0, TimeSpan.Zero));

    private static CatalogSource Category(Guid id, string type, IReadOnlyDictionary<string, string> titles, Guid? parent, DateTimeOffset at) => Source(id, 100, Xml(id, 100, at, "Category", [new XAttribute("Handler", Cat.NamespaceName)], titles, null,
        parent is { } p ? new XElement(Upd + "Relationships", new XElement(Upd + "Prerequisites", Id(p))) : null,
        new XElement(Upd + "HandlerSpecificData", new XAttribute(XNamespace.Xmlns + "cat", Cat), new XAttribute(Xsi + "type", "cat:Category"), new XElement(Cat + "CategoryInformation", new XAttribute("CategoryType", type)))));

    private static CatalogSource Source(Guid id, int revision, string xml) => new(new UpdateIdentity(id, revision), Encoding.Unicode.GetBytes(xml), []);

    private static string Xml(Guid id, int revision, DateTimeOffset at, string type, object?[] properties, IReadOnlyDictionary<string, string> titles, IReadOnlyDictionary<string, string>? descriptions, params XElement?[] rest) => new XElement(Upd + "Update",
        new XAttribute(XNamespace.Xmlns + "upd", Upd), new XAttribute(XNamespace.Xmlns + "xsi", Xsi), Id(id, revision),
        new XElement(Upd + "Properties", new XAttribute("DefaultPropertiesLanguage", "en"), new XAttribute("UpdateType", type), new XAttribute("PublicationState", "Published"), new XAttribute("CreationDate", Time(at)), properties),
        new XElement(Upd + "LocalizedPropertiesCollection", titles.Select(t => Text(t.Key == "zh-Hans" ? "zh-cn" : t.Key, t.Value, descriptions?[t.Key]))), rest).ToString(SaveOptions.DisableFormatting);

    private static XElement Text(string language, string title, string? description) =>
        new(Upd + "LocalizedProperties", new XElement(Upd + "Language", language), new XElement(Upd + "Title", title), description is null ? null : new XElement(Upd + "Description", description));

    private static XElement Id(Guid id, int? revision = null) => new(Upd + "UpdateIdentity", new XAttribute("UpdateID", id), revision is null ? null : new XAttribute("RevisionNumber", revision));

    private static XElement Group(Guid id) => new(Upd + "AtLeastOne", new XAttribute("IsCategory", "true"), Id(id));

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
