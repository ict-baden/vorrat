// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Vorrat.Protocol.Tests;

/// <summary>Die Antworten gleichen denen, die ein Windows 11 26H2 angenommen hat, Element für Element.</summary>
public sealed partial class SoapWriterTests
{
    private static readonly XNamespace Ns = WindowsOperations.ClientNamespace;

    private static void SameAsCapture(string name, Func<XElement, ProtocolResponse> build)
    {
        var expected = Normal(Soap.Body(Soap.Data(name)));
        var actual = Normal(Soap.Body(build(Soap.Body(Soap.Data(name)))));
        Assert.Equal(expected.ToString(), actual.ToString());
    }

    /// <summary>Gleicht die Schreibweise der Zeiten an (<c>+00:00</c> und <c>Z</c>) und lässt Namensraumpräfixe des Umschlags weg.</summary>
    private static XElement Normal(XElement element)
    {
        foreach (var part in element.DescendantsAndSelf().ToList())
        {
            part.Attributes().Where(a => a.IsNamespaceDeclaration && a.Name.LocalName != "xmlns").Remove();
            if (!part.HasElements && part.Value.Length == 0) part.RemoveNodes();
            if (part.Name.LocalName == "Expiration") part.Value = part.Value.Replace("+00:00", "Z");
        }
        return element;
    }

    private static ClientCookie Cookie(XElement parent, string name) => new(DateTimeOffset.Parse(parent.Descendants(Ns + name).Single().Element(Ns + "Expiration")!.Value, CultureInfo.InvariantCulture), new byte[12]);

    [Fact]
    public void The_configuration_matches_the_capture() => SameAsCapture("GetConfig-antwort", body => new GetConfigResponse(new ServerConfig
    {
        LastChange = new DateTimeOffset(2026, 12, 30, 13, 0, 0, TimeSpan.Zero),
        Properties = [.. body.Descendants(Ns + "ConfigurationProperty").Select(p => KeyValuePair.Create(p.Element(Ns + "Name")!.Value, p.Element(Ns + "Value")!.Value))],
    }));

    [Fact]
    public void The_default_properties_are_those_of_the_capture_without_the_address_at_microsoft()
    {
        var captured = Soap.Body(Soap.Data("GetConfig-antwort")).Descendants(Ns + "ConfigurationProperty").Select(p => KeyValuePair.Create(p.Element(Ns + "Name")!.Value, p.Element(Ns + "Value")!.Value));
        Assert.Equal(captured.Where(p => p.Key != "ODFFileURL"), ServerConfig.DefaultProperties());
    }

    [Fact]
    public void The_sign_in_matches_the_capture()
    {
        SameAsCapture("GetAuthorizationCookie-antwort", _ => new GetAuthorizationCookieResponse(new AuthorizationCookie("SimpleTargeting", new byte[5])));
        SameAsCapture("GetCookie-antwort", body => new GetCookieResponse(Cookie(body, "GetCookieResult")));
        SameAsCapture("RegisterComputer-antwort", _ => new RegisterComputerResponse());
        SameAsCapture("ReportEventBatch-antwort", _ => new ReportEventBatchResponse(true));
    }

    [Fact]
    public void The_updates_match_the_capture()
    {
        SameAsCapture("SyncUpdates-antwort", body => new SyncUpdatesResponse(Cookie(body, "NewCookie"))
        {
            NewUpdates = [.. body.Descendants(Ns + "UpdateInfo").Select(u => new UpdateInfo((int)u.Element(Ns + "ID")!, new Deployment(15000, DeploymentAction.Evaluate, new DateOnly(2019, 8, 6)), false, u.Element(Ns + "Xml")!.Value))],
            Truncated = true, DriverSyncNotNeeded = false,
        });
        SameAsCapture("SyncUpdates-leer-antwort", body => new SyncUpdatesResponse(Cookie(body, "NewCookie")) { DriverSyncNotNeeded = false });
    }

    [Fact]
    public void The_details_match_the_capture() => SameAsCapture("GetExtendedUpdateInfo-antwort", body => new GetExtendedUpdateInfoResponse(
        [.. body.Descendants(Ns + "Update").Select(u => new UpdateData((int)u.Element(Ns + "ID")!, u.Element(Ns + "Xml")!.Value))],
        [.. body.Descendants(Ns + "FileLocation").Select(f => new FileLocation(Convert.FromBase64String(f.Element(Ns + "FileDigest")!.Value), f.Element(Ns + "Url")!.Value))], []));

    [Fact]
    public void All_parts_of_an_update_answer_follow_the_schema()
    {
        var deployment = new Deployment(7, DeploymentAction.Install, new DateOnly(2026, 12, 30)) { Deadline = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)), IsAssigned = false };
        var body = Soap.Body(new SyncUpdatesResponse(new ClientCookie(default, new byte[] { 1 }))
        {
            NewUpdates = [new UpdateInfo(1, deployment, true, "<a/>")], OutOfScopeRevisionIds = [2, 3], ChangedUpdates = [new UpdateInfo(4, deployment with { Version18 = false }, false, null)],
            DeployedOutOfScopeRevisionIds = [5],
        }).Elements().Single();
        Assert.Equal(["NewUpdates", "OutOfScopeRevisionIDs", "ChangedUpdates", "Truncated", "NewCookie", "DeployedOutOfScopeRevisionIds", "DriverSyncNotNeeded"], Names(body));
        Assert.Equal(["ID", "Deployment", "IsLeaf", "Xml"], Names(body.Element(Ns + "NewUpdates")!.Elements().Single()));
        Assert.Equal(["ID", "Action", "Deadline", "IsAssigned", "LastChangeTime", "AutoSelect", "AutoDownload", "SupersedenceBehavior"], Names(body.Descendants(Ns + "Deployment").First()));
        Assert.Equal(["ID", "Action", "Deadline", "IsAssigned", "LastChangeTime"], Names(body.Descendants(Ns + "Deployment").Last()));
        Assert.Equal("2027-01-02T02:04:05Z", body.Descendants(Ns + "Deadline").First().Value);
        Assert.Equal(["ID", "Deployment", "IsLeaf"], Names(body.Element(Ns + "ChangedUpdates")!.Elements().Single()));
    }

    [Fact]
    public void The_remaining_answers_follow_the_schema()
    {
        var id = Guid.Parse("0a4c6c73-8887-4d7f-9cbe-d08fa8fa9d1e");
        var refresh = Soap.Body(new RefreshCacheResponse([new RefreshCacheResult(9, new UpdateIdentity(id, 50), true, new Deployment(1, DeploymentAction.Bundle, default))])).Elements().Single();
        Assert.Equal(["RevisionID", "GlobalID", "IsLeaf", "Deployment"], Names(refresh.Elements().Single()));
        Assert.Equal(id.ToString(), refresh.Descendants(Ns + "UpdateID").Single().Value);

        Assert.Equal(["preferredCategoryIds", "requestedCategoryIdsInError"], Names(Soap.Body(new StartCategoryScanResponse([id], []))));
        Assert.Equal(["Updates", "FileLocations", "FileDecryptionData"], Names(Soap.Body(new GetExtendedUpdateInfo2Response()).Elements().Single()));
        Assert.Equal(["FileLocations", "NewCookie"], Names(Soap.Body(new GetFileLocationsResponse([], new ClientCookie(default, default))).Elements().Single()));
        Assert.Equal("GetConfig2Result", Assert.Single(Names(Soap.Body(new GetConfig2Response(new ServerConfig { LastChange = default })))));
        Assert.Equal("false", Soap.Body(new ReportEventBatch2Response(false)).Value);
        Assert.Equal(["Updates", "FileLocations", "OutOfScopeRevisionIDs"], Names(Soap.Body(new GetExtendedUpdateInfoResponse([], [], [1])).Elements().Single()));
    }

    [Fact]
    public void Fragments_arrive_character_by_character()
    {
        const string xml = "<Title a=\"&lt;&amp;&quot;'\">Ä 漢字 😀 ]]&gt;\r\n\tEnde</Title>";
        var update = Soap.Body(new GetExtendedUpdateInfoResponse([new UpdateData(1, xml)], [], [])).Descendants(Ns + "Xml").Single();
        Assert.Equal(xml, update.Value);
    }

    [Fact]
    public void A_fault_has_the_documented_detail()
    {
        var fault = new ClientFault(ClientFaultCode.ConfigChanged) { Operation = WindowsOperation.GetCookie };
        var text = System.Text.Encoding.UTF8.GetString(SoapWriter.ToBytes(fault).Span);
        var body = Soap.Body(text);
        Assert.Equal(XName.Get("Fault", "http://schemas.xmlsoap.org/soap/envelope/"), body.Name);
        Assert.Equal(["faultcode", "faultstring", "detail"], Names(body));
        Assert.Equal("soap:Client", body.Element("faultcode")!.Value);
        Assert.Matches(FaultDetail(), text);
        Assert.Contains("<Method>\"http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService/GetCookie\"</Method>", text);
        Assert.Contains("<faultcode>soap:Server</faultcode>", System.Text.Encoding.UTF8.GetString(SoapWriter.ToBytes(new ClientFault(ClientFaultCode.ServerBusy)).Span));
    }

    [GeneratedRegex("<detail><ErrorCode>ConfigChanged</ErrorCode><Message></Message><ID>[0-9a-f-]{36}</ID><Method>|<detail><ErrorCode>ConfigChanged</ErrorCode><Message ?/><ID>[0-9a-f-]{36}</ID><Method>")]
    private static partial Regex FaultDetail();

    private static IEnumerable<string> Names(XElement element) => element.Elements().Select(e => e.Name.LocalName);
}
