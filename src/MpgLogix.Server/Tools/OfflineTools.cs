using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Logic;
using MpgLogix.Core.Structure;
using MpgLogix.Server.Sessions;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace MpgLogix.Server.Tools;

public sealed record TagValueInput(string Tag, string Value);

public sealed record TagValueChange(string Tag, string? Before, string? After);

public sealed record TagValuesResult(string Status, IReadOnlyList<TagValueChange> Changes, IReadOnlyList<string> UnsavedChanges, string Message);

public sealed record DeleteInput(string Kind, string Name, string? Program = null);

/// <summary>Offline work on the open project beyond structure edits: values, controller type, checking, deleting.</summary>
[McpServerToolType]
public static partial class OfflineTools
{
    private const string SaveHint = " The change is in the working copy only; save it with logix_save_project.";

    [McpServerTool(Name = "logix_set_tag_values")]
    [Description("Sets tag values in the open project file (offline: the values the project starts with when downloaded). " +
                 "Each entry is a tag path and a value: a whole BOOL/integer/REAL tag, a member or array element " +
                 "(Motor1.Speed, Hist[3], Recipe.Steps[2].Time), or a STRING's text. Controller scope, or program scope when " +
                 "program is given. Values are checked against each type first. Offline edit of the working copy; " +
                 "it does not touch a controller.")]
    public static async Task<TagValuesResult> SetTagValues(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("Tag paths and values, e.g. {tag: \"Motor1.Speed\", value: \"12.5\"}.")] TagValueInput[] values,
        [Description("Program for program-scope tags; omit for controller scope.")] string? program = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        if (values.Length == 0) throw new ToolException("No values given.");
        var prog = program is null ? null
            : s.Reader.Summary().Programs.FirstOrDefault(p => p.Name.Equals(program.Trim(), StringComparison.OrdinalIgnoreCase))?.Name
              ?? throw new ToolException($"No program '{program}'.");
        var scopeNames = prog is null ? s.Reader.ControllerTagNames() : s.Reader.ProgramTagNames(prog);
        var scopeLabel = prog is null ? "controller scope" : "program " + prog;

        // Group by base tag, check each tag, and plan the edits before touching anything.
        var byTag = new Dictionary<string, List<(string Path, string Member, string Value)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in values)
        {
            var m = TagPath().Match(v.Tag.Trim());
            if (!m.Success) throw new ToolException($"'{v.Tag}' is not a tag path such as Motor1.Speed or Hist[3]. Nothing was changed.");
            var baseName = m.Groups["base"].Value;
            if (!scopeNames.Contains(baseName))
                throw new ToolException($"There is no tag {baseName} in {scopeLabel}." + (prog is null ? " For a program tag, give program." : "") + " Nothing was changed.");
            if (!byTag.TryGetValue(baseName, out var list)) byTag[baseName] = list = [];
            list.Add((v.Tag.Trim(), m.Groups["rest"].Value, v.Value));
        }

        var plans = new List<(string Tag, XElement? Element, List<TagValueChange> Changes, string? AtomicType, string? AtomicValue)>();
        foreach (var (baseName, edits) in byTag)
        {
            var info = s.Reader.Tag(baseName, prog ?? "Controller").Tag;
            if (info.TagType == "Alias") throw new ToolException($"{baseName} is an alias of {info.AliasFor}; set that tag instead. Nothing was changed.");
            if (info.TagType is "Consumed") throw new ToolException($"{baseName} is a consumed tag; its value comes from the producing controller. Nothing was changed.");
            if (info.Constant) throw new ToolException($"{baseName} is a constant tag; Logix keeps constants fixed. Nothing was changed.");
            // A whole atomic tag: the SDK sets it directly.
            if (edits.Count == 1 && edits[0].Member.Length == 0 && info.Dimensions is null && info.DataType is { } t && DecoratedEditor.Atomic.Contains(t))
            {
                var formatted = DecoratedEditor.Format(t, "Decimal", edits[0].Value, out var problem)
                                ?? throw new ToolException($"{baseName}: {problem} Nothing was changed.");
                plans.Add((baseName, null, [new TagValueChange(edits[0].Path, info.Value, formatted)], t, formatted));
                continue;
            }
            plans.Add((baseName, null, [], null, null)); // the element comes from a fresh export below
        }

        using var heartbeat = Heartbeat.Start(progress, "Setting tag values");
        var xpath = prog is null ? "Controller/Tags" : $"Controller/Programs/Program[@Name='{prog}']/Tags";
        var tagXPath = (string name) => xpath + $"/Tag[@Name='{name}']";
        var changes = new List<TagValueChange>();
        var label = $"set offline value(s) of {string.Join(", ", values.Select(v => v.Tag.Trim()).Take(10))}{(values.Length > 10 ? " …" : "")} in {scopeLabel}";
        await ProjectEdits.RunAsync(s, label, heartbeat.Say, ct, async p =>
        {
            XDocument? export = null;
            var structured = new List<XElement>();
            foreach (var plan in plans)
            {
                if (plan.AtomicType is { } type)
                {
                    await SetAtomicAsync(p, tagXPath(plan.Tag), type, plan.AtomicValue!).ConfigureAwait(false);
                    changes.AddRange(plan.Changes);
                    continue;
                }
                export ??= await SdkXml.ExportAsync(p, s.WorkFolder, xpath, ct).ConfigureAwait(false);
                var target = export.Descendants().First(e => e.Attr("Use") == "Target");
                var tag = new XElement(target.Elements("Tag").First(e => e.NameIs(plan.Tag)));
                var decorated = tag.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "Decorated")
                                ?? throw new ToolException($"{plan.Tag} ({tag.Attr("DataType")}) has no value data that can be edited here. Nothing was changed.");
                foreach (var other in tag.Elements("Data").Where(d => d != decorated).ToList()) other.Remove();
                foreach (var edit in byTag[plan.Tag])
                {
                    var problem = DecoratedEditor.Set(decorated, edit.Member, edit.Value, out var before);
                    if (problem is not null) throw new ToolException($"{edit.Path}: {problem} Nothing was changed.");
                    changes.Add(new TagValueChange(edit.Path, before, DecoratedEditor.Get(decorated, edit.Member, out _)));
                }
                structured.Add(tag);
            }
            if (structured.Count > 0)
                await SdkXml.ImportAsync(p, s.WorkFolder, xpath, L5xEnvelope.WithOnlyInTarget(export!, structured.ToArray()), ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        // Read back what the project now holds.
        var mismatches = new List<string>();
        foreach (var c in changes)
        {
            var m = TagPath().Match(c.Tag);
            var data = s.Reader.TagElement(m.Groups["base"].Value, prog ?? "Controller")?.Elements("Data").FirstOrDefault(d => d.Attr("Format") == "Decorated");
            var now = data is null ? null : DecoratedEditor.Get(data, m.Groups["rest"].Value, out _);
            if (now is not null && c.After is not null && !SameValue(now, c.After)) mismatches.Add($"{c.Tag} reads back {now}, not {c.After}");
        }
        var message = mismatches.Count == 0 ? $"Set {changes.Count} value(s) in {scopeLabel}." + SaveHint
            : $"The SDK accepted the values, but {string.Join("; ", mismatches)}. Check them in Studio.";
        return new TagValuesResult(mismatches.Count == 0 ? "applied" : "applied-check", changes, s.UnsavedChanges.ToList(), message);
    }

    [McpServerTool(Name = "logix_change_controller_type")]
    [Description("Changes the open project's controller to another type of the same Logix Designer version, e.g. a " +
                 "1756-L85E to a 1756-L83E. Logix Designer refuses changes it cannot make (some families cannot be " +
                 "converted into each other). Offline edit of the working copy.")]
    public static async Task<EditResult> ChangeControllerType(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("Controller type name, as logix_list_controller_types lists it, e.g. 1756-L83E.")] string controllerType,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var before = s.Reader.ControllerInfo();
        if (string.Equals(before.ProcessorType, controllerType.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ToolException($"The controller is already a {before.ProcessorType}.");
        if (!int.TryParse(before.Revision?.Split('.')[0], out var major)) throw new ToolException("The project's version could not be read.");
        var types = await NewProjectTools.ControllerTypesAsync(major).ConfigureAwait(false);
        var wanted = types?.FirstOrDefault(t => t.Equals(controllerType.Trim(), StringComparison.OrdinalIgnoreCase));
        if (types is not null && wanted is null)
        {
            var near = types.Where(t => t.Contains(controllerType.Trim().Split('-')[0], StringComparison.OrdinalIgnoreCase)).Take(20);
            throw new ToolException($"'{controllerType}' is not a v{major} controller type. Similar: {string.Join(", ", near)}. Nothing was changed.");
        }
        var modulesBefore = s.Reader.ListModules().Count;
        using var heartbeat = Heartbeat.Start(progress, "Changing controller type");
        try
        {
            await ProjectEdits.RunAsync(s, $"changed controller type {before.ProcessorType} → {wanted ?? controllerType.Trim()}", heartbeat.Say, ct,
                p => p.ChangeControllerTypeAsync(wanted ?? controllerType.Trim(), ct)).ConfigureAwait(false);
        }
        catch (ToolException ex) when (ex.Message.Contains("MORPH_TO_THIS_CONTROLLER_NOT_SUPPORTED", StringComparison.Ordinal))
        {
            throw new ToolException($"Logix Designer cannot change this {before.ProcessorType} into the {controllerType.Trim()} type. Nothing was changed.", ex);
        }
        var after = s.Reader.ControllerInfo();
        var notes = new List<string>();
        var modulesAfter = s.Reader.ListModules().Count;
        if (modulesAfter != modulesBefore) notes.Add($"The I/O tree had {modulesBefore} module(s) and now has {modulesAfter}; check it with logix_list_modules.");
        return new EditResult("applied", [$"controller {before.ProcessorType} → {after.ProcessorType}"], notes, s.UnsavedChanges.ToList(),
            $"The controller is now a {after.ProcessorType}." + SaveHint);
    }

    [McpServerTool(Name = "logix_check_project", ReadOnly = true, Idempotent = true)]
    [Description("Checks every ladder rung of the open project (or one program) without Logix Designer: tags, " +
                 "instructions, JSR targets and AOI operands that do not exist or do not fit, AOI logic, and missing main " +
                 "routines. Works for any version; for v37 and later, logix_build is the full verify. Structured text and " +
                 "function block routines are not checked.")]
    public static CheckReport CheckProject(
        ProjectSessions sessions,
        [Description("Check only this program (default: the whole project, AOIs included).")] string? program = null)
    {
        var s = sessions.Require();
        try { return ProjectCheck.Run(s.Reader, program); }
        catch (ProjectLookupException ex) { throw new ToolException(ex.Message, ex); }
    }

    [McpServerTool(Name = "logix_delete")]
    [Description("Deletes from the open project: tags (controller, or program with program), routines, programs, tasks, " +
                 "data types, AOIs and modules. Refuses anything still in use, saying where. Routines and program tags go " +
                 "in seconds; anything else rebuilds the project from L5X, which takes a few minutes, so list several " +
                 "deletions in one call. Offline edit of the working copy.")]
    public static async Task<EditResult> Delete(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("What to delete: kind (tag, routine, program, task, datatype, aoi, module), name, and program for routines and program tags.")] DeleteInput[] items,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var list = items.Select(i => new DeleteItem(i.Kind, i.Name, i.Program)).ToList();
        var plan = DeletePlanner.Plan(list, s.Reader);
        if (!plan.Ok) throw new ToolException(plan.Refusal!);

        using var heartbeat = Heartbeat.Start(progress, "Deleting");
        var label = "deleted " + string.Join(", ", plan.Summary);
        if (!plan.NeedsRebuild)
        {
            await ProjectEdits.RunAsync(s, label, heartbeat.Say, ct, async p =>
            {
                foreach (var program in plan.ProgramsToRewrite!)
                {
                    var programXPath = $"Controller/Programs/Program[@Name='{program}']";
                    var export = await SdkXml.ExportAsync(p, s.WorkFolder, programXPath, ct).ConfigureAwait(false);
                    DeletePlanner.ApplyToProgram(export, program, list);
                    await SdkXml.ImportAsync(p, s.WorkFolder, "Controller/Programs", export, ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        else
        {
            await s.RebuildAsync(doc => DeletePlanner.ApplyToProject(doc, list), heartbeat.Say, ct).ConfigureAwait(false);
            s.UnsavedChanges.Add(label);
        }

        var stillThere = list.Where(i => Exists(s.Reader, i)).Select(i => $"{i.Kind} {i.Name}").ToList();
        if (stillThere.Count > 0) throw new ToolException($"Logix Designer kept {string.Join(", ", stillThere)}; nothing reports why. Check in Studio.");
        return new EditResult("applied", plan.Summary.Select(x => "deleted " + x).ToList(), plan.Notes, s.UnsavedChanges.ToList(),
            $"Deleted {plan.Summary.Count} item(s)." + SaveHint);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static Task SetAtomicAsync(LogixProject p, string xpath, string type, string value) => type.ToUpperInvariant() switch
    {
        "BOOL" => p.SetTagValueBOOLAsync(xpath, OperationMode.Offline, value == "1"),
        "SINT" => p.SetTagValueSINTAsync(xpath, OperationMode.Offline, sbyte.Parse(value, CultureInfo.InvariantCulture)),
        "INT" => p.SetTagValueINTAsync(xpath, OperationMode.Offline, short.Parse(value, CultureInfo.InvariantCulture)),
        "DINT" => p.SetTagValueDINTAsync(xpath, OperationMode.Offline, int.Parse(value, CultureInfo.InvariantCulture)),
        "LINT" => p.SetTagValueLINTAsync(xpath, OperationMode.Offline, long.Parse(value, CultureInfo.InvariantCulture)),
        "USINT" => p.SetTagValueUSINTAsync(xpath, OperationMode.Offline, byte.Parse(value, CultureInfo.InvariantCulture)),
        "UINT" => p.SetTagValueUINTAsync(xpath, OperationMode.Offline, ushort.Parse(value, CultureInfo.InvariantCulture)),
        "UDINT" => p.SetTagValueUDINTAsync(xpath, OperationMode.Offline, uint.Parse(value, CultureInfo.InvariantCulture)),
        "ULINT" => p.SetTagValueULINTAsync(xpath, OperationMode.Offline, ulong.Parse(value, CultureInfo.InvariantCulture)),
        "REAL" => p.SetTagValueREALAsync(xpath, OperationMode.Offline, float.Parse(value, CultureInfo.InvariantCulture)),
        _ => p.SetTagValueLREALAsync(xpath, OperationMode.Offline, double.Parse(value, CultureInfo.InvariantCulture)),
    };

    private static bool SameValue(string a, string b) =>
        a == b || (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                   double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) <= Math.Abs(y) * 1e-6);

    private static bool Exists(ProjectReader r, DeleteItem i) => i.Kind.Trim().ToLowerInvariant() switch
    {
        "tag" => i.Program is null ? r.ControllerTagNames().Contains(i.Name) : r.ProgramTagNames(i.Program).Contains(i.Name),
        "routine" => r.RoutineNames(i.Program!).Contains(i.Name),
        "program" => r.Summary().Programs.Any(p => p.Name.Equals(i.Name, StringComparison.OrdinalIgnoreCase)),
        "task" => r.Summary().Tasks.Any(t => t.Name.Equals(i.Name, StringComparison.OrdinalIgnoreCase)),
        "datatype" or "udt" => r.DataTypeNames().Contains(i.Name),
        "aoi" => r.AoiNames().Contains(i.Name),
        _ => r.ModuleStates().Any(m => m.Name.Equals(i.Name, StringComparison.OrdinalIgnoreCase)),
    };

    [GeneratedRegex(@"^(?<base>[A-Za-z_][A-Za-z0-9_]*)(?<rest>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\s*\d+\s*(?:,\s*\d+\s*){0,2}\])*)$")]
    private static partial Regex TagPath();
}
