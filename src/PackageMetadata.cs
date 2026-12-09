using System.Xml.Linq;
using static Jellyfin.Plugin.ScribeFin.EpubMetadataWriter;

namespace Jellyfin.Plugin.ScribeFin;

internal sealed class PackageMetadata
{
    // Keep the original marker so EPUBs written by Bookbind can be synchronized in place.
    private const string TagMarker = "bookbind:tags";
    private readonly XElement _root;
    private readonly XElement _metadata;

    public PackageMetadata(XDocument package)
    {
        _root = package.Root ?? throw new InvalidDataException("The EPUB has an empty package document.");
        var version = (string?)_root.Attribute("version");
        if (_root.Name != Opf + "package" || version is not ("2.0" or "3.0" or "3.1" or "3.2" or "3.3"))
        {
            throw new InvalidDataException("Only EPUB 2 and EPUB 3 package documents are supported.");
        }

        IsEpub3 = version.StartsWith('3');
        _metadata = _root.Element(Opf + "metadata") ?? throw new InvalidDataException("The EPUB package has no metadata section.");
        Manifest = _root.Element(Opf + "manifest") ?? throw new InvalidDataException("The EPUB package has no manifest.");
        if (_root.Element(Opf + "spine")?.Elements(Opf + "itemref").Any() != true)
        {
            throw new InvalidDataException("The EPUB package has no reading order.");
        }
    }

    public bool IsEpub3 { get; }
    public XElement Manifest { get; }
    public IEnumerable<XElement> Metas => _metadata.Elements(Opf + "meta");

    public void Apply(BookMetadata book)
    {
        var titles = _metadata.Elements(Dc + "title").ToArray();
        var mainTitle = titles.FirstOrDefault(title => Refinements(title, "title-type").Any(meta => meta.Value == "main"))
            ?? titles.FirstOrDefault();
        if (Present(book.Title) is { } name)
        {
            mainTitle ??= Add(Dc + "title", name);
            SetValue(mainTitle, name);
        }
        if (mainTitle is not null && Present(book.SortTitle) is { } sortTitle)
        {
            if (IsEpub3)
            {
                UpsertMeta("file-as", sortTitle, mainTitle);
            }
            else
            {
                EnsureOpfPrefix();
                mainTitle.SetAttributeValue(Opf + "file-as", sortTitle);
                UpsertLegacyMeta("calibre:title_sort", sortTitle);
            }
        }

        // Preserve contributor roles and secondary titles, dates, and language declarations.
        var creators = _metadata.Elements(Dc + "creator")
            .Where(creator =>
            {
                var roles = Refinements(creator, "role").Select(meta => meta.Value)
                    .Append((string?)creator.Attribute(Opf + "role"))
                    .Where(role => !string.IsNullOrWhiteSpace(role)).ToArray();
                return roles.Length == 0 || roles.Contains("aut", StringComparer.OrdinalIgnoreCase);
            }).ToArray();
        SetMany(Dc + "creator", creators, book.Authors);
        SetOne(Dc + "description", book.Description);
        SetOne(Dc + "date", book.PublicationDate, e =>
            (string?)e.Attribute(Opf + "event") is null or "" or "publication");
        SetOne(Dc + "language", book.Language);
        SetMany(Dc + "publisher", _metadata.Elements(Dc + "publisher").ToArray(), book.Publishers);

        var priorTags = Metas.FirstOrDefault(e => (string?)e.Attribute("name") == TagMarker);
        var cachedTags = (string?)priorTags?.Attribute("content");
        var subjects = _metadata.Elements(Dc + "subject").ToArray();
        var genres = Clean(book.Genres);
        var tags = Clean(book.Tags);
        var existingTags = cachedTags is null ? [] : cachedTags.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Dublin Core subjects make both genres and tags visible to ordinary EPUB readers.
        // The marker allows a later sync to keep the two fields independent.
        if (genres.Length > 0 || tags.Length > 0)
        {
            var merged = (genres.Length > 0 ? genres : subjects.Select(e => e.Value).Except(existingTags))
                .Concat(tags.Length > 0 ? tags : existingTags);
            SetMany(Dc + "subject", subjects, merged);
            if (tags.Length > 0)
            {
                UpsertLegacyMeta(TagMarker, string.Join('\n', tags));
            }
        }

        if (Present(book.Series) is { } series)
        {
            ApplySeries(series, Present(book.SeriesIndex));
        }

        foreach (var (provider, value) in book.Identifiers)
        {
            var scheme = provider.ToUpperInvariant();
            if (scheme is ("ISBN" or "ISSN" or "DOI" or "ASIN" or "OCLC" or "LCCN")
                && Present(value) is { } identifier)
            {
                SetIdentifier(scheme, identifier);
            }
        }
    }

    private void ApplySeries(string series, string? index)
    {
        if (IsEpub3)
        {
            // Keep independently identified series and non-series collections.
            var collections = Metas.Where(e => (string?)e.Attribute("property") == "belongs-to-collection"
                && Refinements(e, "collection-type").Any(m => m.Value == "series")).ToArray();
            var collection = collections.FirstOrDefault(e => e.Value == series) ?? collections.FirstOrDefault();
            collection ??= Add(Opf + "meta", series, new XAttribute("property", "belongs-to-collection"));
            SetValue(collection, series);
            UpsertMeta("collection-type", "series", collection);
            if (index is not null)
            {
                UpsertMeta("group-position", index, collection);
            }
        }

        if (!IsEpub3 || Metas.Any(e => (string?)e.Attribute("name") == "calibre:series"))
        {
            UpsertLegacyMeta("calibre:series", series);
            if (index is not null)
            {
                UpsertLegacyMeta("calibre:series_index", index);
            }
        }
    }

    private void SetIdentifier(string scheme, string value)
    {
        var prefix = "urn:" + scheme.ToLowerInvariant() + ":";
        var identifiers = _metadata.Elements(Dc + "identifier").ToArray();
        // The publication identifier is also used for EPUB font obfuscation. Keep it intact.
        var uniqueIdentifier = (string?)_root.Attribute("unique-identifier");
        if (identifiers.Any(e => MatchesScheme(e) && CleanIdentifier(scheme, e.Value) == CleanIdentifier(scheme, value)))
        {
            return;
        }
        var element = identifiers.FirstOrDefault(e => (string?)e.Attribute("id") != uniqueIdentifier && MatchesScheme(e));
        element ??= Add(Dc + "identifier", prefix + value);
        SetValue(element, prefix + value);
        if (!IsEpub3)
        {
            EnsureOpfPrefix();
            element.SetAttributeValue(Opf + "scheme", scheme);
        }

        bool MatchesScheme(XElement element) =>
            string.Equals((string?)element.Attribute(Opf + "scheme"), scheme, StringComparison.OrdinalIgnoreCase)
            || element.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || (scheme == "ISBN" && Refinements(element, "identifier-type").Any(meta =>
                meta.Value is "02" or "15" || meta.Value.Equals("ISBN", StringComparison.OrdinalIgnoreCase)));
    }

    private static string CleanIdentifier(string scheme, string value)
    {
        var prefix = "urn:" + scheme + ":";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..];
        }
        return scheme == "ISBN" ? value.Replace("-", "").Replace(" ", "").ToUpperInvariant() : value;
    }

    public void UpsertLegacyMeta(string name, string value)
    {
        var element = Metas.FirstOrDefault(meta => (string?)meta.Attribute("name") == name)
            ?? Add(Opf + "meta", null, new XAttribute("name", name));
        element.SetAttributeValue("content", value);
    }

    public void UpsertMeta(string property, string value, XElement? target = null)
    {
        var id = target is null ? null : "#" + EnsureId(target);
        var element = Metas.FirstOrDefault(meta => (string?)meta.Attribute("property") == property
            && (string?)meta.Attribute("refines") == id);
        if (element is null)
        {
            element = Add(Opf + "meta", value, new XAttribute("property", property));
            element.SetAttributeValue("refines", id);
        }
        SetValue(element, value);
    }

    public string NewId(string stem)
    {
        var ids = _root.DescendantsAndSelf().Select(e => (string?)e.Attribute("id")).ToHashSet();
        var candidate = stem;
        for (var suffix = 2; ids.Contains(candidate); suffix++)
        {
            candidate = FormattableString.Invariant($"{stem}-{suffix}");
        }
        return candidate;
    }

    private string EnsureId(XElement element)
    {
        var id = (string?)element.Attribute("id");
        if (id is null or "")
        {
            id = NewId("scribefin-" + element.Name.LocalName);
            element.SetAttributeValue("id", id);
        }
        return id;
    }

    private void EnsureOpfPrefix()
    {
        if (string.IsNullOrEmpty(_root.GetPrefixOfNamespace(Opf))
            && _root.GetNamespaceOfPrefix("opf") is null)
        {
            _root.SetAttributeValue(XNamespace.Xmlns + "opf", Opf.NamespaceName);
        }
    }

    private IEnumerable<XElement> Refinements(XElement element, string? property = null)
    {
        var id = (string?)element.Attribute("id");
        return id is null ? [] : Metas.Where(meta => (string?)meta.Attribute("refines") == "#" + id
            && (property is null || (string?)meta.Attribute("property") == property));
    }

    private void SetOne(XName name, string? value, Func<XElement, bool>? filter = null)
    {
        if (Present(value) is { } valid)
        {
            var element = _metadata.Elements(name).FirstOrDefault(filter ?? (_ => true)) ?? Add(name, valid);
            SetValue(element, valid);
        }
    }

    private void SetMany(XName name, XElement[] existing, IEnumerable<string> proposed)
    {
        var values = Clean(proposed);
        if (values.Length == 0 || existing.Select(element => element.Value).SequenceEqual(values))
        {
            return;
        }

        // Retain refinements for values that survive, including individual author sort names.
        var used = new HashSet<XElement>();
        var desired = new List<XElement>();
        foreach (var value in values)
        {
            var match = existing.FirstOrDefault(e => e.Value == value && !used.Contains(e));
            if (match is not null)
            {
                used.Add(match);
            }
            desired.Add(match ?? new XElement(name, value));
        }
        if (existing.Length == 0)
        {
            _metadata.Add(desired);
            return;
        }

        var anchor = new XComment("ScribeFin insertion point");
        existing[0].AddBeforeSelf(anchor);
        foreach (var element in existing)
        {
            if (!used.Contains(element))
            {
                RemoveWithRefinements(element);
            }
            else
            {
                element.Remove();
            }
        }
        anchor.AddAfterSelf(desired);
        anchor.Remove();
    }

    private void RemoveWithRefinements(XElement element)
    {
        var related = Refinements(element).Where(meta => meta != element).ToArray();
        element.Remove();
        foreach (var refinement in related.Where(meta => meta.Parent is not null))
        {
            RemoveWithRefinements(refinement);
        }
    }

    private XElement Add(XName name, string? value, params XAttribute[] attributes)
    {
        var element = new XElement(name, attributes, value);
        _metadata.Add(element);
        return element;
    }

    private static void SetValue(XElement element, string value)
    {
        if (element.Value != value)
        {
            element.Value = value;
        }
    }

    private static string[] Clean(IEnumerable<string> values) =>
        values.Select(Present).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
