// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Vorrat.Upstream.Tests.Fakes;

/// <summary>Eine erfundene Update-Datei samt Inhalt.</summary>
public sealed record FakeFile(string Name, byte[] Content)
{
    /// <summary>SHA-1 in Kleinbuchstaben.</summary>
    public string Sha1 { get; } = Convert.ToHexStringLower(SHA1.HashData(Content));

    /// <summary>SHA-256 in Kleinbuchstaben.</summary>
    public string Sha256 { get; } = Convert.ToHexStringLower(SHA256.HashData(Content));
}

/// <summary>Ein erfundenes Update mit echtem Aufbau: Die Form des XML entspricht der von Microsoft, alle Angaben sind ausgedacht.</summary>
public sealed record FakeUpdate(UpdateIdentity Identity, string Xml)
{
    private static readonly XNamespace Upd = "http://schemas.microsoft.com/msus/2002/12/Update", Cat = "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/Category", Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>Kategorie, Klassifikation oder Regel: kommt mit der Liste der Kategorien.</summary>
    public bool IsCategory { get; init; }

    /// <summary>Produkte, zu denen das Update gehört.</summary>
    public IReadOnlyList<Guid> Products { get; init; } = [];

    /// <summary>Klassifikation.</summary>
    public Guid? Classification { get; init; }

    /// <summary>Teile des Bündels; sie stehen mit in der Liste der Updates.</summary>
    public IReadOnlyList<UpdateIdentity> Children { get; init; } = [];

    /// <summary>Dateien.</summary>
    public IReadOnlyList<FakeFile> Files { get; init; } = [];

    /// <summary>Das XML, wie der Dienst es verpackt: UTF-16 ohne Marke.</summary>
    public byte[] XmlBytes => Encoding.Unicode.GetBytes(Xml);

    /// <summary>Kategorie: <c>Company</c>, <c>ProductFamily</c>, <c>Product</c> oder <c>UpdateClassification</c>.</summary>
    public static FakeUpdate Category(Guid id, string type, string title, Guid? parent = null, int revision = 100) => new(new UpdateIdentity(id, revision), Build(id, revision,
        Properties("Category", new XAttribute("Handler", Cat.NamespaceName)),
        [Text("en", title, title + " (en)"), Text("de", title + " DE", null)],
        parent is { } p ? new XElement(Upd + "Relationships", new XElement(Upd + "Prerequisites", Id(p))) : null,
        new XElement(Upd + "HandlerSpecificData", new XAttribute(XNamespace.Xmlns + "cat", Cat), new XAttribute(Xsi + "type", "cat:Category"), new XElement(Cat + "CategoryInformation", new XAttribute("CategoryType", type)))))
    {
        IsCategory = true,
    };

    /// <summary>Regel, mit der Windows eine Eigenschaft feststellt.</summary>
    public static FakeUpdate Detectoid(Guid id, string title, int revision = 100) => new(new UpdateIdentity(id, revision), Build(id, revision,
        Properties("Detectoid", new XAttribute("ExplicitlyDeployable", "false"), new XAttribute("DetectoidType", "Architecture")), [Text("en", title, null)]))
    {
        IsCategory = true,
    };

    /// <summary>Softwareupdate mit Dateien, in der Regel Teil eines Bündels.</summary>
    public static FakeUpdate Software(Guid id, string title, IReadOnlyList<FakeFile> files, int revision = 200, IReadOnlyList<Guid>? prerequisites = null) => new(new UpdateIdentity(id, revision), Build(id, revision,
        Properties("Software", new XAttribute("Handler", "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/Cbs"), new XElement(Upd + "InstallationBehavior", new XAttribute("RebootBehavior", "CanRequestReboot"))),
        [Text("en", title, null)],
        prerequisites is null ? null : new XElement(Upd + "Relationships", new XElement(Upd + "Prerequisites", prerequisites.Select(p => Id(p)))),
        new XElement(Upd + "Files", files.Select(File))))
    {
        Files = files,
    };

    /// <summary>Bündel, wie es freigegeben wird.</summary>
    public static FakeUpdate Bundle(Guid id, string title, string kb, Guid product, Guid classification, IReadOnlyList<FakeUpdate> children, int revision = 200, IReadOnlyList<Guid>? supersedes = null, string severity = "Critical") => new(new UpdateIdentity(id, revision), Build(id, revision,
        Properties("Software", new XAttribute("ExplicitlyDeployable", "true"), new XAttribute("MsrcSeverity", severity), new XElement(Upd + "KBArticleID", kb)),
        [Text("en", title, "Install this update."), Text("de", title + " (deutsch)", "Installieren Sie dieses Update.")],
        new XElement(Upd + "Relationships",
            new XElement(Upd + "Prerequisites", Group(product), Group(classification)),
            supersedes is null ? null : new XElement(Upd + "SupersededUpdates", supersedes.Select(s => Id(s))),
            new XElement(Upd + "BundledUpdates", children.Select(c => new XElement(Upd + "AtLeastOne", Id(c.Identity.UpdateId, c.Identity.Revision)))))))
    {
        Products = [product], Classification = classification, Children = [.. children.Select(c => c.Identity)],
    };

    /// <summary>Dasselbe Update mit Regeln, nach denen Windows es für installiert und für installierbar hält.</summary>
    public FakeUpdate WithRules(string installed, string installable) => this with
    {
        Xml = Xml.Replace("</upd:Update>", $"<upd:ApplicabilityRules xmlns:lar=\"http://schemas.microsoft.com/msus/2002/12/LogicalApplicabilityRules\" xmlns:bar=\"http://schemas.microsoft.com/msus/2002/12/BaseApplicabilityRules\"><upd:IsInstalled>{installed}</upd:IsInstalled><upd:IsInstallable>{installable}</upd:IsInstallable></upd:ApplicabilityRules></upd:Update>", StringComparison.Ordinal),
    };

    /// <summary>
    /// Regeln eines kumulativen Updates für eine Fassung von Windows, in der Form von Microsoft: installiert, sobald das System mindestens diesen Stand hat, auch wenn es eine ganz andere Fassung
    /// ist; installierbar nur auf dieser Fassung ab dem Stand <paramref name="from"/>.
    /// </summary>
    public FakeUpdate ForWindows(int build, int revision, int from = 1) => WithRules($"<upd:ProductReleaseInstalled Name=\"Client.OS.RS2.AMD64\" Version=\"10.0.{build}.{revision}\" />",
        $"""
        <lar:And>
          <lar:And><lar:Not><DeviceAttribute Name="OSSkuId" Type="String" Comparison="EqualTo" Value="119" /></lar:Not><lar:Not><DeviceAttribute Name="sku" Type="String" Comparison="EqualTo" Value="119" /></lar:Not></lar:And>
          <DeviceAttribute Name="OSVersion" Type="Version" Comparison="GreaterThanOrEqualTo" Value="10.0.{build}.{from}" />
          <DeviceAttribute Name="OSVersion" Type="Version" Comparison="LessThan" Value="10.0.{build + 1}.0" />
        </lar:And>
        """);

    private static string Build(Guid id, int revision, XElement properties, XElement[] texts, params XElement?[] rest) => new XElement(Upd + "Update",
        new XAttribute(XNamespace.Xmlns + "upd", Upd), new XAttribute(XNamespace.Xmlns + "xsi", Xsi), Id(id, revision), properties, new XElement(Upd + "LocalizedPropertiesCollection", texts), rest).ToString(SaveOptions.DisableFormatting);

    private static XElement Properties(string type, params object[] content) => new(Upd + "Properties",
        new XAttribute("DefaultPropertiesLanguage", "en"), new XAttribute("UpdateType", type), new XAttribute("PublicationState", "Published"), new XAttribute("CreationDate", "2026-01-13T18:00:00Z"), content);

    private static XElement Text(string language, string title, string? description) => new(Upd + "LocalizedProperties",
        new XElement(Upd + "Language", language), new XElement(Upd + "Title", title), description is null ? null : new XElement(Upd + "Description", description));

    private static XElement Id(Guid id, int? revision = null) => new(Upd + "UpdateIdentity", new XAttribute("UpdateID", id), revision is null ? null : new XAttribute("RevisionNumber", revision));

    private static XElement Group(Guid id) => new(Upd + "AtLeastOne", new XAttribute("IsCategory", "true"), Id(id));

    private static XElement File(FakeFile file) => new(Upd + "File",
        new XAttribute("Digest", Convert.ToBase64String(Convert.FromHexString(file.Sha1))), new XAttribute("DigestAlgorithm", "SHA1"), new XAttribute("FileName", file.Name), new XAttribute("Size", file.Content.Length), new XAttribute("Modified", "2026-01-13T18:00:00Z"), new XAttribute("PatchingType", "SelfContained"),
        new XElement(Upd + "AdditionalDigest", new XAttribute("Algorithm", "SHA256"), Convert.ToBase64String(Convert.FromHexString(file.Sha256))));
}

/// <summary>Ein kleiner erfundener Katalog: ein Hersteller, zwei Produkte, zwei Klassifikationen, eine Regel, je Produkt ein Bündel mit einer Datei.</summary>
public static class FakeCatalog
{
    /// <summary>Hersteller.</summary>
    public static readonly Guid Company = new("56309036-0000-4000-8000-000000000001");

    /// <summary>Erstes Produkt.</summary>
    public static readonly Guid ProductA = new("a0000000-0000-4000-8000-000000000001");

    /// <summary>Zweites Produkt.</summary>
    public static readonly Guid ProductB = new("a0000000-0000-4000-8000-000000000002");

    /// <summary>„Sicherheitsupdates“, mit der echten Kennung.</summary>
    public static readonly Guid Security = new("0fa1201d-4330-4fa8-8ae9-b877473b6441");

    /// <summary>„Updates“, mit der echten Kennung.</summary>
    public static readonly Guid Updates = new("cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83");

    /// <summary>Regel „x64“.</summary>
    public static readonly Guid X64 = new("d0000000-0000-4000-8000-000000000001");

    /// <summary>Bündel für das erste Produkt, Sicherheitsupdate.</summary>
    public static readonly Guid BundleA = new("b0000000-0000-4000-8000-000000000001");

    /// <summary>Bündel für das zweite Produkt, Update.</summary>
    public static readonly Guid BundleB = new("b0000000-0000-4000-8000-000000000002");

    /// <summary>Teil von <see cref="BundleA"/>.</summary>
    public static readonly Guid ChildA = new("c0000000-0000-4000-8000-000000000001");

    /// <summary>Teil von <see cref="BundleB"/>.</summary>
    public static readonly Guid ChildB = new("c0000000-0000-4000-8000-000000000002");

    /// <summary>Alle Einträge.</summary>
    public static IReadOnlyList<FakeUpdate> Standard()
    {
        var childA = FakeUpdate.Software(ChildA, "Child A", [new FakeFile("windows-kb9000001-x64.cab", Content(200_000, 1))], prerequisites: [X64]);
        var childB = FakeUpdate.Software(ChildB, "Child B", [new FakeFile("windows-kb9000002-x64.cab", Content(5_000, 2))], prerequisites: [X64]);
        return
        [
            FakeUpdate.Category(Company, "Company", "Example Company"),
            FakeUpdate.Category(ProductA, "Product", "Example OS 1", Company),
            FakeUpdate.Category(ProductB, "Product", "Example OS 2", Company),
            FakeUpdate.Category(Security, "UpdateClassification", "Security Updates"),
            FakeUpdate.Category(Updates, "UpdateClassification", "Updates"),
            FakeUpdate.Detectoid(X64, "x64"),
            childA,
            childB,
            FakeUpdate.Bundle(BundleA, "2026-01 Cumulative Update for Example OS 1 (KB9000001)", "9000001", ProductA, Security, [childA]),
            FakeUpdate.Bundle(BundleB, "2026-01 Update for Example OS 2 (KB9000002)", "9000002", ProductB, Updates, [childB], severity: "Low"),
        ];
    }

    /// <summary>Wiederholbar zufälliger Inhalt.</summary>
    public static byte[] Content(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }
}
