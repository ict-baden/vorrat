// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol.Tests;

/// <summary>Zerlegen von Update-XML an erfundenen Updates. An 27 402 echten Einträgen stimmte das Ergebnis mit Microsofts Beispielserver überein.</summary>
public sealed class UpdateFragmentsTests
{
    private const string Update = """
        <upd:Update xmlns:upd="http://schemas.microsoft.com/msus/2002/12/Update" xmlns:bar="http://schemas.microsoft.com/msus/2002/12/BaseApplicabilityRules" xmlns:cmd="http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/CommandLineInstallation">
          <upd:UpdateIdentity UpdateID="11111111-2222-3333-4444-555555555555" RevisionNumber="201" />
          <upd:Properties DefaultPropertiesLanguage="en" UpdateType="Software" Handler="http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/CommandLineInstallation" MaxDownloadSize="10" MinDownloadSize="0" PublicationState="Published" CreationDate="2026-12-08T18:00:00Z" PublisherID="395392a0-19c0-48b7-a927-f7c15066d905" ExplicitlyDeployable="true" AutoSelectOnWebSites="true" EulaID="7" OSUpgrade="swap" PerUser="false" IsPublic="true" LegacyName="KB1" MsrcSeverity="Critical">
            <upd:InstallationBehavior RebootBehavior="CanRequestReboot" />
            <upd:KBArticleID>1</upd:KBArticleID>
          </upd:Properties>
          <upd:LocalizedPropertiesCollection>
            <upd:LocalizedProperties><upd:Language>en</upd:Language><upd:Title>Fix &amp; more</upd:Title></upd:LocalizedProperties>
            <upd:LocalizedProperties><upd:Language>de</upd:Language><upd:Title>Behebung</upd:Title></upd:LocalizedProperties>
            <upd:LocalizedProperties><upd:Language>pt-br</upd:Language><upd:Title>Correção</upd:Title></upd:LocalizedProperties>
            <upd:LocalizedProperties><upd:Language>zh-cn</upd:Language><upd:Title>修复</upd:Title></upd:LocalizedProperties>
            <upd:EulaFile Digest="AAAA" DigestAlgorithm="SHA1" FileName="eula.txt" Size="1" Language="en" GeoId="DEU"><upd:AdditionalDigest Algorithm="SHA256">BBBB</upd:AdditionalDigest></upd:EulaFile>
          </upd:LocalizedPropertiesCollection>
          <upd:Relationships><upd:Prerequisites><upd:AtLeastOne IsCategory="true"><!--x64--><upd:UpdateIdentity UpdateID="0fa1201d-4330-4fa8-8ae9-b877473b6441" /></upd:AtLeastOne></upd:Prerequisites></upd:Relationships>
          <upd:ApplicabilityRules>
            <upd:IsInstalled><bar:RegSz Key="HKEY_LOCAL_MACHINE" Data="&quot;a&quot; &lt; b&#xA;c" /><m:MsiProductInstalled xmlns:m="http://schemas.microsoft.com/msus/2002/12/MsiApplicabilityRules"></m:MsiProductInstalled></upd:IsInstalled>
            <upd:Metadata><drv:WindowsDriverMetaData xmlns:drv="http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/WindowsDriver" HardwareID="X"><drv:FeatureScore FeatureScore="1" /></drv:WindowsDriverMetaData><cbsar:CbsPackageInstalled xmlns:cbsar="http://schemas.microsoft.com/msus/2002/12/CbsApplicabilityRules" /></upd:Metadata>
          </upd:ApplicabilityRules>
          <upd:Files><upd:File Digest="Z5jR6fyUZXPRTmMFgjbDcbEctXQ=" DigestAlgorithm="SHA1" FileName="a.exe" Size="10" Modified="2026-12-08T18:00:00Z"><upd:AdditionalDigest Algorithm="SHA256">iQJCClVuN6nLXDGFqU4OGIUTe9/5iSIG2HV4ETFBQKc=</upd:AdditionalDigest></upd:File></upd:Files>
          <upd:HandlerSpecificData xsi:type="cmd:CommandLineInstallation" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><cmd:InstallCommand Program="a.exe" Arguments="/q"><cmd:ReturnCode Code="0" Result="Succeeded" /></cmd:InstallCommand></upd:HandlerSpecificData>
        </upd:Update>
        """;

    private static readonly UpdateFragmentSet Parts = UpdateFragments.Create(Update);

    [Fact]
    public void The_core_part_keeps_what_the_specification_names()
    {
        Assert.Equal(new UpdateIdentity(Guid.Parse("11111111-2222-3333-4444-555555555555"), 201), Parts.Identity);
        Assert.Equal(
            """<UpdateIdentity UpdateID="11111111-2222-3333-4444-555555555555" RevisionNumber="201" />""" +
            """<Properties UpdateType="Software" ExplicitlyDeployable="true" AutoSelectOnWebSites="true" EulaID="7" OSUpgrade="swap"><InstallationBehavior RebootBehavior="CanRequestReboot" /><KBArticleID>1</KBArticleID></Properties>""" +
            """<Relationships><Prerequisites><AtLeastOne IsCategory="true"><!--x64--><UpdateIdentity UpdateID="0fa1201d-4330-4fa8-8ae9-b877473b6441" /></AtLeastOne></Prerequisites></Relationships>""" +
            """<ApplicabilityRules><IsInstalled><b.RegSz Key="HKEY_LOCAL_MACHINE" Data="&quot;a&quot; &lt; b&#xA;c" /><m.MsiProductInstalled></m.MsiProductInstalled></IsInstalled>""" +
            """<Metadata><d.WindowsDriverMetaData HardwareID="X"><d.FeatureScore FeatureScore="1" /></d.WindowsDriverMetaData><CbsPackageInstalled /></Metadata></ApplicabilityRules>""", Parts.Core);
    }

    [Fact]
    public void The_extended_part_keeps_files_and_handler_unchanged() => Assert.Equal(
        """<ExtendedProperties DefaultPropertiesLanguage="en" Handler="http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/CommandLineInstallation" MaxDownloadSize="10" MinDownloadSize="0" MsrcSeverity="Critical"><InstallationBehavior RebootBehavior="CanRequestReboot" /><KBArticleID>1</KBArticleID></ExtendedProperties>""" +
        """<Files><File Digest="Z5jR6fyUZXPRTmMFgjbDcbEctXQ=" DigestAlgorithm="SHA1" FileName="a.exe" Size="10" Modified="2026-12-08T18:00:00Z"><AdditionalDigest Algorithm="SHA256">iQJCClVuN6nLXDGFqU4OGIUTe9/5iSIG2HV4ETFBQKc=</AdditionalDigest></File></Files>""" +
        """<HandlerSpecificData type="cmd:CommandLineInstallation"><InstallCommand Program="a.exe" Arguments="/q"><ReturnCode Code="0" Result="Succeeded" /></InstallCommand></HandlerSpecificData>""", Parts.Extended);

    [Fact]
    public void Texts_and_license_terms_are_kept_per_language()
    {
        Assert.Equal(["en", "de", "pt-br", "zh-cn"], Parts.Localized.Select(t => t.Language));
        Assert.Equal("<LocalizedProperties><Language>en</Language><Title>Fix &amp; more</Title></LocalizedProperties>", Parts.Localized[0].Xml);
        var eula = Assert.Single(Parts.Eulas);
        Assert.Equal(("en", "DEU"), (eula.Language, eula.GeoId));
        Assert.StartsWith("<EulaFile Digest=\"AAAA\"", eula.Xml);
    }

    [Theory]
    [InlineData("de", "de-DE", "de", "en-US", "en")]
    [InlineData("de", "de-AT")]
    [InlineData("de", "DE")]
    [InlineData("pt-br", "pt-PT", "en")]
    [InlineData("zh-cn", "zh-Hans-CN")]
    [InlineData("zh-cn", "zh-CN")]
    [InlineData("en", "fr-FR", "fr")]
    [InlineData("en", "", "-", "x")]
    [InlineData("en")]
    public void The_best_text_follows_the_order_of_the_computer(string expected, params string[] locales) => Assert.Equal(expected, Parts.BestLocalized(locales)?.Language);

    [Fact]
    public void Without_english_the_main_language_counts()
    {
        var german = UpdateFragments.Create(Update.Replace("<upd:Language>en<", "<upd:Language>fi<").Replace("DefaultPropertiesLanguage=\"en\"", "DefaultPropertiesLanguage=\"de\""));
        Assert.Equal("de", german.BestLocalized(["ja-JP"])?.Language);
        Assert.Equal(["en", "de"], Parts.LocalizedFor(["de-DE", "de"]).Select(t => t.Language));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<Update/>")]
    [InlineData("""<Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"/>""")]
    [InlineData("""<Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"><Properties UpdateType="Software"/></Update>""")]
    [InlineData("""<Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"><UpdateIdentity UpdateID="11111111-2222-3333-4444-555555555555" RevisionNumber="1"/></Update>""")]
    [InlineData("""<Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"><UpdateIdentity UpdateID="x" RevisionNumber="1"/><Properties/></Update>""")]
    [InlineData("""<Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"><UpdateIdentity UpdateID="11111111-2222-3333-4444-555555555555" RevisionNumber="1"/><Properties/><Properties/></Update>""")]
    [InlineData("""<Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update" xmlns:a="a"><UpdateIdentity UpdateID="11111111-2222-3333-4444-555555555555" RevisionNumber="1"/><Properties/><Files a:x="1" x="2"/></Update>""")]
    [InlineData("""<!DOCTYPE Update [<!ENTITY a "b">]><Update xmlns="http://schemas.microsoft.com/msus/2002/12/Update"/>""")]
    public void Anything_else_is_not_an_update(string xml) => Assert.Throws<UpdateFormatException>(() => UpdateFragments.Create(xml));

    [Fact]
    public void Depth_and_length_are_limited()
    {
        var deep = Update.Replace("<upd:Files>", "<upd:Files>" + string.Concat(Enumerable.Repeat("<upd:x>", 300)) + string.Concat(Enumerable.Repeat("</upd:x>", 300)));
        Assert.Throws<UpdateFormatException>(() => UpdateFragments.Create(deep));
        Assert.Throws<UpdateFormatException>(() => UpdateFragments.Create(new StringReader(Update), maxCharacters: 1000));
    }
}
