// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Upstream;
using Vorrat.Upstream.Content;

namespace Vorrat.Core.Sync;

/// <summary>Themen und Ereignisse des Moduls <c>sync</c>.</summary>
public static class SyncTopics
{
    /// <summary>Ereignisthema: Lauf begonnen, vorangekommen (höchstens einmal je Sekunde) oder beendet (<c>{ run }</c>).</summary>
    public const string Sync = "sync";

    /// <summary>Stand in <see cref="IStamps"/>; steigt mit jeder Änderung an <c>sync_selection</c> und ist zugleich die Fassung der Auswahl.</summary>
    public const string SelectionStamp = "sync.selection";

    /// <summary>Betriebsereignis: Abgleich gescheitert. Zustandsschlüssel <c>sync.failed</c>.</summary>
    public const string Failed = "sync.failed";

    /// <summary>Betriebsereignis: Abgleich gelingt wieder.</summary>
    public const string Recovered = "sync.recovered";

    /// <summary>Betriebsereignis: Neue Updates sind da. Werte: <c>count</c>. Nur, wenn es welche gibt.</summary>
    public const string NewUpdates = "sync.newUpdates";
}

/// <summary>Betriebsart des Servers.</summary>
public enum OperatingMode
{
    /// <summary>Holt Updates von Microsoft.</summary>
    Online,

    /// <summary>
    /// Nimmt nur Pakete an. Weder <c>sync</c> noch <c>content</c> bauen dann eine Verbindung nach außen auf, auch nicht zur Probe; beide prüfen das
    /// unmittelbar vor jeder Verbindung.
    /// </summary>
    Offline,
}

/// <summary>Verbindung zu Microsoft (Einstellung <c>sync.connection</c>); gilt für den Abgleich und das Laden der Dateien.</summary>
public sealed record UpstreamSettings
{
    /// <summary>Betriebsart.</summary>
    public OperatingMode Mode { get; init; } = OperatingMode.Online;

    /// <summary>Proxy, zum Beispiel <c>http://proxy.example:3128</c>; leer = Einstellung des Systems.</summary>
    public string? ProxyUrl { get; init; }

    /// <summary>Anmeldename am Proxy.</summary>
    public string? ProxyUser { get; init; }

    /// <summary>Kennwort am Proxy.</summary>
    public string? ProxyPassword { get; init; }

    /// <summary>Proxy für <see cref="UpstreamOptions.Proxy"/> und <see cref="ContentDownloadOptions.Proxy"/>; <c>null</c> ohne Angabe.</summary>
    public IWebProxy? ToProxy() => string.IsNullOrWhiteSpace(ProxyUrl) ? null : new WebProxy(ProxyUrl)
    {
        Credentials = string.IsNullOrWhiteSpace(ProxyUser) ? null : new NetworkCredential(ProxyUser, ProxyPassword),
    };
}

/// <summary>Zeitplan des Abgleichs (Einstellung <c>sync.schedule</c>), in der Zeitzone des Servers. Ohne ausgewählte Produkte läuft nichts.</summary>
public sealed record SyncSchedule
{
    /// <summary>Von selbst abgleichen.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Volle Stunde des ersten Laufs am Tag.</summary>
    public int Hour { get; init; } = 3;

    /// <summary>Läufe je Tag, gleichmäßig verteilt.</summary>
    public int RunsPerDay { get; init; } = 1;
}

/// <summary>
/// Wohin der Server sich verbindet. Fest eingebaut auf Microsofts Dienste; nur Tests ersetzen den Dienst durch einen Nachbau auf
/// <c>127.0.0.1</c> (<c>services.AddSingleton(new UpstreamEndpoints { … })</c>). Mit Absicht keine Einstellung.
/// </summary>
public sealed record UpstreamEndpoints
{
    /// <summary>Abgleichdienst.</summary>
    public Uri Service { get; init; } = UpstreamOptions.MicrosoftAddress;

    /// <summary>Erlaubte Dateiserver.</summary>
    public IReadOnlyList<string> ContentHosts { get; init; } = ContentDownloadOptions.MicrosoftHosts;
}

/// <summary>Anlass eines Laufs.</summary>
public enum SyncTrigger
{
    /// <summary>Zeitplan.</summary>
    Schedule,

    /// <summary>Von Hand in der Oberfläche oder über die API.</summary>
    Manual,

    /// <summary>Befehl <c>vorrat sync</c>.</summary>
    Command,
}

/// <summary>Umfang eines Laufs.</summary>
public enum SyncScope
{
    /// <summary>Nur Produkte, Klassifikationen und Regeln: der erste Schritt, damit es etwas auszuwählen gibt.</summary>
    Categories,

    /// <summary>Kategorien und Updates der Auswahl.</summary>
    Full,
}

/// <summary>Zustand eines Laufs.</summary>
public enum SyncRunState
{
    /// <summary>Angefordert oder in Arbeit. Endet der Server mittendrin, bleibt der Lauf in diesem Zustand, und der nächste freie Knoten macht weiter.</summary>
    Running,

    /// <summary>Gelungen; der Anker ist gespeichert.</summary>
    Succeeded,

    /// <summary>Gescheitert; der nächste Lauf beginnt beim alten Anker und übergeht Vorhandenes.</summary>
    Failed,

    /// <summary>Von Hand abgebrochen, durch den Wechsel in den Betrieb ohne Netz oder durch das Zurückspielen einer Sicherung.</summary>
    Cancelled,
}

/// <summary>Ein Lauf.</summary>
public sealed record SyncRun
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Anlass.</summary>
    public required SyncTrigger Trigger { get; init; }

    /// <summary>Umfang.</summary>
    public required SyncScope Scope { get; init; }

    /// <summary>Zustand.</summary>
    public required SyncRunState State { get; init; }

    /// <summary>Wer ihn verlangt hat.</summary>
    public PrincipalRef? RequestedBy { get; init; }

    /// <summary>Beginn.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Ende.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Fertige Revisionen.</summary>
    public int Done { get; init; }

    /// <summary>Verlangte Revisionen; 0, solange die Liste noch nicht da ist.</summary>
    public int Total { get; init; }

    /// <summary>Empfangene Bytes.</summary>
    public long ReceivedBytes { get; init; }

    /// <summary>Neue Updates, die sich freigeben lassen.</summary>
    public int NewUpdates { get; init; }

    /// <summary>Nicht aufgenommene Revisionen.</summary>
    public int Rejected { get; init; }

    /// <summary>Fehler.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Technische Einzelheiten zum Fehler und zu nicht aufgenommenen Revisionen, für die Fehlersuche.</summary>
    public string? Detail { get; init; }
}

/// <summary>Überblick für andere Seiten und Befehle.</summary>
/// <param name="Mode">Betriebsart.</param>
/// <param name="Configured">Mindestens ein Produkt und eine Klassifikation sind ausgewählt.</param>
/// <param name="Current">Laufender Abgleich.</param>
/// <param name="Last">Letzter beendeter Lauf.</param>
/// <param name="LastSuccessAt">Ende des letzten gelungenen vollständigen Laufs.</param>
/// <param name="NextAt">Nächster geplanter Lauf.</param>
public sealed record SyncStatus(OperatingMode Mode, bool Configured, SyncRun? Current, SyncRun? Last, DateTimeOffset? LastSuccessAt, DateTimeOffset? NextAt);

/// <summary>Abgleich mit Microsoft aus Sicht der anderen Module (Übersicht, Befehlszeile).</summary>
public interface ISync
{
    /// <summary>Stand; ohne Rechteprüfung.</summary>
    Task<SyncStatus> StatusAsync(CancellationToken ct = default);

    /// <summary>
    /// Verlangt einen Lauf und kehrt sofort zurück. Fehler: <see cref="SyncErrors.Running"/>, <see cref="SyncErrors.Offline"/>,
    /// <see cref="SyncErrors.NothingSelected"/>. Verlangt das Recht <see cref="Permissions.SyncManage"/>.
    /// </summary>
    Task<SyncRun> StartAsync(IAccess access, SyncTrigger trigger, SyncScope scope, CancellationToken ct = default);
}

/// <summary>Fehler des Moduls <c>sync</c> (2500–2999).</summary>
public static class SyncErrors
{
    /// <summary>Es läuft schon ein Abgleich.</summary>
    public static readonly ErrorCode Running = new(409, "VOR-2501", "sync.running");

    /// <summary>Der Server arbeitet ohne Verbindung nach außen.</summary>
    public static readonly ErrorCode Offline = new(409, "VOR-2502", "sync.offline");

    /// <summary>Es ist kein Produkt oder keine Klassifikation ausgewählt.</summary>
    public static readonly ErrorCode NothingSelected = new(409, "VOR-2503", "sync.nothingSelected");

    /// <summary>Neben der Datenbank ist zu wenig Platz frei. Werte: <c>needed</c>, <c>free</c> in ganzen Megabyte.</summary>
    public static readonly ErrorCode DiskFull = new(507, "VOR-2504", "sync.diskFull");

    /// <summary>Microsoft ist nicht erreichbar.</summary>
    public static readonly ErrorCode Unreachable = new(503, "VOR-2510", "sync.unreachable");

    /// <summary>TLS gescheitert, oft wegen eines Proxys, der Verbindungen aufbricht.</summary>
    public static readonly ErrorCode Tls = new(502, "VOR-2511", "sync.tls");

    /// <summary>Microsoft ist überlastet.</summary>
    public static readonly ErrorCode Busy = new(503, "VOR-2512", "sync.busy");

    /// <summary>Microsoft lehnt die Anfrage ab oder antwortet unverständlich.</summary>
    public static readonly ErrorCode Rejected = new(502, "VOR-2513", "sync.rejected");

    /// <summary>Fehlercode zu einem Fehler der Microsoft-Seite.</summary>
    public static ErrorCode Of(UpstreamError error) => error switch
    {
        UpstreamError.Unreachable => Unreachable,
        UpstreamError.Tls => Tls,
        UpstreamError.ServerBusy => Busy,
        _ => Rejected,
    };
}

/// <summary>Modul <c>sync</c>. Hier steht, was zum Vertrag gehört; die Dienste ergänzt die Umsetzung.</summary>
public sealed class SyncModule : IModule
{
    /// <inheritdoc/>
    public string Name => "sync";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, VorratOptions options)
    {
        services.AddSingleton(new UpstreamEndpoints());
        services.AddSingleton(new SyncTimes());
        services.AddSingleton<Outbound>();
        services.AddSingleton<SyncService>();
        services.AddSingleton<ISync>(sp => sp.GetRequiredService<SyncService>());
        services.AddSingleton<SyncSelectionService>();
        services.AddSingleton<SyncRunner>();
        services.AddHostedService<SyncWorker>();
        services.AddRestoreCleanup<SyncRestoreCleanup>();
        services.AddEventTopic(SyncTopics.Sync, Permissions.SyncManage);
        services.AddEventTypes(SyncTopics.Failed, SyncTopics.Recovered, SyncTopics.NewUpdates);
        services.AddSettings(new SettingsSection<UpstreamSettings>("sync.connection", Permissions.SyncManage)
            .Choice(s => s.Mode)
            .Url(s => s.ProxyUrl)
            .Text(s => s.ProxyUser, required: false)
            .Secret(s => s.ProxyPassword)
            .ValidateChange((before, after, given, v) =>
            {
                // Das gespeicherte Kennwort gehört zu diesem Proxy; niemand soll es an einen anderen schicken lassen.
                if (before.ProxyUrl != after.ProxyUrl && !string.IsNullOrEmpty(before.ProxyPassword) && !given.Contains("proxyPassword")) v.Add("proxyPassword", "common.required");
            }));
        services.AddSettings(new SettingsSection<SyncSchedule>("sync.schedule", Permissions.SyncManage)
            .Flag(s => s.Enabled)
            .Integer(s => s.Hour, 0, 23)
            .Integer(s => s.RunsPerDay, 1, 24));
    }
}
