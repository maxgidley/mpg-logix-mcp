using System.Globalization;
using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Logic;
using MpgLogix.Core.Structure;

namespace MpgLogix.Core.Aoi;

/// <summary>A parameter of an Add-On Instruction.</summary>
/// <param name="Usage">Input, Output or InOut. Input and Output parameters hold one atomic value (BOOL, DINT, REAL ...);
/// structures and arrays are passed InOut.</param>
/// <param name="Required">Must be given on every call (InOut always is). Default false for Input/Output.</param>
/// <param name="Visible">Shown on the instruction in ladder. Default: same as Required.</param>
/// <param name="Default">Initial value for an Input or Output, e.g. 0, 1, 2.5.</param>
/// <param name="Dimensions">Array size, InOut only.</param>
public sealed record AoiParameterSpec(string Name, string DataType, string Usage = "Input", bool? Required = null, bool? Visible = null,
                                      string? Description = null, string? Default = null, string? Dimensions = null);

/// <summary>A local tag of an Add-On Instruction: internal storage, any data type.</summary>
public sealed record AoiLocalSpec(string Name, string DataType, string? Dimensions = null, string? Description = null, string? Default = null);

/// <summary>A new Add-On Instruction.</summary>
/// <param name="Language">Logic routine language: RLL (ladder) or ST.</param>
public sealed record AoiSpec(
    string Name, string? Description, IReadOnlyList<AoiParameterSpec> Parameters, IReadOnlyList<AoiLocalSpec> LocalTags,
    string Language = "RLL", IReadOnlyList<RungSpec>? Rungs = null, IReadOnlyList<string>? StLines = null,
    string Revision = "1.0", string? Vendor = null, string? RevisionNote = null);

/// <summary>Changes to an existing Add-On Instruction. Null or empty means "leave as is".</summary>
/// <param name="SetParameters">Parameters to add, or to replace when one of that name exists (it keeps its place).</param>
/// <param name="SetLocalTags">Local tags to add or replace.</param>
/// <param name="Rungs">New ladder logic for the Logic routine, replacing all of it.</param>
/// <param name="StLines">New structured text for the Logic routine, replacing all of it.</param>
public sealed record AoiChanges(
    string? Description = null, string? Revision = null, string? RevisionNote = null,
    IReadOnlyList<AoiParameterSpec>? SetParameters = null, IReadOnlyList<string>? RemoveParameters = null,
    IReadOnlyList<AoiLocalSpec>? SetLocalTags = null, IReadOnlyList<string>? RemoveLocalTags = null,
    IReadOnlyList<RungSpec>? Rungs = null, IReadOnlyList<string>? StLines = null);

public sealed record AoiResult(XElement? Definition, IReadOnlyList<string> Changes, string? Problem)
{
    public bool Ok => Problem is null;
}

/// <summary>
/// Builds and edits <c>AddOnInstructionDefinition</c> elements. An AOI is imported as one unit, so an edit rewrites
/// the whole definition: the existing element is copied, changed, checked, and imported over the old one.
/// </summary>
public static class AoiDefinitions
{
    private static readonly HashSet<string> Atomic = new(StringComparer.OrdinalIgnoreCase)
        { "BOOL", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "REAL", "LREAL" };
    private static readonly string[] Usages = ["Input", "Output", "InOut"];
    private static readonly string[] Reserved = ["EnableIn", "EnableOut"];

    public static AoiResult Create(AoiSpec spec)
    {
        if (!LogixNames.IsValid(spec.Name)) return Fail($"'{spec.Name}' is not a valid AOI name. {LogixNames.Rule}");
        if (!IsRevision(spec.Revision)) return Fail($"Revision '{spec.Revision}' must look like 1.0 (major.minor).");
        if (spec.Description is { Length: > 512 }) return Fail("The description is longer than 512 characters.");

        var aoi = new XElement("AddOnInstructionDefinition",
            new XAttribute("Name", spec.Name), new XAttribute("Revision", spec.Revision.Trim()),
            spec.Vendor is { Length: > 0 } v ? new XAttribute("Vendor", v) : null,
            new XAttribute("ExecutePrescan", "false"), new XAttribute("ExecutePostscan", "false"), new XAttribute("ExecuteEnableInFalse", "false"),
            spec.Description is { Length: > 0 } d ? new XElement("Description", new XCData(d)) : null,
            spec.RevisionNote is { Length: > 0 } n ? new XElement("RevisionNote", new XCData(n)) : null,
            new XElement("Parameters", SystemParameter("EnableIn", "Input", "Enable Input - System Defined Parameter"),
                                       SystemParameter("EnableOut", "Output", "Enable Output - System Defined Parameter")),
            new XElement("LocalTags"),
            new XElement("Routines", Logic(spec.Language, spec.Rungs ?? [], spec.StLines ?? [], out var langProblem)));
        if (langProblem is not null) return Fail(langProblem);

        var changes = new AoiChanges(SetParameters: spec.Parameters, SetLocalTags: spec.LocalTags);
        return Apply(aoi, changes, creating: true);
    }

    /// <summary>Applies <paramref name="changes"/> to a copy of <paramref name="existing"/>, then checks the result.</summary>
    public static AoiResult Edit(XElement existing, AoiChanges changes) => Apply(new XElement(existing), changes, creating: false);

    private static AoiResult Apply(XElement aoi, AoiChanges c, bool creating)
    {
        if (aoi.Name.LocalName == "EncodedData" || aoi.Element("EncodedData") is not null)
            return Fail($"{aoi.Attr("Name")} is source-protected; its definition cannot be read or changed.");
        var name = aoi.Attr("Name")!;
        var log = new List<string>();

        if (c.Description is not null) { SetText(aoi, "Description", c.Description, before: ["RevisionNote", "AdditionalHelpText", "Parameters"]); log.Add("description"); }
        if (c.Revision is not null)
        {
            if (!IsRevision(c.Revision)) return Fail($"Revision '{c.Revision}' must look like 1.0 (major.minor).");
            aoi.SetAttributeValue("Revision", c.Revision.Trim());
            log.Add($"revision {c.Revision.Trim()}");
        }
        if (c.RevisionNote is not null) { SetText(aoi, "RevisionNote", c.RevisionNote, before: ["AdditionalHelpText", "Parameters"]); log.Add("revision note"); }

        var parameters = aoi.Element("Parameters") ?? Insert(aoi, new XElement("Parameters"), before: ["LocalTags", "Routines"]);
        var locals = aoi.Element("LocalTags") ?? Insert(aoi, new XElement("LocalTags"), before: ["Routines"]);

        foreach (var r in c.RemoveParameters ?? [])
        {
            if (Reserved.Contains(r, StringComparer.OrdinalIgnoreCase)) return Fail($"{r} is a system parameter and cannot be removed.");
            var p = parameters.Elements("Parameter").FirstOrDefault(x => x.NameIs(r));
            if (p is null) return Fail($"{name} has no parameter {r}.");
            p.Remove();
            log.Add($"removed parameter {r}");
        }
        foreach (var r in c.RemoveLocalTags ?? [])
        {
            var t = locals.Elements("LocalTag").FirstOrDefault(x => x.NameIs(r));
            if (t is null) return Fail($"{name} has no local tag {r}.");
            t.Remove();
            log.Add($"removed local tag {r}");
        }
        foreach (var p in c.SetParameters ?? [])
        {
            if (CheckParameter(p) is { } problem) return Fail(problem);
            var element = Parameter(p);
            var old = parameters.Elements("Parameter").FirstOrDefault(x => x.NameIs(p.Name));
            if (old is not null) { old.ReplaceWith(element); log.Add($"changed parameter {p.Name}"); }
            else { parameters.Add(element); if (!creating) log.Add($"added {p.Usage.ToLowerInvariant()} parameter {p.Name}"); }
        }
        foreach (var l in c.SetLocalTags ?? [])
        {
            if (CheckLocal(l) is { } problem) return Fail(problem);
            var element = Local(l);
            var old = locals.Elements("LocalTag").FirstOrDefault(x => x.NameIs(l.Name));
            if (old is not null) { old.ReplaceWith(element); log.Add($"changed local tag {l.Name}"); }
            else { locals.Add(element); if (!creating) log.Add($"added local tag {l.Name}"); }
        }

        if (c.Rungs is not null || c.StLines is not null)
        {
            if (c.Rungs is not null && c.StLines is not null) return Fail("Give rungs or stLines, not both.");
            var routines = aoi.Element("Routines") ?? Insert(aoi, new XElement("Routines"), before: ["Dependencies"]);
            var logic = routines.Elements("Routine").FirstOrDefault(r => r.NameIs("Logic"));
            var lang = c.Rungs is not null ? "RLL" : "ST";
            var fresh = Logic(lang, c.Rungs ?? [], c.StLines ?? [], out var problem);
            if (problem is not null) return Fail(problem);
            if (logic is null) routines.AddFirst(fresh); else logic.ReplaceWith(fresh);
            if (!creating) log.Add($"replaced the Logic routine ({(lang == "RLL" ? $"{c.Rungs!.Count} rung(s)" : $"{c.StLines!.Count} line(s) of ST")})");
        }

        // The whole definition must hang together: unique names, and logic that uses only its own parameters and local tags.
        var names = Members(aoi);
        var dup = names.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) return Fail($"{dup.Key} is used for more than one parameter or local tag.");
        if (LogicProblems(aoi) is { Count: > 0 } logicProblems)
            return Fail($"The logic of {name} would not verify: {string.Join(" | ", logicProblems)}.");

        if (creating)
            log.Add($"{parameters.Elements("Parameter").Count() - 2} parameter(s), {locals.Elements("LocalTag").Count()} local tag(s)");
        return new AoiResult(aoi, log, null);
    }

    /// <summary>
    /// What a call to the AOI must list after the instance tag: every required parameter, in order.
    /// Changing it breaks the rungs that call the AOI.
    /// </summary>
    public static IReadOnlyList<string> CallSignature(XElement aoi) =>
        aoi.Element("Parameters")?.Elements("Parameter")
            .Where(p => p.BoolAttr("Required") || p.Attr("Usage") == "InOut")
            .Select(p => $"{p.Attr("Name")}:{p.Attr("DataType")}{(p.Attr("Dimensions") is { } d ? $"[{d}]" : "")}:{p.Attr("Usage")}")
            .ToList() ?? [];

    /// <summary>Rungs whose text names references in the AOI's own routines that are not its parameters or local tags.</summary>
    public static List<string> LogicProblems(XElement aoi, ISet<string>? projectAois = null)
    {
        var scope = new RungScope(
            new HashSet<string>(Members(aoi), StringComparer.OrdinalIgnoreCase),
            projectAois ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(aoi.Element("Routines")?.Elements("Routine").Select(r => r.Attr("Name")).OfType<string>() ?? [], StringComparer.OrdinalIgnoreCase));
        var problems = new List<string>();
        foreach (var routine in aoi.Element("Routines")?.Elements("Routine") ?? [])
            foreach (var rung in routine.Element("RLLContent")?.Elements("Rung") ?? [])
            {
                if (rung.Element("Text") is not { } text) continue;
                var check = RungChecker.Check(text.CData(), scope);
                // Inside an AOI, an unknown instruction name may be another AOI we were not told about; only judge tags.
                var parts = new List<string>();
                if (check.SyntaxProblem is not null) parts.Add(check.SyntaxProblem);
                if (check.UnknownTags.Count > 0) parts.Add("not a parameter or local tag: " + string.Join(", ", check.UnknownTags));
                if (projectAois is not null && check.UnknownInstructions.Count > 0) parts.Add("unknown instruction(s) " + string.Join(", ", check.UnknownInstructions));
                if (parts.Count > 0) problems.Add($"{routine.Attr("Name")} rung {rung.Attr("Number")}: {string.Join("; ", parts)}");
            }
        return problems.Take(10).ToList();
    }

    /// <summary>An import file holding just <paramref name="aoi"/>, with the project's schema and software revision.</summary>
    public static XDocument Document(XElement projectRoot, string controller, XElement aoi) =>
        new(new XElement("RSLogix5000Content",
            new XAttribute("SchemaRevision", projectRoot.Attr("SchemaRevision") ?? "1.0"),
            new XAttribute("SoftwareRevision", projectRoot.Attr("SoftwareRevision") ?? ""),
            new XAttribute("TargetName", aoi.Attr("Name")!), new XAttribute("TargetType", "AddOnInstructionDefinition"),
            new XAttribute("TargetRevision", aoi.Attr("Revision") ?? "1.0"), new XAttribute("ContainsContext", "true"),
            new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", controller),
                new XElement("AddOnInstructionDefinitions", new XAttribute("Use", "Context"),
                    new XElement(aoi.Name, new XAttribute("Use", "Target"), aoi.Attributes().Where(a => a.Name != "Use"), aoi.Nodes())))));

    /// <summary>Parameter and local tag names, including EnableIn and EnableOut.</summary>
    public static List<string> Members(XElement aoi) =>
        (aoi.Element("Parameters")?.Elements("Parameter") ?? []).Concat(aoi.Element("LocalTags")?.Elements("LocalTag") ?? [])
            .Select(e => e.Attr("Name")).OfType<string>().ToList();

    // ── checks ────────────────────────────────────────────────────────────────

    internal static string? CheckParameter(AoiParameterSpec p)
    {
        if (!LogixNames.IsValid(p.Name)) return $"'{p.Name}' is not a valid parameter name. {LogixNames.Rule}";
        if (Reserved.Contains(p.Name, StringComparer.OrdinalIgnoreCase)) return $"{p.Name} is a system parameter; it is always there.";
        if (!Fragments.TypeName().IsMatch(p.DataType.Trim())) return $"Parameter {p.Name} needs a data type such as BOOL, DINT, REAL or a UDT name.";
        var usage = Usages.FirstOrDefault(u => u.Equals(p.Usage.Trim(), StringComparison.OrdinalIgnoreCase));
        if (usage is null) return $"Parameter {p.Name}: usage must be Input, Output or InOut.";
        if (usage != "InOut")
        {
            if (!Atomic.Contains(p.DataType.Trim()))
                return $"Parameter {p.Name}: an {usage} parameter holds one value (BOOL, DINT, REAL ...); pass {p.DataType} as InOut.";
            if (p.Dimensions is not null) return $"Parameter {p.Name}: arrays are passed as InOut parameters.";
            if (p.Default is not null && DefaultValue(p.DataType, p.Default) is null)
                return $"Parameter {p.Name}: default '{p.Default}' is not a {p.DataType.ToUpperInvariant()} value.";
            if (p.Required == true && p.Visible == false) return $"Parameter {p.Name}: a required parameter is always visible.";
        }
        else
        {
            if (p.Required == false) return $"Parameter {p.Name}: InOut parameters are always required.";
            if (p.Default is not null) return $"Parameter {p.Name}: InOut parameters take no default; they point at the caller's tag.";
            if (p.Dimensions is not null && Fragments.ParseDims(p.Dimensions) is not { Length: 1 })
                return $"Parameter {p.Name}: dimensions must be one positive whole number.";
        }
        return p.Description is { Length: > 512 } ? $"Parameter {p.Name}: description longer than 512 characters." : null;
    }

    internal static string? CheckLocal(AoiLocalSpec l)
    {
        if (!LogixNames.IsValid(l.Name)) return $"'{l.Name}' is not a valid local tag name. {LogixNames.Rule}";
        if (Reserved.Contains(l.Name, StringComparer.OrdinalIgnoreCase)) return $"{l.Name} is a system parameter name.";
        if (!Fragments.TypeName().IsMatch(l.DataType.Trim())) return $"Local tag {l.Name} needs a data type.";
        if (l.Dimensions is not null && Fragments.ParseDims(l.Dimensions) is null) return $"Local tag {l.Name}: dimensions must be one to three positive whole numbers.";
        if (l.Default is not null && (l.Dimensions is not null || !Atomic.Contains(l.DataType.Trim()) || DefaultValue(l.DataType, l.Default) is null))
            return $"Local tag {l.Name}: a default is only for a single BOOL, integer or REAL value.";
        return null;
    }

    // ── elements ──────────────────────────────────────────────────────────────

    internal static XElement Parameter(AoiParameterSpec p)
    {
        var type = p.DataType.Trim();
        var usage = Usages.First(u => u.Equals(p.Usage.Trim(), StringComparison.OrdinalIgnoreCase));
        var required = usage == "InOut" || (p.Required ?? false);
        var visible = required || (p.Visible ?? false);
        var e = new XElement("Parameter", new XAttribute("Name", p.Name), new XAttribute("TagType", "Base"), new XAttribute("DataType", type));
        if (usage == "InOut" && Fragments.ParseDims(p.Dimensions) is { } dims) e.Add(new XAttribute("Dimensions", dims[0]));
        e.Add(new XAttribute("Usage", usage));
        if (Fragments.RadixFor(type) is { } radix) e.Add(new XAttribute("Radix", radix));
        e.Add(new XAttribute("Required", required ? "true" : "false"), new XAttribute("Visible", visible ? "true" : "false"));
        e.Add(usage == "InOut" ? new XAttribute("Constant", "false") : new XAttribute("ExternalAccess", usage == "Output" ? "Read Only" : "Read/Write"));
        if (p.Description is { Length: > 0 } d) e.Add(new XElement("Description", new XCData(d)));
        if (usage != "InOut" && p.Default is { } def)
            e.Add(new XElement("DefaultData", new XAttribute("Format", "L5K"), new XCData(DefaultValue(type, def)!)));
        return e;
    }

    internal static XElement Local(AoiLocalSpec l)
    {
        var type = l.DataType.Trim();
        var e = new XElement("LocalTag", new XAttribute("Name", l.Name), new XAttribute("DataType", type));
        if (Fragments.ParseDims(l.Dimensions) is { } dims) e.Add(new XAttribute("Dimensions", string.Join(" ", dims)));
        if (Fragments.RadixFor(type) is { } radix) e.Add(new XAttribute("Radix", radix));
        e.Add(new XAttribute("ExternalAccess", "Read/Write"));
        if (l.Description is { Length: > 0 } d) e.Add(new XElement("Description", new XCData(d)));
        if (l.Default is { } def) e.Add(new XElement("DefaultData", new XAttribute("Format", "L5K"), new XCData(DefaultValue(type, def)!)));
        return e;
    }

    private static XElement SystemParameter(string name, string usage, string description) =>
        new("Parameter", new XAttribute("Name", name), new XAttribute("TagType", "Base"), new XAttribute("DataType", "BOOL"),
            new XAttribute("Usage", usage), new XAttribute("Radix", "Decimal"), new XAttribute("Required", "false"),
            new XAttribute("Visible", "false"), new XAttribute("ExternalAccess", "Read Only"),
            new XElement("Description", new XCData(description)));

    private static XElement Logic(string language, IReadOnlyList<RungSpec> rungs, IReadOnlyList<string> lines, out string? problem)
    {
        problem = null;
        var lang = language.Trim().ToUpperInvariant().Replace(" ", "") switch
        {
            "RLL" or "LADDER" => "RLL",
            "ST" or "STRUCTUREDTEXT" => "ST",
            _ => null,
        };
        if (lang is null) { problem = $"language '{language}' is not supported; use RLL or ST."; return new XElement("Routine"); }
        if (lang == "RLL" && lines.Count > 0) problem = "stLines are for an ST routine; give rungs for ladder.";
        if (lang == "ST" && rungs.Count > 0) problem = "rungs are for a ladder routine; give stLines for ST.";
        if (rungs.Any(r => string.IsNullOrWhiteSpace(r.Text))) problem = "Every rung needs text.";
        return lang == "RLL"
            ? new XElement("Routine", new XAttribute("Name", "Logic"), new XAttribute("Type", "RLL"), new XElement("RLLContent", Fragments.Rungs(rungs)))
            : new XElement("Routine", new XAttribute("Name", "Logic"), new XAttribute("Type", "ST"),
                new XElement("STContent", (lines.Count == 0 ? [""] : lines).Select((l, i) => new XElement("Line", new XAttribute("Number", i), new XCData(l)))));
    }

    /// <summary>A default value written the way L5K writes it; null when it is not a value of that type.</summary>
    internal static string? DefaultValue(string type, string value)
    {
        var v = value.Trim();
        var t = type.Trim().ToUpperInvariant();
        if (t == "BOOL")
            return v.ToLowerInvariant() switch { "1" or "true" or "on" => "1", "0" or "false" or "off" => "0", _ => null };
        if (t is "REAL" or "LREAL")
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                ? d.ToString("0.00000000e+000", CultureInfo.InvariantCulture) : null;
        var (min, max) = IntegerRange(t);
        return decimal.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n.ToString(CultureInfo.InvariantCulture) : null;
    }

    private static (decimal Min, decimal Max) IntegerRange(string type) => type switch
    {
        "SINT" => (sbyte.MinValue, sbyte.MaxValue),
        "INT" => (short.MinValue, short.MaxValue),
        "DINT" => (int.MinValue, int.MaxValue),
        "LINT" => (long.MinValue, long.MaxValue),
        "USINT" => (0m, byte.MaxValue),
        "UINT" => (0m, ushort.MaxValue),
        "UDINT" => (0m, uint.MaxValue),
        "ULINT" => (0m, ulong.MaxValue),
        _ => (1m, 0m), // not an integer type: nothing fits
    };

    private static bool IsRevision(string r) =>
        r.Trim().Split('.') is [var major, var minor] && ushort.TryParse(major, out _) && ushort.TryParse(minor, out _);

    private static void SetText(XElement aoi, string element, string text, string[] before)
    {
        aoi.Element(element)?.Remove();
        if (text.Length > 0) Insert(aoi, new XElement(element, new XCData(text)), before);
    }

    private static XElement Insert(XElement parent, XElement child, string[] before)
    {
        var next = parent.Elements().FirstOrDefault(e => before.Contains(e.Name.LocalName));
        if (next is null) parent.Add(child); else next.AddBeforeSelf(child);
        return child;
    }

    private static AoiResult Fail(string why) => new(null, [], why + " Nothing was changed.");
}
