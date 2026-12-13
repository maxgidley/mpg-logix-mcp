using RockwellAutomation.LogixDesigner;

namespace MpgLogix.Server.Sessions;

/// <summary>
/// Runs one offline change to the open project's working copy through the SDK: makes sure the project is open in
/// the SDK, runs the change, re-reads the project so the browse tools show it, and records it as unsaved.
/// A change that fails leaves the working copy as it was (the SDK aborts a failed import with no changes).
/// </summary>
public static class ProjectEdits
{
    public static async Task RunAsync(
        ProjectSession session, string change, Action<string>? progress, CancellationToken ct,
        Func<LogixProject, Task> edit, bool allowOnline = false)
    {
        if (!allowOnline) session.RequireOffline("this change");
        await session.EnsureSdkAsync(progress, ct).ConfigureAwait(false);
        try
        {
            await session.WithSdkAsync(edit, ct).ConfigureAwait(false);
        }
        catch (SdkImportException ex) when (ex.Partial)
        {
            // Reported as done, but the log has errors: re-read so the browse tools show what was kept.
            session.UnsavedChanges.Add($"{change} (Logix Designer reported errors; check what was kept)");
            await session.RefreshAsync(ct).ConfigureAwait(false);
            throw new ToolException($"Logix Designer reported errors: {string.Join(" | ", ex.Log)} " +
                "What failed was not added; check the result with the browse tools before saving.", ex);
        }
        catch (SdkImportException ex)
        {
            throw new ToolException($"Logix Designer refused the change: {ex.Explain()} Nothing was changed.", ex);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ToolException))
        {
            throw new ToolException($"The change failed: {SdkErrors.Describe(ex)} Nothing was changed.", ex);
        }
        session.UnsavedChanges.Add(change);
        progress?.Invoke("Reading the project back…");
        await session.RefreshAsync(ct).ConfigureAwait(false);
    }
}
