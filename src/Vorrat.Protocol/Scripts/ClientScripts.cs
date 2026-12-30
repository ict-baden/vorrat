// SPDX-License-Identifier: MIT
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vorrat.Protocol;

/// <summary>Wann ein Rechner freigegebene Updates installiert.</summary>
public enum InstallMode
{
    /// <summary>Windows meldet neue Updates; jemand am Rechner startet Herunterladen und Installation.</summary>
    Notify,

    /// <summary>Windows lädt von selbst und installiert zur eingestellten Zeit.</summary>
    Automatic,
}

/// <summary>Zeitplan eines Rechners.</summary>
/// <param name="Mode">Benachrichtigen oder automatisch.</param>
/// <param name="Day">Wochentag bei <see cref="InstallMode.Automatic"/>; <c>null</c> heißt täglich.</param>
/// <param name="Hour">Stunde bei <see cref="InstallMode.Automatic"/>, 0 bis 23, Ortszeit des Rechners.</param>
public sealed record UpdateSchedule(InstallMode Mode, DayOfWeek? Day = null, int Hour = 3)
{
    /// <summary>
    /// Windows sucht spätestens nach so vielen Stunden wieder, 1 bis 22; meist etwas früher, weil es bis zu einem Fünftel abzieht. Ohne diese Vorgabe sind es 17 bis 22 Stunden: Dann verpasst ein
    /// Rechner die meisten Wartungsfenster und erfährt auch ihr Ende erst am nächsten Tag.
    /// </summary>
    public int SearchHours { get; init; } = 4;

    /// <summary>
    /// Die Stunde liegt in einem Wartungsfenster, und nur dort soll etwas geschehen: Der Neustart folgt gleich auf die Installation, auch wenn jemand angemeldet ist, statt irgendwann danach, und
    /// eine verpasste Installation wird nicht beim nächsten Einschalten nachgeholt.
    /// </summary>
    public bool WithinWindow { get; init; }
}

/// <summary>Angaben für die Umstellung eines Rechners.</summary>
/// <param name="Server">Adresse des Windows-Zugangs, z. B. <c>https://updates.example:8531</c>.</param>
/// <param name="Schedule">Zeitplan.</param>
public sealed record ClientSettings(Uri Server, UpdateSchedule Schedule)
{
    /// <summary>Zielgruppe, die der Rechner dem Server nennt; <c>null</c> überlässt die Zuordnung dem Server.</summary>
    public string? TargetGroup { get; init; }

    /// <summary>Zertifikat der eigenen Zertifizierungsstelle (DER oder PEM), damit der Rechner dem Server vertraut.</summary>
    public ReadOnlyMemory<byte>? CaCertificate { get; init; }
}

/// <summary>Einzelner Wert in der Registrierung unter <c>HKEY_LOCAL_MACHINE</c>.</summary>
/// <param name="Key">Schlüssel ohne <c>HKEY_LOCAL_MACHINE</c>.</param>
/// <param name="Name">Name des Wertes.</param>
/// <param name="Text">Inhalt als Text (<c>REG_SZ</c>); <c>null</c> bei einer Zahl.</param>
/// <param name="Number">Inhalt als Zahl (<c>REG_DWORD</c>); <c>null</c> bei einem Text.</param>
/// <param name="Policy">Kennung der Richtlinie aus <see cref="ClientScripts.Policies"/>, die diesen Wert setzt.</param>
public sealed record RegistryValue(string Key, string Name, string? Text, int? Number, string Policy);

/// <summary>Gruppenrichtlinie, die dasselbe bewirkt.</summary>
/// <param name="Id">Beständige Kennung für eigene Texte.</param>
/// <param name="Name">Englischer Name im Gruppenrichtlinieneditor.</param>
/// <param name="Path">Englischer Pfad im Gruppenrichtlinieneditor.</param>
public sealed record GroupPolicy(string Id, string Name, string Path);

/// <summary>Datei zum Herunterladen.</summary>
/// <param name="FileName">Vorgeschlagener Name.</param>
/// <param name="Text">Inhalt als Text, zum Anzeigen und Kopieren.</param>
/// <param name="Content">Inhalt der Datei in der Kodierung, die Windows dafür erwartet.</param>
public sealed record ClientFile(string FileName, string Text, ReadOnlyMemory<byte> Content);

/// <summary>
/// Erzeugt, was einen Windows-Rechner auf den Server umstellt und wieder zurück. Adressen, Quelle und Zeitplan haben an einem Windows 11 26H2 gewirkt;
/// der Abstand der Suchen und die Werte für <see cref="UpdateSchedule.WithinWindow"/> folgen der Beschreibung der Richtlinien von Microsoft und sind noch an keinem Rechner geprüft.
/// Alle Angaben kommen vom Benutzer der Oberfläche und landen in Skripten mit Verwalterrechten: Sie werden streng geprüft und immer maskiert.
/// </summary>
public static class ClientScripts
{
    /// <summary>Längste Zielgruppe.</summary>
    public const int MaxTargetGroupLength = 256;

    private const string UpdateKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string AutomaticKey = UpdateKey + @"\AU";
    private const string PolicyPath = @"Computer Configuration\Administrative Templates\Windows Components\Windows Update\";

    /// <summary>Die Richtlinien, die denselben Werten entsprechen.</summary>
    public static ImmutableArray<GroupPolicy> Policies { get; } =
    [
        new("intranetServer", "Specify intranet Microsoft update service location", PolicyPath + "Manage updates offered from Windows Server Update Service"),
        new("noInternetLocations", "Do not connect to any Windows Update Internet locations", PolicyPath + "Manage updates offered from Windows Server Update Service"),
        new("updateSource", "Specify source service for specific classes of Windows Updates", PolicyPath + "Manage updates offered from Windows Server Update Service"),
        new("targetGroup", "Enable client-side targeting", PolicyPath + "Manage updates offered from Windows Server Update Service"),
        new("detectionFrequency", "Automatic Updates detection frequency", PolicyPath + "Manage updates offered from Windows Server Update Service"),
        new("automaticUpdates", "Configure Automatic Updates", PolicyPath + "Manage end user experience"),
        new("restartAtOnce", "Always automatically restart at the scheduled time", PolicyPath + "Legacy Policies"),
        new("restartDespiteUsers", "No auto-restart with logged on users for scheduled automatic updates installations", PolicyPath + "Legacy Policies"),
        new("missedInstallation", "Reschedule Automatic Updates scheduled installations", PolicyPath + "Legacy Policies"),
    ];

    /// <summary>Werte für die Umstellung in fester Reihenfolge.</summary>
    /// <param name="settings">Angaben.</param>
    /// <exception cref="ArgumentException">Eine Angabe ist ungültig.</exception>
    public static IReadOnlyList<RegistryValue> Values(ClientSettings settings)
    {
        var server = ServerAddress(settings.Server);
        List<RegistryValue> values =
        [
            new(UpdateKey, "WUServer", server, null, "intranetServer"),
            new(UpdateKey, "WUStatusServer", server, null, "intranetServer"),
            new(UpdateKey, "UpdateServiceUrlAlternate", "", null, "intranetServer"),
            new(UpdateKey, "DoNotConnectToWindowsUpdateInternetLocations", null, 1, "noInternetLocations"),
            new(UpdateKey, "SetPolicyDrivenUpdateSourceForFeatureUpdates", null, 1, "updateSource"),
            new(UpdateKey, "SetPolicyDrivenUpdateSourceForQualityUpdates", null, 1, "updateSource"),
            new(UpdateKey, "SetPolicyDrivenUpdateSourceForDriverUpdates", null, 1, "updateSource"),
            new(UpdateKey, "SetPolicyDrivenUpdateSourceForOtherUpdates", null, 1, "updateSource"),
        ];
        if (settings.TargetGroup is { } group)
        {
            values.Add(new(UpdateKey, "TargetGroupEnabled", null, 1, "targetGroup"));
            values.Add(new(UpdateKey, "TargetGroup", TargetGroup(group), null, "targetGroup"));
        }
        values.Add(new(AutomaticKey, "UseWUServer", null, 1, "intranetServer"));
        values.Add(new(AutomaticKey, "UseUpdateClassPolicySource", null, 1, "updateSource"));
        values.Add(new(AutomaticKey, "NoAutoUpdate", null, 0, "automaticUpdates"));
        var schedule = settings.Schedule;
        if (schedule.SearchHours is < 1 or > 22) throw new ArgumentException("Zwischen zwei Suchen liegen 1 bis 22 Stunden.", nameof(settings));
        values.Add(new(AutomaticKey, "DetectionFrequencyEnabled", null, 1, "detectionFrequency"));
        values.Add(new(AutomaticKey, "DetectionFrequency", null, schedule.SearchHours, "detectionFrequency"));
        switch (schedule.Mode)
        {
            case InstallMode.Notify: values.Add(new(AutomaticKey, "AUOptions", null, 2, "automaticUpdates")); break;
            case InstallMode.Automatic:
                if (schedule.Hour is < 0 or > 23) throw new ArgumentException("Die Stunde liegt zwischen 0 und 23.", nameof(settings));
                if (schedule.Day is { } day && !Enum.IsDefined(day)) throw new ArgumentException("Unbekannter Wochentag.", nameof(settings));
                values.Add(new(AutomaticKey, "AUOptions", null, 4, "automaticUpdates"));
                values.Add(new(AutomaticKey, "ScheduledInstallDay", null, schedule.Day is { } weekday ? (int)weekday + 1 : 0, "automaticUpdates")); // 0 täglich, 1 Sonntag … 7 Samstag
                values.Add(new(AutomaticKey, "ScheduledInstallTime", null, schedule.Hour, "automaticUpdates"));
                values.Add(new(AutomaticKey, "ScheduledInstallEveryWeek", null, 1, "automaticUpdates")); // Fenster einzelner Wochen kennt der Server: In den anderen bietet er nichts an
                values.Add(new(AutomaticKey, "AutomaticMaintenanceEnabled", null, 0, "automaticUpdates")); // sonst wählt Windows die Zeit selbst und übergeht Tag und Stunde
                if (schedule.WithinWindow)
                {
                    values.Add(new(AutomaticKey, "AlwaysAutoRebootAtScheduledTime", null, 1, "restartAtOnce"));
                    values.Add(new(AutomaticKey, "AlwaysAutoRebootAtScheduledTimeMinutes", null, 15, "restartAtOnce")); // die kürzeste Frist, die Windows zulässt
                    values.Add(new(AutomaticKey, "NoAutoRebootWithLoggedOnUsers", null, 0, "restartDespiteUsers")); // ausgeschaltet: Eingeschaltet höbe sie den Neustart zur geplanten Zeit auf
                    values.Add(new(AutomaticKey, "RescheduleWaitTimeEnabled", null, 0, "missedInstallation")); // ausgeschaltet: Verpasstes wartet auf die nächste geplante Zeit
                }
                break;
            default: throw new ArgumentException("Unbekannter Zeitplan.", nameof(settings));
        }
        return values;
    }

    /// <summary>
    /// Alle Werte, die eine Umstellung gesetzt haben kann. Das Rückgängigmachen entfernt genau sie, unabhängig davon, mit welchen Angaben
    /// umgestellt wurde; danach gelten wieder die Voreinstellungen von Windows oder die Richtlinien der Domäne.
    /// </summary>
    public static IReadOnlyList<RegistryValue> ValuesToRemove { get; } = Values(new ClientSettings(new Uri("http://localhost"), new UpdateSchedule(InstallMode.Automatic) { WithinWindow = true }) { TargetGroup = "-" });

    /// <summary>PowerShell-Skript für die Umstellung.</summary>
    /// <param name="settings">Angaben.</param>
    /// <exception cref="ArgumentException">Eine Angabe ist ungültig.</exception>
    public static ClientFile ConnectScript(ClientSettings settings)
    {
        var values = Values(settings);
        var script = Header("Connects this computer to the update server. Run in an elevated Windows PowerShell.");
        if (settings.CaCertificate is { } data)
        {
            using var certificate = Certificate(data);
            script.Line("$certificate = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (,[Convert]::FromBase64String(" + Quote(Convert.ToBase64String(certificate.RawData)) + "))");
            Store(script, "$store.Add($certificate)");
        }
        foreach (var key in values.Select(value => value.Key).Distinct()) script.Line($"if (-not (Test-Path -LiteralPath {Path(key)})) {{ New-Item -Path {Path(key)} -Force | Out-Null }}");
        foreach (var value in values)
        {
            var (kind, content) = value.Number is { } number ? ("DWord", number.ToString(CultureInfo.InvariantCulture)) : ("String", Quote(value.Text ?? ""));
            script.Line($"New-ItemProperty -LiteralPath {Path(value.Key)} -Name {Quote(value.Name)} -PropertyType {kind} -Value {content} -Force | Out-Null");
        }
        foreach (var value in Leftovers(values)) Remove(script, value);
        if (settings.Schedule is { Mode: InstallMode.Automatic, WithinWindow: true })
        {
            // Fristen von Windows Update for Business gehen Tag, Stunde und Neustart vor. Sie gehören jemand anderem, meist der Domäne; deshalb nur eine Warnung.
            script.Line($"$policies = Get-ItemProperty -LiteralPath {Path(UpdateKey)}");
            script.Line("foreach ($name in 'SetComplianceDeadline', 'SetComplianceDeadlineForQU', 'SetComplianceDeadlineForFU') {");
            script.Line("  if ($policies.$name -eq 1) { Write-Warning \"The policy $name sets deadlines for updates. Windows may then install and restart outside the maintenance window.\" }");
            script.Line("}");
        }
        Restart(script);
        script.Line("try { (New-Object -ComObject Microsoft.Update.AutoUpdate).DetectNow() } catch { Write-Warning $_ }"); // sucht gleich, statt Stunden zu warten
        return PowerShellFile("vorrat-connect.ps1", script);
    }

    /// <summary>PowerShell-Skript, das die Umstellung rückgängig macht.</summary>
    /// <param name="caCertificate">Zertifikat, das die Umstellung eingerichtet hat und das mit entfernt werden soll.</param>
    /// <exception cref="ArgumentException">Das Zertifikat ist unlesbar.</exception>
    public static ClientFile DisconnectScript(ReadOnlyMemory<byte>? caCertificate = null)
    {
        var script = Header("Disconnects this computer from the update server. Run in an elevated Windows PowerShell.");
        foreach (var value in ValuesToRemove) Remove(script, value);
        if (caCertificate is { } data)
        {
            using var certificate = Certificate(data);
            Store(script, $"$store.Certificates.Find('FindByThumbprint', {Quote(certificate.Thumbprint)}, $false) | ForEach-Object {{ $store.Remove($_) }}");
        }
        Restart(script);
        return PowerShellFile("vorrat-disconnect.ps1", script);
    }

    /// <summary>Registrierungsdatei für die Umstellung. Ein Zertifikat kann sie nicht mitbringen; es ist getrennt zu verteilen.</summary>
    /// <param name="settings">Angaben.</param>
    /// <exception cref="ArgumentException">Eine Angabe ist ungültig.</exception>
    public static ClientFile ConnectRegistryFile(ClientSettings settings)
    {
        var values = Values(settings);
        return RegistryFile("vorrat-connect.reg", [.. values, .. Leftovers(values)], value => !values.Contains(value) ? "-" : value.Number is { } number ? $"dword:{number:x8}" : RegistryText(value.Text ?? ""));
    }

    /// <summary>Registrierungsdatei, die die Umstellung rückgängig macht.</summary>
    public static ClientFile DisconnectRegistryFile() => RegistryFile("vorrat-disconnect.reg", ValuesToRemove, _ => "-");

    /// <summary>
    /// Maskiert einen Text für PowerShell in einfachen Anführungszeichen. Dort wird nichts ausgewertet; beenden können den Text nur das gerade
    /// Zeichen und die vier typografischen, die PowerShell ebenso versteht. Alle werden verdoppelt.
    /// </summary>
    internal static string Quote(string text)
    {
        var result = new StringBuilder("'", text.Length + 2);
        foreach (var c in text)
        {
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B') result.Append(c);
            result.Append(c);
        }
        return result.Append('\'').ToString();
    }

    /// <summary>Maskiert einen Text für eine Registrierungsdatei.</summary>
    internal static string RegistryText(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Prüft die Adresse und schreibt sie in der Form, die Windows erwartet: Schema, Name in ASCII, Port, kein Pfad.</summary>
    private static string ServerAddress(Uri uri)
    {
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) throw new ArgumentException("Die Adresse beginnt mit http:// oder https://.", nameof(uri));
        if (uri.UserInfo.Length > 0 || uri.PathAndQuery != "/" || uri.Fragment.Length > 0) throw new ArgumentException("Die Adresse besteht nur aus Name und Port.", nameof(uri));
        var host = uri.HostNameType switch
        {
            UriHostNameType.IPv6 => $"[{uri.IdnHost}]",
            UriHostNameType.IPv4 or UriHostNameType.Dns => uri.IdnHost,
            _ => throw new ArgumentException("Der Name des Servers ist ungültig.", nameof(uri)),
        };
        return string.Create(CultureInfo.InvariantCulture, $"{uri.Scheme}://{host}:{uri.Port}");
    }

    private static string TargetGroup(string group)
    {
        // Strichpunkte trennen bei Windows mehrere Gruppen; bei Vorrat gehört ein Rechner in genau eine.
        if (string.IsNullOrWhiteSpace(group) || group.Length > MaxTargetGroupLength || group.Contains(';') || group.Any(char.IsControl) || group.Any(c => c is '\u2028' or '\u2029'))
        {
            throw new ArgumentException($"Die Zielgruppe hat 1 bis {MaxTargetGroupLength} Zeichen, keinen Strichpunkt und keinen Zeilenumbruch.", nameof(group));
        }
        return group;
    }

    /// <summary>Liest das Zertifikat. Weitergegeben wird nur der öffentliche Teil, auch wenn jemand mehr einreicht.</summary>
    private static X509Certificate2 Certificate(ReadOnlyMemory<byte> data)
    {
        try
        {
            return data.Span.StartsWith("-----BEGIN"u8) ? X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(data.Span)) : X509CertificateLoader.LoadCertificate(data.Span);
        }
        catch (CryptographicException e) { throw new ArgumentException("Das Zertifikat ist nicht lesbar.", nameof(data), e); }
    }

    private static StringBuilder Header(string purpose) => new StringBuilder().Line("#Requires -RunAsAdministrator").Line("# " + purpose).Line("$ErrorActionPreference = 'Stop'");

    private static void Store(StringBuilder script, string action) => script
        .Line("$store = New-Object System.Security.Cryptography.X509Certificates.X509Store -ArgumentList 'Root', 'LocalMachine'").Line("$store.Open('ReadWrite')").Line($"try {{ {action} }} finally {{ $store.Close() }}");

    /// <summary>Werte einer früheren Umstellung, die zu den neuen Angaben nicht mehr gehören, z. B. eine alte Zielgruppe.</summary>
    private static IEnumerable<RegistryValue> Leftovers(IReadOnlyList<RegistryValue> values) => ValuesToRemove.ExceptBy(values.Select(value => (value.Key, value.Name)), value => (value.Key, value.Name));

    private static void Remove(StringBuilder script, RegistryValue value) => script.Line($"Remove-ItemProperty -LiteralPath {Path(value.Key)} -Name {Quote(value.Name)} -ErrorAction SilentlyContinue");

    private static void Restart(StringBuilder script) => script.Line("Restart-Service -Name wuauserv -Force");

    private static string Path(string key) => Quote(@"HKLM:\" + key);

    private static StringBuilder Line(this StringBuilder script, string line) => script.Append(line).Append("\r\n");

    // Windows PowerShell 5.1 liest Skripte ohne Kennzeichen in der Zeichentabelle des Systems: Umlaute gingen verloren.
    private static ClientFile PowerShellFile(string name, StringBuilder script) => File(name, script.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    private static ClientFile RegistryFile(string name, IReadOnlyList<RegistryValue> values, Func<RegistryValue, string> content)
    {
        var text = new StringBuilder().Line("Windows Registry Editor Version 5.00");
        foreach (var group in values.GroupBy(value => value.Key))
        {
            text.Line("").Line($@"[HKEY_LOCAL_MACHINE\{group.Key}]");
            foreach (var value in group) text.Line($"{RegistryText(value.Name)}={content(value)}");
        }
        return File(name, text.Line("").ToString(), Encoding.Unicode); // UTF-16 mit Kennzeichen, wie regedit selbst schreibt
    }

    private static ClientFile File(string name, string text, Encoding encoding) => new(name, text, (byte[])[.. encoding.Preamble, .. encoding.GetBytes(text)]);
}
