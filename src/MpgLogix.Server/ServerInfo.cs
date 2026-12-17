using System.Reflection;

namespace MpgLogix.Server;

/// <summary>Server identity and the instructions sent to the MCP client.</summary>
internal static class ServerInfo
{
    public const string Name = "mpg-logix-mcp";

    public static string Version { get; } =
        typeof(ServerInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0";

    public const string Instructions =
        """
        mpg-logix-mcp works with Allen-Bradley Logix controllers and Studio 5000 Logix Designer
        projects through the Logix Designer SDK (v31 and later).
        Start with logix_status to check the SDK service, the installed Logix Designer versions
        and which controller actions this server allows.
        Open the project file the engineer names, as it is. Do not convert a .ACD to .L5X to
        save time: it needs the same SDK load, and an .L5X session cannot build, go online or
        download. If a .ACD fails to open, report why (for example a stopped LdSdkService)
        rather than switching to .L5X.
        Projects are always opened from a working copy; the original file is never changed
        unless the engineer asks to overwrite it. Edits stay in the working copy until
        logix_save_project.
        Anything that changes a controller (tag writes, online rung edits, downloads, mode
        changes, tests) is done only on the engineer's explicit request, and only when the
        server's settings allow it. Before any controller change the server asks the engineer
        to approve it in a form (their name and an Approve tick). If they decline or cancel,
        nothing is changed: do not call again unless they ask. When the form is turned off or
        the client cannot show it, downloads, mode changes and online rung edits that are
        accepted or finalized take two calls instead: the first returns a summary and a
        confirmation token; show the summary to the engineer and repeat the call with that
        token only after they approve. Online rung edits are pending (in the project only) by
        default.
        After a download, save the project: the controller only goes online again with that
        exact file.
        """;
}
