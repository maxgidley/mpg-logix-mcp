using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core.L5x;
using MpgLogix.Server.Sessions;

namespace MpgLogix.Server.Tools;

public sealed record OpenProjectResult(
    string Project, string Mode, ControllerInfo Controller,
    int Programs, int Routines, int ControllerTags, int ProgramTags, int DataTypes, int AddOnInstructions, int Modules,
    string WorkingCopy, double Seconds, string Message);

public sealed record CloseProjectResult(string? Closed, string Message);

[McpServerToolType]
public static class ProjectTools
{
    [McpServerTool(Name = "logix_open_project")]
    [Description("Opens a Logix Designer project (.ACD or .L5X) for browsing and editing. Open the file the engineer " +
                 "names, as it is: do not convert a .ACD to .L5X first. Converting needs the same SDK load, and a .L5X " +
                 "session cannot build, go online or download. The file is copied to a private working copy first; the " +
                 "original is never changed. Expect a .ACD to take about a minute to open in the Logix Designer SDK; the " +
                 "session then stays open, so later calls are quick. A .L5X opens as a file in seconds. If a .ACD fails " +
                 "to open, tell the engineer why instead of switching to .L5X. Opening a project closes the one open before.")]
    public static async Task<OpenProjectResult> OpenProject(
        ProjectSessions sessions,
        IProgress<ProgressNotificationValue> progress,
        [Description("Full path of the .ACD or .L5X file.")] string path,
        [Description("Drop unsaved changes in the currently open project (default false).")] bool discardUnsaved = false,
        CancellationToken ct = default)
    {
        using var heartbeat = Heartbeat.Start(progress, "Opening project");
        var (s, seconds) = await sessions.OpenAsync(path, discardUnsaved, heartbeat.Say, ct).ConfigureAwait(false);
        var sum = s.Reader.Summary();
        var mode = s.Sdk is null ? "file" : "sdk";
        return new OpenProjectResult(
            Project: s.SourcePath, Mode: mode, Controller: sum.Controller,
            Programs: sum.Programs.Count, Routines: sum.Programs.Sum(p => p.Routines.Count),
            ControllerTags: sum.ControllerTags, ProgramTags: sum.ProgramTags,
            DataTypes: sum.DataTypes, AddOnInstructions: sum.AddOnInstructions, Modules: sum.Modules,
            WorkingCopy: s.WorkingFile, Seconds: seconds,
            Message: (mode == "sdk"
                ? $"Opened '{s.Name}' in the Logix Designer SDK from a working copy."
                : $"Opened '{s.Name}' as a file from a working copy.") +
                     (s.Reader.Partial is { } p ? $" Note: this L5X is a partial export ({p}), not a whole project." : "") +
                     " Use logix_project_summary for tasks, programs and routines.");
    }

    [McpServerTool(Name = "logix_close_project")]
    [Description("Closes the open project, releases its SDK session and deletes its working copy. " +
                 "Refuses when there are unsaved changes unless discardUnsaved=true.")]
    public static async Task<CloseProjectResult> CloseProject(
        ProjectSessions sessions,
        [Description("Drop unsaved changes (default false).")] bool discardUnsaved = false)
    {
        var name = await sessions.CloseAsync(discardUnsaved).ConfigureAwait(false);
        return new CloseProjectResult(name, name is null ? "No project was open." : $"Closed '{name}'.");
    }

    [McpServerTool(Name = "logix_project_summary", ReadOnly = true)]
    [Description("The open project's controller (type, revision, comm path), counts, tasks with their programs, " +
                 "and every program with its routines (type and rung or line count).")]
    public static ProjectSummary ProjectSummary(ProjectSessions sessions) => sessions.Require().Reader.Summary();
}

/// <summary>Sends an MCP progress notification every few seconds while a long call runs, so the client knows it is alive.</summary>
internal sealed class Heartbeat : IDisposable
{
    private readonly IProgress<ProgressNotificationValue>? _progress;
    private readonly string _what;
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    private readonly Timer _timer;
    private string _message;
    private int _tick;

    private Heartbeat(IProgress<ProgressNotificationValue>? progress, string what)
    {
        _progress = progress;
        _what = what;
        _message = what + "…";
        _timer = new Timer(_ => Report(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public static Heartbeat Start(IProgress<ProgressNotificationValue>? progress, string what) => new(progress, what);

    /// <summary>Changes the message and reports it now.</summary>
    public void Say(string message)
    {
        _message = message;
        Report();
    }

    private void Report()
    {
        var n = Interlocked.Increment(ref _tick);
        _progress?.Report(new ProgressNotificationValue
        {
            Progress = n,
            Message = $"{_message} ({_sw.Elapsed.TotalSeconds:0} s)",
        });
    }

    public void Dispose() => _timer.Dispose();
}
