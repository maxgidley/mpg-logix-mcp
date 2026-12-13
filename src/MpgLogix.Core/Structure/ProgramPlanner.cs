using System.Globalization;
using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Structure;

/// <summary>The task a new program should run in.</summary>
/// <param name="Name">Task name. An existing task is reused (its settings are kept); otherwise a task is created.</param>
/// <param name="Kind"><c>continuous</c> or <c>periodic</c>; for a new task, default periodic.</param>
/// <param name="PeriodMs">Period of a new periodic task (default 10 ms).</param>
/// <param name="Priority">Priority of a new task, 1 (highest) to 15 (default 10).</param>
/// <param name="WatchdogMs">Watchdog of a new task (default 500 ms).</param>
public sealed record TaskChoice(string Name, string? Kind = null, int? PeriodMs = null, int? Priority = null, int? WatchdogMs = null);

/// <summary>A program to add.</summary>
/// <param name="Name">Program name.</param>
/// <param name="Task">Task to schedule it in, or null to leave it unscheduled.</param>
/// <param name="MainRoutine">Name of its empty main routine (default MainRoutine).</param>
/// <param name="Language"><c>RLL</c>/<c>ladder</c> (default) or <c>ST</c>/<c>structured text</c>.</param>
/// <param name="Description">Program description.</param>
public sealed record ProgramSpec(string Name, TaskChoice? Task = null, string MainRoutine = "MainRoutine",
                                 string Language = "RLL", string? Description = null);

/// <summary>The outcome of planning: either elements to import, or the reason it was refused.</summary>
public sealed record ProgramPlan
{
    /// <summary>The Program element to import; null when refused.</summary>
    public XElement? Program { get; init; }
    /// <summary>The Task element to import (new, or a copy of the existing one with the program added); null when none.</summary>
    public XElement? Task { get; init; }
    public bool NewTask { get; init; }
    public List<string> Summary { get; init; } = [];
    public List<string> Notes { get; init; } = [];
    /// <summary>Why the request was refused; null when it can go ahead.</summary>
    public string? Refusal { get; init; }

    public bool Ok => Refusal is null;

    internal static ProgramPlan Refuse(string why) => new() { Refusal = why + " Nothing was changed." };
}

/// <summary>
/// Checks a new program (and its task) against the project's existing programs and tasks, and builds the
/// L5X elements for the SDK to import. Pure: needs no SDK.
/// </summary>
public static class ProgramPlanner
{
    private const int MaxPeriodMs = 2_000_000;

    public static ProgramPlan Plan(ProgramSpec spec, IEnumerable<XElement> existingTasks, IEnumerable<XElement> existingPrograms)
    {
        var tasks = existingTasks.ToList();

        if (!LogixNames.IsValid(spec.Name)) return ProgramPlan.Refuse($"'{spec.Name}' is not a valid program name ({LogixNames.Rule})");
        if (!LogixNames.IsValid(spec.MainRoutine)) return ProgramPlan.Refuse($"'{spec.MainRoutine}' is not a valid routine name ({LogixNames.Rule})");
        if (existingPrograms.FirstOrDefault(p => p.NameIs(spec.Name)) is { } clash)
            return ProgramPlan.Refuse($"A program named '{clash.Attr("Name")}' already exists.");

        var content = NormaliseLanguage(spec.Language);
        if (content is null) return ProgramPlan.Refuse($"Routine language '{spec.Language}' is not supported; use RLL (ladder) or ST.");

        var plan = new ProgramPlan { Program = BuildProgram(spec, content) };
        plan.Summary.Add($"program {spec.Name} with an empty {(content == "RLL" ? "ladder" : "structured text")} routine {spec.MainRoutine}");

        if (spec.Task is not { } t)
        {
            plan.Notes.Add($"{spec.Name} is not in any task, so it will not execute until it is scheduled.");
            return plan;
        }
        if (!LogixNames.IsValid(t.Name)) return ProgramPlan.Refuse($"'{t.Name}' is not a valid task name ({LogixNames.Rule})");

        var kind = t.Kind?.Trim().ToUpperInvariant();
        if (kind is not (null or "CONTINUOUS" or "PERIODIC"))
            return ProgramPlan.Refuse(kind == "EVENT"
                ? "Event tasks need a trigger and are not created here; create the task in Studio, then schedule programs in it by name."
                : $"Task type '{t.Kind}' is not valid; use continuous or periodic.");

        var existing = tasks.FirstOrDefault(x => x.NameIs(t.Name));
        return existing is null ? WithNewTask(plan, spec, t, kind ?? "PERIODIC", tasks) : WithExistingTask(plan, spec, t, kind, existing);
    }

    private static ProgramPlan WithExistingTask(ProgramPlan plan, ProgramSpec spec, TaskChoice t, string? kind, XElement existing)
    {
        var existingKind = (existing.Attr("Type") ?? "").ToUpperInvariant();
        if (kind is not null && kind != existingKind)
            return ProgramPlan.Refuse($"Task '{existing.Attr("Name")}' already exists as a {existingKind.ToLowerInvariant()} task.");
        if (t.PeriodMs is not null || t.Priority is not null || t.WatchdogMs is not null)
            plan.Notes.Add($"Task {existing.Attr("Name")} already exists, so its period, priority and watchdog were left as they are.");

        var task = new XElement(existing);
        var schedule = task.Element("ScheduledPrograms");
        if (schedule is null)
        {
            schedule = new XElement("ScheduledPrograms");
            task.Add(schedule);
        }
        schedule.Add(new XElement("ScheduledProgram", new XAttribute("Name", spec.Name)));
        plan.Summary.Add($"added to the schedule of task {existing.Attr("Name")}");
        // A GuardLogix safety task runs only safety programs.
        if (string.Equals(existing.Attr("Class"), "Safety", StringComparison.OrdinalIgnoreCase))
        {
            plan.Program!.SetAttributeValue("Class", "Safety");
            plan.Summary.Add("a safety program, since the task is the safety task");
        }
        return plan with { Task = task, NewTask = false };
    }

    private static ProgramPlan WithNewTask(ProgramPlan plan, ProgramSpec spec, TaskChoice t, string kind, List<XElement> tasks)
    {
        if (kind == "CONTINUOUS" && tasks.FirstOrDefault(x => string.Equals(x.Attr("Type"), "CONTINUOUS", StringComparison.OrdinalIgnoreCase)) is { } other)
            return ProgramPlan.Refuse($"Only one continuous task is allowed and '{other.Attr("Name")}' is already continuous.");

        var priority = t.Priority ?? 10;
        var watchdog = t.WatchdogMs ?? 500;
        var period = t.PeriodMs ?? 10;
        if (priority is < 1 or > 15) return ProgramPlan.Refuse($"Priority {priority} must be between 1 and 15.");
        if (watchdog is < 1 or > MaxPeriodMs) return ProgramPlan.Refuse($"Watchdog {watchdog} ms must be between 1 and {MaxPeriodMs} ms.");
        if (kind == "PERIODIC" && period is < 1 or > MaxPeriodMs) return ProgramPlan.Refuse($"Period {period} ms must be between 1 and {MaxPeriodMs} ms.");
        if (kind == "CONTINUOUS" && t.PeriodMs is not null) plan.Notes.Add("A continuous task has no period; the period given was not used.");

        string N(int v) => v.ToString(CultureInfo.InvariantCulture);
        var task = new XElement("Task", new XAttribute("Name", t.Name), new XAttribute("Type", kind));
        if (kind == "PERIODIC") task.Add(new XAttribute("Rate", N(period)));
        task.Add(new XAttribute("Priority", N(priority)),
                 new XAttribute("Watchdog", N(watchdog)),
                 new XAttribute("DisableUpdateOutputs", "false"),
                 new XAttribute("InhibitTask", "false"),
                 new XElement("ScheduledPrograms", new XElement("ScheduledProgram", new XAttribute("Name", spec.Name))));
        plan.Summary.Add(kind == "PERIODIC"
            ? $"new periodic task {t.Name}: every {period} ms, priority {priority}, watchdog {watchdog} ms"
            : $"new continuous task {t.Name}: priority {priority}, watchdog {watchdog} ms");
        return plan with { Task = task, NewTask = true };
    }

    private static string? NormaliseLanguage(string language) => language.Trim().ToUpperInvariant().Replace(" ", "") switch
    {
        "RLL" or "LADDER" => "RLL",
        "ST" or "STRUCTUREDTEXT" => "ST",
        _ => null,
    };

    private static XElement BuildProgram(ProgramSpec spec, string language)
    {
        var program = new XElement("Program",
            new XAttribute("Name", spec.Name),
            new XAttribute("TestEdits", "false"),
            new XAttribute("MainRoutineName", spec.MainRoutine),
            new XAttribute("Disabled", "false"),
            new XAttribute("UseAsFolder", "false"));
        if (!string.IsNullOrWhiteSpace(spec.Description))
            program.Add(new XElement("Description", new XCData(spec.Description.Trim())));
        var routine = new XElement("Routine", new XAttribute("Name", spec.MainRoutine), new XAttribute("Type", language),
                                   new XElement(language == "RLL" ? "RLLContent" : "STContent"));
        program.Add(new XElement("Tags"), new XElement("Routines", routine));
        return program;
    }
}
