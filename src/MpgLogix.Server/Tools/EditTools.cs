using MpgLogix.Core;
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Logic;
using MpgLogix.Core.Structure;
using MpgLogix.Server.Sessions;
using PartialImportOption = RockwellAutomation.LogixDesigner.LogixProject.PartialImportOption;

namespace MpgLogix.Server.Tools;

/// <summary>A tag to create, as the edit tools take it.</summary>
/// <param name="Name">Tag name.</param>
/// <param name="DataType">Data type, e.g. DINT, REAL, TIMER or a UDT/AOI name.</param>
/// <param name="Dimensions">Array size, e.g. "10" or "4,8"; omit for a single value.</param>
/// <param name="Description">Description.</param>
/// <param name="AliasFor">Make it an alias of this tag or member (no data type needed).</param>
/// <param name="Scope">For logix_edit_rungs: "Program" (default, the routine's program) or "Controller".</param>
public sealed record TagInput(string Name, string? DataType = null, string? Dimensions = null, string? Description = null,
                              string? AliasFor = null, string? Scope = null);

public sealed record RungInput(string Text, string? Comment = null);

public sealed record MemberInput(string Name, string DataType, int Dimension = 0, string? Description = null, string? Radix = null);

public sealed record EditResult(string Status, IReadOnlyList<string> Changes, IReadOnlyList<string> Notes, IReadOnlyList<string> UnsavedChanges, string Message);

public sealed record RungEditResult(
    string Status, string Routine, string Action, int RungsBefore, int RungsAfter,
    IReadOnlyList<RungInfo> Result, IReadOnlyList<string> TagsCreated, IReadOnlyList<string> UnsavedChanges, string Message);

/// <summary>Offline edits to the open project's working copy. Nothing reaches the project file until logix_save_project.</summary>
[McpServerToolType]
public static class EditTools
{
    private const string SaveHint = " The change is in the working copy only; save it with logix_save_project.";

    [McpServerTool(Name = "logix_add_program")]
    [Description("Adds a program with an empty main routine (ladder or structured text) to the open project, and schedules " +
                 "it in a task: an existing task by name, or a new continuous or periodic task created with it. A program in a GuardLogix safety task is made a safety program. " +
                 "Offline edit of the working copy.")]
    public static async Task<EditResult> AddProgram(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("Program name.")] string name,
        [Description("Task to run it in: an existing task, or a new one to create. Omit to leave the program unscheduled.")] string? task = null,
        [Description("For a new task: continuous or periodic (default periodic).")] string? taskType = null,
        [Description("For a new periodic task: period in ms (default 10).")] int? periodMs = null,
        [Description("For a new task: priority 1 (highest) to 15 (default 10).")] int? priority = null,
        [Description("For a new task: watchdog in ms (default 500).")] int? watchdogMs = null,
        [Description("Main routine name (default MainRoutine).")] string mainRoutine = "MainRoutine",
        [Description("Main routine language: RLL (ladder, default) or ST.")] string language = "RLL",
        [Description("Program description.")] string? description = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        using var heartbeat = Heartbeat.Start(progress, "Adding program");
        var spec = new ProgramSpec(name, task is null ? null : new TaskChoice(task, taskType, periodMs, priority, watchdogMs), mainRoutine, language, description);
        ProgramPlan? plan = null;
        await ProjectEdits.RunAsync(s, $"added program {name}" + (task is null ? "" : $" in task {task}"), heartbeat.Say, ct,
            async p =>
            {
                plan = await NewProjectTools.AddProgramAsync(p, s.WorkFolder, spec, ct).ConfigureAwait(false);
                if (!plan.Ok) throw new ToolException(plan.Refusal!);
            }).ConfigureAwait(false);

        var added = s.Reader.Summary().Programs.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (added is null) throw new ToolException($"The SDK accepted program {name}, but it is not in the project when read back. Check it in Studio.");
        return Done(s, plan!.Summary, plan.Notes,
            $"Added program {added.Name}" + (added.Task is null ? " (not scheduled)" : $" in task {added.Task}") + ".");
    }

    [McpServerTool(Name = "logix_add_routine")]
    [Description("Adds an empty routine (ladder RLL or structured text ST) to a program of the open project. " +
                 "Call it from the main routine with JSR to make it run. Offline edit of the working copy.")]
    public static async Task<EditResult> AddRoutine(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("Program to add it to.")] string program,
        [Description("Routine name.")] string name,
        [Description("RLL (ladder, default) or ST (structured text).")] string language = "RLL",
        [Description("Routine description.")] string? description = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var lang = language.Trim().ToUpperInvariant().Replace(" ", "") switch
        {
            "RLL" or "LADDER" => "RLL",
            "ST" or "STRUCTUREDTEXT" => "ST",
            _ => throw new ToolException($"language '{language}' is not supported; use RLL or ST. Nothing was changed."),
        };
        if (!LogixNames.IsValid(name)) throw new ToolException($"'{name}' is not a valid routine name. {LogixNames.Rule}");
        var prog = FindProgram(s, program);
        if (prog.Routines.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException($"Program {prog.Name} already has a routine named {name}. Nothing was changed.");

        using var heartbeat = Heartbeat.Start(progress, "Adding routine");
        var doc = Fragments.NewRoutine(s.Reader.Root, s.Reader.ControllerInfo().Name, prog.Name, name, lang, description);
        await ProjectEdits.RunAsync(s, $"added {lang} routine {prog.Name}/{name}", heartbeat.Say, ct,
            p => SdkXml.ImportAsync(p, s.WorkFolder, $"Controller/Programs/Program[@Name='{prog.Name}']/Routines", doc, ct)).ConfigureAwait(false);

        if (!FindProgram(s, prog.Name).Routines.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException($"The SDK accepted routine {name}, but it is not in program {prog.Name} when read back.");
        return Done(s, [$"{(lang == "RLL" ? "ladder" : "structured text")} routine {prog.Name}/{name}"],
            [$"Nothing calls {name} yet: add JSR({name},0) to a rung of {prog.MainRoutine ?? "the main routine"} to run it."],
            $"Added routine {prog.Name}/{name}.");
    }

    [McpServerTool(Name = "logix_create_tags")]
    [Description("Creates tags in the open project: controller scope, or program scope when program is given. Each tag " +
                 "has a name and data type (and optionally array dimensions and a description), or aliasFor to make an " +
                 "alias. Refuses names that already exist in that scope. Offline edit of the working copy.")]
    public static async Task<EditResult> CreateTags(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("The tags to create.")] TagInput[] tags,
        [Description("Program for program-scope tags; omit for controller scope.")] string? program = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        using var heartbeat = Heartbeat.Start(progress, "Creating tags");
        var created = await CreateTagsCoreAsync(s, tags, program, heartbeat.Say, ct).ConfigureAwait(false);
        var scope = program is null ? "controller scope" : $"program {program}";
        return Done(s, created.Select(t => $"tag {t}").ToList(), [], $"Created {created.Count} tag(s) in {scope}.");
    }

    [McpServerTool(Name = "logix_create_datatype")]
    [Description("Creates a user-defined data type (UDT) in the open project from a list of members (name, data type, " +
                 "optional array size and description). BOOL members are packed the way Logix Designer packs them. " +
                 "overwrite=true replaces an existing UDT of that name. Offline edit of the working copy.")]
    public static async Task<EditResult> CreateDataType(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("Data type name.")] string name,
        [Description("Members in order.")] MemberInput[] members,
        [Description("Data type description.")] string? description = null,
        [Description("Replace an existing data type of this name (default false).")] bool overwrite = false,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var specs = members.Select(m => new MemberSpec(m.Name, m.DataType, m.Dimension, m.Description, m.Radix)).ToList();
        if (Fragments.CheckDataType(name, specs) is { } problem) throw new ToolException(problem + " Nothing was changed.");
        var exists = s.Reader.ListDataTypes(includeAll: true).Any(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exists && !overwrite)
            throw new ToolException($"Data type {name} already exists. Pass overwrite=true to replace it. Nothing was changed.");
        if (s.Reader.ListAois().Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException($"{name} is the name of an Add-On Instruction. Nothing was changed.");

        using var heartbeat = Heartbeat.Start(progress, "Creating data type");
        var element = Fragments.DataType(name, description, specs);
        await ProjectEdits.RunAsync(s, $"{(exists ? "replaced" : "created")} data type {name}", heartbeat.Say, ct, async p =>
        {
            var export = await SdkXml.ExportAsync(p, s.WorkFolder, "Controller/DataTypes", ct).ConfigureAwait(false);
            await SdkXml.ImportAsync(p, s.WorkFolder, "Controller/DataTypes", L5xEnvelope.WithOnlyInTarget(export, element), ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var back = s.Reader.DataType(name);
        var missing = specs.Select(m => m.Name).Except(back.Members.Select(m => m.Name), StringComparer.OrdinalIgnoreCase).ToList();
        return Done(s, [$"data type {back.Name} with {back.Members.Count} member(s)"],
            missing.Count == 0 ? [] : [$"Read back without member(s) {string.Join(", ", missing)}; check the type in Studio."],
            $"{(exists ? "Replaced" : "Created")} data type {back.Name}.");
    }

    [McpServerTool(Name = "logix_edit_rungs")]
    [Description("Edits ladder rungs in a routine of the open project. action: insert " +
                 "(rungs go in before rung 'at'; omit 'at' to append), replace ('count' rungs from 'at' are replaced by " +
                 "the given rungs; count defaults to the number of rungs given) or delete ('count' rungs from 'at', default 1). " +
                 "Rungs are neutral text, e.g. XIC(Start)OTE(Motor_Run); with an optional comment. tags are created first " +
                 "(program scope unless scope='Controller'); existing tags are left alone. Logix Designer checks the rungs " +
                 "and refuses the whole edit if any rung is invalid. Offline this changes the working copy. Online it is an " +
                 "online edit: by default the rungs stay pending in this project only (the controller does not have them). " +
                 "online=finalize sends them and they run at once; online=accept sends them as accepted edits that wait to be " +
                 "tested and assembled in Studio, and until then the program takes no further online imports. Both need the " +
                 "server's live-writes setting and the engineer's approval in a form (or, where the form is off, a confirmation token from a first " +
                 "call). Tags created online exist on the " +
                 "controller at once. Online edits only on the engineer's explicit request.")]
    public static async Task<RungEditResult> EditRungs(
        McpServer server, ProjectSessions sessions, ServerSettings settings, Confirmations confirmations, Approvals approvals,
        IProgress<ProgressNotificationValue> progress,
        [Description("Program name.")] string program,
        [Description("Ladder routine name.")] string routine,
        [Description("insert, replace or delete.")] string action,
        [Description("Rung number the edit starts at; for insert, omit to append.")] int? at = null,
        [Description("For replace and delete: how many existing rungs to remove.")] int? count = null,
        [Description("The new rungs, for insert and replace.")] RungInput[]? rungs = null,
        [Description("Tags the rungs need that do not exist yet.")] TagInput[]? tags = null,
        [Description("Skip the check that every instruction, tag and JSR routine exists (default false). " +
                     "Logix Designer itself accepts rungs naming things that do not exist, leaving the routine with errors.")]
        bool allowUnknown = false,
        [Description("Online only: pending (default), accept or finalize.")] string? online = null,
        [Description("Online accept or finalize: the token the first call returned.")] string? confirm = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        if (await s.CheckConnectionAsync(ct).ConfigureAwait(false) is { } lost) throw new ToolException(lost + " The rungs were not changed.");
        var prog = FindProgram(s, program);
        var before = Lookup(() => s.Reader.Routine(prog.Name, routine, 0, 1));
        if (before.Type != "RLL") throw new ToolException($"{prog.Name}/{before.Routine} is a {before.Type} routine; this tool edits ladder (RLL) routines.");
        if (before.Note?.Contains("source-protected") == true) throw new ToolException($"{prog.Name}/{before.Routine} is source-protected and cannot be edited.");
        var total = before.Total;
        var newRungs = (rungs ?? []).Select(r => new RungSpec(r.Text, r.Comment)).ToList();
        if (newRungs.Any(r => string.IsNullOrWhiteSpace(r.Text))) throw new ToolException("Every rung needs text. Nothing was changed.");

        var verb = action.Trim().ToLowerInvariant();
        uint insertAt, remove;
        switch (verb)
        {
            case "insert":
                if (newRungs.Count == 0) throw new ToolException("insert needs rungs. Nothing was changed.");
                var pos = at ?? total;
                if (pos < 0 || pos > total) throw new ToolException($"at={pos} is outside the routine, which has {total} rung(s) (0 to {total} for insert).");
                (insertAt, remove) = ((uint)pos, 0u);
                break;
            case "replace":
            case "delete":
                if (at is null) throw new ToolException($"{verb} needs 'at', the first rung to {verb}.");
                if (verb == "replace" && newRungs.Count == 0) throw new ToolException("replace needs rungs; use delete to remove rungs.");
                if (verb == "delete" && newRungs.Count > 0) throw new ToolException("delete takes no rungs; use replace.");
                var n = count ?? (verb == "replace" ? newRungs.Count : 1);
                if (n < 1 || at < 0 || at + n > total)
                    throw new ToolException($"Rungs {at}–{at + n - 1} are not all in the routine, which has {total} rung(s) (0–{total - 1}).");
                (insertAt, remove) = ((uint)at.Value, (uint)n);
                break;
            default:
                throw new ToolException($"action '{action}' is not insert, replace or delete.");
        }

        if (!allowUnknown && newRungs.Count > 0)
        {
            var visible = s.Reader.TagNamesVisibleTo(prog.Name);
            foreach (var t in tags ?? []) visible.Add(t.Name);
            var scope = new RungScope(visible, s.Reader.AoiNames(), s.Reader.RoutineNames(prog.Name), s.Reader.AoiOperandCounts());
            var problems = new List<string>();
            for (var i = 0; i < newRungs.Count; i++)
            {
                var check = RungChecker.Check(newRungs[i].Text, scope);
                if (check.Ok) continue;
                var parts = new List<string>();
                if (check.SyntaxProblem is not null) parts.Add(check.SyntaxProblem);
                if (check.UnknownInstructions.Count > 0) parts.Add("unknown instruction(s) " + string.Join(", ", check.UnknownInstructions));
                if (check.UnknownTags.Count > 0) parts.Add("tag(s) that do not exist " + string.Join(", ", check.UnknownTags));
                if (check.UnknownRoutines.Count > 0) parts.Add($"JSR to routine(s) not in {prog.Name}: " + string.Join(", ", check.UnknownRoutines));
                if (check.OperandProblems is { Count: > 0 } operandProblems) parts.Add(string.Join("; ", operandProblems));
                problems.Add($"rung {i} of the edit: {string.Join("; ", parts)}");
            }
            if (problems.Count > 0)
                throw new ToolException("The rungs refer to things the project does not have, or call an AOI with the wrong operands: " +
                    string.Join(" | ", problems) +
                    ". Add missing tags to 'tags' (with their data types), create routines with logix_add_routine, " +
                    "give each AOI call its instance tag and every required parameter (logix_get_aoi lists them), " +
                    "or pass allowUnknown=true to import anyway. Nothing was changed.");
        }

        // Online: what kind of online edit, and is it allowed?
        var mode = (online ?? "pending").Trim().ToLowerInvariant();
        var option = mode switch
        {
            "pending" => PartialImportOption.LeaveEdits,
            "accept" => PartialImportOption.AcceptEdits,
            "finalize" => PartialImportOption.FinalizeEdits,
            _ => throw new ToolException($"online '{online}' is not pending, accept or finalize."),
        };
        var toCreate = (tags ?? []).Where(t => !TagExists(s, t.Name, string.Equals(t.Scope?.Trim(), "Controller", StringComparison.OrdinalIgnoreCase) ? null : prog.Name)).ToList();
        string? approvedBy = null;
        if (!s.IsOnline && (online is not null || confirm is not null))
            throw new ToolException("The project is offline, so online and confirm do not apply; offline edits change the working copy only. Nothing was changed.");
        if (s.IsOnline)
        {
            var edits = EditsIn(s, prog.Name);
            if (edits.Accepted.Count > 0)
                throw new ToolException($"{prog.Name} has accepted online edits on the controller that are not yet assembled ({string.Join("; ", edits.Accepted)}). " +
                                        "Logix accepts no further online imports into the program until they are tested and assembled, or cancelled, in Studio " +
                                        "(Logic > Online Edits). Nothing was changed.");
            if (toCreate.Count > 0 && !settings.EnableLiveWrites)
                throw new ToolException($"Creating tags while online ({string.Join(", ", toCreate.Select(t => t.Name))}) adds them to the controller right away; " +
                                        $"they are not pending. That needs live writes turned on ({ServerSettings.LiveWritesVariable}=1). Nothing was changed.");
            if (mode != "pending")
            {
                if (!settings.EnableLiveWrites)
                    throw new ToolException($"online={mode} sends the rungs to the running controller, which needs live writes turned on " +
                                            $"({ServerSettings.LiveWritesVariable}=1). The default, pending, leaves them for review in Studio. Nothing was changed.");
                var request = System.Text.Json.JsonSerializer.Serialize(new
                {
                    s.OnlinePath, Program = prog.Name, Routine = before.Routine, verb, insertAt, remove, mode,
                    Rungs = newRungs.Select(r => new { r.Text, r.Comment }), Tags = toCreate.Select(t => new { t.Name, t.DataType, t.Dimensions, t.Scope }),
                });
                if (confirm is null)
                {
                    var what = verb switch
                    {
                        "insert" => $"insert {newRungs.Count} rung(s) at {insertAt}",
                        "replace" => $"replace {remove} rung(s) from {insertAt} with {newRungs.Count}",
                        _ => $"delete {remove} rung(s) from {insertAt}",
                    };
                    var effect = mode == "finalize"
                        ? (verb == "insert" ? "The new rungs go to the controller and run at once. " : "The change goes to the controller and runs at once; the old rungs are gone. ")
                        : "The new logic goes to the controller as accepted edits that do not run until tested in Studio (in Program mode they take effect at once). " +
                          $"Accepted edits can only be tested and assembled, or cancelled, in Studio (not by this server); until then Logix accepts no further online imports into {prog.Name}. ";
                    if (edits.Pending.Count > 0)
                        effect += $"Edits already pending in {prog.Name} go with it: {string.Join("; ", edits.Pending)}. ";
                    var summary = $"Online {mode} at {s.OnlinePath}: {what} in {prog.Name}/{before.Routine}" +
                        (toCreate.Count > 0 ? $", creating tag(s) {string.Join(", ", toCreate.Select(t => t.Name))}" : "") +
                        $". {effect}" +
                        string.Concat(newRungs.Select((r, i) => $"\nRung {insertAt + i}: {r.Text}"));
                    var approval = await approvals.RequestAsync(server, $"Online rung edit ({mode})", summary, ct).ConfigureAwait(false);
                    if (!approval.Approved)
                    {
                        var token = confirmations.Issue(request);
                        return new RungEditResult("confirm", $"{prog.Name}/{before.Routine}", verb, total, total,
                            newRungs.Select((r, i) => new RungInfo((int)insertAt + i, "new", r.Text, r.Comment)).ToList(), [], s.UnsavedChanges.ToList(),
                            summary.Split('\n')[0] + $"Nothing has been changed yet. To go ahead, call again with the same arguments and confirm=\"{token}\" " +
                            $"(valid {Confirmations.Lifetime.TotalMinutes:0} minutes), only after the engineer approves.");
                    }
                    approvedBy = approval.By;
                }
                else if (confirmations.Redeem(confirm, request) is { } refused) throw new ToolException(refused + " Nothing was changed.");
            }
            else if (toCreate.Count > 0)
            {
                // Pending rungs stay in the project, but tags created online exist on the controller at once.
                approvedBy = (await approvals.RequestAsync(server, "Create tags on the controller",
                    $"Create tag(s) {string.Join(", ", toCreate.Select(t => $"{t.Name} ({t.DataType})"))} on the controller at {s.OnlinePath}, " +
                    $"for a pending rung edit in {prog.Name}/{before.Routine}. The tags exist on the controller at once; the rungs stay pending in the project.",
                    ct).ConfigureAwait(false)).By;
            }
        }

        using var heartbeat = Heartbeat.Start(progress, "Editing rungs");
        var createdTags = new List<string>();
        if (tags is { Length: > 0 })
        {
            foreach (var group in tags.GroupBy(t => string.Equals(t.Scope?.Trim(), "Controller", StringComparison.OrdinalIgnoreCase)))
            {
                var scopeProgram = group.Key ? null : prog.Name;
                var needed = group.Where(t => !TagExists(s, t.Name, scopeProgram)).ToArray();
                if (needed.Length > 0)
                    createdTags.AddRange(await CreateTagsCoreAsync(s, needed, scopeProgram, heartbeat.Say, ct, allowOnline: s.IsOnline).ConfigureAwait(false));
            }
        }

        var routineXPath = $"Controller/Programs/Program[@Name='{prog.Name}']/Routines/Routine[@Name='{before.Routine}']";
        var span = remove == 1 ? $"rung {insertAt}" : $"rungs {insertAt}–{insertAt + remove - 1}";
        var prefix = s.IsOnline ? $"online ({mode}): " : "";
        var label = verb switch
        {
            "insert" => $"inserted {newRungs.Count} rung(s) at {insertAt} in {prog.Name}/{before.Routine}",
            "replace" => $"replaced {span} in {prog.Name}/{before.Routine} with {newRungs.Count} rung(s)",
            _ => $"deleted {span} in {prog.Name}/{before.Routine}",
        };
        try
        {
            await ProjectEdits.RunAsync(s, prefix + label, heartbeat.Say, ct, async p =>
            {
                var export = await SdkXml.ExportAsync(p, s.WorkFolder, routineXPath, ct).ConfigureAwait(false);
                var doc = Fragments.RoutineWithRungs(export, newRungs);
                await SdkXml.ImportRungsAsync(p, s.WorkFolder, routineXPath, insertAt, remove, doc, option, ct).ConfigureAwait(false);
            }, allowOnline: s.IsOnline).ConfigureAwait(false);
        }
        catch (ToolException ex) when (ex.Message.Contains("EDITS_EXIST_FOR_PROGRAM", StringComparison.Ordinal))
        {
            await s.RefreshAsync(ct).ConfigureAwait(false);
            throw new ToolException($"{prog.Name} has accepted online edits on the controller that are not yet assembled. Logix accepts no further " +
                                    "online imports into the program until they are tested and assembled, or cancelled, in Studio (Logic > Online Edits). " +
                                    "The rungs were not changed" + (createdTags.Count > 0 ? $"; these tags were already created: {string.Join(", ", createdTags)}." : "."), ex);
        }
        catch (ToolException ex) when (createdTags.Count > 0)
        {
            throw new ToolException(ex.Message.Replace(" Nothing was changed.", "") +
                $" The rungs were not changed, but these tags were already created: {string.Join(", ", createdTags)}.", ex);
        }

        var after = s.Reader.Routine(prog.Name, before.Routine, (int)insertAt, Math.Max(newRungs.Count, 1));
        var expected = total - (int)remove + newRungs.Count;
        var shown = verb == "delete" ? [] : after.Rungs!.Take(newRungs.Count).ToList();
        var status = after.Total == expected ? "applied" : "applied-check";
        if (s.IsOnline) ActivityLog.Write($"online rung edit ({mode})", s.OnlinePath, s.Name, label + (createdTags.Count > 0 ? $"; created tags {string.Join(", ", createdTags)}" : "") + OnlineTools.Approved(approvedBy));
        return new RungEditResult(status, $"{prog.Name}/{before.Routine}", verb, total, after.Total, shown, createdTags, s.UnsavedChanges.ToList(),
            (status == "applied" ? $"Done: {label}." : $"The SDK accepted the edit, but the routine has {after.Total} rungs, not the expected {expected}; check it.") +
            (!s.IsOnline ? SaveHint
             : mode == "pending"
                 ? " The edit is pending in this project only: the controller does not have it and keeps running the old logic. " +
                   "To send it, call again with online=finalize (or accept); to review it in Studio first, save the project with " +
                   "logix_save_project and open that file online in Studio. Closing without saving drops it."
                 : mode == "accept"
                 ? $" The controller at {s.OnlinePath} has the edit as accepted, not yet running (in Program mode it takes effect at once). " +
                   $"Test and assemble, or cancel, it in Studio (Logic > Online Edits); until then {prog.Name} takes no further online imports. " +
                   "Save the project so the file keeps matching the controller."
                 : $" The controller at {s.OnlinePath} runs the new logic. Save the project so the file keeps matching the controller."));
    }

    [McpServerTool(Name = "logix_build")]
    [Description("Builds (compiles and verifies) the whole open project with the Logix Designer SDK and reports errors. " +
                 "target: physical (default) or echo (an emulated controller). Needs a v37 or later project.")]
    public static async Task<EditResult> Build(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("physical (default) or echo.")] string target = "physical",
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var rev = s.Reader.ControllerInfo().Revision;
        if (rev is not null && int.TryParse(rev.Split('.')[0], out var major) && major < 37)
            throw new ToolException($"The SDK can only build v37 and later projects; this one is v{rev}. Convert it with logix_convert_project, or verify it in Studio.");
        var buildTarget = target.Trim().ToLowerInvariant() switch
        {
            "physical" => RockwellAutomation.LogixDesigner.LogixProject.RequestedBuildTarget.PhysicalController,
            "echo" or "emulated" => RockwellAutomation.LogixDesigner.LogixProject.RequestedBuildTarget.EchoController,
            _ => throw new ToolException("target must be physical or echo."),
        };
        s.RequireOffline("a build");
        using var heartbeat = Heartbeat.Start(progress, "Building");
        await s.EnsureSdkAsync(heartbeat.Say, ct).ConfigureAwait(false);
        var capture = new SdkXml.EventCapture();
        try
        {
            await s.WithSdkAsync(async p =>
            {
                p.AddEventHandler(capture);
                try { await p.BuildAsync(buildTarget, ct).ConfigureAwait(false); }
                finally { p.RemoveEventHandler(capture); }
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ToolException))
        {
            var detail = capture.Messages().Where(m => m.Contains("rror", StringComparison.Ordinal)).Take(30).ToList();
            throw new ToolException($"The build failed: {SdkErrors.Describe(ex)}" + (detail.Count > 0 ? " Errors: " + string.Join(" | ", detail) : ""), ex);
        }
        var warnings = capture.Messages().Where(m => m.Contains("arning", StringComparison.Ordinal)).Take(30).ToList();
        return Done(s, [$"built for the {target.Trim().ToLowerInvariant()} target"], warnings, "The project built without errors.", saveHint: false);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Online edits in progress in a program's ladder routines, by rung type: lower-case types (e, i, r, d) are pending
    /// in this project only; upper-case I, R and D are accepted on the controller but not yet assembled.
    /// </summary>
    internal static (List<string> Pending, List<string> Accepted) EditsIn(ProjectSession s, string program)
    {
        var pending = new List<string>();
        var accepted = new List<string>();
        var info = s.Reader.Summary().Programs.First(p => p.Name.Equals(program, StringComparison.OrdinalIgnoreCase));
        foreach (var r in info.Routines.Where(r => r.Type == "RLL" && !r.Protected))
        {
            var rungs = s.Reader.Routine(info.Name, r.Name, 0, int.MaxValue).Rungs ?? [];
            var p = rungs.Where(x => x.Type is { Length: > 0 } t && t != "N" && char.IsLower(t[0])).Select(x => x.Number).ToList();
            var a = rungs.Where(x => x.Type is "I" or "R" or "D").Select(x => x.Number).ToList();
            if (p.Count > 0) pending.Add($"{r.Name} rung(s) {string.Join(", ", p)}");
            if (a.Count > 0) accepted.Add($"{r.Name} rung(s) {string.Join(", ", a)}");
        }
        return (pending, accepted);
    }

    internal static async Task<List<string>> CreateTagsCoreAsync(ProjectSession s, IReadOnlyList<TagInput> tags, string? program,
                                                                Action<string>? progress, CancellationToken ct, bool allowOnline = false)
    {
        if (tags.Count == 0) throw new ToolException("No tags given.");
        var prog = program is null ? null : FindProgram(s, program).Name;
        var specs = tags.Select(t => new TagSpec(t.Name, t.DataType, t.Dimensions, t.Description, t.AliasFor)).ToList();
        foreach (var t in specs)
            if (Fragments.CheckTag(t) is { } problem) throw new ToolException(problem + " Nothing was changed.");
        var dup = specs.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new ToolException($"Tag {dup.Key} is listed twice. Nothing was changed.");
        var clash = specs.FirstOrDefault(t => TagExists(s, t.Name, prog));
        if (clash is not null)
            throw new ToolException($"Tag {clash.Name} already exists in {(prog is null ? "controller scope" : "program " + prog)}. Nothing was changed.");

        var xpath = prog is null ? "Controller/Tags" : $"Controller/Programs/Program[@Name='{prog}']/Tags";
        var elements = specs.Select(Fragments.Tag).ToArray();
        await ProjectEdits.RunAsync(s, $"created tag(s) {string.Join(", ", specs.Select(t => t.Name))} in {(prog is null ? "controller scope" : prog)}",
            progress, ct, async p =>
            {
                var export = await SdkXml.ExportAsync(p, s.WorkFolder, xpath, ct).ConfigureAwait(false);
                await SdkXml.ImportAsync(p, s.WorkFolder, xpath, L5xEnvelope.WithOnlyInTarget(export, elements), ct).ConfigureAwait(false);
            }, allowOnline).ConfigureAwait(false);

        var missing = specs.Where(t => !TagExists(s, t.Name, prog)).Select(t => t.Name).ToList();
        if (missing.Count > 0)
            throw new ToolException($"The SDK accepted the tags, but {string.Join(", ", missing)} are not in the project when read back.");
        return specs.Select(t => (prog is null ? "" : prog + ".") + t.Name + " (" + (t.AliasFor is null ? t.DataType : "alias for " + t.AliasFor) +
                                  (t.Dimensions is null ? "" : $"[{t.Dimensions}]") + ")").ToList();
    }

    private static bool TagExists(ProjectSession s, string name, string? program) =>
        s.Reader.FindTags(scope: program ?? "Controller", name: name, limit: 2000).Tags
            .Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static ProgramInfo FindProgram(ProjectSession s, string program) =>
        s.Reader.Summary().Programs.FirstOrDefault(p => p.Name.Equals(program.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ToolException($"No program '{program}'. Programs: {string.Join(", ", s.Reader.Summary().Programs.Select(p => p.Name))}.");

    private static T Lookup<T>(Func<T> read)
    {
        try { return read(); }
        catch (ProjectLookupException ex) { throw new ToolException(ex.Message, ex); }
    }

    private static EditResult Done(ProjectSession s, IReadOnlyList<string> changes, IReadOnlyList<string> notes, string message, bool saveHint = true) =>
        new("applied", changes, notes, s.UnsavedChanges.ToList(), message + (saveHint ? SaveHint : ""));
}
