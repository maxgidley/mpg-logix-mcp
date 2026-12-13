using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core.Structure;
using MpgLogix.Server.Sessions;

namespace MpgLogix.Server.Tools;

public sealed record SaveProjectResult(string SavedTo, string Format, long Bytes, string? Backup, IReadOnlyList<string> ChangesSaved, string Message);

public sealed record ExportResult(string ExportedTo, string What, long Bytes, string Message);

[McpServerToolType]
public static class FileTools
{
    [McpServerTool(Name = "logix_save_project")]
    [Description("Saves the open project, with all its unsaved changes, as .ACD or .L5X (by the file extension). " +
                 "By default it saves to outputPath, which must not exist. To replace an existing file, including the " +
                 "project's own original file (outputPath omitted), pass overwrite=true; the old file is first copied " +
                 "to a timestamped backup beside it.")]
    public static async Task<SaveProjectResult> SaveProject(
        ProjectSessions sessions,
        IProgress<ProgressNotificationValue> progress,
        [Description("Full path of the .ACD or .L5X file to write. Omit to save over the file the project was opened from (needs overwrite=true).")]
        string? outputPath = null,
        [Description("Allow replacing an existing file; a backup copy is made first (default false).")] bool overwrite = false,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var dest = outputPath is null ? s.SourcePath : FullPath(outputPath, "outputPath");
        var format = ProjectSessions.KindOf(dest) switch
        {
            ProjectKind.Acd => "ACD",
            ProjectKind.L5x => "L5X",
            _ => throw new ToolException($"'{Path.GetFileName(dest)}' must end in .ACD or .L5X. Nothing was saved."),
        };
        if (!Directory.Exists(Path.GetDirectoryName(dest)))
            throw new ToolException($"The folder for '{dest}' does not exist. Nothing was saved.");
        var exists = File.Exists(dest);
        if (exists && !overwrite)
            throw new ToolException(outputPath is null
                ? $"Saving over the original '{dest}' needs overwrite=true (a backup is made first). Nothing was saved."
                : $"'{dest}' already exists. Pass overwrite=true to replace it (a backup is made first), or choose another path. Nothing was saved.");

        using var heartbeat = Heartbeat.Start(progress, "Saving project");
        var temp = Path.Combine(s.WorkFolder, "tmp", "save-" + Guid.NewGuid().ToString("N")[..8], Path.GetFileName(dest));
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        try
        {
            try { await s.WriteToAsync(temp, heartbeat.Say, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not (OperationCanceledException or ToolException))
            {
                throw new ToolException($"The SDK could not save the project: {SdkErrors.Describe(ex)}. '{dest}' was not changed.", ex);
            }
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
                throw new ToolException($"The SDK reported success but wrote no file. '{dest}' was not changed.");

            string? backup = null;
            if (exists)
            {
                backup = BackupPath(dest);
                try { File.Copy(dest, backup, overwrite: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new ToolException($"Could not back up '{dest}' before replacing it: {ex.Message}. Nothing was saved.", ex);
                }
            }
            try { File.Copy(temp, dest, overwrite: true); }
            catch (IOException ex) when (FileErrors.IsLocked(ex))
            {
                throw new ToolException($"'{dest}' is open in another program (probably Studio 5000), so it was not replaced. " +
                                        "Close it there or save to another path. The changes are still in the session.", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ToolException($"Could not write '{dest}': {ex.Message}. The changes are still in the session.", ex);
            }

            var saved = s.UnsavedChanges.ToList();
            s.UnsavedChanges.Clear();
            return new SaveProjectResult(dest, format, new FileInfo(dest).Length, backup, saved,
                $"Saved '{s.Name}' to '{dest}'" + (backup is null ? "." : $"; the previous file is in '{backup}'.") +
                (saved.Count == 0 ? " (There were no unsaved changes.)" : ""));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(temp)!, true); } catch { }
        }
    }

    [McpServerTool(Name = "logix_export_l5x")]
    [Description("Exports the open project, or one component of it, to an .L5X file, e.g. to share an AOI or a UDT or to " +
                 "import a routine into another project. component: routine (needs program), program, aoi, datatype, " +
                 "module or tag (controller scope, or program scope with program). Omit component for the whole project. " +
                 "Component exports use the Logix Designer SDK; an .L5X project is opened in it first (1–2 minutes).")]
    public static async Task<ExportResult> ExportL5x(
        ProjectSessions sessions,
        IProgress<ProgressNotificationValue> progress,
        [Description("Full path of the .L5X file to write.")] string outputPath,
        [Description("routine, program, aoi, datatype, module or tag; omit for the whole project.")] string? component = null,
        [Description("The component's name.")] string? name = null,
        [Description("The program, for a routine or a program-scope tag.")] string? program = null,
        [Description("Allow replacing an existing file (default false).")] bool overwrite = false,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        var dest = FullPath(outputPath, "outputPath");
        if (!dest.EndsWith(".L5X", StringComparison.OrdinalIgnoreCase))
            throw new ToolException("outputPath must end in .L5X.");
        if (!Directory.Exists(Path.GetDirectoryName(dest)))
            throw new ToolException($"The folder for '{dest}' does not exist.");
        if (File.Exists(dest) && !overwrite)
            throw new ToolException($"'{dest}' already exists. Pass overwrite=true to replace it, or choose another path.");

        using var heartbeat = Heartbeat.Start(progress, "Exporting");
        string what;
        if (component is null)
        {
            what = "the whole project";
            await s.WriteToAsync(dest, heartbeat.Say, ct).ConfigureAwait(false);
        }
        else
        {
            var (xpath, label) = ComponentXPath(component, name, program);
            what = label;
            await s.EnsureSdkAsync(heartbeat.Say, ct).ConfigureAwait(false);
            try
            {
                await s.WithSdkAsync(p => p.PartialExportToXmlFileAsync(xpath, dest, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ToolException($"Could not export {label}: {SdkErrors.Describe(ex)}. Check the name with the browse tools.", ex);
            }
        }
        return new ExportResult(dest, what, new FileInfo(dest).Length, $"Exported {what} to '{dest}'.");
    }

    /// <summary>The SDK XPath of one component, and a label for messages.</summary>
    internal static (string XPath, string Label) ComponentXPath(string component, string? name, string? program)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ToolException("name is required with component.");
        Check(name, "name");
        if (program is not null) Check(program, "program");
        return component.Trim().ToLowerInvariant() switch
        {
            "routine" => program is null
                ? throw new ToolException("A routine export needs program.")
                : ($"Controller/Programs/Program[@Name='{program}']/Routines/Routine[@Name='{name}']", $"routine {program}/{name}"),
            "program" => ($"Controller/Programs/Program[@Name='{name}']", $"program {name}"),
            "aoi" or "addoninstruction" => ($"Controller/AddOnInstructionDefinitions/AddOnInstructionDefinition[@Name='{name}']", $"AOI {name}"),
            "datatype" or "udt" => ($"Controller/DataTypes/DataType[@Name='{name}']", $"data type {name}"),
            "module" => ($"Controller/Modules/Module[@Name='{name}']", $"module {name}"),
            "tag" => program is null
                ? ($"Controller/Tags/Tag[@Name='{name}']", $"tag {name}")
                : ($"Controller/Programs/Program[@Name='{program}']/Tags/Tag[@Name='{name}']", $"tag {program}/{name}"),
            _ => throw new ToolException($"component '{component}' is not one of routine, program, aoi, datatype, module, tag."),
        };

        static void Check(string value, string what)
        {
            if (!LogixNames.IsValid(value)) throw new ToolException($"'{value}' is not a valid {what}. {LogixNames.Rule}");
        }
    }

    internal static string FullPath(string path, string what)
    {
        var p = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(p)) throw new ToolException($"{what} must be a full path, e.g. C:\\Projects\\Line1.ACD.");
        return Path.GetFullPath(p);
    }

    internal static string BackupPath(string file)
    {
        var dir = Path.GetDirectoryName(file)!;
        var stem = Path.GetFileNameWithoutExtension(file);
        var ext = Path.GetExtension(file);
        var candidate = Path.Combine(dir, $"{stem}.backup-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
        for (var i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(dir, $"{stem}.backup-{DateTime.Now:yyyyMMdd-HHmmss}-{i}{ext}");
        return candidate;
    }
}
