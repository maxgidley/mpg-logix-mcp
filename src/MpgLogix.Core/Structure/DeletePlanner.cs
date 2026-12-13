using System.Text.RegularExpressions;
using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Logic;

namespace MpgLogix.Core.Structure;

/// <summary>Something to delete.</summary>
/// <param name="Kind">tag, routine, program, task, datatype, aoi or module.</param>
/// <param name="Program">For a routine or a program-scope tag: its program.</param>
public sealed record DeleteItem(string Kind, string Name, string? Program = null);

/// <summary>What will be deleted, and how.</summary>
/// <param name="ProgramsToRewrite">When only routines and program tags go: the programs to re-import without them
/// (seconds). Otherwise null: the whole project is rebuilt from an edited L5X (a few minutes).</param>
public sealed record DeletePlan(IReadOnlyList<string> Summary, IReadOnlyList<string> Notes, IReadOnlyList<string>? ProgramsToRewrite, string? Refusal)
{
    public bool Ok => Refusal is null;
    public bool NeedsRebuild => ProgramsToRewrite is null;
}

/// <summary>
/// The SDK cannot delete. Two ways work instead (both verified on copies): importing a whole program over itself
/// without the routines or tags to drop (the import replaces, it does not merge); or saving the project as L5X,
/// removing the elements, and opening that L5X as the new working copy (the round trip keeps everything else).
/// Before either, this checks that nothing still uses what goes, so a delete never leaves the project broken.
/// </summary>
public static partial class DeletePlanner
{
    private static readonly string[] Kinds = ["tag", "routine", "program", "task", "datatype", "aoi", "module"];

    public static DeletePlan Plan(IReadOnlyList<DeleteItem> items, ProjectReader reader)
    {
        if (items.Count == 0) return Refuse("Nothing to delete was given.");
        var summary = reader.Summary();
        var normalised = new List<DeleteItem>();
        foreach (var raw in items)
        {
            var kind = raw.Kind.Trim().ToLowerInvariant().Replace(" ", "").Replace("udt", "datatype").Replace("addoninstruction", "aoi");
            if (!Kinds.Contains(kind)) return Refuse($"'{raw.Kind}' is not something this tool deletes; use one of {string.Join(", ", Kinds)}.");
            var program = raw.Program?.Trim() is { Length: > 0 } p
                ? summary.Programs.FirstOrDefault(x => x.Name.Equals(p, StringComparison.OrdinalIgnoreCase))?.Name ?? $"\u0000{p}"
                : null;
            if (program is not null && program.StartsWith('\u0000')) return Refuse($"There is no program {program[1..]}.");
            if (kind == "routine" && program is null) return Refuse($"Routine {raw.Name}: give its program.");
            if (kind is not ("tag" or "routine") && program is not null) return Refuse($"program applies to routines and program tags, not to a {kind}.");
            normalised.Add(new DeleteItem(kind, raw.Name.Trim(), program));
        }
        var dup = normalised.GroupBy(i => (i.Kind, i.Name.ToLowerInvariant(), i.Program?.ToLowerInvariant())).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) return Refuse($"{dup.Key.Kind} {dup.First().Name} is listed twice.");

        var goingPrograms = normalised.Where(i => i.Kind == "program").Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var goingModules = normalised.Where(i => i.Kind == "module").Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var goingRoutines = normalised.Where(i => i.Kind == "routine").Select(i => (i.Program!, summary.Programs.First(p => p.Name == i.Program).Routines.FirstOrDefault(r => r.Name.Equals(i.Name, StringComparison.OrdinalIgnoreCase))?.Name ?? i.Name)).ToHashSet();
        var goingTags = normalised.Where(i => i.Kind == "tag").Select(i => ((i.Program ?? "Controller").ToLowerInvariant(), i.Name.ToLowerInvariant())).ToHashSet();
        var lines = new List<string>();
        var notes = new List<string>();

        foreach (var item in normalised)
        {
            string? problem = item.Kind switch
            {
                "tag" => CheckTag(item, reader, summary, goingPrograms, goingRoutines, goingTags),
                "routine" => CheckRoutine(item, reader, summary, goingRoutines),
                "program" => summary.Programs.Any(p => p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)) ? null : $"There is no program {item.Name}.",
                "task" => summary.Tasks.Any(t => t.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)) ? null : $"There is no task {item.Name}.",
                "datatype" => CheckDataType(item.Name, reader),
                "aoi" => CheckAoi(item.Name, reader, goingPrograms, goingRoutines),
                _ => CheckModule(item.Name, reader, goingModules, goingPrograms, goingRoutines),
            };
            if (problem is not null) return Refuse(problem);
            lines.Add(item.Program is null ? $"{item.Kind} {item.Name}" : $"{item.Kind} {item.Program}/{item.Name}");
            if (item.Kind == "task" && summary.Tasks.First(t => t.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)).Programs is { Count: > 0 } scheduled)
            {
                var left = scheduled.Where(p => !goingPrograms.Contains(p)).ToList();
                if (left.Count > 0) notes.Add($"Program(s) {string.Join(", ", left)} stay, unscheduled (they will not run until scheduled in a task).");
            }
        }

        var programLevel = normalised.All(i => i.Kind == "routine" || (i.Kind == "tag" && i.Program is not null));
        if (!programLevel) notes.Add("The project is rebuilt from an L5X to do this; it takes a few minutes. Only the project's creation date changes otherwise.");
        return new DeletePlan(lines, notes, programLevel ? normalised.Select(i => i.Program!).Distinct().ToList() : null, null);
    }

    /// <summary>Removes the planned items from a whole-project L5X (for the rebuild).</summary>
    public static void ApplyToProject(XDocument project, IReadOnlyList<DeleteItem> items)
    {
        var controller = project.Root!.Element("Controller")!;
        foreach (var i in items)
        {
            var kind = i.Kind.Trim().ToLowerInvariant().Replace(" ", "").Replace("udt", "datatype").Replace("addoninstruction", "aoi");
            switch (kind)
            {
                case "tag" when i.Program is null:
                    Named(controller.Element("Tags"), "Tag", i.Name)?.Remove(); break;
                case "tag":
                    Named(Named(controller.Element("Programs"), "Program", i.Program!)?.Element("Tags"), "Tag", i.Name)?.Remove(); break;
                case "routine":
                    Named(Named(controller.Element("Programs"), "Program", i.Program!)?.Element("Routines"), "Routine", i.Name)?.Remove(); break;
                case "program":
                    Named(controller.Element("Programs"), "Program", i.Name)?.Remove();
                    foreach (var s in controller.Descendants("ScheduledProgram").Where(s => s.NameIs(i.Name)).ToList()) s.Remove();
                    break;
                case "task":
                    Named(controller.Element("Tasks"), "Task", i.Name)?.Remove(); break;
                case "datatype":
                    Named(controller.Element("DataTypes"), "DataType", i.Name)?.Remove(); break;
                case "aoi":
                    controller.Element("AddOnInstructionDefinitions")?.Elements().FirstOrDefault(a => a.NameIs(i.Name))?.Remove(); break;
                case "module":
                    Named(controller.Element("Modules"), "Module", i.Name)?.Remove(); break;
            }
        }
    }

    /// <summary>Removes the planned routines and tags of one program from its export (for the program re-import).</summary>
    public static void ApplyToProgram(XDocument programExport, string program, IReadOnlyList<DeleteItem> items)
    {
        var target = programExport.Descendants("Program").First(p => p.Attr("Use") == "Target");
        foreach (var i in items.Where(i => string.Equals(i.Program, program, StringComparison.OrdinalIgnoreCase)))
            Named(target.Element(i.Kind.Equals("routine", StringComparison.OrdinalIgnoreCase) ? "Routines" : "Tags"),
                  i.Kind.Equals("routine", StringComparison.OrdinalIgnoreCase) ? "Routine" : "Tag", i.Name)?.Remove();
    }

    // ── what still uses it ────────────────────────────────────────────────────

    private static string? CheckTag(DeleteItem item, ProjectReader reader, ProjectSummary summary, ISet<string> goingPrograms,
                                    ISet<(string, string)> goingRoutines, ISet<(string, string)> goingTags)
    {
        var exists = item.Program is null ? reader.ControllerTagNames().Contains(item.Name) : reader.ProgramTagNames(item.Program).Contains(item.Name);
        if (!exists) return $"There is no tag {item.Name} in {(item.Program is null ? "controller scope" : "program " + item.Program)}.";
        var uses = new List<string>();
        foreach (var p in summary.Programs.Where(p => !goingPrograms.Contains(p.Name)))
        {
            if (item.Program is not null && !p.Name.Equals(item.Program, StringComparison.OrdinalIgnoreCase)) continue;
            // A program tag of the same name hides the controller tag inside that program.
            if (item.Program is null && reader.ProgramTagNames(p.Name).Contains(item.Name)) continue;
            uses.AddRange(UsesInProgram(reader, p, goingRoutines, text => NamesTag(text, item.Name)));
        }
        var scope = item.Program ?? "Controller";
        uses.AddRange(reader.FindTags(scope: scope, limit: 2000).Tags
            .Where(t => t.AliasFor is { } a && BaseName(a).Equals(item.Name, StringComparison.OrdinalIgnoreCase) &&
                        !goingTags.Contains((scope.ToLowerInvariant(), t.Name.ToLowerInvariant())))
            .Select(t => $"alias tag {t.Name}"));
        return uses.Count == 0 ? null : $"Tag {item.Name} is still used: {Places(uses)}. Change those first.";
    }

    private static string? CheckRoutine(DeleteItem item, ProjectReader reader, ProjectSummary summary, ISet<(string, string)> goingRoutines)
    {
        var p = summary.Programs.First(x => x.Name.Equals(item.Program, StringComparison.OrdinalIgnoreCase));
        if (!p.Routines.Any(r => r.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase))) return $"Program {p.Name} has no routine {item.Name}.";
        if (item.Name.Equals(p.MainRoutine, StringComparison.OrdinalIgnoreCase)) return $"{item.Name} is the main routine of {p.Name}; it cannot go while the program stays.";
        if (item.Name.Equals(p.FaultRoutine, StringComparison.OrdinalIgnoreCase)) return $"{item.Name} is the fault routine of {p.Name}; set another in Studio first.";
        var calls = UsesInProgram(reader, p, goingRoutines, text => Jsr(text, item.Name));
        return calls.Count == 0 ? null : $"Routine {item.Name} is still called (JSR): {Places(calls)}. Remove those calls first.";
    }

    private static string? CheckDataType(string name, ProjectReader reader)
    {
        var udt = reader.ListDataTypes(includeAll: true).FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (udt is null) return $"There is no data type {name}.";
        if (udt.Class is { } c && c != "User") return $"{name} is a built-in ({c}) data type.";
        var uses = reader.FindTags(dataType: name, limit: 2000).Tags.Select(t => $"tag {(t.Scope == "Controller" ? "" : t.Scope + ".")}{t.Name}").ToList();
        foreach (var other in reader.ListDataTypes().Where(d => !d.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            if (reader.DataType(other.Name).Members.Any(m => string.Equals(m.DataType, name, StringComparison.OrdinalIgnoreCase)))
                uses.Add($"data type {other.Name}");
        uses.AddRange(AoiUses(reader, name, skip: null));
        return uses.Count == 0 ? null : $"Data type {name} is still used: {Places(uses)}.";
    }

    private static string? CheckAoi(string name, ProjectReader reader, ISet<string> goingPrograms, ISet<(string, string)> goingRoutines)
    {
        if (!reader.AoiNames().Contains(name)) return $"There is no AOI {name}.";
        var uses = reader.FindTags(dataType: name, limit: 2000).Tags.Select(t => $"tag {(t.Scope == "Controller" ? "" : t.Scope + ".")}{t.Name}").ToList();
        uses.AddRange(reader.AoiCallSites(name).Where(s => !goingPrograms.Contains(s.Split('/')[0]) &&
                                                          !goingRoutines.Contains((s.Split('/')[0], s.Split('/')[1].Split(' ')[0]))));
        uses.AddRange(AoiUses(reader, name, skip: name));
        return uses.Count == 0 ? null : $"AOI {name} is still used: {Places(uses)}.";
    }

    private static string? CheckModule(string name, ProjectReader reader, ISet<string> goingModules, ISet<string> goingPrograms, ISet<(string, string)> goingRoutines)
    {
        var modules = reader.ListModules();
        var module = modules.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (module is null) return $"There is no module {name}.";
        if (module.Depth == 0 || name.Equals("Local", StringComparison.OrdinalIgnoreCase)) return "Local is the controller itself.";
        var below = modules.Where(m => string.Equals(m.Parent, module.Name, StringComparison.OrdinalIgnoreCase) && m.Name.Length > 0 && !goingModules.Contains(m.Name)).ToList();
        if (below.Count > 0) return $"Module {name} has module(s) below it: {string.Join(", ", below.Select(m => m.Name))}. Delete them too, in the same call.";
        // Its I/O tags: Name:I / Name:O / Name:C, or Owner:Slot:I for a module in the controller's chassis.
        var prefix = module.TagPrefix is { } tp ? tp[..tp.LastIndexOf(':')] : module.Name;
        var uses = new List<string>();
        foreach (var p in reader.Summary().Programs.Where(p => !goingPrograms.Contains(p.Name)))
            uses.AddRange(UsesInProgram(reader, p, goingRoutines, text => text.Contains(prefix + ":", StringComparison.OrdinalIgnoreCase)));
        return uses.Count == 0 ? null : $"Module {name}'s I/O tags ({prefix}:...) are still used: {Places(uses)}.";
    }

    private static IEnumerable<string> AoiUses(ProjectReader reader, string type, string? skip)
    {
        foreach (var aoi in reader.ListAois().Where(a => !a.Protected && !a.Name.Equals(skip, StringComparison.OrdinalIgnoreCase)))
        {
            var d = reader.Aoi(aoi.Name, includeLogic: false);
            if (d.Parameters.Any(p => string.Equals(p.DataType, type, StringComparison.OrdinalIgnoreCase)) ||
                d.LocalTags.Any(l => string.Equals(l.DataType, type, StringComparison.OrdinalIgnoreCase)))
                yield return $"AOI {aoi.Name}";
        }
    }

    /// <summary>Places in a program's ladder rungs and ST lines where <paramref name="uses"/> is true.</summary>
    private static List<string> UsesInProgram(ProjectReader reader, ProgramInfo p, ISet<(string, string)> goingRoutines, Func<string, bool> uses)
    {
        var places = new List<string>();
        foreach (var r in p.Routines.Where(r => !r.Protected && !goingRoutines.Contains((p.Name, r.Name))))
        {
            var content = reader.Routine(p.Name, r.Name, 0, int.MaxValue);
            foreach (var rung in content.Rungs ?? [])
                if (rung.Text is { } t && uses(t)) places.Add($"{p.Name}/{r.Name} rung {rung.Number}");
            foreach (var line in content.Lines ?? [])
                if (uses(line.Text)) places.Add($"{p.Name}/{r.Name} line {line.Number}");
        }
        return places;
    }

    /// <summary>True when the text names <paramref name="tag"/> as a tag (not as a member of something else).</summary>
    internal static bool NamesTag(string text, string tag) =>
        Regex.IsMatch(text, $@"(?<![A-Za-z0-9_.\\:#]){Regex.Escape(tag)}(?![A-Za-z0-9_:])", RegexOptions.IgnoreCase);

    internal static bool Jsr(string text, string routine) =>
        Regex.IsMatch(text, $@"\bJSR\s*\(\s*{Regex.Escape(routine)}\s*[,)]", RegexOptions.IgnoreCase);

    private static string BaseName(string path) => Regex.Match(path, @"^[A-Za-z_][A-Za-z0-9_]*").Value;

    private static XElement? Named(XElement? parent, string element, string name) =>
        parent?.Elements(element).FirstOrDefault(e => e.NameIs(name));

    private static string Places(List<string> uses) => string.Join("; ", uses.Distinct().Take(15)) + (uses.Distinct().Count() > 15 ? $" … ({uses.Distinct().Count()} in all)" : "");

    private static DeletePlan Refuse(string why) => new([], [], null, why + " Nothing was deleted.");
}
