namespace MpgLogix.Core;

/// <summary>
/// Server settings, read once at startup from environment variables set in the MCP client's
/// server registration (the <c>env</c> block). Changing one takes a server restart.
/// </summary>
/// <param name="EnableLiveWrites">
/// <c>MPG_LOGIX_ENABLE_LIVE_WRITES</c>: allows tag writes on a controller, controller mode changes
/// and finalized online rung edits. Off by default.
/// </param>
/// <param name="EnableDownload">
/// <c>MPG_LOGIX_ENABLE_DOWNLOAD</c>: allows downloading a project to a controller. Off by default.
/// </param>
/// <param name="EchoOnly">
/// <c>MPG_LOGIX_ECHO_ONLY</c>: online work is limited to FactoryTalk Logix Echo emulated controllers.
/// On by default; only an explicit 0/false/off/no turns it off.
/// </param>
/// <param name="WorkDirectory">
/// <c>MPG_LOGIX_WORK_DIR</c>: where working copies of opened projects are kept.
/// Default <c>%LOCALAPPDATA%\mpg-logix-mcp\work</c>.
/// </param>
public sealed record ServerSettings(
    bool EnableLiveWrites,
    bool EnableDownload,
    bool EchoOnly,
    string WorkDirectory)
{
    public const string LiveWritesVariable = "MPG_LOGIX_ENABLE_LIVE_WRITES";
    public const string DownloadVariable = "MPG_LOGIX_ENABLE_DOWNLOAD";
    public const string EchoOnlyVariable = "MPG_LOGIX_ECHO_ONLY";
    public const string WorkDirectoryVariable = "MPG_LOGIX_WORK_DIR";

    /// <summary>Folder under <c>%LOCALAPPDATA%</c> that holds the server's own files.</summary>
    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mpg-logix-mcp");

    /// <summary>Reads the settings from the process environment.</summary>
    public static ServerSettings FromEnvironment() => FromLookup(Environment.GetEnvironmentVariable);

    /// <summary>Reads the settings through <paramref name="lookup"/> (testable).</summary>
    public static ServerSettings FromLookup(Func<string, string?> lookup)
    {
        var work = lookup(WorkDirectoryVariable);
        return new ServerSettings(
            EnableLiveWrites: IsTrue(lookup(LiveWritesVariable)),
            EnableDownload: IsTrue(lookup(DownloadVariable)),
            EchoOnly: !IsFalse(lookup(EchoOnlyVariable)),
            WorkDirectory: string.IsNullOrWhiteSpace(work)
                ? Path.Combine(DefaultDataDirectory, "work")
                : Path.GetFullPath(work.Trim()));
    }

    private static bool IsTrue(string? value) =>
        value?.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";

    private static bool IsFalse(string? value) =>
        value?.Trim().ToLowerInvariant() is "0" or "false" or "off" or "no";
}
