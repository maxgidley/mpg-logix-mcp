using System.Runtime.Versioning;
using System.ServiceProcess;
using MpgLogix.Core;

namespace MpgLogix.Server;

/// <summary>The Windows service the Logix Designer SDK talks to (LdSdkService), and what to tell the user when it isn't running.</summary>
[SupportedOSPlatform("windows")]
internal static class SdkService
{
    /// <summary>The service's state: Running, Stopped, StartPending ..., NotInstalled, or Unknown (...).</summary>
    public static string State()
    {
        try
        {
            using var sc = new ServiceController(LogixInstall.SdkServiceName);
            return sc.Status.ToString();
        }
        catch (InvalidOperationException)
        {
            return "NotInstalled";
        }
        catch (Exception ex)
        {
            return "Unknown (" + ex.GetType().Name + ")";
        }
    }

    /// <summary>What to do when the service is in <paramref name="state"/>; null when it is running (or its state can't be read).</summary>
    public static string? Advice(string state)
    {
        var name = LogixInstall.SdkServiceName;
        if (state == "Running" || state.StartsWith("Unknown", StringComparison.Ordinal)) return null;
        if (state == "NotInstalled")
            return $"The {name} service is not installed. Install the Logix Designer SDK 2.02.00 from Rockwell's download center.";
        if (state == "StartPending")
            return $"The {name} service is still starting. Wait a few seconds and try again.";
        return $"The {name} service is {state}, so the Logix Designer SDK can't be reached. Start it from an administrator " +
               $"PowerShell with: Start-Service {name} (or open Services, right-click {name}, Start). It needs administrator " +
               "rights. If it keeps stopping, check that its Startup type is Automatic. A project that was open before it " +
               "stopped must be closed (logix_close_project) and opened again.";
    }
}
