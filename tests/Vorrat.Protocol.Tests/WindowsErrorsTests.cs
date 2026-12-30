// SPDX-License-Identifier: MIT
namespace Vorrat.Protocol.Tests;

/// <summary>Fehlernummern und ihre Texte.</summary>
public sealed class WindowsErrorsTests
{
    [Theory]
    [InlineData(-2145107943, "addressNotFound", "0x80244019")] // Beispiel aus MS-WUSP 4
    [InlineData(unchecked((int)0x80070070), "diskFull", "0x80070070")]
    [InlineData(unchecked((int)0xC1900101), "rolledBack", "0xC1900101")]
    [InlineData(unchecked((int)0x8ABCDEF0), "unknown", "0x8ABCDEF0")]
    public void An_error_has_a_key_and_the_number_windows_shows(int number, string key, string hex) => Assert.Equal(new WindowsError(key, hex, number), WindowsErrors.Describe(number));

    [Fact]
    public void Success_is_no_error() => Assert.Null(WindowsErrors.Describe(0));

    [Fact]
    public void Every_language_explains_every_key_in_sentences_with_a_hint()
    {
        Assert.InRange(WindowsErrors.KnownCodes.Length, 60, 200);
        Assert.Equal(["de", "en", "es", "fr", "zh-Hans"], WindowsErrorTexts.Languages.Order(StringComparer.Ordinal));
        foreach (var language in WindowsErrorTexts.Languages)
        {
            var texts = WindowsErrorTexts.For(language);
            Assert.Equal(WindowsErrors.AllKeys.Order(StringComparer.Ordinal), texts.Keys.Order(StringComparer.Ordinal));
            foreach (var (key, text) in texts)
            {
                Assert.True(text.EndsWith('.') || text.EndsWith('。'), $"{language} {key}");
                Assert.True(text.Count(c => c is '.' or '。') >= 2, $"{language} {key}: ein Satz zur Ursache, einer zur Abhilfe");
            }
            Assert.Equal(texts.Count, texts.Values.Distinct().Count());
        }
        Assert.Equal(WindowsErrorTexts.For("en"), WindowsErrorTexts.For("xx"));
    }
}
