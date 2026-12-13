using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Online;

/// <summary>How a data type sits in controller memory.</summary>
public abstract record Shape(string Name, int Size, int Align);

public sealed record AtomicShape(string Name, int Size) : Shape(Name, Size, Size);

/// <summary>A type whose layout is not in the project (Logix Designer leaves some system types out).</summary>
public sealed record OpaqueShape(string Name) : Shape(Name, 0, 4);

/// <summary>A structure: a UDT, a built-in or module type, a STRING type, or an AOI's instance data.</summary>
public sealed record StructShape(string Name, int Size, int Align, IReadOnlyList<Field> Fields, bool IsString) : Shape(Name, Size, Align);

/// <summary>
/// One member. <see cref="Bit"/> ≥ 0 marks a BOOL kept as a bit of the member at <see cref="Offset"/>;
/// <see cref="BoolArray"/> marks a BOOL array packed 32 to a DINT; <see cref="Count"/> &gt; 0 marks an array.
/// </summary>
public sealed record Field(string Name, Shape Shape, int Offset, int Count, bool Hidden, int Bit = -1, bool BoolArray = false, string? AliasFor = null);

/// <summary>
/// Works out the memory layout of a project's data types from its detailed L5X export (which lists built-in and
/// module types with their hidden members) and from AOI definitions, so a whole tag read from a controller as bytes
/// can be turned into member values. Logix Designer's SDK reads and writes whole tags only.
/// </summary>
public sealed partial class TagLayout
{
    private static readonly Dictionary<string, int> AtomicSizes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BOOL"] = 1, ["SINT"] = 1, ["USINT"] = 1, ["INT"] = 2, ["UINT"] = 2, ["DINT"] = 4, ["UDINT"] = 4, ["REAL"] = 4,
        ["LINT"] = 8, ["ULINT"] = 8, ["LREAL"] = 8,
    };

    private readonly Dictionary<string, XElement> _types;
    private readonly Dictionary<string, XElement> _aois;
    private readonly Dictionary<string, Shape> _shapes = new(StringComparer.OrdinalIgnoreCase);

    private readonly XElement _controller;
    private readonly Dictionary<string, string?> _aoiDoubts = new(StringComparer.OrdinalIgnoreCase);

    public TagLayout(XElement controller)
    {
        _controller = controller;
        _types = controller.Elements("DataTypes").Elements("DataType").Where(d => d.Attr("Name") is not null)
            .GroupBy(d => d.Attr("Name")!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _aois = controller.Elements("AddOnInstructionDefinitions").Elements().Where(d => d.Attr("Name") is not null)
            .GroupBy(d => d.Attr("Name")!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    public bool IsAoi(string type) => _aois.ContainsKey(type);

    /// <summary>
    /// Why an AOI's instance data cannot be decoded, or null when it can. An AOI keeps its members in controller
    /// memory in the order they were created, which can differ from the order its definition lists them, and the
    /// project does not record it. So the layout is trusted only when the AOI's own instance tags confirm it: their
    /// L5K data lists values in memory order, their decorated data by name.
    /// </summary>
    public string? AoiDoubt(string type)
    {
        if (_aoiDoubts.TryGetValue(type, out var known)) return known;
        var doubt = CheckAoiOrder(type);
        _aoiDoubts[type] = doubt;
        return doubt;
    }

    private sealed class Evidence { public string? Problem; public int Confirmed; }
    private Dictionary<string, Evidence>? _evidence;

    private string? CheckAoiOrder(string type)
    {
        if (ShapeOf(type) is not StructShape shape) return $"AOI {type} is source-protected or has no definition in the project.";
        _evidence ??= GatherEvidence();
        var e = _evidence.GetValueOrDefault(type);
        if (e?.Problem is { } problem) return problem;
        if (Slots(shape).Count(s => s.Field is not null) <= 1) return null; // nothing that could be out of order
        return e is { Confirmed: > 0 } ? null
            : $"AOI {type}'s member order in controller memory cannot be confirmed from this project (no instance with values to check against), so its members are not decoded online.";
    }

    /// <summary>A structure's L5K slots in memory order: each field that is not a bit or an alias, and each bit host that is not a field.</summary>
    private static List<(int Offset, Field? Field)> Slots(StructShape s)
    {
        var slots = s.Fields.Where(f => f.Bit < 0 && f.AliasFor is null).Select(f => (f.Offset, (Field?)f)).ToList();
        var taken = slots.Select(x => x.Offset).ToHashSet();
        slots.AddRange(s.Fields.Where(f => f.Bit >= 0 && !taken.Contains(f.Offset)).Select(f => f.Offset).Distinct().Select(o => (o, (Field?)null)));
        return slots.OrderBy(x => x.Offset).ToList();
    }

    /// <summary>Compares every AOI instance in the project, top-level or inside a structure or array, with its L5K data.</summary>
    private Dictionary<string, Evidence> GatherEvidence()
    {
        var evidence = new Dictionary<string, Evidence>(StringComparer.OrdinalIgnoreCase);
        var tags = _controller.Elements("Tags").Elements("Tag").Concat(_controller.Elements("Programs").Elements("Program").Elements("Tags").Elements("Tag"));
        foreach (var tag in tags)
        {
            if (tag.Attr("DataType") is not { } type || ShapeOf(type) is not StructShape) continue;
            var l5k = tag.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "L5K")?.CData();
            var decorated = tag.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "Decorated")?.Elements().FirstOrDefault();
            if (l5k is null || decorated is null) continue;
            if (ParseDims(tag.Attr("Dimensions")).Count > 0)
            {
                var items = L5kItems(l5k);
                var elements = decorated.Elements("Element").ToList();
                for (var i = 0; i < Math.Min(items.Count, elements.Count); i++) Collect(ShapeOf(type), items[i], elements[i].Elements().FirstOrDefault(), evidence);
            }
            else Collect(ShapeOf(type), l5k, decorated, evidence);
        }
        return evidence;
    }

    private void Collect(Shape shape, string l5k, XElement? decorated, Dictionary<string, Evidence> evidence)
    {
        if (shape is not StructShape s || s.IsString || decorated is null) return;
        var slots = Slots(s);
        var items = L5kItems(l5k);
        Evidence? e = null;
        if (decorated.Name.LocalName is "Structure" or "StructureMember" && IsAoi(s.Name))
        {
            if (!evidence.TryGetValue(s.Name, out e)) evidence[s.Name] = e = new Evidence();
            if (items.Count != slots.Count) { e.Problem ??= $"AOI {s.Name}'s instance data does not match its definition, so its members are not decoded online."; return; }
        }
        else if (items.Count != slots.Count) return;
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].Field is not { } f) continue;
            var member = decorated.Elements().FirstOrDefault(m => m.NameIs(f.Name));
            if (member is null) continue;
            if (f.Shape is AtomicShape && f.Count == 0 && !f.BoolArray)
            {
                if (e is null || member.Attr("Value") is not { } v) continue;
                if (!SameNumber(items[i], v))
                    e.Problem ??= $"AOI {s.Name} keeps its members in controller memory in a different order than its definition lists them, so its members are not decoded online.";
                else if (!IsZero(v)) e.Confirmed++;
            }
            else if (f.Shape is StructShape && f.Count == 0) Collect(f.Shape, items[i], member, evidence);
            else if (f.Shape is StructShape && f.Count > 0)
            {
                var sub = L5kItems(items[i]);
                var elements = member.Elements("Element").ToList();
                for (var j = 0; j < Math.Min(sub.Count, elements.Count); j++) Collect(f.Shape, sub[j], elements[j].Elements().FirstOrDefault(), evidence);
            }
        }
    }

    /// <summary>The top-level items of L5K data such as [3,100,[1,2],'text'].</summary>
    internal static List<string> L5kItems(string l5k)
    {
        var s = l5k.Trim();
        if (s.StartsWith('[') && s.EndsWith(']')) s = s[1..^1];
        var items = new List<string>();
        int depth = 0, start = 0;
        var quoted = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\'' ) quoted = !quoted;
            else if (quoted && c == '$') i++;
            else if (!quoted && c == '[') depth++;
            else if (!quoted && c == ']') depth--;
            else if (!quoted && depth == 0 && c == ',') { items.Add(s[start..i].Trim()); start = i + 1; }
        }
        if (s.Trim().Length > 0) items.Add(s[start..].Trim());
        return items;
    }

    private static bool SameNumber(string a, string b)
    {
        static double? Parse(string s)
        {
            s = s.Trim().Replace("_", "");
            try
            {
                if (s.StartsWith("2#")) return unchecked((int)Convert.ToUInt64(s[2..], 2));
                if (s.StartsWith("8#")) return unchecked((int)Convert.ToUInt64(s[2..], 8));
                if (s.StartsWith("16#")) return unchecked((int)Convert.ToUInt64(s[3..], 16));
            }
            catch (FormatException) { return null; }
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        }
        var (x, y) = (Parse(a), Parse(b));
        return x is null || y is null ? a.Trim() == b.Trim() : Math.Abs(x.Value - y.Value) <= Math.Max(1e-6, Math.Abs(y.Value) * 1e-6);
    }

    private static bool IsZero(string v) => SameNumber(v, "0");

    public static bool IsAtomic(string type) => AtomicSizes.ContainsKey(type);

    public Shape ShapeOf(string type)
    {
        if (_shapes.TryGetValue(type, out var known)) return known;
        _shapes[type] = new OpaqueShape(type); // guards against a type that contains itself
        Shape shape = AtomicSizes.TryGetValue(type, out var size) ? new AtomicShape(type.ToUpperInvariant(), size)
            : _types.TryGetValue(type, out var dt) && dt.Element("Members") is { } members ? FromDataType(dt, members)
            : _aois.TryGetValue(type, out var aoi) && aoi.Name.LocalName == "AddOnInstructionDefinition" ? FromAoi(aoi)
            : new OpaqueShape(type);
        _shapes[type] = shape;
        return shape;
    }

    /// <summary>The bytes a whole tag of this type and these dimensions takes.</summary>
    public int TagSize(string type, IReadOnlyList<int> dims)
    {
        var count = dims.Aggregate(1, (a, b) => a * b);
        if (dims.Count > 0 && type.Equals("BOOL", StringComparison.OrdinalIgnoreCase)) return (count + 31) / 32 * 4;
        return ShapeOf(type).Size * count;
    }

    public static IReadOnlyList<int> ParseDims(string? dims) =>
        string.IsNullOrWhiteSpace(dims) ? [] : dims.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Select(d => int.Parse(d, CultureInfo.InvariantCulture)).ToList();

    // ── building shapes ───────────────────────────────────────────────────────

    private StructShape FromDataType(XElement dt, XElement members)
    {
        var fields = new List<Field>();
        var hosts = new Dictionary<string, Field>(StringComparer.OrdinalIgnoreCase);
        var bits = new List<XElement>();
        int offset = 0, align = 4;
        foreach (var m in members.Elements("Member"))
        {
            var type = m.Attr("DataType") ?? "";
            if (type.Equals("BIT", StringComparison.OrdinalIgnoreCase)) { bits.Add(m); continue; }
            var count = int.TryParse(m.Attr("Dimension"), out var d) ? d : 0;
            var field = Place(m.Attr("Name") ?? "", type, count, m.Attr("Hidden") == "true", ref offset, ref align);
            fields.Add(field);
            hosts[field.Name] = field;
        }
        foreach (var b in bits)
            if (b.Attr("Target") is { } target && hosts.TryGetValue(target, out var host) && int.TryParse(b.Attr("BitNumber"), out var bit))
                fields.Add(new Field(b.Attr("Name") ?? "", host.Shape, host.Offset, 0, b.Attr("Hidden") == "true", bit));
        return new StructShape(dt.Attr("Name")!, AlignUp(offset, align), align, fields,
            string.Equals(dt.Attr("Family"), "StringFamily", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An AOI instance: its BOOL parameters (EnableIn and EnableOut first) and BOOL local tags packed as bits into
    /// leading DINTs, then the other parameters, then the other local tags. InOut parameters take no space.
    /// </summary>
    private StructShape FromAoi(XElement aoi)
    {
        var all = aoi.Elements("Parameters").Elements("Parameter").Where(p => p.Attr("Usage") != "InOut").ToList();
        var parameters = all.Where(p => p.Attr("TagType") != "Alias").ToList();
        var locals = aoi.Elements("LocalTags").Elements("LocalTag").ToList();
        static bool IsBit(XElement e) => string.Equals(e.Attr("DataType"), "BOOL", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(e.Attr("Dimensions"));
        var bitMembers = parameters.Where(IsBit).Concat(locals.Where(IsBit)).ToList();
        var fields = new List<Field>();
        var dint = (AtomicShape)ShapeOf("DINT");
        for (var i = 0; i < bitMembers.Count; i++)
            fields.Add(new Field(bitMembers[i].Attr("Name") ?? "", dint, i / 32 * 4, 0, bitMembers[i].Name.LocalName == "LocalTag", i % 32));
        int offset = (bitMembers.Count + 31) / 32 * 4, align = 4;
        foreach (var e in parameters.Where(p => !IsBit(p)).Concat(locals.Where(l => !IsBit(l))))
        {
            var dims = ParseDims(e.Attr("Dimensions"));
            fields.Add(Place(e.Attr("Name") ?? "", e.Attr("DataType") ?? "", dims.Count == 0 ? 0 : dims.Aggregate(1, (a, b) => a * b),
                e.Name.LocalName == "LocalTag", ref offset, ref align));
        }
        foreach (var alias in all.Where(p => p.Attr("TagType") == "Alias" && p.Attr("AliasFor") is not null))
            fields.Add(new Field(alias.Attr("Name") ?? "", new OpaqueShape("alias"), 0, 0, false, AliasFor: alias.Attr("AliasFor")));
        return new StructShape(aoi.Attr("Name")!, AlignUp(offset, align), align, fields, false);
    }

    private Field Place(string name, string type, int count, bool hidden, ref int offset, ref int align)
    {
        if (type.Equals("BOOL", StringComparison.OrdinalIgnoreCase) && count > 0)
        {
            offset = AlignUp(offset, 4);
            var packed = new Field(name, ShapeOf("BOOL"), offset, count, hidden, BoolArray: true);
            offset += (count + 31) / 32 * 4;
            return packed;
        }
        var shape = ShapeOf(type);
        offset = AlignUp(offset, shape.Align);
        var field = new Field(name, shape, offset, count, hidden);
        offset += shape.Size * Math.Max(count, 1);
        align = Math.Max(align, shape.Align);
        return field;
    }

    private static int AlignUp(int value, int to) => to <= 1 ? value : (value + to - 1) / to * to;

    // ── reading values ────────────────────────────────────────────────────────

    /// <summary>
    /// The value at <paramref name="member"/> (".Speed", "[3]", ".Data[7].0", or "" for the whole tag) of a tag of
    /// <paramref name="type"/> and <paramref name="dims"/> whose bytes are <paramref name="data"/>: a number, a string,
    /// a list or a name → value map. Hidden members are left out.
    /// </summary>
    public object? Read(ReadOnlySpan<byte> data, string type, IReadOnlyList<int> dims, string member, string? tagName = null)
    {
        var at = Locate(type, dims, member, tagName);
        if (at.Bit < 0 && at.Dims.Count == 0 && IsAoi(at.Shape.Name) && AoiDoubt(at.Shape.Name) is { } doubt) throw new LayoutException(doubt);
        var need = at.Bit >= 0 ? at.Offset + at.Shape.Size : at.Offset + ExtentOf(at);
        if (data.Length < need)
            throw new LayoutException($"The controller sent {data.Length} bytes for a {type}{DimText(dims)}; its layout needs {need}. The project may not match the controller.");
        return Decode(data, at);
    }

    /// <summary>Where a member path leads.</summary>
    private sealed record Location(Shape Shape, int Offset, IReadOnlyList<int> Dims, bool BoolArray, int Bit, string Shown);

    private Location Locate(string type, IReadOnlyList<int> dims, string member, string? tagName = null) =>
        Walk(new Location(ShapeOf(type), 0, dims, dims.Count > 0 && type.Equals("BOOL", StringComparison.OrdinalIgnoreCase), -1, tagName ?? ""), member);

    private Location Walk(Location at, string member)
    {
        foreach (Match m in Step().Matches(member.Trim()))
        {
            if (!m.Success) break;
            if (m.Groups["index"].Success)
            {
                var index = m.Groups["index"].Value.Split(',').Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture)).ToList();
                if (at.Dims.Count == 0) throw new LayoutException($"{Show(at)} is not an array.");
                if (index.Count != at.Dims.Count) throw new LayoutException($"{Show(at)} has {at.Dims.Count} dimension(s); give {at.Dims.Count} index(es).");
                var linear = 0;
                for (var i = 0; i < index.Count; i++)
                {
                    if (index[i] < 0 || index[i] >= at.Dims[i]) throw new LayoutException($"{Show(at)}[{string.Join(",", index)}] is out of range ({DimText(at.Dims)}).");
                    linear = linear * at.Dims[i] + index[i];
                }
                var shown = at.Shown + "[" + string.Join(",", index) + "]";
                at = at.BoolArray
                    ? new Location(ShapeOf("DINT"), at.Offset + linear / 32 * 4, [], false, linear % 32, shown)
                    : new Location(at.Shape, at.Offset + linear * at.Shape.Size, [], false, -1, shown);
                continue;
            }
            if (at.Dims.Count > 0) throw new LayoutException($"{Show(at)} is an array; give an index before .{m.Groups["member"].Value}{m.Groups["bit"].Value}.");
            if (at.Bit >= 0) throw new LayoutException($"{Show(at)} is a BOOL.");
            if (m.Groups["bit"].Success)
            {
                var bit = int.Parse(m.Groups["bit"].Value, CultureInfo.InvariantCulture);
                if (at.Shape is not AtomicShape a || a.Name is "REAL" or "LREAL" or "BOOL")
                    throw new LayoutException($"{Show(at)} is not an integer, so .{bit} does not apply.");
                if (bit >= a.Size * 8) throw new LayoutException($"{Show(at)} is a {a.Name}; bit {bit} is out of range.");
                at = new Location(a, at.Offset, [], false, bit, at.Shown + "." + bit);
                continue;
            }
            var name = m.Groups["member"].Value;
            if (at.Shape is not StructShape s)
                throw new LayoutException(at.Shape is OpaqueShape o
                    ? $"The layout of {o.Name} is not in the project, so its members cannot be read online."
                    : $"{Show(at)} is a {at.Shape.Name}, not a structure.");
            if (IsAoi(s.Name) && AoiDoubt(s.Name) is { } doubt) throw new LayoutException(doubt);
            var f = s.Fields.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new LayoutException($"{Show(at)} ({s.Name}) has no member {name}.");
            var path = at.Shown + "." + f.Name;
            if (f.AliasFor is { } target)
            {
                at = Walk(new Location(s, at.Offset, [], false, -1, at.Shown), "." + target) with { Shown = path };
                continue;
            }
            at = f.Bit >= 0 ? new Location(f.Shape, at.Offset + f.Offset, [], false, f.Bit, path)
               : f.BoolArray ? new Location(ShapeOf("BOOL"), at.Offset + f.Offset, [f.Count], true, -1, path)
               : new Location(f.Shape, at.Offset + f.Offset, f.Count > 0 ? [f.Count] : [], false, -1, path);
        }
        var rest = Step().Replace(member.Trim(), "");
        if (rest.Length > 0) throw new LayoutException($"'{member}' is not a member path such as .Speed, [3] or .Data[7].0.");
        return at;
    }

    /// <summary>
    /// Changes one value inside a whole tag's bytes: an atomic member or element, a BOOL bit, or a STRING's text.
    /// Returns the value before and after, as text. The bytes are then written back as the whole tag.
    /// </summary>
    public (string? Before, string After) Write(Span<byte> data, string type, IReadOnlyList<int> dims, string member, string value, string? tagName = null)
    {
        var at = Locate(type, dims, member, tagName);
        var need = at.Bit >= 0 ? at.Offset + at.Shape.Size : at.Offset + ExtentOf(at);
        if (data.Length < need)
            throw new LayoutException($"The controller sent {data.Length} bytes for a {type}{DimText(dims)}; its layout needs {need}. The project may not match the controller.");
        if (at.Dims.Count > 0) throw new LayoutException($"{Show(at)} is an array; write one element at a time, e.g. {Show(at)}[0].");
        var before = Text(Decode(data, at));

        if (at.Bit >= 0)
        {
            var b = L5x.DecoratedEditor.Format("BOOL", "Decimal", value, out var problem) ?? throw new LayoutException($"{Show(at)}: {problem}");
            var word = ReadInteger(data, at.Offset, at.Shape.Size);
            word = b == "1" ? word | (1L << at.Bit) : word & ~(1L << at.Bit);
            WriteInteger(data, at.Offset, at.Shape.Size, word);
        }
        else if (at.Shape is AtomicShape a)
        {
            var text = L5x.DecoratedEditor.Format(a.Name, "Decimal", value, out var problem) ?? throw new LayoutException($"{Show(at)}: {problem}");
            var slot = data[at.Offset..];
            switch (a.Name)
            {
                case "REAL": BinaryPrimitives.WriteSingleLittleEndian(slot, float.Parse(text, CultureInfo.InvariantCulture)); break;
                case "LREAL": BinaryPrimitives.WriteDoubleLittleEndian(slot, double.Parse(text, CultureInfo.InvariantCulture)); break;
                case "BOOL": slot[0] = text == "1" ? (byte)1 : (byte)0; break;
                case "ULINT": BinaryPrimitives.WriteUInt64LittleEndian(slot, ulong.Parse(text, CultureInfo.InvariantCulture)); break;
                default: WriteInteger(data, at.Offset, a.Size, long.Parse(text, CultureInfo.InvariantCulture)); break;
            }
        }
        else if (at.Shape is StructShape { IsString: true } s && StringParts(s) is { } p)
        {
            if (value.Length > p.Data.Count) throw new LayoutException($"{Show(at)} ({s.Name}) holds {p.Data.Count} characters; the text has {value.Length}.");
            if (value.Any(c => c > 126 || (c < 32 && c != '\t' && c != '\n' && c != '\r'))) throw new LayoutException($"{Show(at)}: the text may only hold printable ASCII characters.");
            WriteInteger(data, at.Offset + p.Len.Offset, 4, value.Length);
            var chars = data.Slice(at.Offset + p.Data.Offset, p.Data.Count);
            chars.Clear();
            Encoding.ASCII.GetBytes(value, chars);
        }
        else if (at.Shape is StructShape st)
        {
            var names = st.Fields.Where(f => !f.Hidden).Select(f => f.Name).Take(12);
            throw new LayoutException($"{Show(at)} is a {st.Name} structure; write its members one at a time ({string.Join(", ", names)}{(st.Fields.Count > 12 ? ", …" : "")}).");
        }
        else throw new LayoutException($"The layout of {at.Shape.Name} is not in the project, so {Show(at)} cannot be written online.");

        return (before, Text(Decode(data, at)) ?? "");
    }

    private static string? Text(object? v) => Convert.ToString(v, CultureInfo.InvariantCulture);

    private static void WriteInteger(Span<byte> data, int offset, int size, long value)
    {
        switch (size)
        {
            case 1: data[offset] = unchecked((byte)value); break;
            case 2: BinaryPrimitives.WriteInt16LittleEndian(data[offset..], unchecked((short)value)); break;
            case 4: BinaryPrimitives.WriteInt32LittleEndian(data[offset..], unchecked((int)value)); break;
            default: BinaryPrimitives.WriteInt64LittleEndian(data[offset..], value); break;
        }
    }

    private static int CountOf(IReadOnlyList<int> dims) => dims.Aggregate(1, (a, b) => a * b);

    private static int ExtentOf(Location at) =>
        at.Dims.Count == 0 ? at.Shape.Size
        : at.BoolArray ? (CountOf(at.Dims) + 31) / 32 * 4
        : at.Shape.Size * CountOf(at.Dims);

    private object? Decode(ReadOnlySpan<byte> data, Location at)
    {
        if (at.Bit >= 0) return (ReadInteger(data, at.Offset, at.Shape.Size) >> at.Bit) & 1;
        if (at.Dims.Count > 0)
        {
            var count = CountOf(at.Dims);
            var list = new List<object?>(count);
            for (var i = 0; i < count; i++)
                list.Add(at.BoolArray
                    ? (ReadInteger(data, at.Offset + i / 32 * 4, 4) >> (i % 32)) & 1
                    : DecodeOne(data, at.Shape, at.Offset + i * at.Shape.Size));
            return list;
        }
        return DecodeOne(data, at.Shape, at.Offset);
    }

    private object? DecodeOne(ReadOnlySpan<byte> data, Shape shape, int offset)
    {
        switch (shape)
        {
            case AtomicShape a:
                return a.Name switch
                {
                    "REAL" => (object)Tidy(BinaryPrimitives.ReadSingleLittleEndian(data[offset..])),
                    "LREAL" => (object)BinaryPrimitives.ReadDoubleLittleEndian(data[offset..]),
                    "BOOL" => (object)(data[offset] != 0 ? 1L : 0L),
                    "USINT" => (object)(long)data[offset],
                    "UINT" => (object)(long)BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]),
                    "UDINT" => (object)(long)BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]),
                    "ULINT" => (object)BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]),
                    _ => (object)ReadInteger(data, offset, a.Size),
                };
            case StructShape { IsString: true } s when StringParts(s) is { } p:
            {
                var len = (int)Math.Clamp(ReadInteger(data, offset + p.Len.Offset, 4), 0, p.Data.Count);
                return Encoding.Latin1.GetString(data.Slice(offset + p.Data.Offset, len));
            }
            case StructShape s:
            {
                if (IsAoi(s.Name) && AoiDoubt(s.Name) is { } doubt) return "(not decoded: " + doubt + ")";
                var map = new Dictionary<string, object?>();
                foreach (var f in s.Fields.Where(f => !f.Hidden))
                    map[f.Name] = f.AliasFor is { } alias ? Decode(data, Walk(new Location(s, offset, [], false, -1, ""), "." + alias))
                        : f.Bit >= 0 ? (ReadInteger(data, offset + f.Offset, f.Shape.Size) >> f.Bit) & 1
                        : f.BoolArray ? Decode(data, new Location(f.Shape, offset + f.Offset, [f.Count], true, -1, f.Name))
                        : f.Count > 0 ? Decode(data, new Location(f.Shape, offset + f.Offset, [f.Count], false, -1, f.Name))
                        : DecodeOne(data, f.Shape, offset + f.Offset);
                return map;
            }
            default:
                return null;
        }
    }

    private static (Field Len, Field Data)? StringParts(StructShape s)
    {
        var len = s.Fields.FirstOrDefault(f => f.Name.Equals("LEN", StringComparison.OrdinalIgnoreCase));
        var data = s.Fields.FirstOrDefault(f => f.Name.Equals("DATA", StringComparison.OrdinalIgnoreCase));
        return len is not null && data is not null ? (len, data) : null;
    }

    /// <summary>A signed little-endian integer of 1, 2, 4 or 8 bytes.</summary>
    private static long ReadInteger(ReadOnlySpan<byte> data, int offset, int size) => size switch
    {
        1 => (sbyte)data[offset],
        2 => BinaryPrimitives.ReadInt16LittleEndian(data[offset..]),
        4 => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]),
        _ => BinaryPrimitives.ReadInt64LittleEndian(data[offset..]),
    };

    /// <summary>A REAL as the shortest decimal that reads back to the same float (12.5, not 12.500000476837158).</summary>
    private static double Tidy(float f) => double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static string Show(Location at) => at.Shown.Length == 0 ? "The tag" : at.Shown.TrimStart('.');
    private static string DimText(IReadOnlyList<int> dims) => dims.Count == 0 ? "" : "[" + string.Join(",", dims) + "]";

    [GeneratedRegex(@"\G(?:\.(?<bit>\d+)|\.?(?<member>[A-Za-z_][A-Za-z0-9_]*)|\[(?<index>\s*\d+\s*(?:,\s*\d+\s*){0,2})\])")]
    private static partial Regex Step();
}

public sealed class LayoutException(string message) : Exception(message);
