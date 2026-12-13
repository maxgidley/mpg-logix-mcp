using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

/// <summary>
/// Turns an L5X <c>Data Format="Decorated"</c> tree into plain values for JSON:
/// atomic values as their text, structures as name → value maps, arrays as lists,
/// and STRING structures as their text.
/// </summary>
public static class DecoratedData
{
    public static object? ToValue(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "DataValue":
            case "DataValueMember":
                return e.Attr("Value") ?? L5xText.Clean(e.Value);

            case "Structure":
            case "StructureMember":
            {
                if (AsString(e) is { } s) return s;
                var map = new Dictionary<string, object?>();
                foreach (var m in e.Elements())
                    map[m.Attr("Name") ?? m.Name.LocalName] = ToValue(m);
                return map;
            }

            case "Array":
            case "ArrayMember":
                return e.Elements("Element").Select(el =>
                    el.Attr("Value") is { } v ? v : el.Elements().FirstOrDefault() is { } inner ? ToValue(inner) : null).ToList();

            default:
                return L5xText.Clean(e.Value);
        }
    }

    /// <summary>A STRING-family structure (LEN + DATA members) as its text, or null.</summary>
    private static string? AsString(XElement e)
    {
        var data = e.Elements("DataValueMember").FirstOrDefault(m => m.NameIs("DATA"));
        var len = e.Elements("DataValueMember").FirstOrDefault(m => m.NameIs("LEN"));
        if (data is null || len is null || e.Elements().Count() != 2) return null;
        var text = data.CData();
        // Decorated STRING data is quoted ASCII with $-escapes, e.g. 'Hello$N'.
        if (text.Length >= 2 && text[0] == '\'' && text[^1] == '\'') text = text[1..^1];
        return text;
    }
}
