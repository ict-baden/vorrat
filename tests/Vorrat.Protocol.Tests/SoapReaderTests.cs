// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;

namespace Vorrat.Protocol.Tests;

/// <summary>Anfragen echter Rechner werden vollständig gelesen.</summary>
public sealed class SoapReaderTests
{
    [Fact]
    public void The_captured_configuration_requests_are_read()
    {
        Assert.Equal("2.90", Soap.Capture<GetConfigRequest>(WindowsOperation.GetConfig, "GetConfig-anfrage").ProtocolVersion);
        Assert.Equal(new GetConfig2Request("2.90", "Amd64Compatible", new Version(1512, 2611, 3032), new Version(10, 0, 26300)), Soap.Capture<GetConfig2Request>(WindowsOperation.GetConfig2, "GetConfig2-anfrage"));
    }

    [Fact]
    public void The_captured_sign_in_is_read()
    {
        var sign = Soap.Capture<GetAuthorizationCookieRequest>(WindowsOperation.GetAuthorizationCookie, "GetAuthorizationCookie-anfrage");
        Assert.Equal(("a0000000-0000-4000-8000-000000000001", null, "PC-01"), (sign.ClientId, sign.TargetGroupName, sign.DnsName));

        var cookie = Soap.Capture<GetCookieRequest>(WindowsOperation.GetCookie, "GetCookie-anfrage");
        var auth = Assert.Single(cookie.AuthCookies);
        Assert.Equal("SimpleTargeting", auth.PlugInId);
        Assert.Equal(new byte[5], auth.Data.ToArray());
        Assert.True(cookie.OldCookie!.Data.IsEmpty);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 13, 0, 0, TimeSpan.Zero), cookie.LastChange);
    }

    [Fact]
    public void The_captured_registration_is_read()
    {
        var computer = Soap.Capture<RegisterComputerRequest>(WindowsOperation.RegisterComputer, "RegisterComputer-anfrage").Computer;
        Assert.Equal(("PC-01", 26300, "en-US", "AMD64", 48, 256), (computer.DnsName, computer.OsBuildNumber, computer.OsLocale, computer.ProcessorArchitecture, computer.NewProductType, computer.SuiteMask));
        Assert.Equal(new Version(1512, 2611, 3032, 0), computer.ClientVersion);
        Assert.Equal("Windows 10 Pro", computer.OsDescription);
    }

    [Fact]
    public void The_captured_software_pass_is_read()
    {
        var sync = Soap.Capture<SyncUpdatesRequest>(WindowsOperation.SyncUpdates, "SyncUpdates-software-anfrage");
        Assert.Equal([1814, 2968, 3358, 3448, 3961, 4126], sync.InstalledNonLeafUpdateIds);
        Assert.Equal([4949], sync.OtherCachedUpdateIds);
        Assert.True(sync.NeedTwoGroupOutOfScopeUpdates);
        Assert.False(sync.SkipSoftwareSync);
        Assert.Equal(0, sync.DeviceCount);
        Assert.Equal("10.0.26100.10251", sync.DeviceAttributes["LCUVer"]);
        Assert.Equal(new byte[12], sync.Cookie.Data.ToArray());
    }

    [Fact]
    public void The_captured_driver_pass_is_read()
    {
        var sync = Soap.Capture<SyncUpdatesRequest>(WindowsOperation.SyncUpdates, "SyncUpdates-treiber-anfrage");
        Assert.True(sync.SkipSoftwareSync);
        Assert.Equal(2, sync.DeviceCount);
        Assert.Equal(6, sync.InstalledNonLeafUpdateIds.Count);
    }

    [Fact]
    public void The_captured_request_for_details_is_read()
    {
        var info = Soap.Capture<GetExtendedUpdateInfoRequest>(WindowsOperation.GetExtendedUpdateInfo, "GetExtendedUpdateInfo-anfrage");
        Assert.Equal(12, info.RevisionIds.Count);
        Assert.Equal([XmlUpdateFragmentType.Extended, XmlUpdateFragmentType.LocalizedProperties], info.InfoTypes);
        Assert.Equal(["en-US", "en", "de-DE", "de"], info.Locales);
        Assert.Equal("DEU", info.GeoId);
    }

    [Fact]
    public void The_captured_events_are_read()
    {
        var report = Soap.Capture<ReportEventBatchRequest>(WindowsOperation.ReportEventBatch, "ReportEventBatch-anfrage");
        Assert.Equal([147, 156], report.Events.Select(e => e.EventId));
        var status = report.Events[1];
        Assert.Null(status.Update);
        Assert.Equal("a0000000-0000-4000-8000-000000000001", status.ClientId);
        Assert.Equal(new Version(10, 0, 26300, 65792), status.OsVersion);
        Assert.Contains("V=a000000e-0000-4000-8000-00000000000f", status.MiscData);
        Assert.Equal(["0"], report.Events[0].ReplacementStrings);
    }

    [Fact]
    public void The_remaining_requests_are_read()
    {
        var id = Guid.Parse("0a4c6c73-8887-4d7f-9cbe-d08fa8fa9d1e");
        var identity = $"<UpdateIdentity><UpdateID>{id}</UpdateID><RevisionNumber>50</RevisionNumber></UpdateIdentity>";
        Assert.Equal([new UpdateIdentity(id, 50)], Soap.Read<RefreshCacheRequest>(WindowsOperation.RefreshCache, $"{Soap.Cookie}<globalIDs>{identity}</globalIDs>").Updates);

        var more = Soap.Read<GetExtendedUpdateInfo2Request>(WindowsOperation.GetExtendedUpdateInfo2, $"{Soap.Cookie}<updateIDs>{identity}</updateIDs><infoTypes><XmlUpdateFragmentType>FileUrl</XmlUpdateFragmentType><XmlUpdateFragmentType>SomethingNew</XmlUpdateFragmentType></infoTypes>");
        Assert.Equal([XmlUpdateFragmentType.FileUrl], more.InfoTypes);

        var digest = Convert.ToBase64String(new byte[20]);
        Assert.Equal(20, Assert.Single(Soap.Read<GetFileLocationsRequest>(WindowsOperation.GetFileLocations, $"{Soap.Cookie}<fileDigests><base64Binary>{digest}</base64Binary></fileDigests>").FileDigests).Length);

        var scan = Soap.Read<StartCategoryScanRequest>(WindowsOperation.StartCategoryScan, $"<requestedCategories><CategoryRelationship><IndexOfAndGroup>1</IndexOfAndGroup><CategoryId>{id}</CategoryId></CategoryRelationship></requestedCategories>");
        Assert.Equal([new CategoryRelationship(1, id)], scan.Categories);

        var report = Soap.Read<ReportEventBatch2Request>(WindowsOperation.ReportEventBatch2, "<computerId>abc</computerId><clientTime>2026-12-30T13:04:25.824</clientTime><eventBatch/>");
        Assert.Equal(("abc", TimeSpan.Zero, 13, 0), (report.ComputerId, report.ClientTime.Offset, report.ClientTime.Hour, report.Events.Count));
    }

    [Fact]
    public void Nil_values_and_soap_array_attributes_of_older_computers_are_accepted()
    {
        const string old = """
            <authCookies xmlns:enc="http://schemas.xmlsoap.org/soap/encoding/" enc:arrayType="q1:AuthorizationCookie[1]"><AuthorizationCookie><PlugInId>SimpleTargeting</PlugInId><CookieData>AQ==</CookieData></AuthorizationCookie></authCookies>
            <oldCookie xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><Expiration>2006-05-16T18:54:28.85Z</Expiration><EncryptedData xsi:nil="1" /></oldCookie>
            <lastChange>2006-05-16T18:54:28.85Z</lastChange><currentTime>2006-05-17T16:16:38</currentTime><protocolVersion>1.8</protocolVersion>
            """;
        var request = Soap.Read<GetCookieRequest>(WindowsOperation.GetCookie, old);
        Assert.True(request.OldCookie!.Data.IsEmpty);
        Assert.Equal(TimeSpan.Zero, request.CurrentTime.Offset);
        const string none = """<parameters xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><SystemSpec xsi:nil="1" /><SkipSoftwareSync>false</SkipSoftwareSync></parameters>""";
        Assert.Equal(0, Soap.Read<SyncUpdatesRequest>(WindowsOperation.SyncUpdates, Soap.Cookie + none).DeviceCount);
    }

    [Fact]
    public void A_cookie_survives_the_way_to_the_computer_and_back()
    {
        var cookie = new ClientCookie(new DateTimeOffset(2027, 1, 4, 13, 2, 39, TimeSpan.Zero).AddTicks(1415), Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
        var result = Soap.Body(new GetCookieResponse(cookie)).Elements().Single();
        var back = Soap.Read<GetFileLocationsRequest>(WindowsOperation.GetFileLocations, $"<cookie>{string.Concat(result.Elements())}</cookie><fileDigests/>").Cookie;
        Assert.Equal(cookie.Expiration, back.Expiration);
        Assert.Equal(cookie.Data.ToArray(), back.Data.ToArray());
    }

    [Theory]
    [InlineData(WindowsOperation.GetAuthorizationCookie, "<dnsName>PC-01</dnsName>", ClientFaultCode.InvalidParameters, "clientId")]
    [InlineData(WindowsOperation.GetAuthorizationCookie, "<clientId>1</clientId>", ClientFaultCode.InvalidParameters, "dnsName")]
    [InlineData(WindowsOperation.GetCookie, "<lastChange>2026-01-01T00:00:00Z</lastChange><currentTime>2026-01-01T00:00:00Z</currentTime>", ClientFaultCode.InvalidAuthorizationCookie, null)]
    [InlineData(WindowsOperation.StartCategoryScan, "", ClientFaultCode.InvalidParameters, "requestedCategories")]
    [InlineData(WindowsOperation.SyncUpdates, "<parameters/>", ClientFaultCode.InvalidCookie, null)]
    [InlineData(WindowsOperation.SyncUpdates, Soap.Cookie, ClientFaultCode.InvalidParameters, "parameters")]
    [InlineData(WindowsOperation.SyncUpdates, Soap.Cookie + "<parameters><SystemSpec/><SkipSoftwareSync>false</SkipSoftwareSync></parameters>", ClientFaultCode.InvalidParameters, "SystemSpec")]
    [InlineData(WindowsOperation.RefreshCache, Soap.Cookie, ClientFaultCode.InvalidParameters, "globalIDs")]
    [InlineData(WindowsOperation.RegisterComputer, Soap.Cookie + "<computerInfo/>", ClientFaultCode.InvalidParameters, "DnsName")]
    [InlineData(WindowsOperation.GetExtendedUpdateInfo, Soap.Cookie + "<revisionIDs/>", ClientFaultCode.InvalidParameters, "infoTypes")]
    [InlineData(WindowsOperation.GetExtendedUpdateInfo, Soap.Cookie + "<revisionIDs/><infoTypes><XmlUpdateFragmentType>Eula</XmlUpdateFragmentType></infoTypes>", ClientFaultCode.InvalidParameters, "locales")]
    [InlineData(WindowsOperation.GetFileLocations, Soap.Cookie + "<fileDigests><base64Binary>AQID</base64Binary></fileDigests>", ClientFaultCode.InvalidParameters, "fileDigests")]
    [InlineData(WindowsOperation.ReportEventBatch, Soap.Cookie + "<eventBatch/>", ClientFaultCode.InvalidParameters, "clientTime")]
    [InlineData(WindowsOperation.ReportEventBatch, Soap.Cookie + "<clientTime>2026-01-01T00:00:00Z</clientTime>", ClientFaultCode.InvalidParameters, "eventBatch")]
    public void Missing_values_name_the_parameter(WindowsOperation operation, string content, ClientFaultCode code, string? parameter)
    {
        var fault = Soap.Fault(operation, content);
        Assert.Equal((code, parameter), (fault.Code, fault.Message));
    }

    [Theory]
    [InlineData("http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService/GetConfig")] // ohne Anführungszeichen
    [InlineData("\"http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService/Format\"")]
    [InlineData("\"http://www.microsoft.com/SoftwareDistribution/ReportEventBatch\"")] // gehört zu einem anderen Dienst
    [InlineData("\"")]
    [InlineData("")]
    [InlineData(null)]
    public void Only_the_exact_action_of_the_service_is_dispatched(string? action)
    {
        var error = Assert.Throws<ProtocolException>(() => SoapReader.Read(WindowsService.Client, action, Soap.ContentType, null, Encoding.UTF8.GetBytes(Soap.Data("GetConfig-anfrage"))));
        Assert.Equal(ClientFaultCode.InvalidParameters, error.Fault!.Code);
    }

    [Fact]
    public void The_body_has_to_match_the_action() =>
        Assert.Equal(ClientFaultCode.InvalidParameters, Assert.Throws<ProtocolException>(() => Soap.Read(WindowsOperation.GetConfig, Soap.Data("GetCookie-anfrage"))).Fault!.Code);

    [Theory]
    [InlineData("text/xml", null, true)]
    [InlineData("text/xml; charset=\"UTF-8\"", "identity", true)]
    [InlineData("text/xml; charset=utf-16", null, false)]
    [InlineData("application/soap+xml", null, false)]
    [InlineData("application/json", null, false)]
    [InlineData(null, null, false)]
    [InlineData(Soap.ContentType, "gzip", false)]
    [InlineData(Soap.ContentType, "xpress", false)]
    public void Other_formats_are_refused_with_415(string? type, string? encoding, bool accepted)
    {
        var body = Encoding.UTF8.GetBytes(Soap.Data("GetConfig-anfrage"));
        var error = Record.Exception(() => SoapReader.Read(WindowsService.Client, Soap.Action(WindowsOperation.GetConfig), type, encoding, body));
        if (accepted) Assert.Null(error);
        else Assert.Equal((415, null), (Assert.IsType<ProtocolException>(error).HttpStatus, ((ProtocolException)error!).Fault));
    }

    [Fact]
    public void Packed_content_without_the_header_is_not_readable_xml()
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionMode.Compress)) gzip.Write(Encoding.UTF8.GetBytes(Soap.Data("GetConfig-anfrage")));
        Assert.Equal(400, Assert.Throws<ProtocolException>(() => SoapReader.Read(WindowsService.Client, Soap.Action(WindowsOperation.GetConfig), Soap.ContentType, null, packed.ToArray())).HttpStatus);
    }

    [Fact]
    public async Task A_stream_is_read_in_small_pieces()
    {
        var body = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Soap.Data("SyncUpdates-software-anfrage"))).ToArray();
        var request = await SoapReader.ReadAsync(WindowsService.Client, Soap.Action(WindowsOperation.SyncUpdates), Soap.ContentType, null, null, new SlowStream(body, 7, TimeSpan.Zero));
        Assert.Equal(6, Assert.IsType<SyncUpdatesRequest>(request).InstalledNonLeafUpdateIds.Count);
    }

    [Fact]
    public async Task Too_large_and_too_slow_requests_end_early()
    {
        var body = Encoding.UTF8.GetBytes(Soap.Data("GetConfig-anfrage"));
        var small = new ProtocolLimits { MaxBodyBytes = 100, ReadTimeout = TimeSpan.FromMilliseconds(50) };
        Task<ProtocolRequest> Read(long? length, Stream stream, ProtocolLimits limits) => SoapReader.ReadAsync(WindowsService.Client, Soap.Action(WindowsOperation.GetConfig), Soap.ContentType, null, length, stream, limits);
        Assert.Equal(413, (await Assert.ThrowsAsync<ProtocolException>(() => Read(101, Stream.Null, small))).HttpStatus);
        Assert.Equal(413, (await Assert.ThrowsAsync<ProtocolException>(() => Read(null, new MemoryStream(body), small))).HttpStatus);

        // Wer nur einzelne Angaben schickt, bekommt nicht den Platz einer Suche. Entschieden ist das vor dem ersten Byte.
        Assert.Equal(413, (await Assert.ThrowsAsync<ProtocolException>(() => Read(64 * 1024 + 1, Stream.Null, ProtocolLimits.Default))).HttpStatus);
        Assert.Equal(413, (await Assert.ThrowsAsync<ProtocolException>(() => Read(null, new MemoryStream(new byte[64 * 1024 + 1]), ProtocolLimits.Default))).HttpStatus);
        Assert.Equal(408, (await Assert.ThrowsAsync<ProtocolException>(() => Read(null, new SlowStream(body, 1, TimeSpan.FromMilliseconds(20)), small with { MaxBodyBytes = 1000 }))).HttpStatus);
    }

    /// <summary>Gibt je Lesevorgang nur wenige Bytes heraus.</summary>
    private sealed class SlowStream(byte[] data, int piece, TimeSpan pause) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (pause > TimeSpan.Zero) await Task.Delay(pause, cancellationToken);
            return Read(buffer.Span[..Math.Min(piece, buffer.Length)]);
        }
    }
}
