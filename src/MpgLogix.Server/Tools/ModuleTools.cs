using System.ComponentModel;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Modules;
using MpgLogix.Server.Sessions;
using RockwellAutomation.LogixDesigner;

namespace MpgLogix.Server.Tools;

public sealed record ProfileInfo(string CatalogNumber, string? Description, int Vendor, int ProductType, int ProductCode,
                                IReadOnlyList<string> Revisions, IReadOnlyList<string> Ports, IReadOnlyList<string> Categories);

public sealed record ProfileSearchResult(int Total, IReadOnlyList<ProfileInfo> Profiles, string? Note);

public sealed record CopyModuleInput(string Name, string? NewName = null, string? Parent = null, int? Slot = null,
                                     string? IpAddress = null, int? ParentPort = null);

/// <summary>I/O modules, communication modules and drives: from installed module profiles, or copied from a project.</summary>
[McpServerToolType]
public static class ModuleTools
{
    [McpServerTool(Name = "logix_find_module_profiles", ReadOnly = true, Idempotent = true)]
    [Description("Searches the module profiles installed with Logix Designer (I/O, communication modules, drives, adapters) " +
                 "by catalog number or description words, e.g. '1756-IB16', '1734 IB8', 'PowerFlex 525'. Shows each type's " +
                 "major revisions (with series) and ports, which logix_add_module needs. Needs no open project.")]
    public static async Task<ProfileSearchResult> FindModuleProfiles(
        ModuleProfiles profiles,
        [Description("Words that must all appear in the catalog number or description.")] string? search = null,
        [Description("Only types in this category, e.g. Digital, Analog, Communication, Drive, Adapter.")] string? category = null,
        [Description("Most results to return (default 25).")] int limit = 25,
        [Description("Read the profile folder again (after installing a profile). Default false.")] bool rescan = false)
    {
        var catalog = await (rescan ? profiles.RescanAsync() : profiles.GetAsync()).ConfigureAwait(false);
        if (catalog.All.Count == 0)
            throw new ToolException("No module profiles were found. Is Studio 5000 Logix Designer installed on this PC?");
        var hits = catalog.Search(search, category, Math.Clamp(limit, 1, 200), out var total);
        return new ProfileSearchResult(total, hits.Select(Describe).ToList(),
            total > hits.Count ? $"Showing {hits.Count} of {total}; narrow the search." :
            total == 0 ? "Nothing matched. Third-party devices described only by an EDS file are not in this list." : null);
    }

    [McpServerTool(Name = "logix_add_module")]
    [Description("Adds a module from an installed profile to the open project: an I/O card or communication module in a " +
                 "slot of a chassis/bus (slot), or a drive, adapter or other device on an Ethernet network (ipAddress). " +
                 "A slotted communication module such as a 1756-EN2T takes both: slot, and ipAddress for its own Ethernet " +
                 "port. Adapters such as a 1734-AENT take chassisSize. The module gets the profile's default configuration. " +
                 "Offline edit of the working copy.")]
    public static async Task<EditResult> AddModule(
        ProjectSessions sessions, ModuleProfiles profiles, IProgress<ProgressNotificationValue> progress,
        [Description("Module name.")] string name,
        [Description("Catalog number, e.g. 1756-IB16, 1734-AENT/C, PowerFlex 525-EENET.")] string catalogNumber,
        [Description("Module it connects to (default Local, the controller).")] string parent = "Local",
        [Description("Slot in the parent's chassis or bus.")] int? slot = null,
        [Description("IP address: the device's on Ethernet, or a slotted communication module's own Ethernet port.")] string? ipAddress = null,
        [Description("Major revision (default: newest installed). Match the hardware's firmware.")] int? majorRevision = null,
        [Description("Parent port number, when the parent has two that fit (e.g. a 5069 controller's two Ethernet ports).")] int? parentPort = null,
        [Description("For adapters: size of the module's own chassis or bus, counting the adapter.")] int? chassisSize = null,
        [Description("Module description.")] string? description = null,
        [Description("Add it inhibited (default false).")] bool inhibited = false,
        [Description("Only when several profiles share the catalog number: the product code of the one to use (from logix_find_module_profiles).")] int? productCode = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var catalog = await profiles.GetAsync().ConfigureAwait(false);
        var spec = new ModuleSpec(name.Trim(), catalogNumber, parent.Trim(), slot, ipAddress?.Trim(), majorRevision, parentPort, chassisSize, description, inhibited, productCode);
        var plan = ModulePlanner.Plan(spec, catalog.Find(catalogNumber), s.Reader.ModuleStates());
        if (!plan.Ok) throw new ToolException(plan.Refusal!);

        using var heartbeat = Heartbeat.Start(progress, "Adding module");
        // A profile can list revisions whose device database (drives especially) is not installed: Logix Designer then
        // drops the module. With no revision asked for, step down to the next one.
        var skipped = new List<int>();
        while (true)
        {
            try
            {
                await ImportModulesAsync(s, [plan.Module!], $"added module {plan.Summary}", heartbeat.Say, ct).ConfigureAwait(false);
                break;
            }
            catch (ToolException ex) when (majorRevision is not null && ex.Message.Contains("databases for this device are not installed", StringComparison.OrdinalIgnoreCase))
            {
                if (s.UnsavedChanges.Count > 0 && s.UnsavedChanges[^1].Contains("reported errors")) s.UnsavedChanges.RemoveAt(s.UnsavedChanges.Count - 1);
                throw new ToolException($"Logix Designer has no device database for {catalogNumber} major revision {majorRevision} on this PC, so it did not add {name}. " +
                    "Use a lower majorRevision, or omit it to use the newest one that is installed. Nothing was added.", ex);
            }
            catch (ToolException ex) when (majorRevision is null && ex.Message.Contains("databases for this device are not installed", StringComparison.OrdinalIgnoreCase))
            {
                if (s.UnsavedChanges.Count > 0 && s.UnsavedChanges[^1].Contains("reported errors")) s.UnsavedChanges.RemoveAt(s.UnsavedChanges.Count - 1);
                var tried = int.Parse(plan.Module!.Attr("Major")!);
                skipped.Add(tried);
                var lower = catalog.Find(catalogNumber).SelectMany(p => p.Variants).Select(v => v.Major).Where(m => m < tried).Distinct().OrderDescending().ToList();
                if (lower.Count == 0 || skipped.Count >= 6)
                    throw new ToolException($"Logix Designer has no device database for {catalogNumber} major revision(s) {string.Join(", ", skipped)} on this PC. " +
                        "Pass majorRevision with a revision that is installed. Nothing was added.", ex);
                var next = ModulePlanner.Plan(spec with { Major = lower[0] }, catalog.Find(catalogNumber), s.Reader.ModuleStates());
                if (!next.Ok) throw new ToolException(next.Refusal!, ex);
                plan = next;
            }
        }
        var notes = plan.Notes.Where(n => !n.StartsWith("Used the newest", StringComparison.Ordinal)).ToList();
        if (skipped.Count > 0)
            notes.Insert(0, $"Major revision(s) {string.Join(", ", skipped)} have no device database installed on this PC; used {plan.Module!.Attr("Major")}. Pass majorRevision to match the hardware.");
        else notes = plan.Notes.ToList();
        var back = ReadBack(s, [plan.Module!]);
        return new EditResult("applied", [plan.Summary], notes.Concat(back).ToList(), s.UnsavedChanges.ToList(),
            $"Added module {name}. The change is in the working copy only; save it with logix_save_project.");
    }

    [McpServerTool(Name = "logix_copy_modules")]
    [Description("Copies modules, with their configuration, into the open project: from another project (.ACD or .L5X; an " +
                 ".ACD takes 1–2 minutes to read) or, with no sourcePath, from the open project itself (to duplicate a " +
                 "module). Each module can get a new name, parent, slot or IP address. Modules below it (e.g. a Point I/O " +
                 "adapter's cards) come too unless includeChildren=false, renamed when their name starts with the copied " +
                 "module's name. The source file is only read. Offline edit of the working copy.")]
    public static async Task<EditResult> CopyModules(
        ProjectSessions sessions, IProgress<ProgressNotificationValue> progress,
        [Description("The modules to copy and where each goes.")] CopyModuleInput[] modules,
        [Description("Project to copy from (.ACD or .L5X); omit to copy within the open project.")] string? sourcePath = null,
        [Description("Copy the modules below each one too (default true).")] bool includeChildren = true,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        using var heartbeat = Heartbeat.Start(progress, "Copying modules");
        var source = sourcePath is null ? s.Reader.ModuleElements() : await SourceModulesAsync(s, sourcePath, heartbeat.Say, ct).ConfigureAwait(false);
        var requests = modules.Select(m => new CopyRequest(m.Name.Trim(), m.NewName, m.Parent, m.Slot, m.IpAddress?.Trim(), m.ParentPort)).ToList();
        var plan = ModuleCopier.Plan(source, requests, includeChildren, s.Reader.ModuleStates());
        if (!plan.Ok) throw new ToolException(plan.Refusal!);

        var from = sourcePath is null ? "" : $" from {Path.GetFileName(sourcePath)}";
        await ImportModulesAsync(s, plan.Modules, $"copied module(s){from}: {string.Join("; ", plan.Summary)}", heartbeat.Say, ct).ConfigureAwait(false);
        var back = ReadBack(s, plan.Modules);
        return new EditResult("applied", plan.Summary, plan.Notes.Concat(back).ToList(), s.UnsavedChanges.ToList(),
            $"Copied {plan.Modules.Count} module(s){from}. The change is in the working copy only; save it with logix_save_project.");
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static Task ImportModulesAsync(ProjectSession s, IReadOnlyList<XElement> modules, string change, Action<string>? say, CancellationToken ct) =>
        ProjectEdits.RunAsync(s, change, say, ct, async p =>
        {
            var export = await SdkXml.ExportAsync(p, s.WorkFolder, "Controller/Modules", ct).ConfigureAwait(false);
            await SdkXml.ImportAsync(p, s.WorkFolder, "Controller/Modules", L5xEnvelope.WithOnly(export, "Modules", modules.ToArray()), ct).ConfigureAwait(false);
        });

    /// <summary>Checks each module is in the project afterwards, under the expected parent. Returns problems as notes.</summary>
    private static List<string> ReadBack(ProjectSession s, IReadOnlyList<XElement> modules)
    {
        var now = s.Reader.ModuleStates();
        var notes = new List<string>();
        foreach (var m in modules)
        {
            if (m.Attr("Name") is not { } name) continue; // a built-in part of its parent module
            var found = now.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (found is null)
                throw new ToolException($"The SDK accepted module {name}, but it is not in the project when read back.");
            if (!string.Equals(found.Parent, m.Attr("ParentModule"), StringComparison.OrdinalIgnoreCase))
                notes.Add($"{name} reads back under {found.Parent}, not {m.Attr("ParentModule")}; check it in Studio.");
        }
        return notes;
    }

    /// <summary>The modules of another project. An .L5X is read as a file; an .ACD is copied and opened in the SDK.</summary>
    private static async Task<IReadOnlyList<XElement>> SourceModulesAsync(ProjectSession s, string sourcePath, Action<string>? say, CancellationToken ct)
    {
        var path = Path.GetFullPath(sourcePath.Trim().Trim('"'));
        if (!File.Exists(path)) throw new ToolException($"No file at {path}.");
        switch (ProjectSessions.KindOf(path))
        {
            case ProjectKind.L5x:
                var doc = L5xText.Load(path);
                return doc.Root?.Element("Controller")?.Element("Modules")?.Elements("Module").ToList()
                       ?? throw new ToolException($"{Path.GetFileName(path)} has no modules.");
            case ProjectKind.Acd:
                var folder = Path.Combine(s.WorkFolder, "source-" + Guid.NewGuid().ToString("N")[..6]);
                Directory.CreateDirectory(folder);
                try
                {
                    var copy = Path.Combine(folder, Path.GetFileName(path));
                    try { File.Copy(path, copy); }
                    catch (IOException ex) when (FileErrors.IsLocked(ex))
                    {
                        throw new ToolException($"{Path.GetFileName(path)} is open in another program. Close it there, or export it to .L5X and copy from that.");
                    }
                    say?.Invoke($"Reading {Path.GetFileName(path)} (1–2 minutes)");
                    using var source = await LogixProject.OpenLogixProjectAsync(copy, (RockwellAutomation.LogixDesigner.Logging.IOperationEvent?)null, ct).ConfigureAwait(false);
                    var modules = await SdkXml.ExportAsync(source, folder, "Controller/Modules", ct).ConfigureAwait(false);
                    return modules.Root?.Element("Controller")?.Element("Modules")?.Elements("Module").ToList() ?? [];
                }
                catch (Exception ex) when (ex is not (ToolException or OperationCanceledException))
                {
                    throw new ToolException($"Could not read the modules of {Path.GetFileName(path)}: {SdkErrors.Describe(ex)}", ex);
                }
                finally
                {
                    try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            default:
                throw new ToolException("sourcePath must be an .ACD or .L5X project.");
        }
    }

    private static ProfileInfo Describe(ModuleProfile p) => new(
        p.CatalogNumber, p.Description, p.Vendor, p.ProductType, p.ProductCode,
        p.Variants.Select(v => v.Series is null ? $"{v.Major}" : $"{v.Major} ({p.CatalogFor(v)})").ToList(),
        p.Ports.Select(x => $"{x.Number}: {x.Type}" + (x.DownstreamOnly ? " (downstream)" : x.UpstreamOnly ? " (upstream)" : "")).ToList(),
        p.Categories);
}
