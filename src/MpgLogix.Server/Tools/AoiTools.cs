using System.ComponentModel;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core.Aoi;
using MpgLogix.Core.Import;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;
using MpgLogix.Server.Sessions;
using RockwellAutomation.LogixDesigner;
using ImportCollisionOptions = RockwellAutomation.LogixDesigner.LogixProject.ImportCollisionOptions;

namespace MpgLogix.Server.Tools;

public sealed record AoiParameterInput(string Name, string DataType, string Usage = "Input", bool? Required = null, bool? Visible = null,
                                       string? Description = null, string? Default = null, string? Dimensions = null);

public sealed record AoiLocalInput(string Name, string DataType, string? Dimensions = null, string? Description = null, string? Default = null);

/// <summary>Add-On Instructions (create, edit) and importing components exported from Logix Designer.</summary>
[McpServerToolType]
public static class AoiTools
{
    private const string SaveHint = " The change is in the working copy only; save it with logix_save_project.";

    [McpServerTool(Name = "logix_create_aoi")]
    [Description("Creates an Add-On Instruction in the open project: parameters (Input/Output hold one BOOL, integer or " +
                 "REAL value; structures and arrays are InOut), local tags, and its Logic routine as ladder rungs or " +
                 "structured text lines. EnableIn/EnableOut are added automatically. The logic may use only the AOI's own " +
                 "parameters and local tags; this is checked first. Offline edit of the working copy.")]
    public static async Task<EditResult> CreateAoi(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("AOI name.")] string name,
        [Description("Parameters in order.")] AoiParameterInput[]? parameters = null,
        [Description("Local tags.")] AoiLocalInput[]? localTags = null,
        [Description("Logic routine as ladder rungs (neutral text, e.g. XIC(In1)OTE(Out1)).")] RungInput[]? rungs = null,
        [Description("Logic routine as structured text lines, instead of rungs.")] string[]? stLines = null,
        [Description("Description.")] string? description = null,
        [Description("Revision, major.minor (default 1.0).")] string revision = "1.0",
        [Description("Vendor.")] string? vendor = null,
        [Description("Revision note.")] string? revisionNote = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        if (s.Reader.AoiNames().Contains(name)) throw new ToolException($"AOI {name} already exists; change it with logix_edit_aoi. Nothing was changed.");
        if (s.Reader.DataTypeNames().Contains(name)) throw new ToolException($"{name} is the name of a data type. Nothing was changed.");
        var language = stLines is { Length: > 0 } ? "ST" : "RLL";
        var spec = new AoiSpec(name.Trim(), description, Params(parameters), Locals(localTags), language,
            (rungs ?? []).Select(r => new RungSpec(r.Text, r.Comment)).ToList(), stLines, revision, vendor, revisionNote);
        var result = AoiDefinitions.Create(spec);
        if (!result.Ok) throw new ToolException(result.Problem!);
        if (UnknownInstructions(result.Definition!, s.Reader) is { } unknown) throw new ToolException(unknown);

        using var heartbeat = Heartbeat.Start(progress, "Creating AOI");
        await ImportAoiAsync(s, result.Definition!, $"created AOI {spec.Name}", heartbeat.Say, ct).ConfigureAwait(false);
        var back = ReadBack(s, spec.Name);
        return new EditResult("applied", [$"AOI {back.Name} {back.Revision}: {string.Join(", ", result.Changes)}"], [], s.UnsavedChanges.ToList(),
            $"Created AOI {back.Name}." + SaveHint);
    }

    [McpServerTool(Name = "logix_edit_aoi")]
    [Description("Changes an Add-On Instruction in the open project: description, revision, parameters (setParameters adds " +
                 "or replaces by name), local tags, or its whole Logic routine (rungs or stLines). The AOI's logic is checked " +
                 "against its parameters and local tags. If the required parameters change and rungs call the AOI, the edit " +
                 "is refused (listing those rungs) unless confirmBreakingCalls=true. Source-protected AOIs cannot be edited. " +
                 "Offline edit of the working copy.")]
    public static async Task<EditResult> EditAoi(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("AOI name.")] string name,
        [Description("Parameters to add, or to replace when one of that name exists.")] AoiParameterInput[]? setParameters = null,
        [Description("Parameters to remove.")] string[]? removeParameters = null,
        [Description("Local tags to add or replace.")] AoiLocalInput[]? setLocalTags = null,
        [Description("Local tags to remove.")] string[]? removeLocalTags = null,
        [Description("New ladder logic, replacing the whole Logic routine.")] RungInput[]? rungs = null,
        [Description("New structured text, replacing the whole Logic routine.")] string[]? stLines = null,
        [Description("New description.")] string? description = null,
        [Description("New revision, major.minor.")] string? revision = null,
        [Description("New revision note.")] string? revisionNote = null,
        [Description("Allow a change to the required parameters even though rungs call the AOI (they will need new operands).")] bool confirmBreakingCalls = false,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var existing = s.Reader.AoiElement(name) ?? throw new ToolException($"No AOI '{name}'. AOIs: {string.Join(", ", s.Reader.AoiNames())}.");
        var changes = new AoiChanges(description, revision, revisionNote, Params(setParameters), removeParameters,
            Locals(setLocalTags), removeLocalTags, rungs?.Select(r => new RungSpec(r.Text, r.Comment)).ToList(), stLines);
        var result = AoiDefinitions.Edit(existing, changes);
        if (!result.Ok) throw new ToolException(result.Problem!);
        if (result.Changes.Count == 0) throw new ToolException("No changes were given.");
        if (UnknownInstructions(result.Definition!, s.Reader) is { } unknown) throw new ToolException(unknown);

        var notes = new List<string>();
        var aoiName = existing.Attr("Name")!;
        if (!AoiDefinitions.CallSignature(existing).SequenceEqual(AoiDefinitions.CallSignature(result.Definition!)))
        {
            var calls = s.Reader.AoiCallSites(aoiName);
            var signature = string.Join(", ", AoiDefinitions.CallSignature(result.Definition!).Select(x => x.Split(':')[0]));
            if (calls.Count > 0 && !confirmBreakingCalls)
                throw new ToolException($"This changes the operands every call to {aoiName} must give (now: instance tag, {signature}), and {calls.Count} rung(s) call it: " +
                                        $"{string.Join("; ", calls.Take(15))}{(calls.Count > 15 ? " …" : "")}. Pass confirmBreakingCalls=true to change it anyway, " +
                                        "then fix those rungs with logix_edit_rungs. Nothing was changed.");
            if (calls.Count > 0) notes.Add($"These rung(s) now need operands (instance tag, {signature}): {string.Join("; ", calls.Take(15))}.");
        }

        using var heartbeat = Heartbeat.Start(progress, "Editing AOI");
        await ImportAoiAsync(s, result.Definition!, $"changed AOI {aoiName}: {string.Join(", ", result.Changes)}", heartbeat.Say, ct).ConfigureAwait(false);
        var back = ReadBack(s, aoiName);
        return new EditResult("applied", result.Changes.Select(c => $"{aoiName}: {c}").ToList(), notes, s.UnsavedChanges.ToList(),
            $"Changed AOI {back.Name} (revision {back.Revision})." + SaveHint);
    }

    [McpServerTool(Name = "logix_import_l5x")]
    [Description("Imports a component exported from Logix Designer (.L5X of one AOI, data type, routine, program or tag) " +
                 "into the open project. What the component depends on (data types, AOIs, tags) comes along when the " +
                 "project lacks it; the project's own copies are kept, never overwritten. A name already in use is refused " +
                 "unless overwrite=true or newName is given. Routines and program tags go into 'program' (default: the " +
                 "program named in the file); an imported program can be scheduled with 'task'. Offline edit of the working copy.")]
    public static async Task<EditResult> ImportL5x(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("The .L5X file to import.")] string path,
        [Description("Replace the project's component of the same name (default false).")] bool overwrite = false,
        [Description("Import the component under this name.")] string? newName = null,
        [Description("For a routine or program tag: the program to put it in.")] string? program = null,
        [Description("For a program: an existing task to schedule it in.")] string? task = null,
        [Description("For an AOI replacing one whose required parameters differ: import even though rungs call it.")] bool confirmBreakingCalls = false,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var full = Path.GetFullPath(path.Trim().Trim('"'));
        if (!File.Exists(full)) throw new ToolException($"No file at {full}.");
        XDocument file;
        try { file = L5xText.Load(full); }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException) { throw new ToolException($"{Path.GetFileName(full)} is not readable XML: {ex.Message}", ex); }

        var plan = ImportPlanner.Plan(file, s.Reader, new ImportOptions(overwrite, newName, program, confirmBreakingCalls));
        if (!plan.Ok) throw new ToolException(plan.Refusal!);
        TaskInfo? runIn = null;
        if (task is not null)
        {
            if (plan.Kind != "program") throw new ToolException("task applies to importing a program. Nothing was changed.");
            runIn = s.Reader.Summary().Tasks.FirstOrDefault(t => t.Name.Equals(task.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ToolException($"No task '{task}'. Tasks: {string.Join(", ", s.Reader.Summary().Tasks.Select(t => t.Name))}. Nothing was changed.");
            if (runIn.Type == "EVENT") throw new ToolException("Scheduling in an event task is not supported. Nothing was changed.");
        }

        using var heartbeat = Heartbeat.Start(progress, "Importing");
        var where = plan.Program is null ? "" : $" in program {plan.Program}";
        var label = $"{(plan.Overwrite ? "replaced" : "imported")} {plan.Kind} {plan.Name}{where} from {Path.GetFileName(full)}" +
                    (plan.Added.Count > 0 ? $", adding {string.Join(", ", plan.Added)}" : "");
        IReadOnlyList<string> warnings = [];
        await ProjectEdits.RunAsync(s, label, heartbeat.Say, ct, async p =>
        {
            warnings = await SdkXml.ImportAsync(p, s.WorkFolder, plan.XPath, plan.Document!, ct,
                plan.Overwrite ? ImportCollisionOptions.OverwriteOnColl : ImportCollisionOptions.CancelOnColl).ConfigureAwait(false);
            if (runIn is not null) await ScheduleAsync(p, s.WorkFolder, runIn.Name, plan.Name, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var notes = plan.Notes.Where(n => runIn is null || !n.StartsWith("An imported program is not scheduled", StringComparison.Ordinal)).ToList();
        if (plan.Kept.Count > 0) notes.Add($"Kept the project's own {string.Join(", ", plan.Kept)}.");
        notes.AddRange(warnings.Select(w => "Logix Designer warning: " + w));
        if (!Present(s, plan)) throw new ToolException($"The SDK accepted the import, but {plan.Kind} {plan.Name} is not in the project when read back.");
        if (runIn is not null && s.Reader.Summary().Programs.FirstOrDefault(x => x.Name.Equals(plan.Name, StringComparison.OrdinalIgnoreCase))?.Task is null)
            notes.Add($"{plan.Name} reads back unscheduled; schedule it in {runIn.Name} in Studio.");
        var changes = new List<string> { $"{plan.Kind} {plan.Name}{where}" + (runIn is null ? "" : $", scheduled in {runIn.Name}") };
        changes.AddRange(plan.Added.Select(a => "added " + a));
        return new EditResult("applied", changes, notes, s.UnsavedChanges.ToList(), $"{(plan.Overwrite ? "Replaced" : "Imported")} {plan.Kind} {plan.Name}." + SaveHint);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static Task ImportAoiAsync(ProjectSession s, XElement aoi, string change, Action<string>? say, CancellationToken ct) =>
        ProjectEdits.RunAsync(s, change, say, ct, p =>
            SdkXml.ImportAsync(p, s.WorkFolder, "Controller/AddOnInstructionDefinitions",
                AoiDefinitions.Document(s.Reader.Root, s.Reader.ControllerInfo().Name, aoi), ct));

    /// <summary>Adds the program to the task's schedule: export the tasks, add a ScheduledProgram, import that task back.</summary>
    private static async Task ScheduleAsync(LogixProject p, string workFolder, string task, string program, CancellationToken ct)
    {
        var export = await SdkXml.ExportAsync(p, workFolder, "Controller/Tasks", ct).ConfigureAwait(false);
        var t = export.Descendants("Task").First(x => x.NameIs(task));
        var scheduled = t.Element("ScheduledPrograms") ?? new XElement("ScheduledPrograms");
        if (scheduled.Parent is null) t.Add(scheduled);
        if (!scheduled.Elements("ScheduledProgram").Any(x => x.NameIs(program)))
            scheduled.Add(new XElement("ScheduledProgram", new XAttribute("Name", program)));
        await SdkXml.ImportAsync(p, workFolder, "Controller/Tasks", L5xEnvelope.WithOnly(export, "Tasks", t), ct).ConfigureAwait(false);
    }

    private static bool Present(ProjectSession s, ImportPlan plan) => plan.Kind switch
    {
        "data type" => s.Reader.DataTypeNames().Contains(plan.Name),
        "AOI" => s.Reader.AoiNames().Contains(plan.Name),
        "program" => s.Reader.Summary().Programs.Any(x => x.Name.Equals(plan.Name, StringComparison.OrdinalIgnoreCase)),
        "routine" => s.Reader.RoutineNames(plan.Program!).Contains(plan.Name),
        "program tag" => s.Reader.ProgramTagNames(plan.Program!).Contains(plan.Name),
        _ => s.Reader.ControllerTagNames().Contains(plan.Name),
    };

    private static AoiInfo ReadBack(ProjectSession s, string name) =>
        s.Reader.ListAois().FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ToolException($"The SDK accepted AOI {name}, but it is not in the project when read back.");

    /// <summary>Instructions in the AOI's logic that are neither Logix instructions nor AOIs in the project.</summary>
    private static string? UnknownInstructions(XElement aoi, ProjectReader reader)
    {
        var aois = reader.AoiNames();
        aois.Remove(aoi.Attr("Name")!); // an AOI cannot call itself
        var problems = AoiDefinitions.LogicProblems(aoi, aois);
        return problems.Count == 0 ? null : $"The logic of {aoi.Attr("Name")} would not verify: {string.Join(" | ", problems)}. Nothing was changed.";
    }

    private static List<AoiParameterSpec> Params(AoiParameterInput[]? input) =>
        (input ?? []).Select(p => new AoiParameterSpec(p.Name.Trim(), p.DataType, p.Usage, p.Required, p.Visible, p.Description, p.Default, p.Dimensions)).ToList();

    private static List<AoiLocalSpec> Locals(AoiLocalInput[]? input) =>
        (input ?? []).Select(l => new AoiLocalSpec(l.Name.Trim(), l.DataType, l.Dimensions, l.Description, l.Default)).ToList();
}
