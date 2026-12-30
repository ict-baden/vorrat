// SPDX-License-Identifier: MIT
using System.Text;
using Vorrat.Upstream.Metadata;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Upstream.Tests;

public class UpdateMetadataParserTests
{
    private const string Sha1 = "a9993e364706816aba3e25717850c26c9cd0d89d", Sha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Theory]
    [InlineData("company", UpdateKind.Category, "Company", "Example Company")]
    [InlineData("product", UpdateKind.Product, "Product", "Example OS")]
    [InlineData("classification", UpdateKind.Classification, "UpdateClassification", "Security Updates")]
    [InlineData("detectoid", UpdateKind.Detectoid, null, "Example OS x64")]
    [InlineData("cbs-child", UpdateKind.Software, null, "Example package x64")]
    [InlineData("driver", UpdateKind.Driver, null, "Example - Net - 1.0.0.0")]
    public void ErkenntDieArt(string fixture, UpdateKind kind, string? type, string title)
    {
        var update = Load(fixture);
        Assert.Equal((kind, type, title), (update.Kind, update.CategoryType, update.TextFor("en").Title));
    }

    [Fact]
    public void Produkt()
    {
        var update = Load("product");
        Assert.True(update.ExcludedByDefault);
        Assert.Equal("Category", update.Handler);
        Assert.Equal([Id(1)], Assert.Single(update.Prerequisites).AnyOf);
        Assert.Equal("Beispiel-Betriebssystem", update.TextFor("de-DE").Title);
        Assert.Equal("Example OS", update.TextFor("ja").Title);
        Assert.Equal(new DateTimeOffset(2024, 5, 15, 5, 50, 0, TimeSpan.Zero), update.CreationDate);
    }

    [Fact]
    public void Buendel()
    {
        var update = Load("bundle");

        Assert.Equal(new UpdateIdentity(Id(5), 201), update.Identity);
        Assert.Equal(("9000001", "Critical", null, null), (update.KbArticle, update.Severity, update.SecurityBulletin, update.Handler));
        Assert.True(update is { IsBundle: true, ExplicitlyDeployable: true, IsExpired: false, IsBeta: false, CanInstall: false, CanUninstall: false, HasEula: false, IsEncrypted: false });
        Assert.Equal(["10000000-0000-4000-8000-000000000003 False", $"{Id(2)},{Id(0x12)} True", $"{KnownClassifications.SecurityUpdates} True"], update.Prerequisites.Select(p => $"{string.Join(',', p.AnyOf)} {p.IsCategory}"));
        Assert.Equal(KnownClassifications.SecurityUpdates, update.ClassificationId);
        Assert.Equal([Id(2), Id(0x12)], update.ProductIds);
        Assert.Equal([Id(0xb1), Id(0xb2)], update.SupersededUpdates);
        Assert.Equal([$"{Id(4)}.200", $"{Id(0xc1)}.100,{Id(0xc2)}.101"], update.BundledUpdates.Select(b => string.Join(',', b.AnyOf)));
        Assert.Equal(new UpdateText("de", "2026-01 Kumulatives Update (KB9000001)", "Installieren Sie dieses Update & starten Sie neu.", "Über die Systemsteuerung.", "https://support.example.com/kb/9000001", "https://support.example.com/"), update.TextFor("de"));
    }

    [Fact]
    public void EinzelupdateMitDateien()
    {
        var update = Load("cbs-child");

        Assert.Equal(("Cbs", "1.4", "10.0.26100.1"), (update.Handler, update.CompatibleProtocolVersion, update.ReleaseVersion));
        Assert.Equal(RebootBehavior.CanRequestReboot, update.Installation!.Reboot);
        Assert.Equal(RebootBehavior.AlwaysRequiresReboot, update.Uninstallation!.Reboot);
        Assert.Equal([1, 2], update.Prerequisites.Select(p => p.AnyOf.Count));
        Assert.Null(update.ClassificationId);
        Assert.Equal(2, update.Files.Count);
        Assert.Equal(new UpdateFile("Windows11.0-KB9000001-x64.cab", 6026932616, Sha1, Sha256, "SelfContained", null, new DateTimeOffset(2026, 1, 13, 18, 0, 0, TimeSpan.Zero), false), update.Files[0]);
        Assert.Equal(("Express", "ServicingStack", null), (update.Files[1].PatchingType, update.Files[1].PatchingTypePreferred, update.Files[1].Sha256));
    }

    [Fact]
    public void ZurueckgezogeneDefinitionOhneNeustart()
    {
        var update = Load("definition-expired");
        Assert.True(update is { IsExpired: true, CanInstall: true, CanUninstall: false });
        Assert.Equal(new UpdateBehavior(RebootBehavior.NeverReboots, "Minor", false, true), update.Installation);
    }

    [Fact]
    public void BetriebssystemteilMitFremdemInhalt()
    {
        var update = Load("os-installer");
        Assert.Equal(("OSInstaller", true), (update.Handler, update.IsOsUpgrade));
        Assert.Equal("Metadata", Assert.Single(update.Files).PatchingTypePreferred);
    }

    [Fact]
    public void LizenzbedingungenUndBulletin()
    {
        var update = Load("eula-bulletin");
        Assert.Equal(("MS99-001", "900008", true, true), (update.SecurityBulletin, update.KbArticle, update.HasEula, update.IsBeta));
        var eula = Assert.Single(update.EulaFiles);
        Assert.Equal(("en", "US", "eula-en.txt", 1200, Sha256), (eula.Language, eula.GeoId, eula.File.Name, eula.File.Size, eula.File.Sha256));
        Assert.Empty(update.Files);
    }

    [Fact]
    public void Verschluesselt()
    {
        var update = Load("encrypted");
        Assert.True(update.IsEncrypted);
        Assert.True(Assert.Single(update.Files).IsEncrypted);
        Assert.Equal(["FileUrl", "FileDecryption"], update.SecuredFragments);
    }

    [Fact]
    public void UnbekanntesWirdUebergangen()
    {
        var update = Load("unknown-elements");
        Assert.Equal(new UpdateIdentity(Id(0xb), 5), update.Identity);
        Assert.Equal(("9000011", "en", "Titre <spécial>"), (update.KbArticle, update.DefaultLanguage, update.TextFor("de").Title));
        Assert.Equal(RebootBehavior.CanRequestReboot, update.Installation!.Reboot); // im Zweifel mit Neustart rechnen
    }

    [Fact]
    public void AlleKodierungenErgebenDasselbe()
    {
        var text = Read("bundle");
        foreach (var encoding in (Encoding[])[new UnicodeEncoding(false, false), new UnicodeEncoding(false, true), new UnicodeEncoding(true, false), new UnicodeEncoding(true, true), new UTF8Encoding(false), new UTF8Encoding(true)])
        {
            byte[] xml = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
            Assert.Equal("Über die Systemsteuerung.", UpdateMetadataParser.Parse(xml).TextFor("de").UninstallNotes);
        }
    }

    [Fact]
    public void ErfundenerKatalogIstLesbar()
    {
        foreach (var update in FakeCatalog.Standard())
        {
            var parsed = UpdateMetadataParser.Parse(update.XmlBytes);
            Assert.Equal(update.Identity, parsed.Identity);
            Assert.Equal(update.IsCategory, parsed.Kind != UpdateKind.Software);
            Assert.Equal((update.Classification, string.Join(',', update.Products)), (parsed.ClassificationId, string.Join(',', parsed.ProductIds)));
            Assert.Equal(update.Children, parsed.BundledUpdates.SelectMany(b => b.AnyOf));
            Assert.Equal(update.Files.Select(f => (f.Name, f.Sha1, f.Sha256)), parsed.Files.Select(f => (f.Name, f.Sha1, f.Sha256!)));
        }
    }

    [Theory]
    [InlineData("", "")]                                                                  // kein XML
    [InlineData("<upd:Update", "<!DOCTYPE a [<!ENTITY b \"c\">]><upd:Update")]            // DTD
    [InlineData("<upd:Update ", "<upd:Anderes ")]
    [InlineData("RevisionNumber=\"200\"", "RevisionNumber=\"-1\"")]
    [InlineData("UpdateID=\"10000000-0000-4000-8000-000000000004\"", "UpdateID=\"x\"")]
    [InlineData("UpdateType=\"Software\"", "")]
    [InlineData("UpdateType=\"Software\"", "UpdateType=\"Unfug\"")]
    [InlineData("<upd:Title>Example package x64</upd:Title>", "")]
    [InlineData("FileName=\"SSU-26100.1-x64.cab\"", "FileName=\"..\\boese.cab\"")]
    [InlineData("FileName=\"SSU-26100.1-x64.cab\"", "FileName=\"..\"")]
    [InlineData("Size=\"0\"", "Size=\"-5\"")]
    [InlineData("Size=\"0\"", "Size=\"99999999999999999999\"")]
    [InlineData("Digest=\"2jmj7l5rSw0yVb/vlWAYkK/YBwk=\"", "Digest=\"AAAA\"")]
    [InlineData("DigestAlgorithm=\"SHA1\" FileName=\"SSU", "DigestAlgorithm=\"MD5\" FileName=\"SSU")]
    [InlineData("47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU=", "kein Base64")]
    public void LehntFehlerhaftesAb(string old, string replacement)
    {
        var text = Read("cbs-child");
        if (old.Length != 0)
        {
            Assert.Contains(old, text);
            text = text[text.IndexOf("<upd:Update", StringComparison.Ordinal)..].Replace(old, replacement).Replace("</upd:Anderes", "</upd:Update");
        }
        else
        {
            text = "";
        }
        Assert.Throws<UpdateMetadataException>(() => UpdateMetadataParser.Parse(new StringReader(text)));
    }

    [Fact]
    public void GrenzenGelten()
    {
        var text = Read("bundle");
        Fails(new UpdateMetadataLimits { MaxCharacters = 1000 });
        Fails(new UpdateMetadataLimits { MaxElements = 10 });
        Fails(new UpdateMetadataLimits { MaxDepth = 4 });
        Fails(new UpdateMetadataLimits { MaxValueLength = 40 });
        Fails(new UpdateMetadataLimits { MaxListItems = 1 });
        Assert.NotNull(UpdateMetadataParser.Parse(new StringReader(text), new UpdateMetadataLimits { MaxDepth = 5, MaxListItems = 3, MaxValueLength = 200 }));

        void Fails(UpdateMetadataLimits limits) => Assert.Throws<UpdateMetadataException>(() => UpdateMetadataParser.Parse(new StringReader(text), limits));
    }

    [Fact]
    public void AbgeschnittenesXmlIstImmerEinSaubererFehler()
    {
        var xml = Encoding.Unicode.GetBytes(Read("bundle").TrimEnd());
        for (var length = 0; length < xml.Length; length += 7) Assert.Throws<UpdateMetadataException>(() => UpdateMetadataParser.Parse(xml.AsMemory(0, length)));
    }

    private static UpdateMetadata Load(string fixture) => UpdateMetadataParser.Parse(Encoding.UTF8.GetBytes(Read(fixture)));

    private static string Read(string fixture)
    {
        using var reader = new StreamReader(typeof(UpdateMetadataParserTests).Assembly.GetManifestResourceStream(fixture + ".xml")!);
        return reader.ReadToEnd();
    }

    private static Guid Id(int number) => new($"10000000-0000-4000-8000-{number:x12}");
}
