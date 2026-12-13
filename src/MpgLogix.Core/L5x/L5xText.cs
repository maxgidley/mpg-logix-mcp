using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

/// <summary>Small helpers for reading values out of L5X elements.</summary>
public static class L5xText
{
    /// <summary>Loads an L5X file without resolving external entities.</summary>
    public static XDocument Load(string path)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = false };
        using var reader = XmlReader.Create(path, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    /// <summary>Parses L5X text without resolving external entities.</summary>
    public static XDocument Parse(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    /// <summary>Attribute value, or null when missing or empty.</summary>
    public static string? Attr(this XElement e, string name)
    {
        var v = e.Attribute(name)?.Value;
        return string.IsNullOrEmpty(v) ? null : v;
    }

    /// <summary>Integer attribute, or null.</summary>
    public static int? IntAttr(this XElement e, string name) =>
        int.TryParse(e.Attribute(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Boolean attribute (<c>true</c>/<c>false</c>), or <paramref name="fallback"/>.</summary>
    public static bool BoolAttr(this XElement e, string name, bool fallback = false) =>
        e.Attribute(name)?.Value is { } v ? string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) : fallback;

    /// <summary>
    /// Text of a description-like child (<c>Description</c>, <c>Comment</c>, <c>RevisionNote</c>...).
    /// A plain child is used first; a project with several languages stores the text in
    /// <c>Localized*</c> children instead, and the first of those is used.
    /// </summary>
    public static string? ChildText(this XElement e, string name)
    {
        var direct = e.Element(name);
        if (direct is not null)
        {
            var localized = direct.Elements("Localized" + name).FirstOrDefault();
            var text = (localized ?? direct).Value;
            return Clean(text);
        }
        return null;
    }

    /// <summary>
    /// The element's CDATA text exactly as written (keeps indentation), or its trimmed text when it has
    /// no CDATA. L5X puts newlines around CDATA blocks that are not part of the value.
    /// </summary>
    public static string CData(this XElement e) =>
        e.Nodes().OfType<XCData>().FirstOrDefault()?.Value ?? e.Value.Trim();

    /// <summary>Trims the whitespace L5X wraps around CDATA text; null when nothing is left.</summary>
    public static string? Clean(string? text)
    {
        if (text is null) return null;
        var t = text.Trim();
        return t.Length == 0 ? null : t;
    }

    /// <summary>Case-insensitive name match.</summary>
    public static bool NameIs(this XElement e, string name) =>
        string.Equals(e.Attribute("Name")?.Value, name, StringComparison.OrdinalIgnoreCase);
}
