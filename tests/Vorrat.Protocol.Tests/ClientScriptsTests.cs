// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vorrat.Protocol.Tests;

/// <summary>Skripte und Registrierungsdateien für die Umstellung eines Rechners.</summary>
public sealed class ClientScriptsTests
{
    private const string Key = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private static readonly ClientSettings Settings = new(new Uri("https://updates.example:8531/"), new UpdateSchedule(InstallMode.Automatic, DayOfWeek.Sunday, 4)) { TargetGroup = "Halle 1" };

    private static X509Certificate2 Authority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public void The_values_are_those_that_worked_on_a_real_computer()
    {
        var values = ClientScripts.Values(Settings).ToDictionary(v => (v.Key, v.Name), v => (object?)v.Text ?? v.Number);
        Assert.Equal("https://updates.example:8531", values[(Key, "WUServer")]);
        Assert.Equal("https://updates.example:8531", values[(Key, "WUStatusServer")]);
        Assert.Equal("", values[(Key, "UpdateServiceUrlAlternate")]);
        Assert.Equal(1, values[(Key, "DoNotConnectToWindowsUpdateInternetLocations")]);
        foreach (var kind in (string[])["Feature", "Quality", "Driver", "Other"]) Assert.Equal(1, values[(Key, $"SetPolicyDrivenUpdateSourceFor{kind}Updates")]);
        Assert.Equal(("Halle 1", 1), (values[(Key, "TargetGroup")], values[(Key, "TargetGroupEnabled")]));
        Assert.Equal((1, 1, 0), (values[(Key + @"\AU", "UseWUServer")], values[(Key + @"\AU", "UseUpdateClassPolicySource")], values[(Key + @"\AU", "NoAutoUpdate")]));
        Assert.Equal((4, 1, 4), (values[(Key + @"\AU", "AUOptions")], values[(Key + @"\AU", "ScheduledInstallDay")], values[(Key + @"\AU", "ScheduledInstallTime")]));
        Assert.All(ClientScripts.Values(Settings), v => Assert.Contains(ClientScripts.Policies, p => p.Id == v.Policy));
    }

    [Theory]
    [InlineData(InstallMode.Notify, null, 2, null)]
    [InlineData(InstallMode.Automatic, null, 4, 0)]
    [InlineData(InstallMode.Automatic, DayOfWeek.Saturday, 4, 7)]
    public void The_schedule_uses_the_numbers_of_windows(InstallMode mode, DayOfWeek? day, int option, int? number)
    {
        var values = ClientScripts.Values(Settings with { Schedule = new UpdateSchedule(mode, day) });
        Assert.Equal(option, values.Single(v => v.Name == "AUOptions").Number);
        Assert.Equal(number, values.SingleOrDefault(v => v.Name == "ScheduledInstallDay")?.Number);
    }

    /// <summary>Ohne Vorgabe sucht Windows nur alle 17 bis 22 Stunden und verpasst die meisten Fenster.</summary>
    [Theory]
    [InlineData(InstallMode.Automatic)]
    [InlineData(InstallMode.Notify)]
    public void Computers_search_often_enough(InstallMode mode)
    {
        var values = ClientScripts.Values(Settings with { Schedule = new UpdateSchedule(mode) { SearchHours = 2 } }).ToDictionary(v => v.Name, v => v.Number);
        Assert.Equal((1, 2), (values["DetectionFrequencyEnabled"], values["DetectionFrequency"]));
        foreach (var hours in (int[])[0, 23]) Assert.Throws<ArgumentException>(() => ClientScripts.Values(Settings with { Schedule = new UpdateSchedule(mode) { SearchHours = hours } }));
    }

    /// <summary>Tag und Stunde gelten nur ohne automatische Wartung, und der Neustart gehört ins Fenster. Außerhalb eines Fensters startet niemand ungefragt neu.</summary>
    [Fact]
    public void Within_a_window_the_restart_follows_at_once_and_nothing_is_made_up_for()
    {
        var plain = ClientScripts.Values(Settings).ToDictionary(v => v.Name, v => v.Number);
        Assert.Equal((0, 1), (plain["AutomaticMaintenanceEnabled"], plain["ScheduledInstallEveryWeek"]));
        Assert.DoesNotContain("AlwaysAutoRebootAtScheduledTime", plain.Keys);
        Assert.DoesNotContain("SetComplianceDeadline", ClientScripts.ConnectScript(Settings).Text);

        var strict = Settings with { Schedule = Settings.Schedule with { WithinWindow = true } };
        var values = ClientScripts.Values(strict).ToDictionary(v => v.Name, v => v.Number);
        Assert.Equal((1, 15, 0, 0), (values["AlwaysAutoRebootAtScheduledTime"], values["AlwaysAutoRebootAtScheduledTimeMinutes"], values["NoAutoRebootWithLoggedOnUsers"], values["RescheduleWaitTimeEnabled"]));
        Assert.Contains("'SetComplianceDeadline'", ClientScripts.ConnectScript(strict).Text); // eine fremde Frist wird gemeldet, nicht überschrieben
        Assert.DoesNotContain("Set-ItemProperty", ClientScripts.ConnectScript(strict).Text);
    }

    [Fact]
    public void The_registry_file_is_what_regedit_reads()
    {
        var file = ClientScripts.ConnectRegistryFile(Settings with { TargetGroup = "a\\b \"c\"" });
        Assert.Equal([0xFF, 0xFE], file.Content.Span[..2].ToArray());
        Assert.Equal(file.Text, Encoding.Unicode.GetString(file.Content.Span[2..]));
        Assert.StartsWith("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\" + Key + "]\r\n\"WUServer\"=\"https://updates.example:8531\"\r\n", file.Text);
        Assert.Contains("\"TargetGroup\"=\"a\\\\b \\\"c\\\"\"\r\n", file.Text);
        Assert.Contains("\"ScheduledInstallTime\"=dword:00000004\r\n", file.Text);
        Assert.Contains("\"UpdateServiceUrlAlternate\"=\"\"\r\n", file.Text);
    }

    [Fact]
    public void Undoing_removes_every_value_that_can_be_set()
    {
        var set = ClientScripts.Values(Settings with { Schedule = Settings.Schedule with { WithinWindow = true } }).Select(v => (v.Key, v.Name)).ToHashSet();
        Assert.Equal(set, ClientScripts.ValuesToRemove.Select(v => (v.Key, v.Name)).ToHashSet());
        var (script, file) = (ClientScripts.DisconnectScript().Text, ClientScripts.DisconnectRegistryFile().Text);
        foreach (var (key, name) in set)
        {
            Assert.Contains($@"Remove-ItemProperty -LiteralPath 'HKLM:\{key}' -Name '{name}' ", script);
            Assert.Contains($"\"{name}\"=-\r\n", file);
        }
        Assert.DoesNotContain("[-", file); // ganze Schlüssel bleiben, darin können fremde Werte stehen
    }

    [Fact]
    public void A_new_connection_clears_values_of_an_earlier_one()
    {
        var plain = Settings with { TargetGroup = null, Schedule = new UpdateSchedule(InstallMode.Notify) };
        foreach (var name in (string[])["TargetGroup", "TargetGroupEnabled", "ScheduledInstallDay", "ScheduledInstallTime"])
        {
            Assert.Matches($"Remove-ItemProperty [^\r]* -Name '{name}' ", ClientScripts.ConnectScript(plain).Text);
            Assert.Contains($"\"{name}\"=-\r\n", ClientScripts.ConnectRegistryFile(plain).Text);
        }
        Assert.DoesNotContain("Remove-ItemProperty", ClientScripts.ConnectScript(Settings with { Schedule = Settings.Schedule with { WithinWindow = true } }).Text);
    }

    [Theory]
    [InlineData("'; Remove-Item C:\\ -Recurse; '")]
    [InlineData("\u2019; Start-Process calc; \u2018")]
    [InlineData("\u201A\u201B$(calc)`n\"")]
    [InlineData("$env:TEMP")]
    [InlineData("Halle Ö")]
    public void A_target_group_cannot_leave_its_quotes(string group)
    {
        var script = ClientScripts.ConnectScript(Settings with { TargetGroup = group.Replace(';', ',') });
        var line = script.Text.Split("\r\n").Single(l => l.Contains("'TargetGroup'"));
        var start = line.IndexOf("-Value ", StringComparison.Ordinal) + 7;
        Assert.Equal((group.Replace(';', ','), " -Force | Out-Null"), SingleQuoted(line[start..]));
        Assert.Equal(Encoding.UTF8.GetPreamble(), script.Content.Span[..3].ToArray());
    }

    /// <summary>Liest einen Text in einfachen Anführungszeichen nach den Regeln von PowerShell und gibt Inhalt und Rest der Zeile zurück.</summary>
    private static (string Value, string Tail) SingleQuoted(string text)
    {
        static bool IsQuote(char c) => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B';
        Assert.True(IsQuote(text[0]));
        var value = new StringBuilder();
        for (var i = 1; i < text.Length; i++)
        {
            if (IsQuote(text[i]))
            {
                if (i + 1 >= text.Length || !IsQuote(text[i + 1])) return (value.ToString(), text[(i + 1)..]);
                i++;
            }
            value.Append(text[i]);
        }
        throw new InvalidOperationException("Text ohne Ende");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a;b")]
    [InlineData("a\r\nb")]
    [InlineData("a\0")]
    [InlineData("a\u2028b")]
    public void Groups_that_windows_would_misread_are_refused(string group) => Assert.Throws<ArgumentException>(() => ClientScripts.Values(Settings with { TargetGroup = group }));

    [Theory]
    [InlineData("ftp://updates.example")]
    [InlineData("http://user:pw@updates.example")]
    [InlineData("http://updates.example/pfad")]
    [InlineData("http://updates.example/?a=1")]
    [InlineData("http://updates.example/#a")]
    [InlineData("file:///c:/x")]
    public void Only_plain_addresses_are_accepted(string address) => Assert.Throws<ArgumentException>(() => ClientScripts.Values(Settings with { Server = new Uri(address) }));

    [Theory]
    [InlineData("http://updates.example", "http://updates.example:80")]
    [InlineData("http://192.0.2.1:8530", "http://192.0.2.1:8530")]
    [InlineData("https://[2001:db8::1]:8531", "https://[2001:db8::1]:8531")]
    [InlineData("https://müller.example:8531", "https://xn--mller-kva.example:8531")]
    public void Addresses_are_written_in_the_form_windows_expects(string address, string expected) => Assert.Equal(expected, ClientScripts.Values(Settings with { Server = new Uri(address) })[0].Text);

    [Theory]
    [InlineData(-1)]
    [InlineData(24)]
    public void Impossible_hours_are_refused(int hour) => Assert.Throws<ArgumentException>(() => ClientScripts.Values(Settings with { Schedule = new UpdateSchedule(InstallMode.Automatic, null, hour) }));

    [Fact]
    public void The_certificate_is_added_and_removed_without_its_private_key()
    {
        using var authority = Authority();
        var pem = authority.ExportCertificatePem() + "\n" + authority.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem();
        foreach (var data in (byte[][])[authority.RawData, Encoding.ASCII.GetBytes(pem)])
        {
            var script = ClientScripts.ConnectScript(Settings with { CaCertificate = data }).Text;
            Assert.Contains($"FromBase64String('{Convert.ToBase64String(authority.RawData)}')", script);
            Assert.Contains("$store.Add($certificate)", script);
            Assert.DoesNotContain("PRIVATE", script);
            Assert.Contains($"'{authority.Thumbprint}'", ClientScripts.DisconnectScript(data).Text);
        }
        Assert.DoesNotContain("X509", ClientScripts.ConnectScript(Settings).Text);
        Assert.Throws<ArgumentException>(() => ClientScripts.ConnectScript(Settings with { CaCertificate = new byte[] { 1, 2, 3 } }));
    }
}
