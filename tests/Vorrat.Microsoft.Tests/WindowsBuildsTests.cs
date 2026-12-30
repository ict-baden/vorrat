// SPDX-License-Identifier: MIT
using System.Text;
using Vorrat.Upstream.Metadata;
using Vorrat.Upstream.Tests.Fakes;

namespace Vorrat.Upstream.Tests;

/// <summary>Auf welche Fassungen von Windows ein Update nach seiner Regel passen kann.</summary>
public class WindowsBuildsTests
{
    private const string Other = """<bar:RegKeyExists Key="HKEY_LOCAL_MACHINE" Subkey="X" />""";

    [Theory]
    // Bedingungen an die Fassung, wie sie seit 22H2 üblich sind; die Revision zählt nicht
    [InlineData("26300", """<lar:And><lar:Not><DeviceAttribute Name="OSSkuId" Type="String" Comparison="EqualTo" Value="119" /></lar:Not>[>=10.0.26300.1][<10.0.26301.0]</lar:And>""")]
    [InlineData("26100", "<lar:And>[>=10.0.26100.4349][<10.0.26101.0]</lar:And>")]
    [InlineData("26100", "<lar:And>[>=10.0.26100.1][<=10.0.26100.2000]</lar:And>")]
    [InlineData("", "<lar:And>[>10.0.26100.2000][<10.0.26100.1000]</lar:And>")]
    [InlineData("22621-", "[>=10.0.22621.1]")]
    [InlineData("17763", "[=10.0.17763.1]")]
    [InlineData("-26100", "[<10.0.26100.1]")]
    [InlineData("-26099", "[<10.0.26100.0]")]
    [InlineData("", "[<6.3.9600.0]")]
    [InlineData("*", "[>=6.1.7601.0]")]
    [InlineData("", "[>=11.0.1.0]")]
    // Unbekanntes schließt nichts aus, hebt aber auch nichts Entschiedenes auf
    [InlineData("*", "<bar:RegKeyExists Key=\"X\" />")]
    [InlineData("*", "<lar:Or>[=10.0.26300.1]?</lar:Or>")]
    [InlineData("*", "<lar:Not><lar:And>?[=10.0.26300.1]</lar:And></lar:Not>")]
    [InlineData("26300", "<lar:Not><lar:Or>?[<10.0.26300.0][>=10.0.26301.0]</lar:Or></lar:Not>")]
    [InlineData("-26299,26301-", "<lar:Not><lar:And>[>=10.0.26300.0][<10.0.26301.0]</lar:And></lar:Not>")]
    [InlineData("22621,26100", "<lar:And>?<lar:Or><lar:And>[>=10.0.22621.1][<10.0.22622.0]</lar:And><lar:And>[>=10.0.26100.1][<10.0.26101.0]</lar:And></lar:Or></lar:And>")]
    // 23H2: Es genügt auch die Fassung, die der Rechner gerade lädt; die kennt der Server nicht
    [InlineData("-22631", """<lar:And><lar:Or>[>=10.0.22631.1]<DeviceAttribute Name="DL_OSVersion" Type="Version" Comparison="GreaterThanOrEqualTo" Value="10.0.22631.1" /></lar:Or>[<10.0.22632.0]</lar:And>""")]
    // Was die Regel anders schreibt als erwartet, bleibt offen
    [InlineData("*", """<DeviceAttribute Name="OSVersion" Type="String" Comparison="EqualTo" Value="10.0.26300.1" />""")]
    [InlineData("*", """<DeviceAttribute Name="OSVersion" Type="Version" Comparison="SomethingElse" Value="10.0.26300.1" />""")]
    [InlineData("*", """<DeviceAttribute Name="OSVersion" Type="Version" Comparison="LessThan" Value="10.0.26300" />""")]
    [InlineData("*", "<And>[=10.0.26300.1]</And>")]
    [InlineData("*", "<lar:And></lar:And>")]
    [InlineData("*", "[=10.0.26300.1][=10.0.26300.1]")]
    [InlineData("", "<lar:And>?<lar:False /></lar:And>")]
    // Ältere Regeln
    [InlineData("17763", """<bar:WindowsVersion Comparison="EqualTo" MajorVersion="10" MinorVersion="0" BuildNumber="17763" />""")]
    [InlineData("20348", """<bar:WindowsVersion Comparison="EqualTo" BuildNumber="20348" />""")]
    [InlineData("14393-", """<bar:WindowsVersion Comparison="GreaterThanOrEqualTo" MajorVersion="10" MinorVersion="0" BuildNumber="14393" ProductType="1" />""")]
    [InlineData("-15062", """<bar:WindowsVersion Comparison="LessThanOrEqualTo" MajorVersion="10" MinorVersion="0" BuildNumber="15062" />""")]
    [InlineData("-14392", """<bar:WindowsVersion Comparison="LessThan" MajorVersion="10" MinorVersion="0" BuildNumber="14393" />""")]
    [InlineData("", """<bar:WindowsVersion Comparison="EqualTo" MajorVersion="6" MinorVersion="1" ProductType="3" />""")]
    [InlineData("", """<bar:WindowsVersion Comparison="LessThan" MajorVersion="6" MinorVersion="0" BuildNumber="5000" />""")]
    [InlineData("*", """<bar:WindowsVersion Comparison="GreaterThan" MajorVersion="6" MinorVersion="2" />""")]
    [InlineData("*", """<bar:WindowsVersion Comparison="GreaterThanOrEqualTo" MajorVersion="6" MinorVersion="2" BuildNumber="99999" />""")] // nacheinander verglichen ja, jede für sich nein
    [InlineData("*", """<bar:WindowsVersion Comparison="EqualTo" ProductType="1" />""")]
    [InlineData("*", """<lar:Not><bar:WindowsVersion Comparison="EqualTo" MajorVersion="10" MinorVersion="0" ProductType="1" /></lar:Not>""")]
    [InlineData("", """<lar:Not><bar:WindowsVersion Comparison="EqualTo" MajorVersion="10" MinorVersion="0" /></lar:Not>""")]
    [InlineData("*", """<bar:WindowsVersion AllSuitesMustBePresent="true" SuiteMask="512" />""")]
    [InlineData("*", """<bar:WindowsVersion Comparison="EqualTo" MajorVersion="6" MinorVersion="x" />""")]
    public void Regel(string expected, string rule) => Assert.Equal(expected, Text(Parse(rule)));

    [Fact]
    public void OhneRegelIstNichtsAusgeschlossen()
    {
        Assert.Null(FakeUpdateMetadata(FakeUpdate.Software(Guid.NewGuid(), "X", [])).Builds);
        var twice = FakeUpdate.Software(Guid.NewGuid(), "X", []).ForWindows(26300, 5);
        Assert.Equal("26300", FakeUpdateMetadata(twice).Builds!.ToString());
        Assert.Null(FakeUpdateMetadata(twice with { Xml = twice.Xml.Replace("</upd:ApplicabilityRules>", "<upd:IsInstallable><lar:True /></upd:IsInstallable></upd:ApplicabilityRules>", StringComparison.Ordinal) }).Builds);
    }

    [Fact]
    public void EineNeueFassungVonWindowsNenntNichts()
    {
        var update = FakeUpdate.Software(Guid.NewGuid(), "Feature update", []).ForWindows(26200, 1);
        Assert.Null(FakeUpdateMetadata(update with { Xml = update.Xml.Replace("UpdateType=\"Software\"", "UpdateType=\"Software\" OSUpgrade=\"swap\"", StringComparison.Ordinal) }).Builds);
    }

    [Fact]
    public void SehrVieleBedingungenBleibenHandhabbar()
    {
        var many = string.Concat(Enumerable.Range(0, 50_000).Select(i => Condition("=", $"10.0.{10_000 + 2 * i}.1")));
        Assert.Null(Parse($"<lar:Or>{many}</lar:Or>")); // mehr Bereiche als sinnvoll: alles möglich
        Assert.Equal("", Text(Parse($"<lar:And>{many}</lar:And>")));
    }

    /// <summary>Zufällige Regeln, verglichen mit der Auswertung für jede Fassung einzeln.</summary>
    [Fact]
    public void WieDieEinzelneAuswertung()
    {
        var random = new Random(4711);
        int[] builds = [0, 1, 2, 3, 4, 5, 6];
        for (var i = 0; i < 2000; i++)
        {
            var (xml, evaluate) = Tree(4);
            var result = Parse(xml);
            foreach (var build in builds)
            {
                var possible = Enumerable.Range(0, 5).Any(revision => evaluate(new Version(10, 0, build, revision)) != false);
                Assert.True((result?.Contains(build) ?? true) == possible, $"Build {build}: {xml}");
            }
        }

        (string Xml, Func<Version, bool?> Evaluate) Tree(int depth)
        {
            var kind = random.Next(depth == 0 ? 2 : 6);
            if (kind == 0) return ("<bar:FileExists Path=\"x\" />", _ => null);
            if (kind is 1 or 2)
            {
                var (op, value) = (new[] { "<", "<=", "=", ">=", ">" }[random.Next(5)], new Version(10, 0, random.Next(6), random.Next(4)));
                return (Condition(op, value.ToString()), v => op switch { "<" => v < value, "<=" => v <= value, "=" => v == value, ">=" => v >= value, _ => v > value });
            }
            if (kind == 3)
            {
                var inner = Tree(depth - 1);
                return ($"<lar:Not>{inner.Xml}</lar:Not>", v => !inner.Evaluate(v));
            }
            var parts = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Tree(depth - 1)).ToList();
            var (name, xml) = (kind == 4 ? "And" : "Or", string.Concat(parts.Select(p => p.Xml)));
            return ($"<lar:{name}>{xml}</lar:{name}>", v => kind == 4
                ? parts.Aggregate((bool?)true, (a, p) => a & p.Evaluate(v)) // bool? rechnet dreiwertig
                : parts.Aggregate((bool?)false, (a, p) => a | p.Evaluate(v)));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("26300")]
    [InlineData("-14392,17763,22621-22631,26100-")]
    public void Schreibweise(string text) => Assert.Equal(text, WindowsBuilds.Parse(text).ToString());

    [Fact]
    public void Mengen()
    {
        var (a, b) = (WindowsBuilds.Parse("22621,26100-26200"), WindowsBuilds.Parse("22622,26200-"));
        Assert.Equal(("22621-22622,26100-", "26200"), (a.Union(b).ToString(), a.Intersect(b).ToString()));
        Assert.Equal((true, true, false), (a.Contains(26100), a.Contains(26200), a.Contains(26201)));
        Assert.Throws<FormatException>(() => WindowsBuilds.Parse("26100;26200"));
    }

    private static string Text(WindowsBuilds? builds) => builds?.ToString() ?? "*";

    /// <summary><c>[&gt;=10.0.1.0]</c> steht für eine Bedingung an die Fassung, <c>?</c> für eine andere.</summary>
    private static WindowsBuilds? Parse(string rule)
    {
        var xml = new StringBuilder();
        for (var i = 0; i < rule.Length; i++)
        {
            if (rule[i] == '?') xml.Append(Other);
            else if (rule[i] != '[') xml.Append(rule[i]);
            else
            {
                var end = rule.IndexOf(']', i);
                var at = rule.IndexOfAny([.. "0123456789"], i);
                xml.Append(Condition(rule[(i + 1)..at], rule[at..end]));
                i = end;
            }
        }
        return FakeUpdateMetadata(FakeUpdate.Software(Guid.NewGuid(), "X", []).WithRules("<bar:RegKeyExists Key=\"X\" />", xml.ToString())).Builds;
    }

    private static string Condition(string op, string value)
    {
        var name = op switch { "<" => "LessThan", "<=" => "LessThanOrEqualTo", "=" => "EqualTo", ">=" => "GreaterThanOrEqualTo", ">" => "GreaterThan", _ => throw new ArgumentException(op) };
        return $"<DeviceAttribute Name=\"OSVersion\" Type=\"Version\" Comparison=\"{name}\" Value=\"{value}\" />";
    }

    private static UpdateMetadata FakeUpdateMetadata(FakeUpdate update) => UpdateMetadataParser.Parse(update.XmlBytes);
}
