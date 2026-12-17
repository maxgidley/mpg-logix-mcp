using ModelContextProtocol;
using RockwellAutomation.LogixDesigner;

namespace MpgLogix.Server;

/// <summary>
/// A refusal or failure whose message is shown to the agent as the tool's error result
/// (an <see cref="McpException"/>'s message reaches the client; other exceptions are hidden).
/// </summary>
public sealed class ToolException(string message, Exception? inner = null) : McpException(message, inner);

/// <summary>Turns SDK exceptions into one readable line.</summary>
internal static class SdkErrors
{
    public static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null && inner is AggregateException) inner = inner.InnerException;
        var message = inner.Message.Trim();
        var grpc = inner.GetType().FullName?.StartsWith("Grpc.", StringComparison.Ordinal) == true;

        // Whatever the SDK says, a service that isn't running is the cause to name, with how to fix it.
        if (OperatingSystem.IsWindows() && SdkService.Advice(SdkService.State()) is { } advice)
            return advice + " (The SDK said: " + message.TrimEnd('.') + ".)";

        if (inner is LogixSdkException) return message;
        if (grpc)
            return "the Logix Designer SDK service did not answer (" + message + "). It is running, so it may have been restarted: " +
                   "close the project (logix_close_project) and open it again.";
        return message;
    }
}
