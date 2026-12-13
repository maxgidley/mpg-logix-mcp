using System.Diagnostics;
using MpgLogix.Core;
using RockwellAutomation.LogixDesigner;

namespace MpgLogix.Server.Sessions;

/// <summary>Holds the open project. One project is open at a time; opening another closes the first.</summary>
public sealed class ProjectSessions(ServerSettings settings) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public ProjectSession? Current { get; private set; }

    public ServerSettings Settings => settings;

    /// <summary>The open project, or an error telling the agent to open one.</summary>
    public ProjectSession Require() =>
        Current ?? throw new ToolException("No project is open. Call logix_open_project with the path of a .ACD or .L5X file first.");

    /// <summary>Opens <paramref name="path"/> from a fresh working copy.</summary>
    public Task<(ProjectSession Session, double Seconds)> OpenAsync(
        string path, bool discardUnsaved, Action<string>? progress, CancellationToken ct)
    {
        var full = Path.GetFullPath(path.Trim().Trim('"'));
        if (!File.Exists(full)) throw new ToolException($"File not found: {full}");
        var kind = KindOf(full) ?? throw new ToolException($"'{Path.GetFileName(full)}' is not a .ACD or .L5X project file.");
        if (full.StartsWith(settings.WorkDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("That file is inside the server's work folder. Open the original project file instead.");

        return ReplaceAsync(discardUnsaved, async () =>
        {
            var sw = Stopwatch.StartNew();
            var folder = NewWorkFolder(Path.GetFileNameWithoutExtension(full));
            var working = Path.Combine(folder, Path.GetFileName(full));
            CopySource(full, working, folder);

            var export = kind == ProjectKind.Acd ? Path.Combine(folder, Path.GetFileNameWithoutExtension(full) + ".export.L5X") : working;
            var session = new ProjectSession(full, kind, folder, working, export);
            await InitialiseAsync(session, async () =>
            {
                if (kind == ProjectKind.Acd)
                {
                    progress?.Invoke("Opening the project in the Logix Designer SDK (usually 1–2 minutes)…");
                    session.Sdk = await LogixProject.OpenLogixProjectAsync(working, (RockwellAutomation.LogixDesigner.Logging.IOperationEvent?)null, ct)
                                                   .ConfigureAwait(false);
                    progress?.Invoke("Exporting the project for browsing…");
                    await session.RefreshAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    session.LoadExport();
                }
            }, $"Could not open '{Path.GetFileName(full)}'").ConfigureAwait(false);
            return (session, Math.Round(sw.Elapsed.TotalSeconds, 1));
        });
    }

    /// <summary>
    /// Makes a project the SDK already has open (just created or converted) the current session. The SDK handle
    /// must be working on <paramref name="workingFile"/> inside <paramref name="workFolder"/>.
    /// </summary>
    public Task<ProjectSession> AdoptAsync(string sourcePath, string workFolder, string workingFile, LogixProject sdk, CancellationToken ct) =>
        ReplaceAsync(discardUnsaved: true, async () =>
        {
            var export = Path.Combine(workFolder, Path.GetFileNameWithoutExtension(workingFile) + ".export.L5X");
            var session = new ProjectSession(sourcePath, ProjectKind.Acd, workFolder, workingFile, export) { Sdk = sdk };
            await InitialiseAsync(session, () => session.RefreshAsync(ct), "The project was written, but could not be read back").ConfigureAwait(false);
            return session;
        });

    /// <summary>Refuses when the open project has unsaved changes and <paramref name="discardUnsaved"/> is false.</summary>
    public void CheckUnsaved(bool discardUnsaved)
    {
        if (Current is { UnsavedChanges.Count: > 0 } s && !discardUnsaved)
            throw new ToolException(
                $"'{s.Name}' has unsaved changes ({string.Join("; ", s.UnsavedChanges)}). " +
                "Save them with logix_save_project, or call again with discardUnsaved=true to drop them.");
    }

    /// <summary>Closes the open project and deletes its working copy.</summary>
    public async Task<string?> CloseAsync(bool discardUnsaved)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Current is not { } s) return null;
            CheckUnsaved(discardUnsaved);
            await s.DisposeAsync().ConfigureAwait(false);
            Current = null;
            return s.Name;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>A new, empty session folder under the work directory.</summary>
    public string NewWorkFolder(string stem)
    {
        var folder = Path.Combine(settings.WorkDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Sanitize(stem)}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    internal static ProjectKind? KindOf(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".ACD" => ProjectKind.Acd,
        ".L5X" => ProjectKind.L5x,
        _ => null,
    };

    private async Task<T> ReplaceAsync<T>(bool discardUnsaved, Func<Task<T>> build) where T : notnull
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            CheckUnsaved(discardUnsaved);
            if (Current is { } old)
            {
                await old.DisposeAsync().ConfigureAwait(false);
                Current = null;
            }
            var result = await build().ConfigureAwait(false);
            Current = result switch
            {
                ProjectSession s => s,
                ValueTuple<ProjectSession, double> t => t.Item1,
                _ => throw new InvalidOperationException("unexpected session result"),
            };
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Runs the session's first load; on failure removes the session and reports a readable error.</summary>
    private static async Task InitialiseAsync(ProjectSession session, Func<Task> load, string what)
    {
        try
        {
            await load().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException or ToolException) throw;
            throw new ToolException($"{what}: {SdkErrors.Describe(ex)}", ex);
        }
    }

    private static void CopySource(string source, string working, string folder)
    {
        try
        {
            File.Copy(source, working, overwrite: false);
        }
        catch (IOException ex)
        {
            try { Directory.Delete(folder, true); } catch { }
            throw new ToolException(FileErrors.IsLocked(ex)
                ? $"'{Path.GetFileName(source)}' is locked, probably open in Studio 5000. Close it there and try again."
                : $"Could not copy '{Path.GetFileName(source)}' to the work folder: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Deletes work folders left behind by servers that exited without closing their project
    /// (older than <paramref name="age"/>, so a folder another running server still uses is kept).
    /// </summary>
    public static int CleanStale(string workDirectory, TimeSpan age)
    {
        if (!Directory.Exists(workDirectory)) return 0;
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(workDirectory))
        {
            try
            {
                if (DateTime.Now - Directory.GetLastWriteTime(dir) < age) continue;
                Directory.Delete(dir, recursive: true);
                removed++;
            }
            catch { /* in use or already gone */ }
        }
        return removed;
    }

    private static string Sanitize(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => bad.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return clean.Length > 40 ? clean[..40] : clean;
    }

    public async ValueTask DisposeAsync()
    {
        if (Current is { } s) await s.DisposeAsync().ConfigureAwait(false);
        Current = null;
    }
}

internal static class FileErrors
{
    /// <summary>ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION: another program has the file open.</summary>
    public static bool IsLocked(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;
}
