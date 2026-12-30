// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text;

namespace Vorrat.Protocol.Tests;

/// <summary>Der Windows-Zugang ist ohne Anmeldung erreichbar: Böswillige Anfragen scheitern früh und immer als <see cref="ProtocolException"/>.</summary>
public sealed class HostileInputTests
{
    private const string Times = "<clientTime>2026-01-01T00:00:00Z</clientTime>";

    private static int Status(string xml, WindowsOperation operation = WindowsOperation.GetConfig, ProtocolLimits? limits = null) => Assert.Throws<ProtocolException>(() => Soap.Read(operation, xml, limits)).HttpStatus;

    [Fact]
    public void Document_types_and_entities_are_refused()
    {
        var body = Soap.Envelope(WindowsOperation.GetConfig, "<protocolVersion>&a;</protocolVersion>");
        Assert.Equal(400, Status("""<!DOCTYPE x [<!ENTITY a "a"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;">]>""" + body));
        Assert.Equal(400, Status("""<!DOCTYPE x [<!ENTITY a SYSTEM "file:///etc/passwd">]>""" + body));
        Assert.Equal(400, Status("""<!DOCTYPE x SYSTEM "http://127.0.0.1:1/x.dtd">""" + body));
        Assert.Equal(400, Status(body));
    }

    [Fact]
    public void Deep_nesting_is_refused_even_in_unknown_parts()
    {
        var deep = string.Concat(Enumerable.Repeat("<x>", 100_000)) + string.Concat(Enumerable.Repeat("</x>", 100_000));
        Assert.Equal(400, Status(Soap.Envelope(WindowsOperation.GetConfig, deep)));
        Assert.Equal("protocolVersion", Soap.Fault(WindowsOperation.GetConfig, "<protocolVersion><protocolVersion/></protocolVersion>").Message);
        Assert.Equal(400, Status($"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Header>{deep}</s:Header></s:Envelope>"""));
    }

    [Fact]
    public void Lists_end_at_their_limit()
    {
        var limits = new ProtocolLimits { MaxCachedUpdates = 1000, MaxEvents = 3, MaxExtendedUpdates = 5 };
        string Ints(int count) => string.Concat(Enumerable.Repeat("<int>1</int>", count));
        string Sync(int count) => $"{Soap.Cookie}<parameters><OtherCachedUpdateIDs>{Ints(count)}</OtherCachedUpdateIDs></parameters>";
        Assert.Equal(1000, Soap.Read<SyncUpdatesRequest>(WindowsOperation.SyncUpdates, Sync(1000), limits).OtherCachedUpdateIds.Count);
        Assert.Equal("OtherCachedUpdateIDs", Soap.Fault(WindowsOperation.SyncUpdates, Sync(1001), limits).Message);
        Assert.Equal("revisionIDs", Soap.Fault(WindowsOperation.GetExtendedUpdateInfo, $"{Soap.Cookie}<revisionIDs>{Ints(6)}</revisionIDs>", limits).Message);
        var events = string.Concat(Enumerable.Repeat("<ReportingEvent><BasicData><TimeAtTarget>2026-01-01T00:00:00Z</TimeAtTarget><EventInstanceID>0a4c6c73-8887-4d7f-9cbe-d08fa8fa9d1e</EventInstanceID><EventID>147</EventID></BasicData></ReportingEvent>", 4));
        Assert.Equal("eventBatch", Soap.Fault(WindowsOperation.ReportEventBatch, $"{Soap.Cookie}{Times}<eventBatch>{events}</eventBatch>", limits).Message);
    }

    [Fact]
    public void The_number_of_elements_is_limited_over_all_parts() =>
        Assert.Equal(400, Status(Soap.Envelope(WindowsOperation.GetConfig, string.Concat(Enumerable.Repeat("<x/>", 1001))), limits: new ProtocolLimits { MaxElements = 1000 }));

    [Fact]
    public void Long_texts_are_refused()
    {
        var name = new string('a', 256);
        Assert.Equal("dnsName", Soap.Fault(WindowsOperation.GetAuthorizationCookie, $"<clientId>1</clientId><dnsName>{name}</dnsName>").Message);
        var pieces = string.Concat(Enumerable.Repeat("<![CDATA[aaaaaaaaaa]]>", 26));
        Assert.Equal("dnsName", Soap.Fault(WindowsOperation.GetAuthorizationCookie, $"<clientId>1</clientId><dnsName>{pieces}</dnsName>").Message);
        var cookie = Convert.ToBase64String(new byte[5000]);
        Assert.Equal("EncryptedData", Soap.Fault(WindowsOperation.GetFileLocations, $"<cookie><EncryptedData>{cookie}</EncryptedData></cookie>").Message);
    }

    [Theory]
    [InlineData("<OtherCachedUpdateIDs><int>x</int></OtherCachedUpdateIDs>")]
    [InlineData("<OtherCachedUpdateIDs><int>2147483648</int></OtherCachedUpdateIDs>")]
    [InlineData("<OtherCachedUpdateIDs><int>1.5</int></OtherCachedUpdateIDs>")]
    [InlineData("<OtherCachedUpdateIDs><int></int></OtherCachedUpdateIDs>")]
    [InlineData("<OtherCachedUpdateIDs><int><int>1</int></int></OtherCachedUpdateIDs>")]
    [InlineData("<OtherCachedUpdateIDs>1</OtherCachedUpdateIDs>")]
    [InlineData("<SkipSoftwareSync>ja</SkipSoftwareSync>")]
    [InlineData("<SkipSoftwareSync>true</SkipSoftwareSync><SkipSoftwareSync>false</SkipSoftwareSync>")]
    [InlineData("<FilterCategoryIds><CategoryIdentifier><Id>1</Id></CategoryIdentifier></FilterCategoryIds>")]
    [InlineData("<FilterCategoryIds><CategoryIdentifier/></FilterCategoryIds>")]
    public void Wrong_types_are_invalid_parameters(string content) =>
        Assert.Equal(ClientFaultCode.InvalidParameters, Soap.Fault(WindowsOperation.SyncUpdates, $"{Soap.Cookie}<parameters>{content}</parameters>").Code);

    [Theory]
    [InlineData("0001-01-01T00:00:00+14:00")]
    [InlineData("9999-12-31T23:59:59-14:00")]
    [InlineData("2026-13-01T00:00:00Z")]
    [InlineData("gestern")]
    [InlineData("")]
    public void Impossible_times_do_not_break_the_reader(string time)
    {
        var error = Record.Exception(() => Soap.Read(WindowsOperation.ReportEventBatch, Soap.Envelope(WindowsOperation.ReportEventBatch, $"{Soap.Cookie}<clientTime>{time}</clientTime><eventBatch/>")));
        if (error is not null) Assert.Equal(ClientFaultCode.InvalidParameters, Assert.IsType<ProtocolException>(error).Fault!.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<")]
    [InlineData("{}")]
    [InlineData("<a/>")]
    [InlineData("""<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Body/></s:Envelope>""")]
    [InlineData("""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>""")]
    [InlineData("""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body/></s:Envelope><b/>""")]
    public void Anything_but_an_envelope_is_a_bad_request(string xml) => Assert.Equal(400, Status(xml));

    [Fact]
    public void Two_calls_in_one_body_are_refused()
    {
        var call = $"""<GetConfig xmlns="{WindowsOperations.ClientNamespace}"/>""";
        Assert.Equal(500, Status($"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>{call}{call}</s:Body></s:Envelope>"""));
        Assert.Equal(500, Status("""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body/></s:Envelope>"""));
    }

    [Fact]
    public void Broken_utf8_is_a_bad_request()
    {
        byte[] body = [.. "<a>"u8, 0xFF, 0xFE, .. "</a>"u8];
        Assert.Equal(400, Assert.Throws<ProtocolException>(() => SoapReader.Read(WindowsService.Client, Soap.Action(WindowsOperation.GetConfig), Soap.ContentType, null, body)).HttpStatus);
    }

    /// <summary>Zufällig veränderte echte Anfragen ergeben eine gelesene Anfrage oder eine Ablehnung, nie einen anderen Fehler.</summary>
    [Fact]
    public void Altered_requests_never_cause_another_error()
    {
        var random = new Random(20261230);
        (WindowsOperation, string)[] samples = [(WindowsOperation.SyncUpdates, "SyncUpdates-treiber-anfrage"), (WindowsOperation.ReportEventBatch, "ReportEventBatch-anfrage"), (WindowsOperation.RegisterComputer, "RegisterComputer-anfrage"), (WindowsOperation.GetCookie, "GetCookie-anfrage")];
        foreach (var (operation, name) in samples)
        {
            var original = Encoding.UTF8.GetBytes(Soap.Data(name));
            for (var i = 0; i < 1500; i++)
            {
                var body = original.ToArray();
                for (var change = random.Next(1, 5); change > 0; change--) body[random.Next(body.Length)] = (byte)random.Next(32, 127);
                if (i % 3 == 0) body = body[..random.Next(body.Length)];
                var error = Record.Exception(() => SoapReader.Read(operation.Service(), Soap.Action(operation), Soap.ContentType, null, body));
                Assert.True(error is null or ProtocolException, error?.ToString());
            }
        }
    }

    [Fact]
    public void The_largest_request_is_read_quickly()
    {
        var ids = string.Concat(Enumerable.Range(1, 60_000).Select(i => $"<int>{i + 1_000_000_000}</int>"));
        var watch = Stopwatch.StartNew();
        Soap.Read<SyncUpdatesRequest>(WindowsOperation.SyncUpdates, $"{Soap.Cookie}<parameters><InstalledNonLeafUpdateIDs>{ids}</InstalledNonLeafUpdateIDs><OtherCachedUpdateIDs>{ids}</OtherCachedUpdateIDs></parameters>");
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }
}
