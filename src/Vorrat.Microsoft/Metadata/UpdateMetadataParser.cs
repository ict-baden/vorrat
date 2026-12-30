// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;

namespace Vorrat.Upstream.Metadata;

/// <summary>Grenzen beim Lesen von Update-XML.</summary>
public sealed record UpdateMetadataLimits
{
    /// <summary>Vorgabe. Das größte bekannte Update hat rund 47 Millionen Zeichen, 416 000 Elemente und 14 Ebenen.</summary>
    public static UpdateMetadataLimits Default { get; } = new();

    /// <summary>Längster Text in Zeichen.</summary>
    public long MaxCharacters { get; init; } = 256L * 1024 * 1024;

    /// <summary>Höchstzahl der Elemente.</summary>
    public int MaxElements { get; init; } = 5_000_000;

    /// <summary>So viele Elemente dürfen ineinander stehen.</summary>
    public int MaxDepth { get; init; } = 64;

    /// <summary>Längster einzelner Wert, zum Beispiel eine Beschreibung.</summary>
    public int MaxValueLength { get; init; } = 65_536;

    /// <summary>Höchstzahl der Einträge je Liste: Sprachen, Dateien, Voraussetzungen, Bündelteile, Ersetzungen.</summary>
    public int MaxListItems { get; init; } = 20_000;
}

/// <summary>
/// Liest Update-XML in einem Durchgang, ohne einen Baum aufzubauen: Einzelne Updates sind entpackt über 90 MB groß, der größte Teil davon sind
/// Regeln, die nur Windows auswertet. Unbekannte Elemente werden übergangen, Verstöße gegen Aufbau und Grenzen abgelehnt.
/// </summary>
public static class UpdateMetadataParser
{
    private const string Ns = "http://schemas.microsoft.com/msus/2002/12/Update";
    private const string LogicNs = "http://schemas.microsoft.com/msus/2002/12/LogicalApplicabilityRules", BaseNs = "http://schemas.microsoft.com/msus/2002/12/BaseApplicabilityRules";

    /// <summary>Liest ein Update aus dem ursprünglichen XML (UTF-16 oder UTF-8, mit oder ohne Byte-Reihenfolge-Marke).</summary>
    /// <exception cref="UpdateMetadataException">XML beschädigt, Pflichtangabe fehlt oder Grenze überschritten.</exception>
    public static UpdateMetadata Parse(ReadOnlyMemory<byte> xml, UpdateMetadataLimits? limits = null, CancellationToken ct = default)
    {
        var encoding = DetectEncoding(xml.Span);
        using var stream = MemoryMarshal.TryGetArray(xml, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(xml.ToArray(), writable: false);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
        return Parse(reader, limits, ct);
    }

    /// <summary>Liest ein Update aus Text.</summary>
    /// <exception cref="UpdateMetadataException">XML beschädigt, Pflichtangabe fehlt oder Grenze überschritten.</exception>
    public static UpdateMetadata Parse(TextReader text, UpdateMetadataLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        limits ??= UpdateMetadataLimits.Default;
        try
        {
            using var walker = new XmlWalker(text, limits.MaxCharacters, limits.MaxElements, limits.MaxDepth, limits.MaxValueLength, ct);
            return new Pass(walker, limits.MaxListItems).Run();
        }
        catch (Exception ex) when (ex is XmlException or DecoderFallbackException)
        {
            throw new UpdateMetadataException("Update-XML ist nicht lesbar: " + ex.Message, ex);
        }
    }

    /// <summary>Microsoft liefert UTF-16 ohne Marke und ohne XML-Kopf; das erkennt <see cref="XmlReader"/> nicht sicher.</summary>
    private static Encoding DetectEncoding(ReadOnlySpan<byte> xml) => xml switch
    {
        [(byte)'<', 0, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        [0, (byte)'<', ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
    };

    /// <summary>Ein Durchgang durch ein Dokument.</summary>
    private sealed class Pass(XmlWalker walker, int maxListItems)
    {
        private readonly List<UpdateText> _texts = [];
        private readonly List<UpdateEulaFile> _eulaFiles = [];
        private readonly List<UpdateFile> _files = [];
        private readonly List<PrerequisiteGroup> _prerequisites = [];
        private readonly List<BundleGroup> _bundles = [];
        private readonly List<Guid> _superseded = [];
        private readonly List<string> _secured = [];

        private UpdateIdentity? _identity;
        private string? _type, _categoryType, _handler, _language, _created, _severity, _publication, _protocol, _release, _eulaId, _kb, _bulletin;
        private bool _excluded, _deployable, _beta, _osUpgrade;
        private UpdateBehavior? _install, _uninstall;
        private VersionRule? _installable;

        public UpdateMetadata Run()
        {
            walker.MoveToRoot();
            if (!Is("Update")) throw new UpdateMetadataException("Das Wurzelelement ist kein Update.");
            Children(() =>
            {
                if (Is("UpdateIdentity")) _identity ??= new UpdateIdentity(RequiredGuid("UpdateID"), RequiredInt("RevisionNumber"));
                else if (Is("Properties")) Properties();
                else if (Is("LocalizedPropertiesCollection")) Localized();
                else if (Is("Relationships")) Relationships();
                else if (Is("ApplicabilityRules")) Children(() => { if (Is("IsInstallable")) _installable = _installable is null ? Installable() : VersionRule.Unknown; });
                else if (Is("Files")) Children(() => { if (Is("File")) Add(_files, File()); });
                else if (Is("HandlerSpecificData")) Children(CategoryInformation);
            });
            walker.Finish();

            var kind = _type switch
            {
                "Category" => _categoryType switch { "Product" => UpdateKind.Product, "UpdateClassification" => UpdateKind.Classification, _ => UpdateKind.Category },
                "Detectoid" => UpdateKind.Detectoid,
                "Software" => UpdateKind.Software,
                "Driver" => UpdateKind.Driver,
                null => throw new UpdateMetadataException("Die Art des Updates fehlt."),
                _ => throw new UpdateMetadataException($"Unbekannte Art „{_type}“."),
            };
            if (_texts.Count == 0) throw new UpdateMetadataException("Das Update hat keinen Titel.");

            var categories = _prerequisites.Where(p => p.IsCategory).SelectMany(p => p.AnyOf).Distinct().ToList();
            var classification = categories.Where(KnownClassifications.All.Contains).Select(id => (Guid?)id).FirstOrDefault();
            return new UpdateMetadata
            {
                Identity = _identity ?? throw new UpdateMetadataException("Die Kennung des Updates fehlt."),
                Kind = kind,
                CategoryType = _categoryType,
                ExcludedByDefault = _excluded,
                Handler = string.IsNullOrEmpty(_handler) ? null : _handler[(_handler.LastIndexOf('/') + 1)..],
                DefaultLanguage = string.IsNullOrEmpty(_language) ? "en" : _language,
                Texts = _texts,
                CreationDate = Date(_created),
                KbArticle = Trimmed(_kb) is { } kb ? (kb.StartsWith("KB", StringComparison.OrdinalIgnoreCase) ? kb[2..] : kb) : null,
                SecurityBulletin = Trimmed(_bulletin),
                Severity = Trimmed(_severity),
                IsExpired = _publication == "Expired",
                ExplicitlyDeployable = _deployable,
                IsBeta = _beta,
                IsOsUpgrade = _osUpgrade,
                CompatibleProtocolVersion = _protocol,
                ReleaseVersion = _release,
                Builds = _osUpgrade ? null : _installable?.Builds(),
                Installation = _install,
                Uninstallation = _uninstall,
                EulaId = Trimmed(_eulaId),
                EulaFiles = _eulaFiles,
                SecuredFragments = _secured,
                IsEncrypted = _files.Any(f => f.IsEncrypted) || _secured.Contains("FileDecryption", StringComparer.OrdinalIgnoreCase),
                Prerequisites = _prerequisites,
                BundledUpdates = _bundles,
                SupersededUpdates = _superseded,
                Files = _files,
                ClassificationId = classification,
                ProductIds = [.. categories.Where(id => !KnownClassifications.All.Contains(id))],
            };
        }

        private void Properties()
        {
            _type = Attribute("UpdateType");
            _handler = Attribute("Handler");
            _language = Attribute("DefaultPropertiesLanguage");
            _created = Attribute("CreationDate");
            _severity = Attribute("MsrcSeverity");
            _publication = Attribute("PublicationState");
            _protocol = Attribute("CompatibleProtocolVersion");
            _release = Attribute("ReleaseVersion");
            _eulaId = Attribute("EulaID");
            _deployable = Flag("ExplicitlyDeployable");
            _beta = Flag("IsBeta");
            _osUpgrade = !string.IsNullOrEmpty(Attribute("OSUpgrade")) && Attribute("OSUpgrade") is not ("false" or "0");
            Children(() =>
            {
                if (Is("InstallationBehavior")) _install = Behavior();
                else if (Is("UninstallationBehavior")) _uninstall = Behavior();
                else if (Is("KBArticleID")) _kb ??= Text();
                else if (Is("SecurityBulletinID")) _bulletin ??= Text();
                else if (Is("SecuredFragment")) Add(_secured, Text().Trim());
            });
        }

        private UpdateBehavior Behavior() => new(
            Attribute("RebootBehavior") switch
            {
                null or "" or "NeverReboots" => RebootBehavior.NeverReboots,
                "AlwaysRequiresReboot" => RebootBehavior.AlwaysRequiresReboot,
                _ => RebootBehavior.CanRequestReboot,
            },
            Attribute("Impact"), Flag("CanRequestUserInput"), Flag("RequiresNetworkConnectivity"));

        private void Localized() => Children(() =>
        {
            if (Is("EulaFile"))
            {
                Add(_eulaFiles, new UpdateEulaFile(Required("Language"), Attribute("GeoId"), File()));
                return;
            }
            if (!Is("LocalizedProperties")) return;

            string? language = null, title = null, description = null, notes = null, info = null, support = null;
            Children(() =>
            {
                if (Is("Language")) language = Text().Trim();
                else if (Is("Title")) title = Text();
                else if (Is("Description")) description = Text();
                else if (Is("UninstallNotes")) notes = Text();
                else if (Is("MoreInfoUrl")) info = Text().Trim();
                else if (Is("SupportUrl")) support = Text().Trim();
            });
            if (string.IsNullOrEmpty(language) || title is null) throw new UpdateMetadataException("Ein Text ohne Sprache oder Titel.");
            Add(_texts, new UpdateText(language, title, description, notes, info, support));
        });

        private void Relationships() => Children(() =>
        {
            if (Is("Prerequisites"))
            {
                Children(() =>
                {
                    if (Is("UpdateIdentity")) Add(_prerequisites, new PrerequisiteGroup([RequiredGuid("UpdateID")], IsCategory: false));
                    else if (Is("AtLeastOne")) Add(_prerequisites, AtLeastOne());
                });
            }
            else if (Is("BundledUpdates"))
            {
                Children(() =>
                {
                    if (Is("UpdateIdentity")) Add(_bundles, new BundleGroup([Bundled()]));
                    else if (Is("AtLeastOne")) Add(_bundles, new BundleGroup(Group(Bundled)));
                });
            }
            else if (Is("SupersededUpdates"))
            {
                Children(() => { if (Is("UpdateIdentity")) Add(_superseded, RequiredGuid("UpdateID")); });
            }

            UpdateIdentity Bundled() => new(RequiredGuid("UpdateID"), RequiredInt("RevisionNumber"));
        });

        private PrerequisiteGroup AtLeastOne()
        {
            var category = Flag("IsCategory"); // vor den Kindern lesen: Danach steht der Leser nicht mehr auf dem Element
            return new PrerequisiteGroup(Group(() => RequiredGuid("UpdateID")), category);
        }

        private List<T> Group<T>(Func<T> read)
        {
            var group = new List<T>();
            Children(() => { if (Is("UpdateIdentity")) Add(group, read()); });
            return group.Count != 0 ? group : throw new UpdateMetadataException("Eine Auswahl ohne Einträge.");
        }

        private void CategoryInformation()
        {
            if (walker.Reader.LocalName != "CategoryInformation") return;
            _categoryType ??= Attribute("CategoryType");
            _excluded |= Flag("ExcludedByDefault");
        }

        /// <summary>Was die Bedingung „lässt sich installieren“ über die Fassung von Windows sagt.</summary>
        private VersionRule Installable()
        {
            var rules = Rules();
            return rules.Count == 1 ? rules.First : VersionRule.Unknown;
        }

        /// <summary>Liest alle Kinder als Regeln und verknüpft sie gleich, denn es können Zehntausende sein.</summary>
        private (int Count, VersionRule First, VersionRule And, VersionRule Or) Rules()
        {
            (int Count, VersionRule First, VersionRule And, VersionRule Or) result = (0, VersionRule.Unknown, VersionRule.True, VersionRule.False);
            Children(() =>
            {
                var rule = Rule();
                result = (result.Count + 1, result.Count == 0 ? rule : result.First, result.And.And(rule), result.Or.Or(rule));
            });
            return result;
        }

        private VersionRule Rule()
        {
            var (name, ns) = (walker.Reader.LocalName, walker.Reader.NamespaceURI);
            if (ns == LogicNs)
            {
                switch (name)
                {
                    case "True": return VersionRule.True;
                    case "False": return VersionRule.False;
                    case "And" or "Or" or "Not":
                        var rules = Rules();
                        if (rules.Count == 0 || (name == "Not" && rules.Count > 1)) return VersionRule.Unknown;
                        return name switch { "And" => rules.And, "Or" => rules.Or, _ => rules.First.Not() };
                }
            }
            // Ohne Namensraum, so liefert es Microsoft.
            else if (name == "DeviceAttribute" && ns is "" or Ns)
            {
                if (Attribute("Name") == "OSVersion" && Attribute("Type") == "Version") return VersionRule.OfAttribute(Attribute("Comparison"), Attribute("Value"));
            }
            else if (name == "WindowsVersion" && ns == BaseNs) return WindowsVersion();
            return VersionRule.Unknown;
        }

        private VersionRule WindowsVersion()
        {
            var more = false;
            var reader = walker.Reader;
            while (reader.MoveToNextAttribute()) more |= reader.NamespaceURI.Length == 0 && reader.LocalName is not ("Comparison" or "MajorVersion" or "MinorVersion" or "BuildNumber");
            reader.MoveToElement();
            int?[] numbers = [Part("MajorVersion"), Part("MinorVersion"), Part("BuildNumber")];
            return numbers.Contains(-1) ? VersionRule.Unknown : VersionRule.OfWindowsVersion(Attribute("Comparison"), numbers[0], numbers[1], numbers[2], more);

            int? Part(string name) => Attribute(name) is { } text ? VersionRule.Number(text) ?? -1 : null; // -1: angegeben, aber nicht lesbar
        }

        private UpdateFile File()
        {
            var name = Required("FileName");
            if (name.Length > 260 || name is "." or ".." || name.AsSpan().IndexOfAny("\\/:*?\"<>|") >= 0 || name.Any(char.IsControl)) throw new UpdateMetadataException("Ein Dateiname ist unzulässig.");
            if (!long.TryParse(Required("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size)) throw new UpdateMetadataException("Eine Dateigröße ist ungültig.");
            if (Attribute("DigestAlgorithm") is { } algorithm && !algorithm.Equals("SHA1", StringComparison.OrdinalIgnoreCase)) throw new UpdateMetadataException($"Unbekanntes Prüfsummenverfahren „{algorithm}“.");
            var sha1 = Digest(Required("Digest"), 20);
            string? patching = Attribute("PatchingType"), preferred = Attribute("PatchingTypePreferred"), sha256 = null;
            var modified = Date(Attribute("Modified"));
            var encrypted = Flag("IsEncrypted");
            Children(() =>
            {
                if (Is("AdditionalDigest") && string.Equals(Attribute("Algorithm"), "SHA256", StringComparison.OrdinalIgnoreCase)) sha256 ??= Digest(Text().Trim(), 32);
            });
            return new UpdateFile(name, size, sha1, sha256, patching, preferred, modified, encrypted);
        }

        private static string Digest(string base64, int length)
        {
            Span<byte> bytes = stackalloc byte[48];
            return base64.Length <= 64 && Convert.TryFromBase64String(base64, bytes, out var written) && written == length
                ? Convert.ToHexStringLower(bytes[..written])
                : throw new UpdateMetadataException("Eine Prüfsumme ist ungültig.");
        }

        private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static DateTimeOffset? Date(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

        private bool Is(string name) => walker.Reader.LocalName == name && walker.Reader.NamespaceURI == Ns;

        private string Required(string name) => Attribute(name) is { Length: > 0 } value ? value : throw new UpdateMetadataException($"{name} fehlt.");

        private Guid RequiredGuid(string name) => Guid.TryParse(Required(name), out var id) ? id : throw new UpdateMetadataException($"{name} ist keine Kennung.");

        private int RequiredInt(string name) => int.TryParse(Required(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new UpdateMetadataException($"{name} ist keine Zahl.");

        private bool Flag(string name) => Attribute(name) is "true" or "1" or "True";

        private void Add<T>(List<T> list, T item)
        {
            if (list.Count >= maxListItems) throw new UpdateMetadataException($"Mehr als {maxListItems} Einträge in einer Liste.");
            list.Add(item);
        }

        private void Children(Action child) => walker.Children(child);

        private string Text() => walker.Text();

        private string? Attribute(string name) => walker.Attribute(name);
    }
}
