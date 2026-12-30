// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml;

namespace Vorrat.Protocol;

/// <summary>Titel und Beschreibung eines Updates in einer Sprache.</summary>
/// <param name="Language">Sprache, wie Microsoft sie schreibt, z. B. <c>de</c> oder <c>pt-br</c>.</param>
/// <param name="Xml">Fragment.</param>
public sealed record LocalizedFragment(string Language, string Xml);

/// <summary>Verweis auf Lizenzbedingungen.</summary>
/// <param name="Language">Sprache.</param>
/// <param name="GeoId">Land nach ISO 3166; <c>null</c> gilt überall.</param>
/// <param name="Xml">Fragment.</param>
public sealed record EulaFragment(string Language, string? GeoId, string Xml);

/// <summary>Das Update-XML ist kein brauchbares Update.</summary>
/// <param name="message">Grund.</param>
/// <param name="inner">Ursache.</param>
public sealed class UpdateFormatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Die Teile eines Updates, wie Windows-Rechner sie bekommen. Kein Teil ist wohlgeformtes XML für sich; das verlangt die Spezifikation so.</summary>
public sealed record UpdateFragmentSet
{
    /// <summary>Kennung der Revision.</summary>
    public required UpdateIdentity Identity { get; init; }

    /// <summary>Kernteil für <c>SyncUpdates</c>.</summary>
    public required string Core { get; init; }

    /// <summary>Erweiterter Teil für <c>GetExtendedUpdateInfo</c>.</summary>
    public required string Extended { get; init; }

    /// <summary>Texte je Sprache in der Reihenfolge des Updates.</summary>
    public required IReadOnlyList<LocalizedFragment> Localized { get; init; }

    /// <summary>Lizenzbedingungen. Die Spezifikation sieht vor, dass der Verwalter ihnen für die Rechner zustimmt.</summary>
    public required IReadOnlyList<EulaFragment> Eulas { get; init; }

    /// <summary>Hauptsprache des Updates.</summary>
    public string? DefaultLanguage { get; init; }

    /// <summary>
    /// Der passendste Text zu den Sprachen eines Rechners: je Wunsch in seiner Reihenfolge erst genau, dann allgemeiner (<c>de-AT</c> → <c>de</c>),
    /// dann eine verwandte Fassung (<c>pt-AO</c> → <c>pt</c>, <c>pt-br</c>); zuletzt Englisch, die Hauptsprache und der erste Text. Ein Eintrag je Update ist
    /// die Form, die Windows 11 im Versuch angenommen hat.
    /// </summary>
    /// <param name="locales">Sprachen in der Reihenfolge des Rechners.</param>
    public LocalizedFragment? BestLocalized(IReadOnlyList<string> locales)
    {
        foreach (var locale in locales)
        {
            if (LanguageMatch.Find(Localized, locale) is { } match) return match;
        }
        return Exact("en") ?? (DefaultLanguage is { } language ? Exact(language) : null) ?? Localized.FirstOrDefault();
    }

    /// <summary>Alle Texte in genau den verlangten Sprachen, dazu Englisch: der Wortlaut von MS-WUSP 2.2.2.2.6.</summary>
    /// <param name="locales">Verlangte Sprachen.</param>
    public IReadOnlyList<LocalizedFragment> LocalizedFor(IReadOnlyList<string> locales) =>
        [.. Localized.Where(text => text.Language.Equals("en", StringComparison.OrdinalIgnoreCase) || locales.Contains(text.Language, StringComparer.OrdinalIgnoreCase))];

    private LocalizedFragment? Exact(string language) => Localized.FirstOrDefault(text => text.Language.Equals(language, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Sucht zu einer Windows-Sprache die passende Sprache eines Updates.</summary>
internal static class LanguageMatch
{
    // Microsofts Updates kennen nur die alten Kürzel.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-Hans"] = "zh-cn", ["zh-SG"] = "zh-cn", ["zh-Hant"] = "zh-tw", ["zh-MO"] = "zh-hk", ["nb"] = "no", ["nn"] = "no", ["sr-Latn"] = "sr", ["iw"] = "he",
    };

    public static LocalizedFragment? Find(IReadOnlyList<LocalizedFragment> texts, string locale)
    {
        for (var name = locale; name.Length > 0; name = name.LastIndexOf('-') is var at and > 0 ? name[..at] : "")
        {
            if (Exact(name) is { } match) return match;
            if (Aliases.TryGetValue(name, out var alias) && Exact(alias) is { } other) return other;
        }
        var family = locale.Split('-')[0];
        return family.Length < 2 ? null : texts.FirstOrDefault(text => text.Language.StartsWith(family + "-", StringComparison.OrdinalIgnoreCase));
        LocalizedFragment? Exact(string language) => texts.FirstOrDefault(text => text.Language.Equals(language, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Zerlegt das ursprüngliche Update-XML von Microsoft in die Teile für Windows-Rechner (MS-WUSP 3.1.1.1, „Metadata Table“). Der Inhalt bleibt
/// unverändert: Es fallen nur die dort genannten Attribute und die Namensräume weg. Das Lesen geschieht in einem Durchgang ohne Baum, denn
/// einzelne Updates von Windows 11 sind über 45 Millionen Zeichen lang.
/// </summary>
/// <remarks>
/// Zwei Einzelheiten stehen nicht im Text der Spezifikation, aber in Microsofts eigenem Beispielserver (MIT), dessen Antworten Windows 11
/// angenommen hat: Im erweiterten Teil heißt <c>Properties</c> dort <c>ExtendedProperties</c>, und das Attribut <c>PerUser</c> fällt weg.
/// Anders als der Beispielserver lässt diese Umsetzung die Angaben zu Treibern vollständig, wie die Spezifikation es beschreibt.
/// </remarks>
public static class UpdateFragments
{
    private const string UpdateNamespace = "http://schemas.microsoft.com/msus/2002/12/Update";
    private const int MaxDepth = 256;

    private static readonly HashSet<string> CoreAttributes = ["UpdateType", "ExplicitlyDeployable", "AutoSelectOnWebSites", "OSUpgrade", "EulaID"];

    private static readonly HashSet<string> NotExtendedAttributes =
        ["UpdateType", "ExplicitlyDeployable", "AutoSelectOnWebSites", "EulaID", "PublicationState", "PublisherID", "CreationDate", "IsPublic", "LegacyName", "DetectoidType", "OSUpgrade", "PerUser"];

    /// <summary>Zerlegt ein Update aus einem Text.</summary>
    /// <param name="xml">Update-XML.</param>
    /// <param name="ct">Abbruch.</param>
    public static UpdateFragmentSet Create(string xml, CancellationToken ct = default) => Create(new StringReader(xml), ct: ct);

    /// <summary>Zerlegt ein Update.</summary>
    /// <param name="xml">Update-XML.</param>
    /// <param name="maxCharacters">Längstes angenommenes XML.</param>
    /// <param name="ct">Abbruch.</param>
    /// <exception cref="UpdateFormatException">Kein lesbares Update.</exception>
    public static UpdateFragmentSet Create(TextReader xml, long maxCharacters = 256 * 1024 * 1024, CancellationToken ct = default)
    {
        try
        {
            using var reader = XmlReader.Create(xml, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true, IgnoreProcessingInstructions = true, MaxCharactersInDocument = maxCharacters, MaxCharactersFromEntities = 1024,
            });
            return Read(reader, ct);
        }
        catch (XmlException e) { throw new UpdateFormatException("Das Update ist kein lesbares XML", e); }
    }

    private static UpdateFragmentSet Read(XmlReader reader, CancellationToken ct)
    {
        reader.MoveToContent();
        if (reader.LocalName != "Update" || reader.NamespaceURI != UpdateNamespace) throw new UpdateFormatException("Das Wurzelelement ist kein Update");
        if (reader.IsEmptyElement) throw new UpdateFormatException("Das Update ist leer");
        UpdateIdentity? identity = null;
        string? identityXml = null, coreProperties = null, extendedProperties = null, relationships = null, rules = null, files = null, handler = null, language = null;
        List<LocalizedFragment> texts = [];
        List<EulaFragment> eulas = [];
        HashSet<string> seen = [];
        reader.Read();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != UpdateNamespace) { reader.Skip(); continue; }
            var name = reader.LocalName;
            if (!seen.Add(name)) throw new UpdateFormatException($"{name} kommt doppelt vor");
            switch (name)
            {
                case "UpdateIdentity":
                    identity = Identity(reader);
                    identityXml = Copy(reader, ct);
                    break;
                case "Properties":
                    language = reader.GetAttribute("DefaultPropertiesLanguage");
                    (coreProperties, extendedProperties) = Properties(reader, ct);
                    break;
                case "Relationships": relationships = Copy(reader, ct); break;
                case "ApplicabilityRules": rules = Copy(reader, ct); break;
                case "Files": files = Copy(reader, ct); break;
                case "HandlerSpecificData": handler = Copy(reader, ct); break;
                case "LocalizedPropertiesCollection": Localized(reader, texts, eulas, ct); break;
                default: reader.Skip(); break;
            }
        }
        while (reader.Read()) { } // bis zum Ende, damit auch der Rest als wohlgeformt geprüft ist
        if (identity is null) throw new UpdateFormatException("UpdateIdentity fehlt");
        if (coreProperties is null) throw new UpdateFormatException("Properties fehlt");
        return new UpdateFragmentSet
        {
            Identity = identity.Value, Core = string.Concat(identityXml, coreProperties, relationships, rules), Extended = string.Concat(extendedProperties, files, handler),
            Localized = texts, Eulas = eulas, DefaultLanguage = language,
        };
    }

    private static UpdateIdentity Identity(XmlReader reader) =>
        Guid.TryParse(reader.GetAttribute("UpdateID"), out var id) && int.TryParse(reader.GetAttribute("RevisionNumber"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var revision)
            ? new UpdateIdentity(id, revision) : throw new UpdateFormatException("UpdateIdentity ist unlesbar");

    /// <summary>Schreibt <c>Properties</c> zweimal, mit den Attributen des Kernteils und denen des erweiterten Teils.</summary>
    private static (string Core, string Extended) Properties(XmlReader reader, CancellationToken ct)
    {
        FragmentWriter core = new(), extended = new();
        core.Start(reader, "Properties", CoreAttributes.Contains);
        extended.Start(reader, "ExtendedProperties", name => !NotExtendedAttributes.Contains(name));
        CopyContent(reader, [core, extended], ct);
        return (core.Finish(), extended.Finish());
    }

    private static string Copy(XmlReader reader, CancellationToken ct)
    {
        var writer = new FragmentWriter();
        writer.Start(reader);
        CopyContent(reader, [writer], ct);
        return writer.Finish();
    }

    /// <summary>Überträgt den Inhalt des begonnenen Elements samt seinem Ende und steht danach dahinter.</summary>
    private static void CopyContent(XmlReader reader, FragmentWriter[] writers, CancellationToken ct)
    {
        var depth = reader.Depth;
        if (reader.IsEmptyElement)
        {
            foreach (var writer in writers) writer.End(empty: true);
            reader.Read();
            return;
        }
        for (var nodes = 1; reader.Read(); nodes++)
        {
            if (nodes % 4096 == 0) ct.ThrowIfCancellationRequested();
            if (reader.Depth - depth > MaxDepth) throw new UpdateFormatException($"Mehr als {MaxDepth} Ebenen");
            foreach (var writer in writers) writer.Node(reader);
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) break;
        }
        reader.Read();
    }

    private static void Localized(XmlReader reader, List<LocalizedFragment> texts, List<EulaFragment> eulas, CancellationToken ct)
    {
        if (reader.IsEmptyElement) { reader.Read(); return; }
        reader.Read();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element) { reader.Skip(); continue; }
            switch (reader.LocalName)
            {
                case "LocalizedProperties":
                    var writer = new FragmentWriter { CaptureLanguage = true };
                    writer.Start(reader);
                    CopyContent(reader, [writer], ct);
                    var xml = writer.Finish();
                    if (writer.Language is { } language) texts.Add(new LocalizedFragment(language, xml));
                    break;
                case "EulaFile":
                    var (eula, geo) = (reader.GetAttribute("Language") ?? "", reader.GetAttribute("GeoId"));
                    eulas.Add(new EulaFragment(eula, string.IsNullOrEmpty(geo) ? null : geo, Copy(reader, ct)));
                    break;
                default: reader.Skip(); break;
            }
        }
        reader.Read();
    }

    /// <summary>Schreibt Knoten ohne Namensräume; drei davon werden als Vorsilbe mit Punkt im Namen festgehalten.</summary>
    private sealed class FragmentWriter
    {
        private static readonly XmlWriterSettings Settings = new() { OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Fragment, NewLineHandling = NewLineHandling.Entitize };
        private readonly StringBuilder _text = new();
        private readonly XmlWriter _writer;
        private int _depth;
        private bool _inLanguage;

        public FragmentWriter() => _writer = XmlWriter.Create(_text, Settings);

        public bool CaptureLanguage { get; init; }

        /// <summary>Inhalt des Elements <c>Language</c> direkt unter dem Anfang.</summary>
        public string? Language { get; private set; }

        public void Start(XmlReader reader, string? name = null, Func<string, bool>? keep = null)
        {
            _writer.WriteStartElement(name ?? Prefix(reader.NamespaceURI) + reader.LocalName);
            while (reader.MoveToNextAttribute())
            {
                if (reader.NamespaceURI != "http://www.w3.org/2000/xmlns/" && keep?.Invoke(reader.LocalName) != false) _writer.WriteAttributeString(reader.LocalName, reader.Value);
            }
            reader.MoveToElement();
            _depth++;
        }

        public void End(bool empty)
        {
            // <a /> und <a></a> bleiben, wie sie waren.
            _inLanguage = false;
            if (empty) _writer.WriteEndElement(); else _writer.WriteFullEndElement();
            _depth--;
        }

        public void Node(XmlReader reader)
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    var empty = reader.IsEmptyElement;
                    _inLanguage = CaptureLanguage && Language is null && _depth == 1 && reader.LocalName == "Language";
                    Start(reader);
                    if (empty) End(empty: true);
                    break;
                case XmlNodeType.EndElement: End(empty: false); break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    if (_inLanguage) Language = reader.Value.Trim();
                    _writer.WriteString(reader.Value);
                    break;
                case XmlNodeType.Comment: _writer.WriteComment(reader.Value); break;
            }
        }

        public string Finish()
        {
            _writer.Dispose();
            return _text.ToString();
        }

        private static string Prefix(string ns) => ns switch
        {
            "http://schemas.microsoft.com/msus/2002/12/BaseApplicabilityRules" => "b.",
            "http://schemas.microsoft.com/msus/2002/12/MsiApplicabilityRules" => "m.",
            "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/WindowsDriver" => "d.",
            _ => "",
        };
    }
}
