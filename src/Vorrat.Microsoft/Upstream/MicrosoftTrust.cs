// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Vorrat.Upstream;

/// <summary>
/// TLS zu Microsofts Update-Servern. Deren Zertifikat führt zur „Microsoft Root Certificate Authority 2011“, die Linux nicht kennt. Sie liegt
/// hier bei und gilt zusätzlich zu den Stammzertifikaten des Systems, aber nur für Verbindungen aus dieser Bibliothek. Name, Gültigkeit, Kette
/// und Verwendungszweck werden immer geprüft.
/// </summary>
public static class MicrosoftTrust
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>Das beigelegte Stammzertifikat.</summary>
    public static X509Certificate2 Root { get; } = LoadRoot();

    /// <summary>Neuer Verbindungsteil: ohne automatische Weiterleitung und ohne automatisches Entpacken.</summary>
    /// <param name="proxy">Proxy; <c>null</c> für die Einstellung des Systems.</param>
    /// <param name="connectTimeout">Zeit für den Verbindungsaufbau.</param>
    public static SocketsHttpHandler CreateHandler(IWebProxy? proxy = null, TimeSpan? connectTimeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxResponseHeadersLength = 64,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, chain, errors) => Validate(certificate, chain, errors, Root) },
        };
        if (proxy is not null) handler.Proxy = proxy;
        return handler;
    }

    /// <summary>
    /// Prüft das Ergebnis des Systems nach: Was es annimmt, gilt. Fehlt ihm nur die Kette, wird sie noch einmal vollständig aufgebaut, mit
    /// <paramref name="root"/> als einzigem Anker. Ein falscher Name oder ein fehlendes Zertifikat bleibt ein Fehler.
    /// </summary>
    internal static bool Validate(X509Certificate? certificate, X509Chain? presented, SslPolicyErrors errors, X509Certificate2 root)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is null) return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // wie die Vorgabe von .NET für HTTPS
        chain.ChainPolicy.DisableCertificateDownloads = true;         // der Server schickt seine Zwischenzertifikate mit; fremde Adressen werden nicht aufgerufen
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        if (presented is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);
            foreach (var element in presented.ChainElements) chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        using var leaf = new X509Certificate2(certificate);
        return chain.Build(leaf);
    }

    private static X509Certificate2 LoadRoot()
    {
        using var stream = typeof(MicrosoftTrust).Assembly.GetManifestResourceStream("microsoft-root-2011.pem") ?? throw new InvalidOperationException("Das Stammzertifikat fehlt in der Bibliothek.");
        using var reader = new StreamReader(stream);
        return X509Certificate2.CreateFromPem(reader.ReadToEnd());
    }
}
