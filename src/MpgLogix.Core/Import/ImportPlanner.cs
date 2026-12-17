using System.Xml.Linq;
using MpgLogix.Core.Aoi;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;

namespace MpgLogix.Core.Import;

/// <summary>How to import a component file.</summary>
/// <param name="Overwrite">Replace the project's component of the same name.</param>
/// <param name="NewName">Import the component under this name.</param>
/// <param name="Program">For a routine or program-scope tag: the program to put it in (default: the one named in the file).</param>
public sealed record ImportOptions(bool Overwrite = false, string? NewName = null, string? Program = null, bool ConfirmBreakingCalls = false);

/// <summary>The import to run, or why not.</summary>
/// <param name="XPath">Where to import (the collection that receives the component).</param>
/// <param name="Overwrite">Import with overwrite-on-collision (only the component itself can collide).</param>
/// <param name="Kept">Dependencies in the file that the project already has: left out, so the project's own stay.</param>
/// <param name="Added">Dependencies the project does not have yet, which the import adds.</param>
public sealed record ImportPlan(
    XDocument? Document, string XPath, bool Overwrite, string Kind, string Name, string? Program,
    IReadOnlyList<string> Kept, IReadOnlyList<string> Added, IReadOnlyList<string> Notes, string? Refusal)
{
    public bool Ok => Refusal is null;
    internal static ImportPlan Refuse(string why) => new(null, "", false, "", "", null, [], [], [], why + " Nothing was changed.");
}

/// <summary>
/// Plans the import of a component exported from Logix Designer (an AOI, data type, routine, program or tag).
/// Such a file carries the component (marked <c>Use="Target"</c>) plus copies of what it depends on: data types,
/// AOIs, tags. Logix Designer imports all of them and, with overwrite on, silently replaces the project's own copies.
/// So the dependencies the project already has are left out of the import: the project keeps its own.
/// </summary>
public static class ImportPlanner
{
    public static ImportPlan Plan(XDocument file, ProjectReader project, ImportOptions options)
    {
        var root = file.Root;
        if (root?.Name.LocalName != "RSLogix5000Content") return ImportPlan.Refuse("The file is not a Logix Designer L5X export.");
        var kind = root.Attr("TargetType") ?? "";
        var controller = root.Element("Controller");
        if (kind == "Controller")
            return ImportPlan.Refuse("The file is a whole project, not a component. Open it with logix_open_project, or copy parts with the other tools.");
        if (controller is null) return ImportPlan.Refuse("The file has no Controller element.");
        var target = controller.DescendantsAndSelf().FirstOrDefault(e => e.Attr("Use") == "Target");

        switch (kind)
        {
            case "Rung":
                var rungs = root.Descendants("Rung").Select(r => r.Element("Text")?.CData()).OfType<string>().ToList();
                return ImportPlan.Refuse($"The file holds {rungs.Count} rung(s); add rungs with logix_edit_rungs, giving their text: " +
                                         string.Join(" ", rungs.Take(30).Select((t, i) => $"[{i}] {t}")) + (rungs.Count > 30 ? " …" : ""));
            case "Module":
                return ImportPlan.Refuse("The file holds a module; use logix_copy_modules with this file as sourcePath, which also re-addresses it.");
            case "DataType" or "AddOnInstructionDefinition" or "Routine" or "Program" or "Tag":
                break;
            default:
                return ImportPlan.Refuse($"Importing a {(kind.Length > 0 ? kind : "file without a TargetType")} is not supported; " +
                                         "export a single AOI, data type, routine, program or tag from Logix Designer.");
        }
        if (target is null) return ImportPlan.Refuse("The file marks no component as the target (Use=\"Target\").");

        if (Major(root.Attr("SoftwareRevision")) is { } fileMajor && Major(project.ControllerInfo().Revision) is { } projectMajor && fileMajor > projectMajor)
            return ImportPlan.Refuse($"The file was exported from Logix Designer v{fileMajor}; this project is v{projectMajor}, which cannot take newer content.");

        var doc = new XDocument(file);
        var t = doc.Root!.Element("Controller")!.DescendantsAndSelf().First(e => e.Attr("Use") == "Target");
        var name = options.NewName?.Trim() is { Length: > 0 } n ? n : t.Attr("Name") ?? "";
        if (!LogixNames.IsValid(name)) return ImportPlan.Refuse($"'{name}' is not a valid name. {LogixNames.Rule}");
        if (name != t.Attr("Name"))
        {
            t.SetAttributeValue("Name", name);
            doc.Root.SetAttributeValue("TargetName", name);
            // A renamed copy must not share the original's identity: Logix Designer v37+ refuses a project in which two
            // components have the same DataExchangeId. Without one, Logix gives the copy its own.
            Identity.Forget(t);
        }

        // The program a routine or program-scope tag goes into, and the program context renamed to it.
        string? program = null;
        var fileProgram = t.Ancestors("Program").FirstOrDefault();
        if (kind is "Routine" || (kind == "Tag" && fileProgram is not null))
        {
            if (fileProgram is null) return ImportPlan.Refuse($"The file's {kind.ToLowerInvariant()} is not inside a program.");
            var wanted = options.Program?.Trim() is { Length: > 0 } p ? p : fileProgram?.Attr("Name");
            program = project.Summary().Programs.FirstOrDefault(x => x.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))?.Name;
            if (program is null)
                return ImportPlan.Refuse($"There is no program {wanted} here; pass program. Programs: {string.Join(", ", project.Summary().Programs.Select(x => x.Name))}.");
            fileProgram.SetAttributeValue("Name", program);
        }
        else if (options.Program is not null && kind != "Tag")
            return ImportPlan.Refuse($"program applies to routines and program tags, not to a {kind}.");

        // Does the project already have it?
        var (xpath, exists, what) = kind switch
        {
            "DataType" => ("Controller/DataTypes", project.DataTypeNames().Contains(name), "data type"),
            "AddOnInstructionDefinition" => ("Controller/AddOnInstructionDefinitions", project.AoiNames().Contains(name), "AOI"),
            "Program" => ("Controller/Programs", project.Summary().Programs.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)), "program"),
            "Routine" => ($"Controller/Programs/Program[@Name='{program}']/Routines", project.RoutineNames(program!).Contains(name), "routine"),
            _ when program is not null => ($"Controller/Programs/Program[@Name='{program}']/Tags", project.ProgramTagNames(program).Contains(name), "program tag"),
            _ => ("Controller/Tags", project.ControllerTagNames().Contains(name), "tag"),
        };
        var notes = new List<string>();
        if (exists && !options.Overwrite)
            return ImportPlan.Refuse($"The project already has {what} {name}. Pass overwrite=true to replace it, or newName to import it alongside.");
        if (kind == "DataType" && project.AoiNames().Contains(name)) return ImportPlan.Refuse($"{name} is the name of an AOI here.");
        if (kind == "AddOnInstructionDefinition")
        {
            if (project.DataTypeNames().Contains(name)) return ImportPlan.Refuse($"{name} is the name of a data type here.");
            if (exists && project.AoiElement(name) is { } current)
            {
                if (current.Name.LocalName == "EncodedData" || current.Element("EncodedData") is not null)
                    notes.Add($"The project's {name} is source-protected; it is replaced as a whole.");
                else if (!AoiDefinitions.CallSignature(current).SequenceEqual(AoiDefinitions.CallSignature(t)))
                {
                    var calls = project.AoiCallSites(name);
                    if (calls.Count > 0 && !options.ConfirmBreakingCalls)
                        return ImportPlan.Refuse($"The file's {name} takes different required parameters than the project's, so {calls.Count} rung(s) calling it would " +
                                                 $"need changes ({string.Join("; ", calls.Take(10))}{(calls.Count > 10 ? " …" : "")}). Pass confirmBreakingCalls=true to import anyway.");
                    if (calls.Count > 0) notes.Add($"{calls.Count} rung(s) calling {name} need their operands updated.");
                }
            }
        }

        // Leave out the dependencies the project already has.
        var kept = new List<string>();
        var added = new List<string>();
        var aoiRevisions = project.AoiNames().ToDictionary(a => a, a => project.AoiElement(a)?.Attr("Revision"), StringComparer.OrdinalIgnoreCase);
        foreach (var dep in Dependencies(doc.Root.Element("Controller")!, t).ToList())
        {
            var depName = dep.Element.Attr("Name");
            if (depName is null) continue;
            var have = dep.Kind switch
            {
                "data type" => project.DataTypeNames().Contains(depName),
                "AOI" => project.AoiNames().Contains(depName),
                "module" => project.ModuleStates().Any(m => m.Name.Equals(depName, StringComparison.OrdinalIgnoreCase)),
                "tag" => project.ControllerTagNames().Contains(depName),
                _ => program is not null && project.ProgramTagNames(program).Contains(depName),
            };
            // Built-in types (BOOL, TIMER, MESSAGE ...) travel with every export; they are not worth reporting.
            var builtIn = dep.Kind == "data type" && dep.Element.Attr("Class") is { } cls && cls != "User";
            if (have)
            {
                if (dep.Kind == "AOI" && aoiRevisions.TryGetValue(depName, out var rev) && rev != dep.Element.Attr("Revision") && dep.Element.Attr("Revision") is { } fileRev)
                    notes.Add($"Kept the project's AOI {depName} {rev}; the file carries {fileRev}.");
                if (!builtIn) kept.Add($"{dep.Kind} {depName}");
                dep.Element.Remove();
            }
            else if (!builtIn) added.Add($"{dep.Kind} {depName}");
        }
        if (kind == "Program") notes.Add("An imported program is not scheduled; give task to run it in one.");
        return new ImportPlan(doc, xpath, exists, what, name, program, kept, added, notes, null);
    }

    /// <summary>The component objects in the file besides the target (and anything inside the target).</summary>
    private static IEnumerable<(string Kind, XElement Element)> Dependencies(XElement controller, XElement target)
    {
        bool Inside(XElement e) => e == target || e.Ancestors().Contains(target);
        foreach (var d in controller.Elements("DataTypes").Elements("DataType").Where(e => !Inside(e))) yield return ("data type", d);
        foreach (var a in controller.Elements("AddOnInstructionDefinitions").Elements().Where(e => !Inside(e))) yield return ("AOI", a);
        foreach (var m in controller.Elements("Modules").Elements("Module").Where(e => !Inside(e))) yield return ("module", m);
        foreach (var tag in controller.Elements("Tags").Elements("Tag").Where(e => !Inside(e))) yield return ("tag", tag);
        foreach (var tag in controller.Elements("Programs").Elements("Program").Where(p => p.Attr("Use") == "Context")
                     .Elements("Tags").Elements("Tag").Where(e => !Inside(e))) yield return ("program tag", tag);
    }

    private static int? Major(string? revision) =>
        revision is not null && int.TryParse(revision.TrimStart('v', 'V').Split('.')[0], out var m) ? m : null;
}
