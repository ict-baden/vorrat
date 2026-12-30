// SPDX-License-Identifier: MIT
using System.Globalization;

namespace Vorrat.Core.Demo;

/// <summary>
/// Texte der Beispieldaten in der Sprache der Demo, aus den Sprachdateien <c>demo.&lt;sprache&gt;.json</c>. Auch die Namen der Rechner stehen dort; Programmteile unterscheiden Rechner und Gruppen
/// deshalb nie am Namen, sondern an festen Schlüsseln.
/// </summary>
public sealed class DemoTexts(ITexts texts, string language)
{
    /// <summary>Sprache der Demo, eine aus <see cref="ProductInfo.Languages"/>.</summary>
    public string Language { get; } = language;

    /// <summary>Sprache und Land, wie Windows sie meldet.</summary>
    public string Locale => Language switch { "de" => "de-DE", "es" => "es-ES", "fr" => "fr-FR", "zh-Hans" => "zh-CN", _ => "en-US" };

    /// <summary>Text zum Schlüssel <c>demo.&lt;key&gt;</c>.</summary>
    public string this[string key] => Get(key);

    /// <summary>Text mit eingesetzten Werten.</summary>
    public string Get(string key, params (string Name, string Value)[] args) => In(Language, key, args);

    /// <summary>Monat und Jahr in der Schreibweise der Sprache.</summary>
    public string Month(DateTimeOffset time)
    {
        var culture = CultureInfo.GetCultureInfo(Locale);
        return time.ToString(culture.DateTimeFormat.YearMonthPattern, culture);
    }

    /// <summary>Derselbe Text in allen Sprachen der Oberfläche, für den Katalog.</summary>
    internal IReadOnlyDictionary<string, string> All(string key, params (string Name, string Value)[] args) => ProductInfo.Languages.ToDictionary(l => l, l => In(l, key, args));

    private string In(string language, string key, (string Name, string Value)[] args)
    {
        var full = "demo." + key;
        return texts.Has(full) ? texts.Get(language, full, args.ToDictionary(a => a.Name, a => (object?)a.Value)) : throw new InvalidOperationException($"Der Text „{full}“ der Beispieldaten fehlt.");
    }
}
