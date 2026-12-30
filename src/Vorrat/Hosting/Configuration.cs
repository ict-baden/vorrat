// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;
using Vorrat.Core;
using Vorrat.Core.Data;

namespace Vorrat.Hosting;

/// <summary>
/// Liest die Konfiguration: <c>vorrat.json</c> im Datenordner, dann <c>VORRAT_…</c>, dann die Befehlszeile. Unbekannte Angaben in der
/// Datei sind ein Fehler, damit ein Tippfehler nicht unbemerkt bleibt.
/// </summary>
internal static class Configuration
{
    public const string FileName = "vorrat.json";
    private const string Prefix = "VORRAT_";

    /// <summary>Alle Angaben: Stelle in der Datei, Umgebungsvariable, Übernahme.</summary>
    private static readonly IReadOnlyList<Entry> Entries =
    [
        new("urls", "URLS", (o, v) => o with { Urls = List(v) }),
        new("clientUrls", "CLIENT_URLS", (o, v) => o with { ClientUrls = v.Equals("none", StringComparison.OrdinalIgnoreCase) ? [] : List(v) }),
        new("clientHttps.certificate", "CLIENT_HTTPS_CERTIFICATE", (o, v) => o with { ClientHttps = o.ClientHttps with { Certificate = v } }),
        new("clientHttps.key", "CLIENT_HTTPS_KEY", (o, v) => o with { ClientHttps = o.ClientHttps with { Key = v } }),
        new("clientHttps.password", "CLIENT_HTTPS_PASSWORD", (o, v) => o with { ClientHttps = o.ClientHttps with { Password = v } }),
        new("clientHttps.names", "CLIENT_HTTPS_NAMES", (o, v) => o with { ClientHttps = o.ClientHttps with { Names = List(v) } }),
        new("clientRequestsPerMinute", "CLIENT_REQUESTS_PER_MINUTE", (o, v) => o with { ClientRequestsPerMinute = Number(v, 0, 1_000_000) }),
        new("trustedProxies", "TRUSTED_PROXIES", (o, v) => o with { TrustedProxies = List(v) }),
        new("proxyHops", "PROXY_HOPS", (o, v) => o with { ProxyHops = Number(v, 1, 10) }),
        new("allowedHosts", "ALLOWED_HOSTS", (o, v) => o with { AllowedHosts = List(v) }),
        new("metrics", "METRICS", (o, v) => o with { Metrics = Flag(v) }),
        new("maxRequestMegabytes", "MAX_REQUEST_MEGABYTES", (o, v) => o with { MaxRequestMegabytes = Number(v, 1, 1024) }),
        new("contentFolder", "CONTENT_FOLDER", (o, v) => o with { ContentFolder = v }),
        new("database.kind", "DATABASE_KIND", (o, v) => o with { Database = o.Database with { Kind = Kind(v) } }),
        new("database.connectionString", "DATABASE_CONNECTION_STRING", (o, v) => o with { Database = o.Database with { ConnectionString = v } }),
        new("https.certificate", "HTTPS_CERTIFICATE", (o, v) => o with { Https = o.Https with { Certificate = v } }),
        new("https.key", "HTTPS_KEY", (o, v) => o with { Https = o.Https with { Key = v } }),
        new("https.password", "HTTPS_PASSWORD", (o, v) => o with { Https = o.Https with { Password = v } }),
        new("https.hsts", "HTTPS_HSTS", (o, v) => o with { Https = o.Https with { Hsts = Flag(v) } }),
        new("log.level", "LOG_LEVEL", (o, v) => o with { Log = o.Log with { Level = Level(v) } }),
        new("log.file", "LOG_FILE", (o, v) => o with { Log = o.Log with { File = Flag(v) } }),
        new("log.retainDays", "LOG_RETAIN_DAYS", (o, v) => o with { Log = o.Log with { RetainDays = Number(v, 1, 3650) } }),
        new("log.maxFileMegabytes", "LOG_MAX_FILE_MEGABYTES", (o, v) => o with { Log = o.Log with { MaxFileMegabytes = Number(v, 1, 1024) } }),
        new("log.eventLog", "LOG_EVENT_LOG", (o, v) => o with { Log = o.Log with { EventLog = Flag(v) } }),
        new("setup.code", "SETUP_CODE", (o, v) => o with { Setup = o.Setup with { Code = v } }),
        new("setup.adminUser", "SETUP_ADMIN_USER", (o, v) => o with { Setup = o.Setup with { AdminUser = v } }),
        new("setup.adminPassword", "SETUP_ADMIN_PASSWORD", (o, v) => o with { Setup = o.Setup with { AdminPassword = v } }),
        new("setup.adminPasswordFile", "SETUP_ADMIN_PASSWORD_FILE", (o, v) => o with { Setup = o.Setup with { AdminPasswordFile = v } }),
        new("setup.instanceName", "SETUP_INSTANCE_NAME", (o, v) => o with { Setup = o.Setup with { InstanceName = v } }),
        // Der Hauptschlüssel darf nicht in der Datei stehen: Neben der Datenbank abgelegt schützt er nichts.
        new(null, "MASTER_KEY", (o, v) => o with { MasterKey = v }),
    ];

    /// <summary>Umgebungsvariablen, die es gibt (Dokumentation, Tests).</summary>
    public static IEnumerable<string> EnvironmentNames => Entries.Select(e => Prefix + e.Environment).Append(Prefix + "DATA");

    /// <summary>Angaben der Datei (Dokumentation, Tests).</summary>
    public static IEnumerable<string> FileKeys => Entries.Select(e => e.Key).OfType<string>();

    /// <summary>Baut die Konfiguration. <paramref name="overrides"/> kommt von der Befehlszeile: Schlüssel wie in der Datei.</summary>
    public static VorratOptions Load(string? dataFolder, IReadOnlyDictionary<string, string> overrides, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var folder = Path.GetFullPath(FirstText(dataFolder, environment(Prefix + "DATA")) ?? DataFolder.DefaultPath());
        var options = new VorratOptions { DataFolder = folder };
        var kindGiven = false;
        foreach (var (key, value) in ReadFile(Path.Combine(folder, FileName)))
        {
            var entry = Entries.FirstOrDefault(e => e.Key == key) ?? throw new ConfigurationException($"{FileName}: Die Angabe „{key}“ gibt es nicht.");
            Apply(entry, value, $"{FileName}, {key}");
        }
        foreach (var entry in Entries)
        {
            if (FirstText(environment(Prefix + entry.Environment)) is { } value) Apply(entry, value, Prefix + entry.Environment);
        }
        foreach (var (key, value) in overrides)
        {
            Apply(Entries.First(e => e.Key == key), value, $"Befehlszeile, {key}");
        }
        if (!kindGiven && !string.IsNullOrWhiteSpace(options.Database.ConnectionString)) options = options with { Database = options.Database with { Kind = DatabaseKind.PostgreSql } };
        Check(options);
        return options;

        void Apply(Entry entry, string value, string source)
        {
            kindGiven |= entry.Key == "database.kind";
            try
            {
                options = entry.Set(options, value);
            }
            catch (FormatException ex)
            {
                throw new ConfigurationException($"{source}: {ex.Message}");
            }
        }
    }

    private static void Check(VorratOptions options)
    {
        if (options.Urls.Count == 0) throw new ConfigurationException("urls: Mindestens eine Adresse ist nötig.");
        CheckUrls("urls", options.Urls);
        CheckUrls("clientUrls", options.ClientUrls ?? []);
        var ports = options.Urls.Select(Port).Where(p => p > 0).ToHashSet();
        if (options.EffectiveClientUrls().FirstOrDefault(u => ports.Contains(Port(u))) is { } same) throw new ConfigurationException($"clientUrls: „{same}“ benutzt den Port der Verwaltung. Beide Zugänge brauchen eigene Ports.");
        foreach (var name in options.ClientHttps.Names.Where(n => !Core.Security.ClientAuthority.IsName(n))) throw new ConfigurationException($"clientHttps.names: „{name}“ ist weder Rechnername noch IP-Adresse.");
        foreach (var proxy in options.TrustedProxies)
        {
            if (!Core.Security.Networks.IsValid(proxy)) throw new ConfigurationException($"trustedProxies: „{proxy}“ ist weder die Adresse eines Proxys (z. B. 10.0.0.5) noch ein Netz, in dem nur Proxys stehen (z. B. 10.0.0.4/30).");
        }
        foreach (var host in options.AllowedHosts)
        {
            var name = host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host;
            if (Uri.CheckHostName(name) != UriHostNameType.Dns) throw new ConfigurationException($"allowedHosts: „{host}“ ist kein Rechnername (z. B. updates.example.com oder *.example.com, ohne Port).");
        }
    }

    private static int Port(string url) => BindingAddress.Parse(url).Port;

    private static void CheckUrls(string key, IReadOnlyList<string> urls)
    {
        foreach (var url in urls)
        {
            BindingAddress address;
            try
            {
                address = BindingAddress.Parse(url);
            }
            catch (FormatException)
            {
                throw new ConfigurationException($"{key}: „{url}“ ist keine Adresse der Form http://127.0.0.1:9330.");
            }
            if (address.Scheme is not ("http" or "https") || address.PathBase.Length > 0) throw new ConfigurationException($"{key}: „{url}“ muss mit http:// oder https:// beginnen und darf keinen Pfad haben.");
        }
    }

    private static Dictionary<string, string> ReadFile(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            Flatten(document.RootElement, "", values);
            return values;
        }
        catch (JsonException ex)
        {
            throw new ConfigurationException($"{path} ist kein gültiges JSON (Zeile {ex.LineNumber + 1}): {ex.Message}");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigurationException($"{path} ist nicht lesbar: Dem Konto fehlt das Recht dazu.");
        }
    }

    private static void Flatten(JsonElement element, string prefix, Dictionary<string, string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) Flatten(property.Value, prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}", values);
                break;
            case JsonValueKind.Array:
                values[prefix] = string.Join(';', element.EnumerateArray().Select(e => e.ToString()));
                break;
            case JsonValueKind.Null:
                break;
            default:
                values[prefix] = element.ToString();
                break;
        }
    }

    private static string? FirstText(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string[] List(string value) => value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Flag(string value) => value.ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "on" => true,
        "false" or "0" or "no" or "off" => false,
        _ => throw new FormatException($"„{value}“ ist weder true noch false."),
    };

    private static int Number(string value, int min, int max) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
        ? number
        : throw new FormatException($"„{value}“ ist keine Zahl von {min} bis {max}.");

    private static DatabaseKind Kind(string value) => value.ToLowerInvariant() switch
    {
        "sqlite" => DatabaseKind.Sqlite,
        "postgresql" or "postgres" => DatabaseKind.PostgreSql,
        _ => throw new FormatException($"„{value}“ ist keine bekannte Datenbank (sqlite, postgresql)."),
    };

    private static string Level(string value) => value.ToLowerInvariant() is var level && level is "trace" or "debug" or "information" or "warning" or "error"
        ? level
        : throw new FormatException($"„{value}“ ist keine Stufe (trace, debug, information, warning, error).");

    private sealed record Entry(string? Key, string Environment, Func<VorratOptions, string, VorratOptions> Set);
}
