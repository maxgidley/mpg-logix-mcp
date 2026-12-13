using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

// ── Result shapes ─────────────────────────────────────────────────────────────

public sealed record ControllerInfo(
    string Name, string? ProcessorType, string? Revision, string? CommPath,
    string? SoftwareRevision, string? Description, string? LastModified);

public sealed record TaskInfo(
    string Name, string? Type, double? RateMs, int? Priority, double? WatchdogMs,
    bool Inhibited, IReadOnlyList<string> Programs);

public sealed record RoutineInfo(string Name, string? Type, int? Rungs, int? Lines, bool Protected, string? Description);

public sealed record ProgramInfo(
    string Name, string? Task, string? MainRoutine, string? FaultRoutine, bool Disabled,
    string? Class, int Tags, IReadOnlyList<RoutineInfo> Routines, string? Description);

public sealed record ProjectSummary(
    ControllerInfo Controller,
    int ControllerTags, int ProgramTags, int DataTypes, int AddOnInstructions, int Modules,
    IReadOnlyList<TaskInfo> Tasks,
    IReadOnlyList<ProgramInfo> Programs,
    IReadOnlyList<string> UnscheduledPrograms);

public sealed record RungInfo(int Number, string? Type, string? Text, string? Comment);

public sealed record StLine(int Number, string Text);

public sealed record RoutineContent(
    string Container, string Routine, string? Type, string? Description,
    int Total, int Offset, IReadOnlyList<RungInfo>? Rungs, IReadOnlyList<StLine>? Lines,
    string? Note);

public sealed record TagInfo(
    string Name, string Scope, string? TagType, string? DataType, string? Dimensions,
    string? AliasFor, string? ExternalAccess, bool Constant, string? Description, string? Value);

public sealed record TagList(int Total, int Offset, IReadOnlyList<TagInfo> Tags);

public sealed record TagDetail(TagInfo Tag, object? Data);

public sealed record DataTypeInfo(string Name, string? Family, string? Class, int Members, string? Description);

public sealed record DataTypeMemberInfo(
    string Name, string? DataType, int? Dimension, string? Radix, string? ExternalAccess,
    int? BitNumber, string? Description);

public sealed record DataTypeDetail(
    string Name, string? Family, string? Class, string? Description,
    IReadOnlyList<DataTypeMemberInfo> Members);

public sealed record AoiInfo(string Name, string? Revision, string? Vendor, int Parameters, bool Protected, string? Description);

public sealed record AoiParameterInfo(
    string Name, string? Usage, string? DataType, string? Dimensions, bool Required, bool Visible,
    string? ExternalAccess, string? TagType, string? AliasFor, string? Default, string? Description);

public sealed record AoiLocalTagInfo(string Name, string? DataType, string? Dimensions, string? ExternalAccess, string? Default, string? Description);

public sealed record AoiDetail(
    string Name, string? Revision, string? RevisionNote, string? Vendor, string? Description, bool Protected,
    IReadOnlyList<AoiParameterInfo> Parameters, IReadOnlyList<AoiLocalTagInfo> LocalTags,
    IReadOnlyList<RoutineContent> Routines);

public sealed record ModuleInfo(
    string Name, string? CatalogNumber, string? Revision, string? Parent, int? ParentPort,
    string? Address, string? PortType, int? ChassisSize, bool Inhibited, bool MajorFaultOnConnectionLoss,
    string? TagPrefix, string? Description, int Depth);

/// <summary>A lookup the caller asked for that the project does not have.</summary>
public sealed class ProjectLookupException(string message) : Exception(message);

/// <summary>
/// Read-only views of a full-project L5X export (Logix Designer "detailed" format).
/// All name matching is case-insensitive, as in Logix Designer.
/// </summary>
public sealed class ProjectReader
{
    private readonly XElement _root;
    private readonly XElement _controller;

    public ProjectReader(XDocument document)
    {
        _root = document.Root ?? throw new ArgumentException("The L5X file is empty.");
        if (_root.Name.LocalName != "RSLogix5000Content")
            throw new ArgumentException("Not an L5X file: the root element is <" + _root.Name.LocalName + ">.");
        _controller = _root.Element("Controller") ?? throw new ArgumentException("The L5X file has no <Controller> element.");
        if (!string.Equals(_root.Attr("TargetType"), "Controller", StringComparison.OrdinalIgnoreCase))
            Partial = _root.Attr("TargetType") ?? "unknown";
    }

    /// <summary>The export's <c>TargetType</c> when it is not a full project (e.g. <c>Routine</c>); null for a full project.</summary>
    public string? Partial { get; }

    public XElement Root => _root;
    public XElement Controller => _controller;

    private IEnumerable<XElement> Programs => _controller.Elements("Programs").Elements("Program");
    private IEnumerable<XElement> Tasks => _controller.Elements("Tasks").Elements("Task");
    private IEnumerable<XElement> ControllerTags => _controller.Elements("Tags").Elements("Tag");
    private IEnumerable<XElement> DataTypes => _controller.Elements("DataTypes").Elements("DataType");
    // A source-protected AOI is stored as <EncodedData EncodedType="AddOnInstructionDefinition">; its parameters stay readable.
    private IEnumerable<XElement> Aois => _controller.Elements("AddOnInstructionDefinitions").Elements()
        .Where(e => e.Name.LocalName == "AddOnInstructionDefinition" || IsEncoded(e, "AddOnInstructionDefinition"));

    /// <summary>A program's routines, including source-protected ones stored as EncodedData.</summary>
    private static IEnumerable<XElement> RoutinesOf(XElement program) =>
        program.Elements("Routines").Elements().Where(e => e.Name.LocalName == "Routine" || IsEncoded(e, "Routine"));

    private static bool IsEncoded(XElement e, string type) =>
        e.Name.LocalName == "EncodedData" && string.Equals(e.Attr("EncodedType"), type, StringComparison.Ordinal);
    private IEnumerable<XElement> Modules => _controller.Elements("Modules").Elements("Module");

    // ── Summary ───────────────────────────────────────────────────────────────

    public ControllerInfo ControllerInfo() => new(
        Name: _controller.Attr("Name") ?? "",
        ProcessorType: _controller.Attr("ProcessorType"),
        Revision: _controller.Attr("MajorRev") is { } maj ? maj + "." + (_controller.Attr("MinorRev") ?? "0") : null,
        CommPath: _controller.Attr("CommPath"),
        SoftwareRevision: _root.Attr("SoftwareRevision"),
        Description: _controller.ChildText("Description"),
        LastModified: _controller.Attr("LastModifiedDate"));

    public ProjectSummary Summary()
    {
        var taskOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tasks = new List<TaskInfo>();
        foreach (var t in Tasks)
        {
            var progs = t.Elements("ScheduledPrograms").Elements("ScheduledProgram")
                         .Select(p => p.Attr("Name")).OfType<string>().ToList();
            foreach (var p in progs) taskOf.TryAdd(p, t.Attr("Name") ?? "");
            tasks.Add(new TaskInfo(
                t.Attr("Name") ?? "", t.Attr("Type"), Number(t.Attr("Rate")), t.IntAttr("Priority"),
                Number(t.Attr("Watchdog")), t.BoolAttr("InhibitTask"), progs));
        }

        var programs = Programs.Select(p => new ProgramInfo(
            Name: p.Attr("Name") ?? "",
            Task: taskOf.GetValueOrDefault(p.Attr("Name") ?? ""),
            MainRoutine: p.Attr("MainRoutineName"),
            FaultRoutine: p.Attr("FaultRoutineName"),
            Disabled: p.BoolAttr("Disabled"),
            Class: p.Attr("Class"),
            Tags: p.Elements("Tags").Elements("Tag").Count(),
            Routines: RoutinesOf(p).Select(RoutineSummary).ToList(),
            Description: p.ChildText("Description"))).ToList();

        return new ProjectSummary(
            ControllerInfo(),
            ControllerTags: ControllerTags.Count(),
            ProgramTags: programs.Sum(p => p.Tags),
            DataTypes: DataTypes.Count(IsUserType),
            AddOnInstructions: Aois.Count(),
            Modules: Modules.Count(),
            Tasks: tasks,
            Programs: programs,
            UnscheduledPrograms: programs.Where(p => p.Task is null).Select(p => p.Name).ToList());
    }

    private static RoutineInfo RoutineSummary(XElement r)
    {
        var type = r.Attr("Type");
        return new RoutineInfo(
            r.Attr("Name") ?? "", type,
            Rungs: type == "RLL" ? r.Elements("RLLContent").Elements("Rung").Count() : null,
            Lines: type == "ST" ? r.Elements("STContent").Elements("Line").Count() : null,
            Protected: IsProtected(r),
            Description: r.ChildText("Description"));
    }

    private static bool IsProtected(XElement e) => e.Name.LocalName == "EncodedData" || e.Element("EncodedData") is not null;

    private static double? Number(string? s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    // ── Routines ──────────────────────────────────────────────────────────────

    /// <summary>The content of a program routine, a page of rungs or lines at a time.</summary>
    public RoutineContent Routine(string program, string routine, int offset = 0, int limit = 100)
    {
        var p = Programs.FirstOrDefault(x => x.NameIs(program))
                ?? throw new ProjectLookupException($"No program '{program}'. Programs: {Names(Programs)}.");
        var r = RoutinesOf(p).FirstOrDefault(x => x.NameIs(routine))
                ?? throw new ProjectLookupException($"Program '{p.Attr("Name")}' has no routine '{routine}'. Routines: {Names(RoutinesOf(p))}.");
        return Content(p.Attr("Name") ?? program, r, offset, limit);
    }

    internal static RoutineContent Content(string container, XElement r, int offset, int limit)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 1000);
        var name = r.Attr("Name") ?? "";
        var type = r.Attr("Type");
        var desc = r.ChildText("Description");

        if (IsProtected(r))
            return new(container, name, type, desc, 0, 0, null, null, "This routine is source-protected; its logic cannot be read.");

        switch (type)
        {
            case "RLL":
            {
                var all = r.Elements("RLLContent").Elements("Rung").ToList();
                var page = all.Skip(offset).Take(limit).Select(g => new RungInfo(
                    g.IntAttr("Number") ?? 0, g.Attr("Type"), L5xText.Clean(g.Element("Text")?.Value), g.ChildText("Comment"))).ToList();
                return new(container, name, type, desc, all.Count, offset, page, null, PageNote(all.Count, offset, page.Count, "rungs"));
            }
            case "ST":
            {
                var all = r.Elements("STContent").Elements("Line").ToList();
                var page = all.Skip(offset).Take(limit).Select(l => new StLine(l.IntAttr("Number") ?? 0, l.CData())).ToList();
                return new(container, name, type, desc, all.Count, offset, null, page, PageNote(all.Count, offset, page.Count, "lines"));
            }
            default:
                return new(container, name, type, desc, 0, 0, null, null,
                    $"{type} routines are not shown as text yet; only ladder (RLL) and structured text (ST) are.");
        }
    }

    private static string? PageNote(int total, int offset, int shown, string what) =>
        offset + shown < total ? $"Showing {what} {offset}–{offset + shown - 1} of {total}; call again with offset={offset + shown} for more." : null;

    // ── Tags ──────────────────────────────────────────────────────────────────

    /// <summary>All tags with their scope (<c>Controller</c> or the program name).</summary>
    private IEnumerable<(XElement Tag, string Scope)> AllTags() =>
        ControllerTags.Select(t => (t, "Controller"))
            .Concat(Programs.SelectMany(p => p.Elements("Tags").Elements("Tag").Select(t => (t, p.Attr("Name") ?? ""))));

    /// <summary>
    /// Finds tags. <paramref name="scope"/>: null for every scope, <c>Controller</c>, or a program name.
    /// <paramref name="name"/>: a substring, or a pattern with <c>*</c> and <c>?</c>. <paramref name="dataType"/>: exact type name.
    /// </summary>
    public TagList FindTags(string? scope = null, string? name = null, string? dataType = null, string? description = null,
                            int offset = 0, int limit = 200)
    {
        if (scope is not null && !scope.Equals("Controller", StringComparison.OrdinalIgnoreCase) && !Programs.Any(p => p.NameIs(scope)))
            throw new ProjectLookupException($"No scope '{scope}'. Use 'Controller' or a program name: {Names(Programs)}.");

        var match = NameMatcher(name);
        var hits = AllTags()
            .Where(x => scope is null || x.Scope.Equals(scope, StringComparison.OrdinalIgnoreCase))
            .Where(x => match(x.Tag.Attr("Name") ?? ""))
            .Where(x => dataType is null || string.Equals(x.Tag.Attr("DataType"), dataType, StringComparison.OrdinalIgnoreCase))
            .Where(x => description is null || (x.Tag.ChildText("Description")?.Contains(description, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 2000);
        return new TagList(hits.Count, offset, hits.Skip(offset).Take(limit).Select(x => ToTagInfo(x.Tag, x.Scope)).ToList());
    }

    /// <summary>One tag with its full offline value (structures and arrays included).</summary>
    public TagDetail Tag(string name, string? scope = null)
    {
        var hits = AllTags()
            .Where(x => scope is null || x.Scope.Equals(scope, StringComparison.OrdinalIgnoreCase))
            .Where(x => x.Tag.NameIs(name)).ToList();
        if (hits.Count == 0) throw new ProjectLookupException($"No tag '{name}'" + (scope is null ? "." : $" in scope '{scope}'."));
        if (hits.Count > 1 && scope is null)
            throw new ProjectLookupException($"'{name}' exists in several scopes ({string.Join(", ", hits.Select(h => h.Scope))}); pass scope.");
        var (tag, sc) = hits[0];
        var decorated = tag.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "Decorated")?.Elements().FirstOrDefault();
        return new TagDetail(ToTagInfo(tag, sc), decorated is null ? null : DecoratedData.ToValue(decorated));
    }

    /// <summary>A tag's element in the given scope ("Controller" or a program name), or null.</summary>
    public XElement? TagElement(string name, string scope) =>
        AllTags().FirstOrDefault(x => x.Scope.Equals(scope, StringComparison.OrdinalIgnoreCase) && x.Tag.NameIs(name)).Tag;

    private static TagInfo ToTagInfo(XElement t, string scope)
    {
        var decorated = t.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "Decorated")?.Elements().FirstOrDefault();
        var value = decorated?.Name.LocalName == "DataValue" ? decorated.Attr("Value") : null;
        return new TagInfo(
            Name: t.Attr("Name") ?? "", Scope: scope, TagType: t.Attr("TagType"), DataType: t.Attr("DataType"),
            Dimensions: t.Attr("Dimensions"), AliasFor: t.Attr("AliasFor"), ExternalAccess: t.Attr("ExternalAccess"),
            Constant: t.BoolAttr("Constant"), Description: t.ChildText("Description"), Value: value);
    }

    /// <summary>
    /// Names a rung in <paramref name="program"/> can use as an operand: controller tags, the program's own tags,
    /// and module names (a module can be passed to an AOI's MODULE parameter).
    /// </summary>
    public HashSet<string> TagNamesVisibleTo(string program)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in ControllerTags) if (t.Attr("Name") is { } n) names.Add(n);
        foreach (var m in Modules) if (m.Attr("Name") is { } n) names.Add(n);
        var p = Programs.FirstOrDefault(x => x.NameIs(program));
        if (p is not null)
            foreach (var t in p.Elements("Tags").Elements("Tag")) if (t.Attr("Name") is { } n) names.Add(n);
        return names;
    }

    /// <summary>Every module with its connection and ports, for planning additions.</summary>
    public IReadOnlyList<MpgLogix.Core.Modules.ModuleState> ModuleStates() => Modules.Select(MpgLogix.Core.Modules.ModuleState.From).ToList();

    /// <summary>The project's <c>Module</c> elements, for copying.</summary>
    public IReadOnlyList<XElement> ModuleElements() => Modules.ToList();

    /// <summary>Routine names in <paramref name="program"/>.</summary>
    public HashSet<string> RoutineNames(string program)
    {
        var p = Programs.FirstOrDefault(x => x.NameIs(program));
        var names = p is null ? [] : RoutinesOf(p).Select(r => r.Attr("Name")).OfType<string>();
        return new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Add-On Instruction names.</summary>
    public HashSet<string> AoiNames() =>
        new(Aois.Select(a => a.Attr("Name")).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>For each AOI (source-protected ones too: their parameters stay readable), the operands a call gives:
    /// the instance tag plus each required parameter.</summary>
    public Dictionary<string, int> AoiOperandCounts() =>
        Aois.Where(a => a.Attr("Name") is not null)
            .ToDictionary(a => a.Attr("Name")!, a => 1 + MpgLogix.Core.Aoi.AoiDefinitions.CallSignature(a).Count, StringComparer.OrdinalIgnoreCase);

    /// <summary>An AOI's definition element (EncodedData when source-protected), or null.</summary>
    public XElement? AoiElement(string name) => Aois.FirstOrDefault(a => a.NameIs(name));

    /// <summary>Names of every data type in the project (user, product-defined and module-defined).</summary>
    public HashSet<string> DataTypeNames() =>
        new(DataTypes.Select(d => d.Attr("Name")).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Controller-scope tag names.</summary>
    public HashSet<string> ControllerTagNames() =>
        new(ControllerTags.Select(t => t.Attr("Name")).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>A program's own tag names (empty when there is no such program).</summary>
    public HashSet<string> ProgramTagNames(string program) =>
        new(Programs.FirstOrDefault(p => p.NameIs(program))?.Elements("Tags").Elements("Tag").Select(t => t.Attr("Name")).OfType<string>() ?? [],
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ladder rungs that call the instruction <paramref name="aoi"/>, as "Program/Routine rung N" (or "AOI x/Routine rung N"
    /// for calls inside another AOI).
    /// </summary>
    public List<string> AoiCallSites(string aoi)
    {
        var sites = new List<string>();
        void Scan(string owner, IEnumerable<XElement> routines)
        {
            foreach (var r in routines)
                foreach (var rung in r.Element("RLLContent")?.Elements("Rung") ?? [])
                    if (rung.Element("Text") is { } text &&
                        Logic.RungChecker.Parse(text.CData()).Any(i => i.Name.Equals(aoi, StringComparison.OrdinalIgnoreCase)))
                        sites.Add($"{owner}/{r.Attr("Name")} rung {rung.Attr("Number")}");
        }
        foreach (var p in Programs) Scan(p.Attr("Name") ?? "?", p.Elements("Routines").Elements("Routine"));
        foreach (var a in Aois.Where(a => !a.NameIs(aoi))) Scan("AOI " + a.Attr("Name"), a.Elements("Routines").Elements("Routine"));
        return sites;
    }

    internal static Func<string, bool> NameMatcher(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return _ => true;
        if (pattern.IndexOfAny(['*', '?']) < 0)
            return n => n.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        var rx = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                           RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return rx.IsMatch;
    }

    // ── Data types ────────────────────────────────────────────────────────────

    /// <summary>
    /// Data types in the project. A detailed export also carries Rockwell's product-defined and module (IO)
    /// types; they are listed only with <paramref name="includeAll"/>.
    /// </summary>
    public IReadOnlyList<DataTypeInfo> ListDataTypes(bool includeAll = false) =>
        DataTypes.Where(d => includeAll || IsUserType(d)).Select(d => new DataTypeInfo(
            d.Attr("Name") ?? "", d.Attr("Family"), d.Attr("Class"),
            d.Elements("Members").Elements("Member").Count(m => !m.BoolAttr("Hidden")),
            d.ChildText("Description"))).ToList();

    private static bool IsUserType(XElement d) => d.Attr("Class") is null or "User";

    public DataTypeDetail DataType(string name)
    {
        var d = DataTypes.FirstOrDefault(x => x.NameIs(name))
                ?? throw new ProjectLookupException(Aois.Any(a => a.NameIs(name))
                    ? $"'{name}' is an Add-On Instruction, not a data type; use logix_get_aoi."
                    : $"No data type '{name}' in the project export. Atomic types and built-in structures like TIMER are not listed here.");
        var members = d.Elements("Members").Elements("Member")
            .Where(m => !m.BoolAttr("Hidden"))
            .Select(m => new DataTypeMemberInfo(
                m.Attr("Name") ?? "", m.Attr("DataType"),
                m.IntAttr("Dimension") is { } dim && dim > 0 ? dim : null,
                m.Attr("Radix"), m.Attr("ExternalAccess"),
                // BIT members also name a hidden backing SINT (Target); that name means nothing to the reader.
                m.IntAttr("BitNumber"), m.ChildText("Description")))
            .ToList();
        return new DataTypeDetail(d.Attr("Name") ?? name, d.Attr("Family"), d.Attr("Class"), d.ChildText("Description"), members);
    }

    // ── Add-On Instructions ───────────────────────────────────────────────────

    public IReadOnlyList<AoiInfo> ListAois() =>
        Aois.Select(a => new AoiInfo(
            a.Attr("Name") ?? "", a.Attr("Revision"), a.Attr("Vendor"),
            a.Elements("Parameters").Elements("Parameter").Count(),
            IsProtected(a),
            a.ChildText("Description"))).ToList();

    public AoiDetail Aoi(string name, bool includeLogic = true)
    {
        var a = Aois.FirstOrDefault(x => x.NameIs(name))
                ?? throw new ProjectLookupException($"No Add-On Instruction '{name}'. AOIs: {Names(Aois)}.");
        var aoiName = a.Attr("Name") ?? name;
        var prot = IsProtected(a);

        var parameters = a.Elements("Parameters").Elements("Parameter").Select(p => new AoiParameterInfo(
            p.Attr("Name") ?? "", p.Attr("Usage"), p.Attr("DataType"), p.Attr("Dimensions"),
            p.BoolAttr("Required"), p.BoolAttr("Visible"), p.Attr("ExternalAccess"), p.Attr("TagType"), p.Attr("AliasFor"),
            DefaultValue(p), p.ChildText("Description"))).ToList();

        var locals = a.Elements("LocalTags").Elements("LocalTag").Select(l => new AoiLocalTagInfo(
            l.Attr("Name") ?? "", l.Attr("DataType"), l.Attr("Dimensions"), l.Attr("ExternalAccess"),
            DefaultValue(l), l.ChildText("Description"))).ToList();

        var routines = includeLogic && !prot
            ? a.Elements("Routines").Elements("Routine").Select(r => Content(aoiName, r, 0, 1000)).ToList()
            : [];

        return new AoiDetail(aoiName, a.Attr("Revision"), a.ChildText("RevisionNote"), a.Attr("Vendor"),
            a.ChildText("Description"), prot, parameters, locals, routines);
    }

    private static string? DefaultValue(XElement e)
    {
        var decorated = e.Elements("DefaultData").FirstOrDefault(d => d.Attr("Format") == "Decorated")?.Elements().FirstOrDefault();
        return decorated?.Name.LocalName == "DataValue" ? decorated.Attr("Value") : null;
    }

    // ── Modules ───────────────────────────────────────────────────────────────

    public IReadOnlyList<ModuleInfo> ListModules() => IoTree.Build(Modules.ToList());

    private static string Names(IEnumerable<XElement> items)
    {
        var names = items.Select(i => i.Attr("Name")).OfType<string>().ToList();
        return names.Count == 0 ? "(none)" : names.Count <= 30 ? string.Join(", ", names) : string.Join(", ", names.Take(30)) + $", … ({names.Count} in all)";
    }
}
