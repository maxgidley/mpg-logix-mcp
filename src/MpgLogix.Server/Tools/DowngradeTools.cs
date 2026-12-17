using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using MpgLogix.Core.Downgrade;
using MpgLogix.Core.L5x;
using MpgLogix.Server.Sessions;
using RockwellAutomation.LogixDesigner;
using IOperationEvent = RockwellAutomation.LogixDesigner.Logging.IOperationEvent;

namespace MpgLogix.Server.Tools;

public sealed record DowngradeResult(
    string Path, int FromRevision, string? ToRevision, string? ControllerType,
    IReadOnlyList<string> Changes, IReadOnlyList<string> Warnings, ProjectComparison Comparison,
    double Seconds, string Message);

[McpServerToolType]
public static class DowngradeTools
{
    [McpServerTool(Name = "logix_downgrade_project")]
    [Description("Takes a project down to an older Logix Designer major revision (v37 down to v31) and writes it to a new " +
                 ".ACD; the source is never changed. Downgrades the open project (unsaved changes included) unless path " +
                 "names another file. The project is exported to L5X, rewritten one version at a time (settings and " +
                 "attributes the older version lacks are removed, v36 instruction names such as MOVE become MOV, and so on), " +
                 "and imported into the older version, which becomes the open project. Refuses with the reason when the " +
                 "older version cannot hold the project (for example equipment phases on a 5580 below v32). Reports what " +
                 "changed, and compares the result with the source: programs, routines, rungs, AOIs, tags, modules and data " +
                 "types. If Logix Designer refuses the import, its itemized import log is returned. The SDK does not check " +
                 "rung text: run Verify in Studio on the result.")]
    public static async Task<DowngradeResult> Downgrade(
        ProjectSessions sessions,
        IProgress<ProgressNotificationValue> progress,
        [Description("Target major revision, e.g. 35. Must be older than the project's, and v31 or later.")] int majorRevision,
        [Description("Full path of the new .ACD file; it must not exist.")] string outputPath,
        [Description("A .ACD or .L5X file to downgrade instead of the open project.")] string? path = null,
        [Description("When path is given, drop unsaved changes in the open project (default false).")] bool discardUnsaved = false,
        CancellationToken ct = default)
    {
        var dest = FileTools.FullPath(outputPath, "outputPath");
        if (!dest.EndsWith(".ACD", StringComparison.OrdinalIgnoreCase)) throw new ToolException("outputPath must end in .ACD. Nothing was written.");
        if (File.Exists(dest)) throw new ToolException($"'{dest}' already exists; choose a new file name. Nothing was written.");
        if (!Directory.Exists(System.IO.Path.GetDirectoryName(dest))) throw new ToolException($"The folder for '{dest}' does not exist. Nothing was written.");
        if (majorRevision < Downgrader.OldestTarget || !LogixInstall.InstalledMajorRevisions().Contains(majorRevision))
            throw new ToolException($"Logix Designer v{majorRevision} is not installed or not supported by the SDK (v{Downgrader.OldestTarget} and later). Nothing was written.");

        ProjectSession? current = null;
        string? src = null;
        if (path is null)
        {
            current = sessions.Require();
            current.RequireOffline("downgrading the project");
        }
        else
        {
            src = FileTools.FullPath(path, "path");
            if (!File.Exists(src)) throw new ToolException($"File not found: {src}");
            if (ProjectSessions.KindOf(src) is null) throw new ToolException($"'{System.IO.Path.GetFileName(src)}' is not a .ACD or .L5X file.");
            sessions.CheckUnsaved(discardUnsaved);
        }

        using var heartbeat = Heartbeat.Start(progress, "Downgrading project");
        var sw = Stopwatch.StartNew();
        var stem = System.IO.Path.GetFileNameWithoutExtension(dest);
        var folder = sessions.NewWorkFolder(stem);
        var keepFolder = false;
        try
        {
            // 1. The source as a whole-project L5X.
            var source = System.IO.Path.Combine(folder, "source.L5X");
            if (current is not null)
            {
                heartbeat.Say("Writing the open project as L5X…");
                await current.WriteToAsync(source, heartbeat.Say, ct).ConfigureAwait(false);
            }
            else if (src!.EndsWith(".L5X", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(src, source);
            }
            else
            {
                heartbeat.Say("Opening the project to export it (about a minute)…");
                var copy = System.IO.Path.Combine(folder, "source.ACD");
                File.Copy(src, copy);
                var opened = await LogixProject.OpenLogixProjectAsync(copy, (IOperationEvent?)null, ct).ConfigureAwait(false);
                try { await opened.SaveAsAsync(source, true, true, ct).ConfigureAwait(false); }
                finally { await DisposeAsync(opened).ConfigureAwait(false); }
            }
            var doc = L5xText.Load(source);

            // 2. Can the older version hold it?
            var check = Downgrader.Check(doc, majorRevision);
            if (!check.Ok) throw new ToolException(string.Join(" ", check.Blocking) + " Nothing was written.");
            var type = check.ProcessorType ?? throw new ToolException("The project names no controller type. Nothing was written.");
            var name = doc.Root!.Element("Controller")!.Attr("Name") ?? "Controller";

            // Logix Designer opens one project of a version at a time: an open project of the target version must go.
            if (sessions.Current is { } open && open != current && MajorOf(open) == majorRevision)
                await sessions.CloseAsync(discardUnsaved).ConfigureAwait(false);

            // 3. The numbers the target version gives this controller type, from an empty project.
            heartbeat.Say($"Reading what v{majorRevision} gives a {type}…");
            var target = DowngradeTarget.FromEmptyProject(await EmptyProjectAsync(folder, majorRevision, type, name, ct).ConfigureAwait(false));

            // 4. Rewrite.
            var changes = Downgrader.Apply(doc, target);
            var converted = System.IO.Path.Combine(folder, stem + ".L5X");
            doc.Save(converted);

            // 5. Import into the older version.
            heartbeat.Say($"Importing into Logix Designer v{majorRevision} (a few minutes for a large project)…");
            LogixProject project;
            try
            {
                project = await LogixProject.OpenLogixProjectAsync(converted, (IOperationEvent?)null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var kept = System.IO.Path.ChangeExtension(dest, ".failed.L5X");
                File.Copy(converted, kept, overwrite: true);
                heartbeat.Say("The import failed; importing the parts one by one for Logix Designer's error log…");
                var log = await DiagnoseAsync(folder, majorRevision, type, name, doc, ct).ConfigureAwait(false);
                throw new ToolException($"Logix Designer v{majorRevision} refused the downgraded project: {SdkErrors.Describe(ex)}{log} " +
                                        $"The downgraded L5X is kept at '{kept}'. Nothing was written to '{dest}'.", ex);
            }

            var working = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(dest));
            try
            {
                await project.SaveAsAsync(working, true, false, ct).ConfigureAwait(false);
                File.Copy(working, dest, overwrite: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await DisposeAsync(project).ConfigureAwait(false);
                throw new ToolException($"The project was downgraded but could not be saved: {SdkErrors.Describe(ex)}. Nothing was written to '{dest}'.", ex);
            }

            // 6. The result becomes the open project; compare it with what was imported.
            keepFolder = true;
            heartbeat.Say("Comparing the result with the source…");
            var session = await sessions.AdoptAsync(dest, folder, working, project, ct).ConfigureAwait(false);
            var comparison = ProjectComparison.Compare(doc, L5xText.Load(session.ExportPath));
            var info = session.Reader.ControllerInfo();

            var notes = new List<string>();
            if (!comparison.LogicUnchanged)
                notes.Add($"The logic did not all come through: {comparison.ChangedRungCount} rung(s) differ or are missing" +
                          (comparison.Counts.Where(c => !c.Same).Select(c => $"{c.What} {c.Before} to {c.After}").ToList() is { Count: > 0 } diff ? $"; {string.Join(", ", diff)}" : "") + ".");
            else
                notes.Add("Every program, routine, rung, AOI and task came through unchanged.");
            if (comparison.DataTypesGone.Count > 0)
                notes.Add($"{comparison.DataTypesGone.Count} data type(s) v{majorRevision} does not have were left out, such as {string.Join(", ", comparison.DataTypesGone.Take(5))}.");
            if (comparison.TagTypeChangeCount > 0)
                notes.Add($"{comparison.TagTypeChangeCount} tag(s) changed data type, such as {comparison.TagTypeChanges[0]}.");

            return new DowngradeResult(dest, check.SourceMajor, info.Revision, info.ProcessorType, changes, check.Warnings, comparison,
                Math.Round(sw.Elapsed.TotalSeconds, 1),
                $"Downgraded from v{check.SourceMajor} to v{info.Revision} ({info.ProcessorType}) and saved as '{dest}', now the open project. " +
                string.Join(" ", notes) +
                (path is null ? "" : $" The source '{path}' was not changed.") +
                " Open it in Studio and run Verify before using it.");
        }
        finally
        {
            if (!keepFolder) TryDeleteFolder(folder);
        }
    }

    /// <summary>Creates an empty project of the target version and type, exports it, and closes it.</summary>
    private static async Task<System.Xml.Linq.XDocument> EmptyProjectAsync(string folder, int major, string type, string name, CancellationToken ct)
    {
        var acd = System.IO.Path.Combine(folder, "empty.ACD");
        var l5x = System.IO.Path.Combine(folder, "empty.L5X");
        LogixProject empty;
        try
        {
            empty = await LogixProject.CreateNewProjectAsync(acd, (uint)major, type, name, (IOperationEvent?)null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ToolException($"Logix Designer v{major} could not create a {type} project: {SdkErrors.Describe(ex)} " +
                                    $"The controller type may not exist in v{major} (logix_list_controller_types lists them). Nothing was written.", ex);
        }
        try { await empty.SaveAsAsync(l5x, true, true, ct).ConfigureAwait(false); }
        finally { await DisposeAsync(empty).ConfigureAwait(false); }
        return L5xText.Load(l5x);
    }

    /// <summary>
    /// Opening a whole L5X reports only that the import was aborted. A partial import of the same content into an empty
    /// project returns Logix Designer's import log; this returns its problems as text for the error message.
    /// </summary>
    private static async Task<string> DiagnoseAsync(string folder, int major, string type, string name, System.Xml.Linq.XDocument doc, CancellationToken ct)
    {
        LogixProject? probe = null;
        try
        {
            probe = await LogixProject.CreateNewProjectAsync(System.IO.Path.Combine(folder, "diagnose.ACD"), (uint)major, type, name, (IOperationEvent?)null, ct)
                                      .ConfigureAwait(false);
            await SdkXml.ImportAsync(probe, folder, "Controller", Downgrader.ForDiagnosis(doc), ct).ConfigureAwait(false);
            return " Its components import without errors on their own, so the problem is in the controller's own settings or its safety partner.";
        }
        catch (SdkImportException ix)
        {
            var problems = ix.Log.Take(15).ToList();
            return problems.Count == 0 ? $" Diagnosis: {ix.Message}"
                : $" Logix Designer's import log ({ix.Log.Count} problem(s)): {string.Join(" | ", problems)}" + (ix.Log.Count > problems.Count ? " | …" : "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $" (The error log could not be read: {SdkErrors.Describe(ex)})";
        }
        finally
        {
            if (probe is not null) await DisposeAsync(probe).ConfigureAwait(false);
        }
    }

    private static int MajorOf(ProjectSession s) =>
        int.TryParse(s.Reader.ControllerInfo().Revision?.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;

    private static async Task DisposeAsync(LogixProject project)
    {
        try { await Task.Run(project.Dispose).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
        catch { /* the handle only needs to go away */ }
    }

    private static void TryDeleteFolder(string folder)
    {
        try { Directory.Delete(folder, recursive: true); } catch { /* left for the stale-folder cleanup */ }
    }
}
