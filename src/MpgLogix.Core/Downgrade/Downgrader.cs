using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Downgrade;

/// <summary>
/// What an empty project of the target version and controller type looks like: the numbers a downgraded project must
/// carry. Read from an L5X export of a new project, so they always match the installed Logix Designer.
/// </summary>
public sealed record DowngradeTarget(
    int Major, string SoftwareRevision, string? ControllerMinorRev,
    string? LocalMajor, string? LocalMinor,
    string? PartnerCatalog, string? PartnerMajor, string? PartnerMinor)
{
    public static DowngradeTarget FromEmptyProject(XDocument empty)
    {
        var root = empty.Root ?? throw new ArgumentException("The empty project has no root.");
        var c = root.Element("Controller") ?? throw new ArgumentException("The empty project has no Controller.");
        var local = Downgrader.LocalModule(c);
        var partner = Downgrader.PartnerModule(c);
        return new DowngradeTarget(
            int.Parse(c.Attr("MajorRev") ?? "0", CultureInfo.InvariantCulture),
            root.Attr("SoftwareRevision") ?? "",
            c.Attr("MinorRev"),
            local?.Attr("Major"), local?.Attr("Minor"),
            partner?.Attr("CatalogNumber"), partner?.Attr("Major"), partner?.Attr("Minor"));
    }
}

/// <summary>Problems that stop a downgrade, and things to know about it.</summary>
public sealed record DowngradeCheck(int SourceMajor, string? ProcessorType, IReadOnlyList<string> Blocking, IReadOnlyList<string> Warnings)
{
    public bool Ok => Blocking.Count == 0;
}

/// <summary>
/// Rewrites a whole-project L5X for an older Logix Designer major revision, one version at a time. The rules come
/// from projects that were taken down a version and compared with native projects of the older version; they cover
/// v37 down to v31. Anything a rule does not know about is found by Logix Designer when the result is imported.
/// </summary>
public static partial class Downgrader
{
    /// <summary>The oldest version the SDK can create (and so the oldest target).</summary>
    public const int OldestTarget = 31;

    /// <summary>The newest version these rules start from.</summary>
    public const int NewestSource = 37;

    /// <summary>v36 renamed these ladder instructions; v35 and older know only the old names.</summary>
    public static readonly IReadOnlyDictionary<string, string> LadderNamesBeforeV36 = new Dictionary<string, string>
    {
        ["MOVE"] = "MOV", ["EQ"] = "EQU", ["NE"] = "NEQ", ["GT"] = "GRT", ["GE"] = "GEQ", ["LT"] = "LES", ["LE"] = "LEQ",
        ["LIMIT"] = "LIM", ["SQRT"] = "SQR", ["TRUNC"] = "TRN", ["EXPT"] = "XPY", ["ACOS"] = "ACS", ["ASIN"] = "ASN",
        ["ATAN"] = "ATN", ["TO_BCD"] = "TOD", ["BCD_TO"] = "FRD",
    };

    // A renamed instruction: the whole name, not part of a tag or another name, followed by '('.
    private static readonly Regex RenamedInstruction = new(
        "(?<![A-Za-z0-9_.:])(" + string.Join("|", LadderNamesBeforeV36.Keys.OrderByDescending(k => k.Length)) + @")\(",
        RegexOptions.CultureInvariant);

    // An I/O data type a drive or device profile generated for its datalinks, e.g. AB:PowerFlex755_E_6DD1AD81:I:0.
    [GeneratedRegex(@"_[0-9A-F]{8}:[A-Z]+:\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedIoType();

    // Controllers without equipment phases before v32: ControlLogix/GuardLogix 5580 and the 5069 CompactLogix families.
    [GeneratedRegex(@"^(1756-L8|5069-L)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PhasesFromV32();

    // Controllers checked to have equipment phases at v31: ControlLogix/GuardLogix 5570.
    [GeneratedRegex(@"^1756-L7", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PhasesAtV31();

    /// <summary>The project's major revision, from the controller (or the file's software revision).</summary>
    public static int SourceMajor(XDocument project)
    {
        var c = project.Root?.Element("Controller");
        if (int.TryParse(c?.Attr("MajorRev"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var major)) return major;
        var soft = project.Root?.Attr("SoftwareRevision")?.Split('.')[0];
        return int.TryParse(soft, NumberStyles.Integer, CultureInfo.InvariantCulture, out major) ? major : 0;
    }

    /// <summary>Checks a whole-project L5X before it is taken down to <paramref name="targetMajor"/>.</summary>
    public static DowngradeCheck Check(XDocument project, int targetMajor)
    {
        var blocking = new List<string>();
        var warnings = new List<string>();
        var c = project.Root?.Element("Controller");
        if (project.Root?.Attr("TargetType") is { } kind && kind != "Controller" || c is null || c.Attr("Use") == "Context")
        {
            blocking.Add("This is not a whole-project L5X (it exports one component). Downgrade the project itself.");
            return new DowngradeCheck(0, null, blocking, warnings);
        }
        var source = SourceMajor(project);
        var type = c.Attr("ProcessorType");
        if (targetMajor >= source)
            blocking.Add($"The project is v{source}; a downgrade goes to an older version, so the target must be below {source}. Use logix_convert_project to go up.");
        if (targetMajor < OldestTarget)
            blocking.Add($"v{targetMajor} is older than the Logix Designer SDK supports (v{OldestTarget} and later).");
        if (source > NewestSource)
            blocking.Add($"Downgrading from v{source} is not supported yet: the rules cover v{NewestSource} down to v{OldestTarget}.");
        if (!blocking.Any() && source - targetMajor > 0)
        {
            var phasePrograms = c.Elements("Programs").Elements("Program").Where(p => p.Attr("Type") == "EquipmentPhase").Select(p => p.Attr("Name")).ToList();
            var phaseTags = c.Descendants("Tag").Count(t => t.Attr("DataType") is "PHASE");
            if (targetMajor < 32 && (phasePrograms.Count > 0 || phaseTags > 0) && type is not null)
            {
                var what = $"equipment phases ({(phasePrograms.Count > 0 ? string.Join(", ", phasePrograms) : $"{phaseTags} PHASE tag(s)")})";
                if (PhasesFromV32().IsMatch(type))
                    blocking.Add($"The project has {what}, and a {type} has equipment phases only from v32. " +
                                 $"At v{targetMajor} they work on a ControlLogix or GuardLogix 5570 (1756-L7x, 1756-L7xS): change the controller type " +
                                 "first (its built-in Ethernet devices then need a 1756-EN2T in the chassis), or go to v32.");
                else if (!PhasesAtV31().IsMatch(type))
                    warnings.Add($"The project has {what}. Whether a {type} has them at v{targetMajor} is not known; Logix Designer refuses the import if it does not.");
            }

            var generated = c.Elements("DataTypes").Elements("DataType")
                .Where(d => d.Attr("Class") == "IO" && GeneratedIoType().IsMatch(d.Attr("Name") ?? "")).Select(d => d.Attr("Name")!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (targetMajor < 33 && generated.Count > 0)
            {
                var modules = c.Elements("Modules").Elements("Module")
                    .Where(m => m.Descendants().Any(e => e.Name.LocalName is "InputTag" or "OutputTag" or "ConfigTag" && generated.Contains(e.Elements("Data").Elements("Structure").Select(s => s.Attr("DataType")).FirstOrDefault() ?? "")))
                    .Select(m => m.Attr("Name")).ToList();
                warnings.Add($"Below v33, Logix Designer does not take the I/O data types drive profiles generate for their datalinks ({generated.Count} type(s)" +
                             (modules.Count > 0 ? $", used by {modules.Count} module(s) such as {string.Join(", ", modules.Take(3))}" : "") +
                             "). Those modules come back with their base I/O types: check every member the logic uses, and the datalinks in Studio.");
            }

            if (source >= 36 && targetMajor <= 35)
            {
                var aois = c.Elements("AddOnInstructionDefinitions").Elements("AddOnInstructionDefinition").Select(a => a.Attr("Name") ?? "")
                    .Where(n => LadderNamesBeforeV36.ContainsKey(n.ToUpperInvariant()) || LadderNamesBeforeV36.Values.Contains(n.ToUpperInvariant())).ToList();
                if (aois.Count > 0)
                    warnings.Add($"An AOI is named like a renamed instruction ({string.Join(", ", aois)}); check its calls by hand.");
                if (c.Descendants("Routine").Any(r => r.Attr("Type") is "FBD" or "SFC"))
                    warnings.Add("Only ladder rung text is renamed (MOVE to MOV and so on); check function block and SFC routines in Studio.");
            }
        }
        if (c.Descendants("Task").Any(t => t.Attr("Class") == "Safety"))
            warnings.Add("This is a safety project: the safety signature must be generated again in Studio.");
        warnings.Add("The SDK does not check rung text on import: open the result in Studio and run Verify before using it.");
        return new DowngradeCheck(source, type, blocking, warnings);
    }

    /// <summary>
    /// Rewrites <paramref name="project"/> (a whole-project L5X) for <paramref name="target"/>, one version at a time.
    /// Returns what was changed, one line per version step.
    /// </summary>
    public static IReadOnlyList<string> Apply(XDocument project, DowngradeTarget target)
    {
        var root = project.Root ?? throw new ArgumentException("The project has no root.");
        var c = root.Element("Controller") ?? throw new ArgumentException("The project has no Controller.");
        var source = SourceMajor(project);
        var log = new List<string>();
        for (var from = source; from > target.Major; from--)
        {
            var done = Step(c, from);
            log.Add($"v{from} to v{from - 1}: " + (done.Count == 0 ? "version numbers only" : string.Join("; ", done)));
        }

        root.SetAttributeValue("SoftwareRevision", target.SoftwareRevision);
        c.SetAttributeValue("MajorRev", target.Major.ToString(CultureInfo.InvariantCulture));
        if (target.ControllerMinorRev is not null) c.SetAttributeValue("MinorRev", target.ControllerMinorRev);
        if (LocalModule(c) is { } local)
        {
            if (target.LocalMajor is not null) local.SetAttributeValue("Major", target.LocalMajor);
            if (target.LocalMinor is not null) local.SetAttributeValue("Minor", target.LocalMinor);
        }
        if (target.PartnerCatalog is not null && PartnerModule(c) is { } partner &&
            string.Equals(partner.Attr("CatalogNumber"), target.PartnerCatalog, StringComparison.OrdinalIgnoreCase))
        {
            if (target.PartnerMajor is not null) partner.SetAttributeValue("Major", target.PartnerMajor);
            if (target.PartnerMinor is not null) partner.SetAttributeValue("Minor", target.PartnerMinor);
        }
        log.Add($"Software revision {target.SoftwareRevision}, controller firmware {target.Major}.{target.ControllerMinorRev}.");
        return log;
    }

    /// <summary>One version step down, from <paramref name="from"/> to the version before it.</summary>
    private static List<string> Step(XElement c, int from)
    {
        var done = new List<string>();
        switch (from)
        {
            case 37:
            {
                // v37 gives components a DataExchangeId; v36 has none (and duplicated ones break imports).
                var ids = c.DescendantsAndSelf().Count(e => e.Attribute(Identity.Attribute) is not null);
                Identity.Forget(c);
                if (ids > 0) done.Add($"removed {ids} DataExchangeId(s)");
                var opc = c.Descendants("OpcUaInfo").ToList();
                opc.ForEach(e => e.Remove());
                if (opc.Count > 0) done.Add("removed the OPC UA settings");
                var opcType = c.Elements("DataTypes").Elements("DataType")
                    .Where(d => d.Attr("Name") == "OPCUA_SERVER_ADDRESS" && d.Attr("Class") == "ProductDefined").ToList();
                opcType.ForEach(e => e.Remove());
                if (opcType.Count > 0) done.Add("removed the OPCUA_SERVER_ADDRESS data type");
                // v36 wants the RPI of safety output connections; v37 leaves it out when it equals the safety task period.
                var safetyTask = c.Elements("Tasks").Elements("Task").FirstOrDefault(t => t.Attr("Class") == "Safety");
                var rate = safetyTask?.Attr("Rate");
                var outputs = c.Descendants("Connection").Where(x => x.Attr("Type") == "SafetyOutput" && x.Attribute("RPI") is null).ToList();
                if (outputs.Count > 0 && double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
                {
                    var rpi = ((long)Math.Round(ms * 1000)).ToString(CultureInfo.InvariantCulture);
                    foreach (var o in outputs) o.SetAttributeValue("RPI", rpi);
                    done.Add($"set RPI {rpi} on {outputs.Count} safety output connection(s) (the safety task period)");
                }
                break;
            }
            case 36:
            {
                var opc = c.DescendantsAndSelf().Select(e => e.Attribute("OpcUaAccess")).OfType<XAttribute>().ToList();
                opc.ForEach(a => a.Remove());
                if (opc.Count > 0) done.Add($"removed OpcUaAccess from {opc.Count} tag(s) and member(s)");
                var (rungs, counts) = RenameLadderInstructions(c);
                if (rungs > 0)
                    done.Add($"renamed instructions in {rungs} rung(s): " + string.Join(", ", counts.Select(k => $"{k.Key} to {LadderNamesBeforeV36[k.Key]} x{k.Value}")));
                break;
            }
            case 33:
            {
                var diags = c.DescendantsAndSelf().Select(e => e.Attribute("AutoDiagsEnabled")).OfType<XAttribute>().ToList();
                diags.ForEach(a => a.Remove());
                if (diags.Count > 0) done.Add($"removed AutoDiagsEnabled from {diags.Count} place(s)");
                if (c.Attribute("WebServerEnabled") is { } web) { web.Remove(); done.Add("removed the controller's WebServerEnabled"); }
                var zeroed = DropZeroIoData(c);
                if (zeroed > 0) done.Add($"left out the all-zero values of {zeroed} module I/O tag(s) (Logix creates them from the module profile)");
                var strings = c.Elements("DataTypes").Elements("DataType")
                    .Where(d => d.Attr("Name") is "STRING_16" or "STRING_32" && d.Attr("Class") == "ProductDefined").ToList();
                foreach (var s in strings) s.SetAttributeValue("Class", "User");
                if (strings.Count > 0) done.Add($"made {string.Join(" and ", strings.Select(s => s.Attr("Name")))} user-defined (built in only from v33)");
                break;
            }
        }
        return done;
    }

    /// <summary>Renames v36+ ladder instructions back to their older names in every rung, AOIs included.</summary>
    public static (int Rungs, SortedDictionary<string, int> Counts) RenameLadderInstructions(XElement scope)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var rungs = 0;
        foreach (var text in scope.Descendants("Rung").Elements("Text"))
        {
            var cdata = text.Nodes().OfType<XCData>().FirstOrDefault();
            var old = cdata?.Value ?? text.Value;
            var changed = RenamedInstruction.Replace(old, m =>
            {
                counts[m.Groups[1].Value] = counts.GetValueOrDefault(m.Groups[1].Value) + 1;
                return LadderNamesBeforeV36[m.Groups[1].Value] + "(";
            });
            if (changed == old) continue;
            rungs++;
            if (cdata is not null) cdata.Value = changed; else text.Value = changed;
        }
        return (rungs, counts);
    }

    /// <summary>Removes the values of module I/O tags that are all zero, so Logix builds them from its own profile.</summary>
    public static int DropZeroIoData(XElement scope)
    {
        var n = 0;
        foreach (var tag in scope.Descendants().Where(e => e.Name.LocalName is "InputTag" or "OutputTag").ToList())
        {
            var l5k = tag.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "L5K")?.Value;
            if (l5k is null || l5k.Any(ch => ch is >= '1' and <= '9')) continue;
            tag.Elements("Data").Remove();
            n++;
        }
        return n;
    }

    /// <summary>
    /// The project reduced to what a partial import into a new, empty project can take: the controller's components
    /// as context, without the safety partner (a partial import cannot create it). Importing it gives Logix Designer's
    /// itemized import log, which opening a whole project does not.
    /// </summary>
    public static XDocument ForDiagnosis(XDocument project)
    {
        var copy = new XDocument(project);
        var c = copy.Root!.Element("Controller")!;
        string[] keep = ["DataTypes", "Modules", "AddOnInstructionDefinitions", "Tags", "Programs", "Tasks"];
        c.Elements().Where(e => !keep.Contains(e.Name.LocalName)).Remove();
        PartnerModule(c)?.Remove();
        c.SetAttributeValue("Use", "Context");
        copy.Root!.SetAttributeValue("ContainsContext", "true");
        return copy;
    }

    internal static XElement? LocalModule(XElement controller) =>
        controller.Elements("Modules").Elements("Module").FirstOrDefault(m => m.Attr("Name") == "Local");

    // The safety partner sits in the controller's chassis and is named "<controller>:Partner".
    internal static XElement? PartnerModule(XElement controller) =>
        controller.Elements("Modules").Elements("Module").FirstOrDefault(m =>
            m.Attr("ParentModule") == "Local" && (m.Attr("Name")?.EndsWith(":Partner", StringComparison.OrdinalIgnoreCase) ?? false));
}
