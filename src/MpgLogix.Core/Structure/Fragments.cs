using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Structure;

/// <summary>A tag to create.</summary>
/// <param name="Name">Tag name.</param>
/// <param name="DataType">Data type, e.g. <c>DINT</c>, <c>TIMER</c> or a UDT.</param>
/// <param name="Dimensions">Array size: <c>10</c>, or <c>2,3</c> for two dimensions; null for a single value.</param>
/// <param name="Description">Description.</param>
/// <param name="AliasFor">Make it an alias of this tag or member instead (DataType is then ignored).</param>
public sealed record TagSpec(string Name, string? DataType, string? Dimensions = null, string? Description = null, string? AliasFor = null);

/// <summary>A rung: neutral text (e.g. <c>XIC(Start)OTE(Run);</c>) and an optional comment.</summary>
public sealed record RungSpec(string Text, string? Comment = null);

/// <summary>A member of a user-defined data type.</summary>
public sealed record MemberSpec(string Name, string DataType, int Dimension = 0, string? Description = null, string? Radix = null);

/// <summary>Builds the L5X elements the edit tools import. Pure: needs no SDK.</summary>
public static partial class Fragments
{
    private static readonly HashSet<string> Integers = new(StringComparer.OrdinalIgnoreCase) { "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT" };
    private static readonly HashSet<string> Reals = new(StringComparer.OrdinalIgnoreCase) { "REAL", "LREAL" };

    /// <summary>Checks a tag request; returns the problem, or null when it is fine.</summary>
    public static string? CheckTag(TagSpec t)
    {
        if (!LogixNames.IsValid(t.Name)) return $"'{t.Name}' is not a valid tag name ({LogixNames.Rule}).";
        if (t.AliasFor is not null)
            return string.IsNullOrWhiteSpace(t.AliasFor) || t.Dimensions is not null ? $"Alias tag '{t.Name}' needs aliasFor and takes no dimensions." : null;
        if (string.IsNullOrWhiteSpace(t.DataType) || !TypeName().IsMatch(t.DataType.Trim()))
            return $"Tag '{t.Name}' needs a data type such as DINT, REAL, TIMER or a UDT name.";
        if (t.Dimensions is not null && ParseDims(t.Dimensions) is null)
            return $"Dimensions '{t.Dimensions}' of tag '{t.Name}' must be one to three positive whole numbers, e.g. 10 or 4,8.";
        return null;
    }

    /// <summary>The Tag element for <paramref name="t"/> (assumes <see cref="CheckTag"/> passed).</summary>
    public static XElement Tag(TagSpec t)
    {
        var e = new XElement("Tag", new XAttribute("Name", t.Name));
        if (t.AliasFor is not null)
        {
            e.Add(new XAttribute("TagType", "Alias"), new XAttribute("AliasFor", t.AliasFor.Trim()), new XAttribute("ExternalAccess", "Read/Write"));
        }
        else
        {
            var type = t.DataType!.Trim();
            e.Add(new XAttribute("TagType", "Base"), new XAttribute("DataType", type));
            if (ParseDims(t.Dimensions) is { } dims) e.Add(new XAttribute("Dimensions", string.Join(" ", dims)));
            if (RadixFor(type) is { } radix) e.Add(new XAttribute("Radix", radix));
            e.Add(new XAttribute("Constant", "false"), new XAttribute("ExternalAccess", "Read/Write"));
        }
        if (!string.IsNullOrWhiteSpace(t.Description)) e.Add(new XElement("Description", new XCData(t.Description.Trim())));
        return e;
    }

    /// <summary>The Rung elements, numbered from 0 (the SDK places them at the insert position it is given).</summary>
    public static IEnumerable<XElement> Rungs(IReadOnlyList<RungSpec> rungs) =>
        rungs.Select((r, i) =>
        {
            var e = new XElement("Rung", new XAttribute("Number", i), new XAttribute("Type", "N"));
            if (!string.IsNullOrWhiteSpace(r.Comment)) e.Add(new XElement("Comment", new XCData(r.Comment.Trim())));
            e.Add(new XElement("Text", new XCData(NormaliseRung(r.Text))));
            return e;
        });

    /// <summary>Trims a rung and ends it with the <c>;</c> Logix Designer expects.</summary>
    public static string NormaliseRung(string text)
    {
        var t = text.Trim();
        return t.EndsWith(';') ? t : t + ";";
    }

    /// <summary>
    /// Puts <paramref name="rungs"/> into an SDK export of a routine, replacing whatever rungs it had. The export
    /// of an empty routine has no <c>RLLContent</c>; one is added.
    /// </summary>
    public static XDocument RoutineWithRungs(XDocument routineExport, IReadOnlyList<RungSpec> rungs)
    {
        var doc = new XDocument(routineExport);
        // The export also carries the definitions of AOIs the routine calls, with their own routines: take the target.
        var routine = doc.Descendants("Routine").FirstOrDefault(r => r.Attr("Use") == "Target")
                      ?? doc.Descendants("Programs").Descendants("Routine").FirstOrDefault()
                      ?? throw new InvalidOperationException("The routine export has no target <Routine> element.");
        if (!string.Equals(routine.Attr("Type"), "RLL", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Routine '{routine.Attr("Name")}' is {routine.Attr("Type")}, not ladder.");
        var rll = routine.Element("RLLContent");
        if (rll is null) routine.Add(rll = new XElement("RLLContent"));
        rll.RemoveNodes();
        rll.Add(Rungs(rungs));
        return doc;
    }

    /// <summary>A new, empty routine (ladder or structured text) in <paramref name="program"/>, as an import file.</summary>
    public static XDocument NewRoutine(XElement exportRoot, string controller, string program, string name, string language, string? description)
    {
        var routine = new XElement("Routine", new XAttribute("Use", "Target"), new XAttribute("Name", name), new XAttribute("Type", language));
        if (!string.IsNullOrWhiteSpace(description)) routine.Add(new XElement("Description", new XCData(description.Trim())));
        routine.Add(language == "ST"
            ? new XElement("STContent", new XElement("Line", new XAttribute("Number", 0), new XCData("")))
            : new XElement("RLLContent"));

        var root = new XElement("RSLogix5000Content",
            exportRoot.Attributes().Where(a => a.Name.LocalName is not ("TargetType" or "TargetSubType" or "TargetName" or "TargetCount")),
            new XAttribute("TargetType", "Routine"),
            new XAttribute("TargetName", name),
            new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", controller),
                new XElement("Programs", new XAttribute("Use", "Context"),
                    new XElement("Program", new XAttribute("Use", "Context"), new XAttribute("Name", program),
                        new XElement("Routines", new XAttribute("Use", "Context"), routine)))));
        return new XDocument(root);
    }

    /// <summary>Checks a UDT request; returns the problem, or null.</summary>
    public static string? CheckDataType(string name, IReadOnlyList<MemberSpec> members)
    {
        if (!LogixNames.IsValid(name)) return $"'{name}' is not a valid data type name ({LogixNames.Rule}).";
        if (members.Count == 0) return "A data type needs at least one member.";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in members)
        {
            if (!LogixNames.IsValid(m.Name)) return $"'{m.Name}' is not a valid member name ({LogixNames.Rule}).";
            if (!seen.Add(m.Name)) return $"Member '{m.Name}' appears twice.";
            if (string.IsNullOrWhiteSpace(m.DataType) || !TypeName().IsMatch(m.DataType.Trim())) return $"Member '{m.Name}' needs a data type.";
            if (m.Dimension < 0) return $"Member '{m.Name}' has a negative array size.";
            if (m.Dimension > 0 && IsBool(m.DataType) && m.Dimension % 32 != 0)
                return $"BOOL array member '{m.Name}' must have a size that is a multiple of 32.";
            if (m.DataType.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return $"Member '{m.Name}' cannot be of the type being defined.";
        }
        return null;
    }

    /// <summary>
    /// The DataType element. Single BOOL members are stored the way Logix Designer stores them: as BIT members of a
    /// hidden SINT, eight to a SINT, packed in order.
    /// </summary>
    public static XElement DataType(string name, string? description, IReadOnlyList<MemberSpec> members)
    {
        var dt = new XElement("DataType", new XAttribute("Name", name), new XAttribute("Family", "NoFamily"), new XAttribute("Class", "User"));
        if (!string.IsNullOrWhiteSpace(description)) dt.Add(new XElement("Description", new XCData(description.Trim())));
        var list = new XElement("Members");
        dt.Add(list);

        string? hostName = null;
        var bit = 8;
        var hosts = 0;
        foreach (var m in members)
        {
            var type = m.DataType.Trim().ToUpperInvariant() is var u && (Integers.Contains(u) || Reals.Contains(u) || u == "BOOL") ? u : m.DataType.Trim();
            if (type == "BOOL" && m.Dimension == 0)
            {
                if (bit == 8)
                {
                    hostName = HiddenHostName(name, hosts++);
                    list.Add(Member(hostName, "SINT", 0, "Decimal", hidden: true, null));
                    bit = 0;
                }
                var b = new XElement("Member",
                    new XAttribute("Name", m.Name), new XAttribute("DataType", "BIT"), new XAttribute("Dimension", "0"),
                    new XAttribute("Radix", "Decimal"), new XAttribute("Hidden", "false"),
                    new XAttribute("Target", hostName!), new XAttribute("BitNumber", (bit++).ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("ExternalAccess", "Read/Write"));
                if (!string.IsNullOrWhiteSpace(m.Description)) b.Add(new XElement("Description", new XCData(m.Description.Trim())));
                list.Add(b);
                continue;
            }
            bit = 8; // a non-BOOL member ends the current group, as in Studio
            list.Add(Member(m.Name, type, m.Dimension, m.Radix ?? RadixFor(type) ?? "NullType", hidden: false, m.Description));
        }
        return dt;
    }

    /// <summary>Logix Designer's name for the n-th hidden SINT that holds a UDT's BOOL members.</summary>
    public static string HiddenHostName(string udt, int n)
    {
        var baseName = "ZZZZZZZZZZ" + udt;
        var suffix = n.ToString(CultureInfo.InvariantCulture);
        return (baseName.Length + suffix.Length > 40 ? baseName[..(40 - suffix.Length)] : baseName) + suffix;
    }

    private static XElement Member(string name, string type, int dim, string radix, bool hidden, string? description)
    {
        var e = new XElement("Member",
            new XAttribute("Name", name), new XAttribute("DataType", type),
            new XAttribute("Dimension", dim.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("Radix", radix), new XAttribute("Hidden", hidden ? "true" : "false"),
            new XAttribute("ExternalAccess", "Read/Write"));
        if (!string.IsNullOrWhiteSpace(description)) e.Add(new XElement("Description", new XCData(description.Trim())));
        return e;
    }

    internal static bool IsBool(string t) => t.Trim().Equals("BOOL", StringComparison.OrdinalIgnoreCase);

    internal static string? RadixFor(string type) =>
        Integers.Contains(type) || IsBool(type) ? "Decimal" : Reals.Contains(type) ? "Float" : null;

    /// <summary>"10" → [10]; "2,3" or "2 3" → [2, 3]; null or invalid → null.</summary>
    public static int[]? ParseDims(string? dims)
    {
        if (string.IsNullOrWhiteSpace(dims)) return null;
        var parts = dims.Split([',', ' ', 'x', 'X'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 3) return null;
        var result = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out result[i]) || result[i] < 1) return null;
        return result;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_:]*$")]
    internal static partial Regex TypeName();
}
