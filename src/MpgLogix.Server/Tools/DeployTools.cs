using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using MpgLogix.Core.Online;
using MpgLogix.Server.Sessions;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace MpgLogix.Server.Tools;

public sealed record DeployResult(string Status, string? CommPath, string? Mode, DeviceInfo? Device, double Seconds, string Message);

public sealed record TestExpect(string Tag, string Value, double? Tolerance = null);

public sealed record TestStep(string? Name = null, TagValueInput[]? Set = null, int WaitMs = 0, TestExpect[]? Expect = null, int WithinMs = 0);

public sealed record TestCheck(string Tag, string Expected, object? Actual, bool Passed, string? Error);

public sealed record TestStepResult(int Step, string? Name, IReadOnlyList<TagWrite> Writes, IReadOnlyList<TestCheck> Checks, bool Passed, string? Error);

public sealed record TestResult(bool Passed, IReadOnlyList<TestStepResult> Steps, IReadOnlyList<TagWrite> Restored, IReadOnlyList<string> Notes, double Seconds, string Message);

/// <summary>Download, controller mode changes, and scripted tests on an emulated controller.</summary>
public static partial class OnlineTools
{
    // ── download ──────────────────────────────────────────────────────────────

    [McpServerTool(Name = "logix_download", Destructive = true)]
    [Description("Downloads the open project to the controller at commPath (default: the project's own path), " +
                 "replacing everything the controller holds; the controller stops and ends in Program mode unless " +
                 "thenRun=true. Off unless the server's download setting is on. The engineer approves it in a form first; " +
                 "where the form is off or not shown, two calls: the first only describes the download and returns a confirmation " +
                 "token; the second, with the same arguments and confirm=<token>, downloads. Only on the engineer's explicit request.")]
    public static async Task<DeployResult> Download(
        McpServer server, ProjectSessions sessions, ServerSettings settings, Confirmations confirmations, Approvals approvals,
        IProgress<ProgressNotificationValue> progress,
        [Description("Communications path, e.g. EmulateEthernet\\127.0.0.1. Default: the project's own path.")] string? commPath = null,
        [Description("Put the controller in Run after the download (default false: it stays in Program).")] bool thenRun = false,
        [Description("The token from the first call, once the engineer has approved.")] string? confirm = null,
        CancellationToken ct = default)
    {
        if (!settings.EnableDownload)
            throw new ToolException($"Downloads are turned off. They are turned on with {ServerSettings.DownloadVariable}=1 in this server's settings (then restart it).");
        if (thenRun && !settings.EnableLiveWrites)
            throw new ToolException($"thenRun changes the controller's mode, which needs live writes turned on ({ServerSettings.LiveWritesVariable}=1). " +
                                    "Download without it, or turn the setting on. Nothing was changed.");
        var s = sessions.Require();
        using var heartbeat = Heartbeat.Start(progress, "Download");
        await s.EnsureSdkAsync(heartbeat.Say, ct).ConfigureAwait(false);
        var current = await s.WithSdkAsync(p => p.GetCommunicationsPathAsync(ct), ct).ConfigureAwait(false);
        var wanted = string.IsNullOrWhiteSpace(commPath) ? s.OnlinePath ?? current : commPath.Trim();
        var (path, device) = await CheckTargetAsync(wanted, settings, ct).ConfigureAwait(false);
        var info = s.Reader.Summary().Controller;
        string? modeBefore = null;
        try { modeBefore = (await s.WithSdkAsync(p => p.ReadControllerModeAsync(ct), ct).ConfigureAwait(false)).ToString(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* an empty controller has no mode to read */ }
        var stopFirst = modeBefore is not (null or "Program");

        var request = JsonSerializer.Serialize(new { Path = path.ToString(), s.SourcePath, Changes = s.UnsavedChanges.ToList(), thenRun, device?.SerialNumber, modeBefore });
        string? approvedBy = null;
        if (confirm is null)
        {
            var who = device is null ? $"the controller at {path}" : $"the {device.ProductName} at {path} (serial {device.SerialNumber})";
            var summary =
                $"Download '{s.Name}' ({info.Name}, {info.ProcessorType} v{info.Revision}" +
                (s.UnsavedChanges.Count > 0 ? $", with {s.UnsavedChanges.Count} unsaved change(s)" : "") +
                $") to {who}. Everything on the controller is replaced: its logic, tags and current tag values (they become the project's). " +
                (stopFirst ? $"It is in {modeBefore} now: it is switched to Program first and stops running" : "It is not running during the download") +
                (thenRun ? ", then it is put in Run." : " and is left in Program.") +
                (s.IsOnline ? " The project goes offline first." : "");
            var approval = await approvals.RequestAsync(server, "Download the project to a controller", summary, ct).ConfigureAwait(false);
            if (!approval.Approved)
            {
                var token = confirmations.Issue(request);
                return new DeployResult("confirm", path.ToString(), null, device, 0,
                    summary + $" Nothing has been changed yet. To go ahead, call again with the same arguments and confirm=\"{token}\" " +
                    $"(valid {Confirmations.Lifetime.TotalMinutes:0} minutes), only after the engineer approves.");
            }
            approvedBy = approval.By;
        }
        else if (confirmations.Redeem(confirm, request) is { } refused) throw new ToolException(refused + " Nothing was changed.");

        var sw = Stopwatch.StartNew();
        if (s.IsOnline)
        {
            heartbeat.Say("Going offline…");
            await s.WithSdkAsync(p => p.GoOfflineAsync(ct), ct).ConfigureAwait(false);
            s.OnlinePath = null;
        }
        if (!string.Equals(path.ToString(), current, StringComparison.OrdinalIgnoreCase))
        {
            await s.WithSdkAsync(p => p.SetCommunicationsPathAsync(path.ToString(), ct), ct).ConfigureAwait(false);
            s.UnsavedChanges.Add($"communications path set to {path}");
        }
        if (stopFirst)
        {
            heartbeat.Say("Switching to Program…");
            try { await s.WithSdkAsync(p => p.ChangeControllerModeAsync(RequestedControllerMode.Program, ct), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ToolException($"The controller at {path} could not be switched to Program for the download: {SdkErrors.Describe(ex)} Nothing was downloaded.", ex);
            }
        }
        heartbeat.Say($"Downloading to {path}…");
        try
        {
            await s.WithSdkAsync(p => p.DownloadAsync(ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ActivityLog.Write("download FAILED", path.ToString(), s.Name, SdkErrors.Describe(ex));
            throw new ToolException($"The download to {path} failed: {SdkErrors.Describe(ex)} The controller may hold no project or part of one now; " +
                                    "check it in Studio before going on.", ex);
        }
        s.UnsavedChanges.Add($"downloaded to {path}");
        var downloaded = Math.Round(sw.Elapsed.TotalSeconds, 1);

        heartbeat.Say("Going online…");
        string? mode = null;
        var notes = "";
        try
        {
            await s.WithSdkAsync(p => p.GoOnlineAsync(ct), ct).ConfigureAwait(false);
            s.OnlinePath = path.ToString();
            if (thenRun)
            {
                heartbeat.Say("Switching to Run…");
                await s.WithSdkAsync(p => p.ChangeControllerModeAsync(RequestedControllerMode.Run, ct), ct).ConfigureAwait(false);
            }
            mode = (await s.WithSdkAsync(p => p.ReadControllerModeAsync(ct), ct).ConfigureAwait(false)).ToString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes = $" Afterwards: {SdkErrors.Describe(ex)}" + (thenRun ? " The controller was not put in Run." : "");
        }
        ActivityLog.Write("download", path.ToString(), s.Name, $"{downloaded} s" + (stopFirst ? $", switched from {modeBefore} to Program first" : "") + (mode is null ? "" : $", now in {mode}") + notes + Approved(approvedBy));
        return new DeployResult("downloaded", path.ToString(), mode, device, Math.Round(sw.Elapsed.TotalSeconds, 1),
            $"Downloaded '{s.Name}' to {path} in {downloaded} s" + (mode is null ? "." : $"; the project is online and the controller is in {mode}.") + notes +
            " Save the project now (logix_save_project): the controller only goes online with this exact project, so the saved file must match it.");
    }

    // ── mode ──────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "logix_set_mode", Destructive = true)]
    [Description("Changes the online controller's mode to run, program or test. Run starts the logic (outputs are " +
                 "driven); program stops it. Off unless the server's live-writes setting is on. The engineer approves it in a " +
                 "form first; where the form is off or not shown, two calls: the first returns a summary and a confirmation token; " +
                 "the second, with the same arguments and confirm=<token>, changes the mode. Only on the engineer's explicit request.")]
    public static async Task<DeployResult> SetMode(
        McpServer server, ProjectSessions sessions, ServerSettings settings, Confirmations confirmations, Approvals approvals,
        [Description("run, program or test.")] string mode,
        [Description("The token from the first call, once the engineer has approved.")] string? confirm = null,
        CancellationToken ct = default)
    {
        if (!settings.EnableLiveWrites)
            throw new ToolException($"Mode changes are turned off. They are turned on with {ServerSettings.LiveWritesVariable}=1 in this server's settings (then restart it).");
        var s = await RequireOnlineAsync(sessions, ct).ConfigureAwait(false);
        var requested = mode.Trim().ToLowerInvariant() switch
        {
            "run" or "rem run" => RequestedControllerMode.Run,
            "program" or "prog" or "rem prog" => RequestedControllerMode.Program,
            "test" or "rem test" => RequestedControllerMode.Test,
            _ => throw new ToolException($"mode '{mode}' is not run, program or test."),
        };
        var now = await s.WithSdkAsync(p => p.ReadControllerModeAsync(ct), ct).ConfigureAwait(false);
        if (now.ToString() == requested.ToString())
            return new DeployResult("unchanged", s.OnlinePath, now.ToString(), null, 0, $"The controller at {s.OnlinePath} is already in {now}.");

        var request = JsonSerializer.Serialize(new { s.OnlinePath, From = now.ToString(), To = requested.ToString() });
        string? approvedBy = null;
        if (confirm is null)
        {
            var effect = requested switch
            {
                RequestedControllerMode.Run => "The logic starts executing and drives outputs.",
                RequestedControllerMode.Program => "The logic stops executing; outputs go to their Program-mode states.",
                _ => "The logic executes but outputs are not driven.",
            };
            var summary = $"Change the controller at {s.OnlinePath} from {now} to {requested}. {effect}";
            var approval = await approvals.RequestAsync(server, $"Put the controller in {requested}", summary, ct).ConfigureAwait(false);
            if (!approval.Approved)
            {
                var token = confirmations.Issue(request);
                return new DeployResult("confirm", s.OnlinePath, now.ToString(), null, 0,
                    summary + $" Nothing has been changed yet. To go ahead, call again with the same arguments and confirm=\"{token}\" " +
                    $"(valid {Confirmations.Lifetime.TotalMinutes:0} minutes), only after the engineer approves.");
            }
            approvedBy = approval.By;
        }
        else if (confirmations.Redeem(confirm, request) is { } refused) throw new ToolException(refused + " Nothing was changed.");
        try
        {
            await s.WithSdkAsync(p => p.ChangeControllerModeAsync(requested, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ToolException($"The controller at {s.OnlinePath} refused the change to {requested}: {SdkErrors.Describe(ex)}", ex);
        }
        var after = await s.WithSdkAsync(p => p.ReadControllerModeAsync(ct), ct).ConfigureAwait(false);
        ActivityLog.Write("mode change", s.OnlinePath, s.Name, $"{now} -> {after}" + Approved(approvedBy));
        return new DeployResult("changed", s.OnlinePath, after.ToString(), null, 0, $"The controller at {s.OnlinePath} is now in {after} (was {now}).");
    }

    // ── test ──────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "logix_test_on_echo")]
    [Description("Runs a scripted test on a FactoryTalk Logix Echo emulated controller the project is online with, " +
                 "in Run: each step writes values (members, elements and bits allowed), waits, and checks expected " +
                 "values, keeping on checking up to withinMs. Reports pass or fail per check. By default every value " +
                 "written is put back afterwards. Needs the live-writes setting; refused on anything but Echo. The engineer " +
                 "approves the test once, in a form, before it starts (unless the form is off).")]
    public static async Task<TestResult> TestOnEcho(
        McpServer server, ProjectSessions sessions, ServerSettings settings, Approvals approvals, IProgress<ProgressNotificationValue> progress,
        [Description("Steps, in order, e.g. {name: \"start\", set: [{tag: \"Start_PB\", value: \"1\"}], waitMs: 500, " +
                     "expect: [{tag: \"Motor_Run\", value: \"1\"}], withinMs: 2000}. A REAL check passes within tolerance (default 0.0001 relative).")] TestStep[] steps,
        [Description("Program whose tags are looked up first; omit for controller scope.")] string? program = null,
        [Description("Write back the values found before the test (default true).")] bool restore = true,
        [Description("Stop at the first failing step (default true).")] bool stopOnFailure = true,
        CancellationToken ct = default)
    {
        if (!settings.EnableLiveWrites)
            throw new ToolException($"Tests write tags, which needs live writes turned on ({ServerSettings.LiveWritesVariable}=1). Nothing was changed.");
        var s = await RequireOnlineAsync(sessions, ct).ConfigureAwait(false);
        await RequireEchoAsync(s.OnlinePath!, ct).ConfigureAwait(false);
        if (steps.Length == 0) throw new ToolException("No steps given.");
        if (steps.Length > 50) throw new ToolException("At most 50 steps a test.");
        if (steps.Any(x => x.WaitMs is < 0 or > 60_000 || x.WithinMs is < 0 or > 60_000))
            throw new ToolException("waitMs and withinMs are 0 to 60000.");
        var mode = await s.WithSdkAsync(p => p.ReadControllerModeAsync(ct), ct).ConfigureAwait(false);
        if (mode != ControllerMode.Run)
            throw new ToolException($"The controller is in {mode}, so the logic is not running and outputs will not follow. Put it in Run with logix_set_mode first. Nothing was changed.");

        // One form for the whole test: its writes, and the writes that put the values back.
        var written = steps.SelectMany(x => x.Set ?? []).Select(v => v.Tag).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var approvedBy = written.Count == 0 ? null : (await approvals.RequestAsync(server, "Run a test on the Echo controller",
            $"Run a {steps.Length}-step test on the Echo emulated controller at {s.OnlinePath} ({s.Name}), in Run. " +
            $"It writes these tags: {string.Join(", ", written)} (members are written by rewriting the whole tag)" +
            (restore ? ", and puts their original values back at the end." : "; the values written are left in place (restore=false)."),
            ct).ConfigureAwait(false)).By;

        using var heartbeat = Heartbeat.Start(progress, "Test on Echo");
        var sw = Stopwatch.StartNew();
        var originals = new List<TagValueInput>();
        var notes = new List<string>();
        var results = new List<TestStepResult>();
        var restored = new List<TagWrite>();
        try
        {
            for (var i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                heartbeat.Say($"Step {i + 1} of {steps.Length}{(step.Name is null ? "" : $": {step.Name}")}");
                IReadOnlyList<TagWrite> writes = [];
                try
                {
                    if (step.Set is { Length: > 0 })
                    {
                        var w = await WriteTagsCoreAsync(sessions, settings, step.Set, program, rewriteWholeTag: true, approve: null, ct).ConfigureAwait(false);
                        writes = w.Writes;
                        foreach (var x in w.Writes)
                            if (x.Before is not null && !originals.Any(o => o.Tag.Equals(x.Tag, StringComparison.OrdinalIgnoreCase)))
                                originals.Add(new TagValueInput(x.Tag, x.Before));
                        foreach (var n in w.Notes.Where(n => n.Contains("AOI", StringComparison.Ordinal)))
                            if (!notes.Contains(n)) notes.Add(n);
                    }
                    if (step.WaitMs > 0) await Task.Delay(step.WaitMs, ct).ConfigureAwait(false);
                    var checks = await CheckAsync(sessions, step.Expect ?? [], program, step.WithinMs, ct).ConfigureAwait(false);
                    var passed = checks.All(c => c.Passed);
                    results.Add(new TestStepResult(i + 1, step.Name, writes, checks, passed, null));
                    if (!passed && stopOnFailure) break;
                }
                catch (ToolException ex)
                {
                    results.Add(new TestStepResult(i + 1, step.Name, writes, [], false, ex.Message));
                    break;
                }
            }
        }
        finally
        {
            if (restore && originals.Count > 0)
            {
                heartbeat.Say("Putting the original values back…");
                try
                {
                    originals.Reverse();
                    var back = await WriteTagsCoreAsync(sessions, settings, originals.ToArray(), program, rewriteWholeTag: true, approve: null, CancellationToken.None).ConfigureAwait(false);
                    restored.AddRange(back.Writes);
                }
                catch (ToolException ex) { notes.Add("Putting the original values back failed: " + ex.Message); }
            }
        }

        var ok = results.Count == steps.Length && results.All(r => r.Passed);
        var failedAt = results.FirstOrDefault(r => !r.Passed);
        if (!restore && originals.Count > 0) notes.Add("The values written were left in place (restore=false).");
        ActivityLog.Write("test on Echo", s.OnlinePath, s.Name, (ok ? "PASSED" : "FAILED") + $", {results.Count} of {steps.Length} step(s) run" + (restored.Count > 0 ? $", {restored.Count} value(s) put back" : "") + Approved(approvedBy));
        return new TestResult(ok, results, restored, notes, Math.Round(sw.Elapsed.TotalSeconds, 1),
            ok ? $"PASSED: all {steps.Length} step(s) on {s.OnlinePath}."
               : $"FAILED at step {failedAt?.Step}{(failedAt?.Name is null ? "" : $" ({failedAt.Name})")}: " +
                 (failedAt?.Error ?? string.Join("; ", failedAt?.Checks.Where(c => !c.Passed).Select(c => $"{c.Tag} is {c.Actual ?? c.Error}, expected {c.Expected}") ?? [])) +
                 (results.Count + 1 == steps.Length ? $". Step {steps.Length} was not run." : results.Count < steps.Length ? $". Steps {results.Count + 1} to {steps.Length} were not run." : "."));
    }

    /// <summary>Reads the expected tags, again until withinMs has passed, until all match.</summary>
    private static async Task<List<TestCheck>> CheckAsync(ProjectSessions sessions, TestExpect[] expects, string? program, int withinMs, CancellationToken ct)
    {
        if (expects.Length == 0) return [];
        var until = Stopwatch.StartNew();
        while (true)
        {
            var read = await ReadTags(sessions, expects.Select(e => e.Tag).ToArray(), program, ct).ConfigureAwait(false);
            var checks = expects.Select((e, i) =>
            {
                var r = read.Tags[i];
                return r.Error is not null
                    ? new TestCheck(e.Tag, e.Value, null, false, r.Error)
                    : new TestCheck(e.Tag, e.Value, r.Value, Matches(r.Value, e.Value, e.Tolerance), null);
            }).ToList();
            if (checks.All(c => c.Passed) || checks.Any(c => c.Error is not null) || until.ElapsedMilliseconds >= withinMs) return checks;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a value read matches the expected text: numbers by value (REALs within a tolerance), BOOLs as 0/1 or true/false, text exactly.</summary>
    internal static bool Matches(object? actual, string expected, double? tolerance)
    {
        var e = expected.Trim();
        if (actual is bool b) actual = b ? 1 : 0;
        if (e.Equals("true", StringComparison.OrdinalIgnoreCase)) e = "1";
        else if (e.Equals("false", StringComparison.OrdinalIgnoreCase)) e = "0";
        var text = Convert.ToString(actual, CultureInfo.InvariantCulture) ?? "";
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
            double.TryParse(e, NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
        {
            var tol = tolerance ?? (actual is float or double ? 1e-4 * Math.Max(1, Math.Abs(x)) : 0);
            return Math.Abs(a - x) <= tol;
        }
        if (e.Length >= 2 && e[0] == '"' && e[^1] == '"') e = e[1..^1];
        return string.Equals(text, e, StringComparison.Ordinal);
    }

    /// <summary>Refuses anything but a local FactoryTalk Logix Echo controller, whatever the server's settings.</summary>
    private static async Task RequireEchoAsync(string onlinePath, CancellationToken ct)
    {
        var problem = EchoCheck.PathProblem(CommPath.Parse(onlinePath), EchoCheck.IsLocalAddress, out var ip);
        if (problem is not null) throw new ToolException("logix_test_on_echo runs only on FactoryTalk Logix Echo: " + problem + " Nothing was changed.");
        DeviceIdentity id;
        try { id = await ListIdentity.QueryAsync(ip!, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new ToolException($"No controller answered at {ip}. Nothing was changed.", ex);
        }
        if (EchoCheck.DeviceProblem(id) is { } bad) throw new ToolException("logix_test_on_echo runs only on FactoryTalk Logix Echo: " + bad + " Nothing was changed.");
    }
}
