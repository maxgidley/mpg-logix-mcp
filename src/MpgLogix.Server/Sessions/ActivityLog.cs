using System.Globalization;
using MpgLogix.Core;

namespace MpgLogix.Server.Sessions;

/// <summary>
/// A plain-text record of everything this server did to a controller (going online and offline, uploads, tag
/// writes, online rung edits, downloads, mode changes, tests), one line each, in
/// <c>%LOCALAPPDATA%\mpg-logix-mcp\activity.log</c>. Kept to about 5 MB: the previous file is kept as activity.1.log.
/// Logging never makes a tool fail.
/// </summary>
public static class ActivityLog
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly Lock Gate = new();

    /// <summary>Where the log is written; settable for tests.</summary>
    public static string FilePath { get; set; } = Path.Combine(ServerSettings.DefaultDataDirectory, "activity.log");

    /// <summary>Records one action: what was done, at which controller path, for which project, with any detail.</summary>
    public static void Write(string action, string? commPath, string? project, string detail)
    {
        try
        {
            var line = string.Join('\t',
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Environment.UserName, action, commPath ?? "-", project ?? "-",
                detail.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '));
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(FilePath, Path.ChangeExtension(FilePath, ".1.log"), overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // A log that cannot be written must not stop the work it records.
        }
    }
}
