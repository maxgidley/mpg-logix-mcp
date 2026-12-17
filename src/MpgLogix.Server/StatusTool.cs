using System.ComponentModel;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Win32;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using RockwellAutomation.LogixDesigner;

namespace MpgLogix.Server;

/// <summary>Result of <c>logix_status</c>.</summary>
public sealed record StatusResult(
    string Server,
    string Version,
    string SdkService,
    string? SdkClientVersion,
    IReadOnlyList<int> InstalledVersions,
    IReadOnlyList<int> SdkUsableVersions,
    bool EchoInstalled,
    bool ModuleProfilesFound,
    ControllerActions ControllerActions,
    string WorkDirectory,
    string ActivityLog,
    SdkCheck? SdkCheck,
    IReadOnlyList<string> Notes);

/// <summary>Which controller-changing actions this server allows, from its settings.</summary>
public sealed record ControllerActions(
    bool LiveWrites,
    bool Download,
    bool ConfirmationRequired,
    string ApprovalForm,
    string? Notice);

/// <summary>Outcome of asking the SDK service for the controller types of one version.</summary>
public sealed record SdkCheck(bool Ok, int MajorRevision, int? ControllerTypes, long ElapsedMs, string? Error);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public static class StatusTool
{
    [McpServerTool(Name = "logix_status", ReadOnly = true, Idempotent = true)]
    [Description("Health check: server version, Logix Designer SDK service state, installed Logix Designer " +
                 "versions (the SDK works with v31 and later), whether FactoryTalk Logix Echo and the module " +
                 "profiles are installed, and which controller actions this server allows. " +
                 "checkSdk=true also asks the SDK service for the controller types of the newest installed version " +
                 "(a few seconds), which proves the SDK answers.")]
    public static async Task<StatusResult> Status(
        McpServer server, ServerSettings settings,
        [Description("Also call the SDK service to prove it answers (default false).")] bool checkSdk = false,
        CancellationToken ct = default)
    {
        var notes = new List<string>();
        var installed = LogixInstall.InstalledMajorRevisions();
        var usable = installed.Where(v => v >= LogixInstall.MinSdkMajorRevision).ToList();
        var service = SdkService.State();

        if (installed.Count == 0) notes.Add("No Logix Designer version folders found under " + LogixInstall.LogixDesignerDirectory + ".");
        else if (usable.Count == 0) notes.Add("No installed Logix Designer version is v31 or later, so the SDK cannot open or create projects.");
        if (SdkService.Advice(service) is { } advice) notes.Add(advice);

        SdkCheck? check = null;
        if (checkSdk)
        {
            if (usable.Count == 0) notes.Add("checkSdk skipped: no SDK-usable Logix Designer version installed.");
            else check = await CheckSdkAsync(usable[^1], ct).ConfigureAwait(false);
        }

        return new StatusResult(
            Server: ServerInfo.Name,
            Version: ServerInfo.Version,
            SdkService: service,
            SdkClientVersion: typeof(LogixProject).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                              ?? typeof(LogixProject).Assembly.GetName().Version?.ToString(),
            InstalledVersions: installed,
            SdkUsableVersions: usable,
            EchoInstalled: EchoInstalled(),
            ModuleProfilesFound: Directory.Exists(LogixInstall.ModuleProfilesDirectory),
            ControllerActions: new ControllerActions(
                LiveWrites: settings.EnableLiveWrites,
                Download: settings.EnableDownload,
                ConfirmationRequired: true,
                ApprovalForm: settings.SkipApprovalPrompt
                    ? $"off ({ServerSettings.SkipApprovalPromptVariable} is on): downloads, mode changes and accepted or finalized online edits use a confirmation token; tag writes and tests are not asked"
                    : server.ClientCapabilities?.Elicitation is null
                        ? "this MCP client cannot show forms: downloads, mode changes and accepted or finalized online edits use a confirmation token; tag writes and tests are not asked"
                        : "on: the engineer approves every controller change in a form (name and Approve)",
                // Only spoken when the Echo-only check is off, so nobody goes online with a real controller unaware.
                Notice: settings.EchoOnly ? null : "Echo-only check is OFF: real controllers allowed."),
            WorkDirectory: settings.WorkDirectory,
            ActivityLog: MpgLogix.Server.Sessions.ActivityLog.FilePath,
            SdkCheck: check,
            Notes: notes);
    }

    private static async Task<SdkCheck> CheckSdkAsync(int major, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var types = await LogixProject.GetProcessorTypesAsync((uint)major, timeout.Token).ConfigureAwait(false);
            return new SdkCheck(true, major, types.Count(), sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new SdkCheck(false, major, null, sw.ElapsedMilliseconds, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool EchoInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Rockwell Software\FactoryTalk Logix Echo");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }
}
