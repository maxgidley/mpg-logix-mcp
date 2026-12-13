using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;
using MpgLogix.Server.Sessions;
using RockwellAutomation.LogixDesigner;
using IOperationEvent = RockwellAutomation.LogixDesigner.Logging.IOperationEvent;

namespace MpgLogix.Server.Tools;

public sealed record ControllerTypesResult(IReadOnlyList<ControllerTypesForVersion> Versions, string Message);

public sealed record ControllerTypesForVersion(int MajorRevision, int Count, IReadOnlyList<string> ControllerTypes);

public sealed record NewProjectResult(
    string Path, string ControllerName, string ControllerType, int MajorRevision,
    IReadOnlyList<string> Contents, IReadOnlyList<string> Warnings, double Seconds, string Message);

public sealed record ConvertProjectResult(
    string Path, string? FromRevision, string? ToRevision, string? ControllerType, double Seconds, string Message);

[McpServerToolType]
public static class NewProjectTools
{
    [McpServerTool(Name = "logix_list_controller_types", ReadOnly = true)]
    [Description("Controller types Logix Designer can create projects for, per installed version (v31 and later). " +
                 "Use the exact name with logix_new_project.")]
    public static async Task<ControllerTypesResult> ListControllerTypes(
        [Description("One major revision, e.g. 36; omit for every installed version.")] int? majorRevision = null,
        [Description("Substring to filter on, e.g. 'L8' or '5069'.")] string? filter = null)
    {
        var versions = majorRevision is { } m
            ? [m]
            : LogixInstall.InstalledMajorRevisions().Where(v => v >= LogixInstall.MinSdkMajorRevision).ToList();
        var results = new List<ControllerTypesForVersion>();
        foreach (var v in versions)
        {
            var types = await ControllerTypesAsync(v).ConfigureAwait(false);
            if (types is null) continue;
            var shown = types.Where(t => filter is null || t.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)).Order().ToList();
            results.Add(new ControllerTypesForVersion(v, types.Count, shown));
        }
        if (results.Count == 0)
            throw new ToolException(majorRevision is { } mm
                ? $"Logix Designer v{mm} is not available to the SDK on this PC (the SDK supports v{LogixInstall.MinSdkMajorRevision} and later)."
                : "No Logix Designer version the SDK supports was found on this PC.");
        return new ControllerTypesResult(results,
            $"Versions: {string.Join(", ", results.Select(r => "v" + r.MajorRevision))}." + (filter is null ? "" : $" Filtered by '{filter}'."));
    }

    [McpServerTool(Name = "logix_new_project")]
    [Description("Creates a new .ACD project: controller type and Logix Designer version, controller name, and optionally " +
                 "the controller's built-in Ethernet IP address and its chassis size. By default it also adds MainTask " +
                 "(continuous) running MainProgram with an empty ladder MainRoutine, as Studio does. The new project " +
                 "becomes the open project (no reopen needed). Never overwrites a file. No controller is contacted.")]
    public static async Task<NewProjectResult> NewProject(
        ProjectSessions sessions,
        IProgress<ProgressNotificationValue> progress,
        [Description("Full path of the new .ACD file; it must not exist.")] string path,
        [Description("Exact controller type, e.g. 1756-L85E or 5069-L320ER (see logix_list_controller_types).")] string controllerType,
        [Description("Logix Designer major revision, e.g. 36.")] int majorRevision,
        [Description("Controller name.")] string controllerName,
        [Description("IPv4 address of the controller's built-in Ethernet port.")] string? ipAddress = null,
        [Description("Number of slots in the controller's chassis, e.g. 4, 7, 10, 13 or 17.")] int? chassisSize = null,
        [Description("Add MainTask, MainProgram and MainRoutine (default true).")] bool mainTask = true,
        [Description("Drop unsaved changes in the currently open project (default false).")] bool discardUnsaved = false,
        CancellationToken ct = default)
    {
        var full = FileTools.FullPath(path, "path");
        if (!full.EndsWith(".ACD", StringComparison.OrdinalIgnoreCase)) throw new ToolException("path must end in .ACD. Nothing was created.");
        if (File.Exists(full)) throw new ToolException($"'{full}' already exists; this tool never overwrites a project. Nothing was created.");
        if (!Directory.Exists(Path.GetDirectoryName(full))) throw new ToolException($"The folder for '{full}' does not exist. Nothing was created.");
        if (!LogixNames.IsValid(controllerName)) throw new ToolException($"'{controllerName}' is not a valid controller name. {LogixNames.Rule}");
        if (majorRevision < LogixInstall.MinSdkMajorRevision)
            throw new ToolException($"The Logix Designer SDK creates v{LogixInstall.MinSdkMajorRevision} and later projects, not v{majorRevision}. Nothing was created.");
        if (ipAddress is not null && !ControllerPorts.IsIPv4(ipAddress)) throw new ToolException($"'{ipAddress}' is not an IPv4 address. Nothing was created.");
        if (chassisSize is < 1 or > 30) throw new ToolException($"chassisSize {chassisSize} is out of range (1–30). Nothing was created.");
        sessions.CheckUnsaved(discardUnsaved);

        var types = await ControllerTypesAsync(majorRevision).ConfigureAwait(false)
                    ?? throw new ToolException($"Logix Designer v{majorRevision} is not installed (or not available to the SDK). Nothing was created.");
        var type = types.FirstOrDefault(t => t.Equals(controllerType.Trim(), StringComparison.OrdinalIgnoreCase));
        if (type is null)
        {
            var key = controllerType.Trim();
            var close = types.Where(t => t.Contains(key.Split('-').Last(), StringComparison.OrdinalIgnoreCase) ||
                                         t.StartsWith(key.Split('-')[0], StringComparison.OrdinalIgnoreCase)).Order().Take(20).ToList();
            throw new ToolException($"'{controllerType}' is not a controller type v{majorRevision} offers." +
                                    (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : "") + " Nothing was created.");
        }

        using var heartbeat = Heartbeat.Start(progress, "Creating project");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var folder = sessions.NewWorkFolder(Path.GetFileNameWithoutExtension(full));
        var working = Path.Combine(folder, Path.GetFileName(full));
        var contents = new List<string> { $"controller {controllerName} ({type}, v{majorRevision})" };
        var warnings = new List<string>();

        LogixProject project;
        try
        {
            project = await LogixProject.CreateNewProjectAsync(working, (uint)majorRevision, type, controllerName, (IOperationEvent?)null, ct)
                                        .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteFolder(folder);
            throw new ToolException($"The SDK could not create the project: {SdkErrors.Describe(ex)}. Nothing was created.", ex);
        }

        try
        {
            if (ipAddress is not null || chassisSize is not null)
            {
                heartbeat.Say("Setting the controller's IP address and chassis size…");
                var skipped = await SetControllerPortsAsync(project, folder, ipAddress, chassisSize, ct).ConfigureAwait(false);
                warnings.AddRange(skipped);
                if (ipAddress is not null && !skipped.Any(n => n.Contains("IP address"))) contents.Add($"Ethernet port {ipAddress}");
                if (chassisSize is not null && !skipped.Any(n => n.Contains("chassis"))) contents.Add($"{chassisSize}-slot chassis");
            }
            if (mainTask)
            {
                heartbeat.Say("Adding MainTask, MainProgram and MainRoutine…");
                var plan = await AddProgramAsync(project, folder,
                    new ProgramSpec("MainProgram", new TaskChoice("MainTask", "continuous")), ct).ConfigureAwait(false);
                if (plan.Ok) contents.Add("MainTask (continuous) running MainProgram with an empty ladder MainRoutine");
                else warnings.Add("MainTask was not added: " + plan.Refusal);
            }
            heartbeat.Say("Saving…");
            await project.SaveAsync(ct).ConfigureAwait(false);
            File.Copy(working, full, overwrite: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { project.Dispose(); } catch { }
            TryDeleteFolder(folder);
            var log = ex is SdkImportException ie && ie.Log.Count > 0 ? " SDK log: " + string.Join(" | ", ie.Log) : "";
            throw new ToolException($"Creating the project failed while setting it up: {SdkErrors.Describe(ex)}.{log} Nothing was written to '{full}'.", ex);
        }

        var session = await sessions.AdoptAsync(full, folder, working, project, ct).ConfigureAwait(false);
        var local = session.Reader.ListModules().FirstOrDefault();
        return new NewProjectResult(full, controllerName, type, majorRevision, contents, warnings,
            Math.Round(sw.Elapsed.TotalSeconds, 1),
            $"Created '{full}' and opened it: {string.Join("; ", contents)}." +
            (local is null ? "" : $" Controller module {local.Name} ({local.CatalogNumber}, firmware {local.Revision}).") +
            " No controller was contacted.");
    }

    [McpServerTool(Name = "logix_convert_project")]
    [Description("Converts a project to a newer Logix Designer major revision and writes it to a new .ACD (the source is " +
                 "never changed). Converts the open project (unsaved changes included) unless path names another file. " +
                 "The converted project becomes the open project. If the controller type does not exist in the new " +
                 "version, Logix Designer picks the closest match.")]
    public static async Task<ConvertProjectResult> ConvertProject(
        ProjectSessions sessions,
        IProgress<ProgressNotificationValue> progress,
        [Description("Target major revision, e.g. 37. Must be newer than the project's.")] int majorRevision,
        [Description("Full path of the new .ACD file; it must not exist.")] string outputPath,
        [Description("A .ACD or .L5X file to convert instead of the open project.")] string? path = null,
        [Description("When path is given, drop unsaved changes in the open project (default false).")] bool discardUnsaved = false,
        CancellationToken ct = default)
    {
        var dest = FileTools.FullPath(outputPath, "outputPath");
        if (!dest.EndsWith(".ACD", StringComparison.OrdinalIgnoreCase)) throw new ToolException("outputPath must end in .ACD. Nothing was converted.");
        if (File.Exists(dest)) throw new ToolException($"'{dest}' already exists; choose a new file name. Nothing was converted.");
        if (!Directory.Exists(Path.GetDirectoryName(dest))) throw new ToolException($"The folder for '{dest}' does not exist. Nothing was converted.");
        if (majorRevision < LogixInstall.MinSdkMajorRevision || !LogixInstall.InstalledMajorRevisions().Contains(majorRevision))
            throw new ToolException($"Logix Designer v{majorRevision} is not installed or not supported by the SDK. Nothing was converted.");

        string? fromRevision = null;
        ProjectSession? current = null;
        if (path is null)
        {
            current = sessions.Require();
            fromRevision = current.Reader.ControllerInfo().Revision;
            if (fromRevision is not null && int.TryParse(fromRevision.Split('.')[0], out var fromMajor) && fromMajor >= majorRevision)
                throw new ToolException($"The project is already v{fromRevision}; conversion only goes to a newer version. Nothing was converted.");
        }
        else
        {
            var src = FileTools.FullPath(path, "path");
            if (!File.Exists(src)) throw new ToolException($"File not found: {src}");
            if (ProjectSessions.KindOf(src) is null) throw new ToolException($"'{Path.GetFileName(src)}' is not a .ACD or .L5X file.");
            sessions.CheckUnsaved(discardUnsaved);
        }

        using var heartbeat = Heartbeat.Start(progress, "Converting project");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var folder = sessions.NewWorkFolder(Path.GetFileNameWithoutExtension(dest));
        var input = Path.Combine(folder, "input" + (path is null ? ".ACD" : Path.GetExtension(path)));
        var working = Path.Combine(folder, Path.GetFileName(dest));

        LogixProject converted;
        try
        {
            if (current is not null)
            {
                heartbeat.Say("Writing the open project for conversion…");
                await current.WriteToAsync(input, heartbeat.Say, ct).ConfigureAwait(false);
            }
            else
            {
                File.Copy(FileTools.FullPath(path!, "path"), input);
            }
            heartbeat.Say($"Converting to v{majorRevision} (this can take a few minutes)…");
            converted = await LogixProject.ConvertAsync(input, majorRevision, (IOperationEvent?)null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ToolException))
        {
            TryDeleteFolder(folder);
            throw new ToolException($"The conversion failed: {SdkErrors.Describe(ex)}. Nothing was written.", ex);
        }

        try
        {
            await converted.SaveAsAsync(working, true, false, ct).ConfigureAwait(false);
            File.Copy(working, dest, overwrite: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { converted.Dispose(); } catch { }
            TryDeleteFolder(folder);
            throw new ToolException($"The project converted but could not be saved: {SdkErrors.Describe(ex)}. Nothing was written to '{dest}'.", ex);
        }
        SdkXml.TryDelete(input);

        var session = await sessions.AdoptAsync(dest, folder, working, converted, ct).ConfigureAwait(false);
        var info = session.Reader.ControllerInfo();
        return new ConvertProjectResult(dest, fromRevision, info.Revision, info.ProcessorType, Math.Round(sw.Elapsed.TotalSeconds, 1),
            $"Converted to v{info.Revision} ({info.ProcessorType}) and saved as '{dest}', now the open project." +
            (path is null ? "" : $" The source '{path}' was not changed."));
    }

    /// <summary>Sets the IP address and chassis size on the controller's Local module; returns what could not be set.</summary>
    internal static async Task<List<string>> SetControllerPortsAsync(
        LogixProject project, string workFolder, string? ipAddress, int? chassisSize, CancellationToken ct)
    {
        const string modulesPath = "Controller/Modules";
        var modules = await SdkXml.ExportAsync(project, workFolder, modulesPath, ct).ConfigureAwait(false);
        var skipped = ControllerPorts.Set(modules, ipAddress, chassisSize);
        await SdkXml.ImportAsync(project, workFolder, modulesPath, modules, ct).ConfigureAwait(false);
        return skipped;
    }

    /// <summary>Plans a program (and its task) against the project and imports it: the program first, then the task that schedules it.</summary>
    internal static async Task<ProgramPlan> AddProgramAsync(LogixProject project, string workFolder, ProgramSpec spec, CancellationToken ct)
    {
        var tasksExport = await SdkXml.ExportAsync(project, workFolder, "Controller/Tasks", ct).ConfigureAwait(false);
        var programsExport = await SdkXml.ExportAsync(project, workFolder, "Controller/Programs", ct).ConfigureAwait(false);
        var plan = ProgramPlanner.Plan(spec,
            tasksExport.Descendants("Task"),
            programsExport.Descendants("Program"));
        if (!plan.Ok) return plan;

        await SdkXml.ImportAsync(project, workFolder, "Controller/Programs",
            L5xEnvelope.WithOnly(programsExport, "Programs", plan.Program!), ct).ConfigureAwait(false);
        if (plan.Task is { } task)
            await SdkXml.ImportAsync(project, workFolder, "Controller/Tasks",
                L5xEnvelope.WithOnly(tasksExport, "Tasks", task), ct).ConfigureAwait(false);
        return plan;
    }

    /// <summary>Controller type names Logix Designer offers at <paramref name="major"/>, or null when that version is unavailable.</summary>
    internal static async Task<IReadOnlyList<string>?> ControllerTypesAsync(int major)
    {
        if (major < LogixInstall.MinSdkMajorRevision) return null;
        try
        {
            var types = await LogixProject.GetProcessorTypesAsync((uint)major).ConfigureAwait(false);
            return types.Select(kv => kv.Key).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private static void TryDeleteFolder(string folder)
    {
        try { Directory.Delete(folder, true); } catch { }
    }
}
