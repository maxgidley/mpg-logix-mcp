using MpgLogix.Core.Aoi;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Logic;

/// <summary>One problem the check found, and where.</summary>
public sealed record CheckFinding(string Where, string Problem);

public sealed record CheckReport(
    int RungsChecked, int RoutinesChecked, int SkippedRoutines, IReadOnlyList<CheckFinding> Findings, int MoreFindings,
    IReadOnlyList<string> Notes);

/// <summary>
/// A whole-project check that needs no SDK: every ladder rung (in programs and in AOIs) is checked for tags,
/// instructions, JSR targets and AOI operands that do not exist or do not fit, and each program for a missing main
/// routine. Logix Designer's own build (v37+) is the full verify; this covers what can be read from the project file,
/// for any version. Structured text and function block routines are not checked.
/// </summary>
public static class ProjectCheck
{
    public static CheckReport Run(ProjectReader reader, string? program = null, int maxFindings = 200)
    {
        var findings = new List<CheckFinding>();
        var notes = new List<string>();
        int rungs = 0, routines = 0, skipped = 0;
        var aois = reader.AoiNames();
        var operands = reader.AoiOperandCounts();
        var summary = reader.Summary();

        var programs = summary.Programs.Where(p => program is null || p.Name.Equals(program, StringComparison.OrdinalIgnoreCase)).ToList();
        if (program is not null && programs.Count == 0)
            throw new ProjectLookupException($"No program '{program}'. Programs: {string.Join(", ", summary.Programs.Select(p => p.Name))}.");

        foreach (var p in programs)
        {
            if (p.MainRoutine is { } main && !p.Routines.Any(r => r.Name.Equals(main, StringComparison.OrdinalIgnoreCase)))
                findings.Add(new($"program {p.Name}", $"main routine {main} does not exist"));
            var scope = new RungScope(reader.TagNamesVisibleTo(p.Name), aois, reader.RoutineNames(p.Name), operands);
            foreach (var r in p.Routines)
            {
                if (r.Type != "RLL" || r.Protected) { skipped++; continue; }
                routines++;
                var content = reader.Routine(p.Name, r.Name, 0, int.MaxValue);
                foreach (var rung in content.Rungs ?? [])
                {
                    rungs++;
                    if (rung.Text is null) continue;
                    var check = RungChecker.Check(rung.Text, scope);
                    if (!check.Ok) findings.Add(new($"{p.Name}/{r.Name} rung {rung.Number}", Describe(check)));
                }
            }
        }

        if (program is null)
            foreach (var name in aois.Order(StringComparer.OrdinalIgnoreCase))
            {
                var aoi = reader.AoiElement(name);
                if (aoi is null || aoi.Name.LocalName == "EncodedData" || aoi.Element("EncodedData") is not null) { skipped++; continue; }
                var others = new HashSet<string>(aois, StringComparer.OrdinalIgnoreCase);
                others.Remove(name);
                routines += aoi.Element("Routines")?.Elements("Routine").Count(x => x.Attr("Type") == "RLL") ?? 0;
                rungs += aoi.Descendants("Rung").Count();
                foreach (var problem in AoiDefinitions.LogicProblems(aoi, others))
                    findings.Add(new($"AOI {name}", problem));
            }

        if (program is null && summary.UnscheduledPrograms.Count > 0)
            notes.Add($"Not scheduled in any task (they do not run): {string.Join(", ", summary.UnscheduledPrograms)}.");
        if (skipped > 0) notes.Add($"{skipped} routine(s) or AOI(s) were not checked: structured text, function block, or source-protected.");
        var more = Math.Max(0, findings.Count - maxFindings);
        return new CheckReport(rungs, routines, skipped, findings.Take(maxFindings).ToList(), more, notes);
    }

    internal static string Describe(RungCheck c)
    {
        var parts = new List<string>();
        if (c.SyntaxProblem is not null) parts.Add(c.SyntaxProblem);
        if (c.UnknownInstructions.Count > 0) parts.Add("unknown instruction(s) " + string.Join(", ", c.UnknownInstructions));
        if (c.UnknownTags.Count > 0) parts.Add("tag(s) that do not exist " + string.Join(", ", c.UnknownTags));
        if (c.UnknownRoutines.Count > 0) parts.Add("JSR to missing routine(s) " + string.Join(", ", c.UnknownRoutines));
        if (c.OperandProblems is { Count: > 0 } o) parts.AddRange(o);
        return string.Join("; ", parts);
    }
}
