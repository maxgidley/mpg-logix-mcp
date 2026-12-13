using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

/// <summary>
/// Changes one value inside a tag's <c>Data Format="Decorated"</c> tree: the tag itself, a structure member, an array
/// element, or a mix (<c>.Data_REAL[0]</c>, <c>.Axis.Pos</c>, <c>[2,3]</c>). Logix Designer can only set whole tags
/// offline, so members are changed here and the tag is imported back.
/// </summary>
public static partial class DecoratedEditor
{
    /// <summary>The atomic types a single value can be written to.</summary>
    public static readonly HashSet<string> Atomic = new(StringComparer.OrdinalIgnoreCase)
        { "BOOL", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "REAL", "LREAL" };

    /// <summary>
    /// Sets the value at <paramref name="path"/> (relative to the tag: empty, <c>.Member</c>, <c>[i]</c>, ...) in
    /// <paramref name="decorated"/>, the <c>Data</c> element. Returns the problem, or null when it was set.
    /// </summary>
    public static string? Set(XElement decorated, string path, string value, out string? oldValue)
    {
        oldValue = null;
        var (node, shown, problem0) = Find(decorated, path);
        if (node is null) return problem0;
        return SetAt(node, shown, value, out oldValue);
    }

    /// <summary>The value at <paramref name="path"/> as text (a STRING as its characters), or null with a problem.</summary>
    public static string? Get(XElement decorated, string path, out string? problem)
    {
        var (node, shown, p) = Find(decorated, path);
        problem = p;
        if (node is null) return null;
        if (node.Name.LocalName is "Structure" or "StructureMember" && StringParts(node) is { } text) return Unquote(text.Data.CData());
        if (node.Attr("Value") is { } v) return v;
        problem = $"{Show(shown)} is a {node.Attr("DataType") ?? "structure or array"}, not one value.";
        return null;
    }

    /// <summary>Walks <paramref name="path"/> from the Data element to the node it names.</summary>
    private static (XElement? Node, string Shown, string? Problem) Find(XElement decorated, string path)
    {
        var node = decorated.Elements().FirstOrDefault();
        if (node is null) return (null, "", "The tag has no value data.");
        var shown = "";
        foreach (var step in Steps(path))
        {
            if (step is null) return (null, shown, $"'{path}' is not a member or index path such as .Speed, [3] or .Data[2].Value.");
            if (step.StartsWith('['))
            {
                if (node.Name.LocalName is not ("Array" or "ArrayMember")) return (null, shown, $"{Show(shown)} is not an array, so {step} does not apply.");
                var index = "[" + string.Join(",", step.Trim('[', ']').Split(',').Select(s => s.Trim())) + "]";
                var element = node.Elements("Element").FirstOrDefault(e => e.Attr("Index") == index);
                if (element is null) return (null, shown, $"{Show(shown)} has no element {index} (it is {node.Attr("DataType")}[{node.Attr("Dimensions")}]).");
                node = element.Attr("Value") is not null ? element : element.Elements().FirstOrDefault() ?? element;
            }
            else
            {
                var structure = node.Name.LocalName is "Structure" or "StructureMember" ? node : null;
                if (structure is null) return (null, shown, $"{Show(shown)} is not a structure, so .{step} does not apply.");
                var member = structure.Elements().FirstOrDefault(m => m.NameIs(step));
                if (member is null)
                    return (null, shown, $"{Show(shown)} ({structure.Attr("DataType")}) has no member {step}. Members: {string.Join(", ", structure.Elements().Select(m => m.Attr("Name")).Take(40))}.");
                node = member;
            }
            shown += step.StartsWith('[') ? step : "." + step;
        }
        return (node, shown, null);
    }

    private static string? SetAt(XElement node, string shown, string value, out string? oldValue)
    {
        oldValue = null;

        // A STRING (LEN + DATA): set both.
        if (node.Name.LocalName is "Structure" or "StructureMember" && StringParts(node) is { } parts)
        {
            var (len, data) = parts;
            oldValue = Unquote(data.CData());
            var limit = StringLimit(node.Attr("DataType"));
            if (limit is { } max && value.Length > max) return $"The text is {value.Length} characters; {node.Attr("DataType")} holds {max}.";
            if (value.Any(c => c > 126 || (c < 32 && c != '\t' && c != '\n' && c != '\r'))) return "The text may only hold printable ASCII characters.";
            len.SetAttributeValue("Value", value.Length);
            data.RemoveNodes();
            data.Add(new XCData(Quote(value)));
            return null;
        }
        if (node.Name.LocalName is "Structure" or "StructureMember")
            return $"{Show(shown)} is a {node.Attr("DataType")} structure; set one of its members: {string.Join(", ", node.Elements().Select(m => m.Attr("Name")).Take(40))}.";
        if (node.Name.LocalName is "Array" or "ArrayMember")
            return $"{Show(shown)} is an array; set one element, e.g. {shown}[0].";

        // An atomic value: DataValue, DataValueMember or an array Element.
        var type = node.Attr("DataType") ?? node.Parent?.Attr("DataType");
        var radix = node.Attr("Radix") ?? node.Parent?.Attr("Radix") ?? "Decimal";
        if (type is null || !Atomic.Contains(type)) return $"{Show(shown)} is a {type ?? "value"} that cannot be set here.";
        var formatted = Format(type, radix, value, out var problem);
        if (formatted is null) return problem;
        oldValue = node.Attr("Value");
        node.SetAttributeValue("Value", formatted);
        return null;
    }

    /// <summary>".A[2].B" → ["A", "[2]", "B"]; a null entry marks text that is not a path.</summary>
    internal static IEnumerable<string?> Steps(string path)
    {
        var p = path.Trim();
        var i = 0;
        while (i < p.Length)
        {
            var m = Step().Match(p, i);
            if (!m.Success || m.Index != i) { yield return null; yield break; }
            yield return m.Groups["index"].Success ? m.Groups["index"].Value : m.Groups["member"].Value;
            i += m.Length;
        }
    }

    /// <summary>A user's value as decorated data writes it for that type and radix; null with a problem when it does not fit.</summary>
    public static string? Format(string type, string radix, string value, out string? problem)
    {
        problem = null;
        var v = value.Trim();
        var t = type.ToUpperInvariant();
        if (t == "BOOL")
        {
            var b = v.ToLowerInvariant() switch { "1" or "true" or "on" => "1", "0" or "false" or "off" => "0", _ => null };
            if (b is null) problem = $"'{value}' is not a BOOL; use 0/1 or true/false.";
            return b;
        }
        if (t is "REAL" or "LREAL")
        {
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d) ||
                (t == "REAL" && Math.Abs(d) > float.MaxValue))
            {
                problem = $"'{value}' is not a {t} number.";
                return null;
            }
            return radix.Equals("Exponential", StringComparison.OrdinalIgnoreCase)
                ? d.ToString("0.00000000e+000", CultureInfo.InvariantCulture)
                : d.ToString("R", CultureInfo.InvariantCulture);
        }

        if (!TryInteger(v, out var n))
        {
            problem = $"'{value}' is not a whole number (decimal, or 16#, 8#, 2# prefixed).";
            return null;
        }
        var (min, max, bits) = t switch
        {
            "SINT" => (-128m, 127m, 8), "INT" => ((decimal)short.MinValue, (decimal)short.MaxValue, 16),
            "DINT" => ((decimal)int.MinValue, (decimal)int.MaxValue, 32), "LINT" => ((decimal)long.MinValue, (decimal)long.MaxValue, 64),
            "USINT" => (0m, (decimal)byte.MaxValue, 8), "UINT" => (0m, (decimal)ushort.MaxValue, 16),
            "UDINT" => (0m, (decimal)uint.MaxValue, 32), _ => (0m, (decimal)ulong.MaxValue, 64),
        };
        if (n < min || n > max)
        {
            problem = $"{value} does not fit a {t} ({min} to {max}).";
            return null;
        }
        // Write it in the element's radix, as Logix Designer exports it.
        var raw = n < 0 ? (ulong)((long)n & (bits == 64 ? -1L : (1L << bits) - 1)) : (ulong)n;
        return radix.ToLowerInvariant() switch
        {
            "hex" => "16#" + Group(Convert.ToString((long)raw, 16).PadLeft(bits / 4, '0'), 4),
            "octal" => "8#" + Group(Convert.ToString((long)raw, 8), 3),
            "binary" => "2#" + Group(Convert.ToString((long)raw, 2).PadLeft(bits, '0'), 4),
            _ => n.ToString(CultureInfo.InvariantCulture),
        };
    }

    private static bool TryInteger(string v, out decimal n)
    {
        n = 0;
        var m = Radix().Match(v.Replace("_", ""));
        if (!m.Success) return false;
        if (!m.Groups["base"].Success) return decimal.TryParse(m.Groups["sign"].Value + m.Groups["digits"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n);
        var b = int.Parse(m.Groups["base"].Value, CultureInfo.InvariantCulture);
        if (b is not (2 or 8 or 16)) return false;
        try { n = Convert.ToUInt64(m.Groups["digits"].Value, b); }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { return false; }
        if (m.Groups["sign"].Value == "-") n = -n;
        return true;
    }

    private static string Group(string digits, int size)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < digits.Length; i++)
        {
            if (i > 0 && (digits.Length - i) % size == 0) sb.Append('_');
            sb.Append(digits[i]);
        }
        return sb.ToString();
    }

    private static (XElement Len, XElement Data)? StringParts(XElement e)
    {
        var len = e.Elements("DataValueMember").FirstOrDefault(m => m.NameIs("LEN"));
        var data = e.Elements("DataValueMember").FirstOrDefault(m => m.NameIs("DATA"));
        return len is not null && data is not null && e.Elements().Count() == 2 ? (len, data) : null;
    }

    private static int? StringLimit(string? type) => type?.ToUpperInvariant() switch
    {
        "STRING" => 82,
        { } t when StringSize().Match(t) is { Success: true } m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>Decorated STRING text: quoted, with $ escapes for $, quote and control characters.</summary>
    internal static string Quote(string text)
    {
        var sb = new StringBuilder("'");
        foreach (var c in text)
            sb.Append(c switch
            {
                '$' => "$$", '\'' => "$'", '\n' => "$N", '\r' => "$R", '\t' => "$T",
                _ => c.ToString(),
            });
        return sb.Append('\'').ToString();
    }

    private static string Unquote(string text) => text.Length >= 2 && text[0] == '\'' && text[^1] == '\'' ? text[1..^1] : text;

    private static string Show(string shown) => shown.Length == 0 ? "The tag" : shown.TrimStart('.');

    [GeneratedRegex(@"\G(?:\.?(?<member>[A-Za-z_][A-Za-z0-9_]*)|(?<index>\[\s*\d+\s*(?:,\s*\d+\s*){0,2}\]))")]
    private static partial Regex Step();
    [GeneratedRegex(@"^(?<sign>[+-]?)(?:(?<base>\d+)#)?(?<digits>[0-9A-Fa-f]+)$")]
    private static partial Regex Radix();
    [GeneratedRegex(@"^STRING_?(\d+)$")]
    private static partial Regex StringSize();
}
