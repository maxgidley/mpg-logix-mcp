using System.Xml.Linq;
using MpgLogix.Core.L5x;
using RockwellAutomation.LogixDesigner;

namespace MpgLogix.Server.Sessions;

/// <summary>What kind of file a session was opened from.</summary>
public enum ProjectKind { Acd, L5x }

/// <summary>
/// One open project. The source file is copied into a private work folder and only the copy is
/// ever opened, so the original is never locked or changed. An ACD is opened in the Logix Designer
/// SDK (one to two minutes) and the handle is kept for later calls; the browse tools read a full L5X
/// export of the working copy. An L5X opens as a file and goes into the SDK only when a call needs it.
/// </summary>
public sealed class ProjectSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _sdkLock = new(1, 1);

    internal ProjectSession(string sourcePath, ProjectKind kind, string workFolder, string workingFile, string exportPath)
    {
        SourcePath = sourcePath;
        Kind = kind;
        WorkFolder = workFolder;
        WorkingFile = workingFile;
        ExportPath = exportPath;
    }

    /// <summary>The project file this session belongs to. Never written to unless the engineer asks to overwrite it.</summary>
    public string SourcePath { get; }
    public ProjectKind Kind { get; }
    /// <summary>The session's private folder under the work directory.</summary>
    public string WorkFolder { get; }
    /// <summary>The copy of the source that is opened and edited.</summary>
    public string WorkingFile { get; private set; }
    /// <summary>The full-project L5X the browse tools read.</summary>
    public string ExportPath { get; private set; }
    public DateTimeOffset OpenedAt { get; } = DateTimeOffset.Now;

    /// <summary>The SDK handle, or null while the project is open as a file only.</summary>
    public LogixProject? Sdk { get; internal set; }

    public ProjectReader Reader { get; private set; } = null!;

    /// <summary>Changes made to the working copy that are not yet saved anywhere.</summary>
    public List<string> UnsavedChanges { get; } = [];

    public string Name => Path.GetFileName(SourcePath);

    /// <summary>Reloads <see cref="Reader"/> from <see cref="ExportPath"/>.</summary>
    internal void LoadExport()
    {
        XDocument doc = L5xText.Load(ExportPath);
        Reader = new ProjectReader(doc);
        _layout = null;
    }

    private MpgLogix.Core.Online.TagLayout? _layout;

    /// <summary>The memory layout of the project's data types, for decoding tags read online.</summary>
    public MpgLogix.Core.Online.TagLayout Layout => _layout ??= new MpgLogix.Core.Online.TagLayout(Reader.Controller);

    /// <summary>The communications path while online with a controller; null when offline.</summary>
    public string? OnlinePath { get; internal set; }

    public bool IsOnline => OnlinePath is not null;

    /// <summary>
    /// While believed online, asks the SDK whether the connection still stands; if it has dropped (the controller
    /// restarted, the cable or Echo went away), marks the project offline and says so. Null when all is well.
    /// </summary>
    public async Task<string?> CheckConnectionAsync(CancellationToken ct)
    {
        if (!IsOnline || Sdk is null) return null;
        string state;
        try { state = (await WithSdkAsync(p => p.ReadConnectedStateAsync(ct), ct).ConfigureAwait(false)).ToString(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { state = "unknown: " + SdkErrors.Describe(ex); }
        if (state == "Online") return null;
        var was = OnlinePath;
        OnlinePath = null;
        return $"The connection to the controller at {was} was lost (the project is now {state}), so the project is offline. " +
               "Check the controller (or Echo) and go online again with logix_go_online.";
    }

    /// <summary>
    /// Refuses offline edits while online: Logix Designer would apply them to the controller as online edits.
    /// </summary>
    public void RequireOffline(string what)
    {
        if (IsOnline)
            throw new ToolException($"The project is online with the controller at {OnlinePath}, so {what} would change the controller. " +
                                    "Go offline with logix_go_offline first.");
    }

    /// <summary>
    /// Opens the working copy in the SDK when it is not yet (an L5X project). The browse export then comes from the
    /// SDK too, so it matches what later edits change.
    /// </summary>
    /// <summary>
    /// When an .L5X failed to import, the SDK gives no reason. Say what can be found in the file itself: components that
    /// share a DataExchangeId (left by copying modules in an older version of this server) and the version it is for.
    /// </summary>
    private string ImportHint(Exception ex)
    {
        if (!WorkingFile.EndsWith(".L5X", StringComparison.OrdinalIgnoreCase) ||
            !SdkErrors.Describe(ex).Contains("IMPORT_ABORTED", StringComparison.OrdinalIgnoreCase)) return "";
        try
        {
            var root = L5xText.Load(WorkingFile).Root!;
            var hints = new List<string>();
            var dups = Identity.Duplicates(root);
            if (dups.Count > 0)
                hints.Add($"{dups.Count} DataExchangeId(s) are used by more than one component, which Logix Designer v37+ refuses " +
                          $"(e.g. {string.Join(" and ", dups[0].Names)}). Remove the DataExchangeId attributes of the copies (or all of " +
                          "them: Logix assigns new ones) and open the file again.");
            if (root.Attr("SoftwareRevision") is { } rev)
                hints.Add($"The file is for Logix Designer {rev}; that major version must be installed.");
            return hints.Count > 0 ? " " + string.Join(" ", hints) : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    public async Task<LogixProject> EnsureSdkAsync(Action<string>? progress, CancellationToken ct)
    {
        if (Sdk is { } open) return open;
        progress?.Invoke("Opening the project in the Logix Designer SDK (usually 1–2 minutes)…");
        try
        {
            Sdk = await LogixProject.OpenLogixProjectAsync(WorkingFile, (RockwellAutomation.LogixDesigner.Logging.IOperationEvent?)null, ct)
                                    .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ToolException($"The Logix Designer SDK could not open '{Name}': {SdkErrors.Describe(ex)}{ImportHint(ex)}", ex);
        }
        ExportPath = Path.Combine(WorkFolder, Path.GetFileNameWithoutExtension(WorkingFile) + ".export.L5X");
        await RefreshAsync(ct).ConfigureAwait(false);
        return Sdk;
    }

    /// <summary>Runs an SDK call; calls are serialised because one SDK project handle is not re-entrant.</summary>
    public async Task<T> WithSdkAsync<T>(Func<LogixProject, Task<T>> call, CancellationToken ct)
    {
        var sdk = Sdk ?? throw new InvalidOperationException("The project is not open in the Logix Designer SDK.");
        await _sdkLock.WaitAsync(ct).ConfigureAwait(false);
        try { return await call(sdk).ConfigureAwait(false); }
        finally { _sdkLock.Release(); }
    }

    public Task WithSdkAsync(Func<LogixProject, Task> call, CancellationToken ct) =>
        WithSdkAsync(async p => { await call(p).ConfigureAwait(false); return 0; }, ct);

    /// <summary>Exports the working copy to <see cref="ExportPath"/> and reloads it (after an SDK edit).</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (Sdk is null) { LoadExport(); return; }
        await WithSdkAsync(p => p.SaveAsAsync(ExportPath, true, true, ct), ct).ConfigureAwait(false);
        LoadExport();
    }

    /// <summary>
    /// Writes the project, unsaved changes included, to <paramref name="path"/> (.ACD or .L5X by extension).
    /// An L5X project with no SDK session is copied as it is; writing it as .ACD opens it in the SDK first.
    /// </summary>
    public async Task WriteToAsync(string path, Action<string>? progress, CancellationToken ct)
    {
        var asL5x = path.EndsWith(".L5X", StringComparison.OrdinalIgnoreCase);
        if (Sdk is null && asL5x)
        {
            File.Copy(WorkingFile, path, overwrite: true);
            return;
        }
        await EnsureSdkAsync(progress, ct).ConfigureAwait(false);
        await WithSdkAsync(p => p.SaveAsAsync(path, true, asL5x, ct), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rebuilds the working copy from an edited whole-project L5X: the SDK has no delete, but a project opened from an
    /// L5X with elements removed has them gone. The current copy is saved as L5X, <paramref name="edit"/> changes it, and
    /// the result is opened in the SDK and saved as the new working copy. The old SDK project is closed only once the new
    /// one is open, so a failure leaves the session as it was. An L5X project not yet in the SDK is edited as a file.
    /// </summary>
    public async Task RebuildAsync(Action<XDocument> edit, Action<string>? progress, CancellationToken ct)
    {
        RequireOffline("rebuilding the project");
        if (Sdk is null && Kind == ProjectKind.L5x)
        {
            var doc = L5xText.Load(WorkingFile);
            edit(doc);
            doc.Save(WorkingFile);
            ExportPath = WorkingFile;
            LoadExport();
            return;
        }
        await EnsureSdkAsync(progress, ct).ConfigureAwait(false);
        var stamp = DateTime.Now.ToString("HHmmss");
        var plain = Path.Combine(WorkFolder, $"rebuild-{stamp}.L5X");
        await WithSdkAsync(p => p.SaveAsAsync(plain, true, false, ct), ct).ConfigureAwait(false);
        var project = L5xText.Load(plain);
        edit(project);
        project.Save(plain);

        progress?.Invoke("Rebuilding the project from the edited L5X (a few minutes)…");
        LogixProject rebuilt;
        try
        {
            rebuilt = await LogixProject.OpenLogixProjectAsync(plain, (RockwellAutomation.LogixDesigner.Logging.IOperationEvent?)null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ToolException($"Logix Designer could not rebuild the project: {SdkErrors.Describe(ex)} Nothing was changed.", ex);
        }
        var acd = Path.Combine(WorkFolder, $"{Path.GetFileNameWithoutExtension(SourcePath)}.rebuilt-{stamp}.ACD");
        try { await rebuilt.SaveAsAsync(acd, true, false, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { rebuilt.Dispose(); } catch { /* best effort */ }
            throw new ToolException($"Logix Designer could not save the rebuilt project: {SdkErrors.Describe(ex)} Nothing was changed.", ex);
        }

        await _sdkLock.WaitAsync(ct).ConfigureAwait(false);
        var old = Sdk;
        try
        {
            Sdk = rebuilt;
            WorkingFile = acd;
            ExportPath = Path.Combine(WorkFolder, Path.GetFileNameWithoutExtension(acd) + ".export.L5X");
        }
        finally { _sdkLock.Release(); }
        if (old is not null)
            try { await Task.Run(old.Dispose).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false); }
            catch { /* the old handle only needs to go away */ }
        await RefreshAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        var sdk = Sdk;
        Sdk = null;
        if (sdk is not null && IsOnline)
        {
            try { await sdk.GoOfflineAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
            catch { /* closing anyway */ }
            OnlinePath = null;
        }
        if (sdk is not null)
        {
            try { await Task.Run(sdk.Dispose).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
            catch { /* the SDK service may already be gone; the work folder is removed regardless */ }
        }
        try { Directory.Delete(WorkFolder, recursive: true); }
        catch { /* best effort: a file may still be held briefly by the SDK service */ }
        _sdkLock.Dispose();
    }
}
