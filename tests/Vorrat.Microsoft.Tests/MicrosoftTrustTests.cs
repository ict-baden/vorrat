// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Vorrat.Upstream.Tests;

/// <summary>Echte TLS-Verbindungen auf 127.0.0.1 mit eigens erzeugten Zertifikaten.</summary>
public sealed class MicrosoftTrustTests : IDisposable
{
    private const string ServerUse = "1.3.6.1.5.5.7.3.1", ClientUse = "1.3.6.1.5.5.7.3.2";
    private readonly X509Certificate2 _root = Authority("Vorrat Test Root", null), _otherRoot = Authority("Vorrat Test Root", null);

    public void Dispose()
    {
        _root.Dispose();
        _otherRoot.Dispose();
    }

    [Fact]
    public void BeigelegtIstGenauDasStammzertifikatVon2011()
    {
        Assert.Equal("847DF6A78497943F27FC72EB93F9A637320A02B561D0A91B09E87A7807ED7C61", MicrosoftTrust.Root.GetCertHashString(HashAlgorithmName.SHA256));
        Assert.Contains("CN=Microsoft Root Certificate Authority 2011", MicrosoftTrust.Root.Subject);
        Assert.False(MicrosoftTrust.Root.HasPrivateKey);
    }

    [Fact]
    public async Task KetteBisZumZusaetzlichenAnkerGilt()
    {
        using var intermediate = Authority("Vorrat Test CA", _root);
        using var server = Leaf(intermediate, "sws.example.test", ServerUse, 30);
        Assert.True(await ConnectAsync(server, intermediate, "sws.example.test", _root));
    }

    [Fact]
    public async Task FehlerBleibenFehler()
    {
        using var intermediate = Authority("Vorrat Test CA", _root);
        using var good = Leaf(intermediate, "sws.example.test", ServerUse, 30);
        using var expired = Leaf(intermediate, "sws.example.test", ServerUse, -1);
        using var client = Leaf(intermediate, "sws.example.test", ClientUse, 30);

        Assert.False(await ConnectAsync(good, intermediate, "andere.example.test", _root));   // falscher Name
        Assert.False(await ConnectAsync(good, intermediate, "sws.example.test", _otherRoot)); // gleichnamiger, aber anderer Anker
        // Kette unvollständig. Eigene Zwischenstelle: Windows merkt sich die aus früheren Verbindungen und ergänzt sie beim nächsten Mal selbst.
        using var unseen = Authority("Vorrat Test CA nie mitgeschickt", _root);
        using var orphan = Leaf(unseen, "sws.example.test", ServerUse, 30);
        Assert.False(await ConnectAsync(orphan, null, "sws.example.test", _root));
        Assert.False(await ConnectAsync(expired, intermediate, "sws.example.test", _root));
        Assert.False(await ConnectAsync(client, intermediate, "sws.example.test", _root));    // nicht für Server ausgestellt
        Assert.False(MicrosoftTrust.Validate(null, null, SslPolicyErrors.RemoteCertificateNotAvailable, _root));
    }

    [Fact]
    public async Task UnbekannterAnkerErgibtFehlerDerArtTls()
    {
        using var server = Leaf(_root, "localhost", ServerUse, 30);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = ServeAsync(listener, server, null);
        using var upstream = new UpstreamClient(new UpstreamOptions { AccountId = Guid.NewGuid(), BaseAddress = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}") });
        Assert.Equal(UpstreamError.Tls, (await Assert.ThrowsAsync<UpstreamException>(() => upstream.GetServerInfoAsync())).Error);
        await serving;
    }

    private static async Task<bool> ConnectAsync(X509Certificate2 server, X509Certificate2? intermediate, string name, X509Certificate2 root)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = ServeAsync(listener, server, intermediate);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        await using var ssl = new SslStream(tcp.GetStream());
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = name, RemoteCertificateValidationCallback = (_, certificate, chain, errors) => MicrosoftTrust.Validate(certificate, chain, errors, root) });
            return true;
        }
        catch (AuthenticationException)
        {
            return false;
        }
        finally
        {
            tcp.Close();
            await serving;
        }
    }

    private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate, X509Certificate2? intermediate)
    {
        try
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = SslStreamCertificateContext.Create(certificate, intermediate is null ? [] : [intermediate], offline: true) });
            await ssl.CopyToAsync(Stream.Null);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            // Der Client hat abgelehnt; darum geht es.
        }
    }

    private static X509Certificate2 Authority(string name, X509Certificate2? issuer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return Sign(request, key, issuer, 3650);
    }

    private static X509Certificate2 Leaf(X509Certificate2 issuer, string host, string usage, int days)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        return Sign(request, key, issuer, days);
    }

    private static X509Certificate2 Sign(CertificateRequest request, ECDsa key, X509Certificate2? issuer, int days)
    {
        DateTimeOffset from = DateTimeOffset.UtcNow.AddDays(-20), to = DateTimeOffset.UtcNow.AddDays(Math.Min(days, 3000));
        if (issuer is null) return request.CreateSelfSigned(from, to);
        using var certificate = request.Create(issuer, from, to < issuer.NotAfter ? to : issuer.NotAfter, RandomNumberGenerator.GetBytes(8));
        using var pair = certificate.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pkcs12), null); // Windows braucht den Schlüssel im Speicher des Systems
    }
}
