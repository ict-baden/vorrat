// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Vorrat.Core;
using Vorrat.Core.Data;
using Vorrat.Core.Security;

namespace Vorrat.Hosting;

/// <summary>Kennzeichen einer Verbindung über den Windows-Zugang; hängt an der Verbindung und lässt sich von außen nicht setzen.</summary>
internal sealed class ClientSide
{
    public static readonly ClientSide Mark = new();

    /// <summary>Die Anfrage kam über den Windows-Zugang.</summary>
    public static bool Is(HttpContext context) => context.Features.Get<ClientSide>() is not null;
}

/// <summary>
/// Bindet die beiden Seiten des Servers an ihre Adressen: Verwaltung und Windows-Zugang. Zu welcher Seite eine Anfrage gehört, entscheidet der
/// Anschluss, an dem sie ankam, nie etwas aus der Anfrage selbst.
/// </summary>
internal sealed class Listeners(VorratOptions options, ServerCertificate certificate, ClientTls clientTls)
{
    private readonly List<(bool Client, string Url, ListenOptions Listen)> _bound = [];

    /// <summary>Adressen des Windows-Zugangs; leer, wenn es ihn nicht gibt.</summary>
    public IReadOnlyList<string> ClientUrls { get; } = options.EffectiveClientUrls();

    /// <summary>Meldet alle Adressen an Kestrel an.</summary>
    public void Bind(KestrelServerOptions kestrel)
    {
        foreach (var url in options.Urls)
        {
            Bind(kestrel, url, client: false, listen =>
            {
                if (IsHttps(url)) UseHttps(listen, () => certificate.Holder!.Context);
            });
        }
        foreach (var url in ClientUrls)
        {
            Bind(kestrel, url, client: true, listen =>
            {
                listen.Protocols = HttpProtocols.Http1; // mehr spricht Windows Update nicht
                listen.Use(next => connection =>
                {
                    connection.Features.Set(ClientSide.Mark);
                    return next(connection);
                });
                if (IsHttps(url)) UseHttps(listen, () => clientTls.Context);
            });
        }
    }

    /// <summary>Adressen einer Seite, nach dem Start mit den wirklich vergebenen Ports.</summary>
    public IReadOnlyList<string> Addresses(bool client) => _bound.Count == 0
        ? client ? ClientUrls : options.Urls
        : [.. _bound.Where(b => b.Client == client).Select(b => b.Listen.EndPoint is IPEndPoint { Port: > 0 } point && BindingAddress.Parse(b.Url) is { Port: 0 } address ? $"{address.Scheme}://{address.Host}:{point.Port}" : b.Url)];

    public static bool IsHttps(string url) => url.StartsWith("https:", StringComparison.OrdinalIgnoreCase);

    private void Bind(KestrelServerOptions kestrel, string url, bool client, Action<ListenOptions> configure)
    {
        var address = BindingAddress.Parse(url);
        if (address.IsUnixPipe) kestrel.ListenUnixSocket(address.UnixPipePath, Configure);
        else if (address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) kestrel.ListenLocalhost(address.Port, Configure);
        else if (IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip)) kestrel.Listen(ip, address.Port, Configure);
        else kestrel.ListenAnyIP(address.Port, Configure);

        void Configure(ListenOptions listen)
        {
            configure(listen);
            _bound.Add((client, url, listen));
        }
    }

    private static void UseHttps(ListenOptions listen, Func<SslStreamCertificateContext> current) => listen.UseHttps(https =>
    {
        https.ServerCertificateSelector = (_, _) => current().TargetCertificate;
        https.OnAuthenticate = (_, tls) =>
        {
            tls.ServerCertificateSelectionCallback = null;
            tls.ServerCertificateContext = current(); // mit Zwischenzertifikaten, die der Auswahl allein fehlen
        };
    });
}

/// <summary>Zertifikat des Windows-Zugangs: aus einer Datei oder von der eigenen Zertifizierungsstelle, die es von selbst erneuert.</summary>
internal sealed class ClientTls : IDisposable
{
    private readonly ClientAuthority _authority;
    private readonly ILogger<ClientTls> _log;
    private readonly CertificateHolder? _file;
    private readonly ITimer? _timer;
    private (ClientAuthority.Issued Issued, SslStreamCertificateContext Context)? _own;

    public ClientTls(VorratOptions options, DataFolder folder, ClientAuthority authority, TimeProvider time, ILogger<ClientTls> log)
    {
        _authority = authority;
        _log = log;
        if (!string.IsNullOrWhiteSpace(options.ClientHttps.Certificate))
        {
            _file = new CertificateHolder(new HttpsOptions { Certificate = options.ClientHttps.Certificate, Key = options.ClientHttps.Key, Password = options.ClientHttps.Password }, folder, time, log);
            return;
        }
        authority.Refresh();
        if (authority.Current is null && options.EffectiveClientUrls().Any(Listeners.IsHttps))
        {
            throw new ConfigurationException("Für den Windows-Zugang über https:// fehlt das Zertifikat: clientHttps.names mit dem Namen dieses Servers eintragen, dann stellt er es selbst aus, oder clientHttps.certificate mit einem eigenen.");
        }
        _timer = time.CreateTimer(_ => Refresh(), null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
    }

    /// <summary>Das Zertifikat stellt der Server selbst aus.</summary>
    public bool IsOwn => _file is null;

    /// <summary>Zertifikat; <c>null</c>, wenn es keins gibt.</summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? Certificate => _file?.Context.TargetCertificate ?? _authority.Current?.Certificate;

    /// <summary>Zertifikat für neue Verbindungen.</summary>
    public SslStreamCertificateContext Context
    {
        get
        {
            if (_file is not null) return _file.Context;
            var issued = _authority.Current ?? throw new InvalidOperationException("Es gibt kein Zertifikat für den Windows-Zugang.");
            if (_own is { } own && ReferenceEquals(own.Issued, issued)) return own.Context;
            var context = SslStreamCertificateContext.Create(issued.Certificate, null, offline: true); // die Stelle selbst haben die Rechner schon
            _own = (issued, context);
            return context;
        }
    }

    internal void Refresh()
    {
        try
        {
            _authority.Refresh();
        }
        catch (Exception ex) when (ex is ConfigurationException or IOException or UnauthorizedAccessException)
        {
            _log.LogError("Das Zertifikat des Windows-Zugangs ließ sich nicht erneuern, das bisherige gilt weiter: {Message}", ex.Message);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _file?.Dispose();
    }
}
