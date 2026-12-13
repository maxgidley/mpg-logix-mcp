using System.Net;
using System.Net.NetworkInformation;

namespace MpgLogix.Core.Online;

/// <summary>A communications path as Logix Designer writes it: driver, address, then optional route hops.</summary>
public sealed record CommPath(string Driver, string Address, IReadOnlyList<string> Route)
{
    public static CommPath? Parse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var parts = path.Trim().Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length < 2 ? null : new CommPath(parts[0], parts[1], parts[2..]);
    }

    public override string ToString() => string.Join('\\', new[] { Driver, Address }.Concat(Route));
}

/// <summary>
/// Decides whether a communications path leads to an emulated controller: the FactoryTalk Logix Echo driver, an
/// address on this PC, and a device there that names itself as an emulator. The device check is done by the caller
/// (it needs the network); this class holds the rules.
/// </summary>
public static class EchoCheck
{
    public const string EchoDriver = "EmulateEthernet";
    public const string EchoProductPrefix = "Emulate";

    /// <summary>The problem with the path itself, or null when it can lead to Echo. <paramref name="address"/> is set when the address parses.</summary>
    public static string? PathProblem(CommPath? path, Func<IPAddress, bool> isLocal, out IPAddress? address)
    {
        address = null;
        if (path is null) return "No communications path is set. Give one such as EmulateEthernet\\127.0.0.1.";
        if (!path.Driver.Equals(EchoDriver, StringComparison.OrdinalIgnoreCase))
            return $"This server only goes online with FactoryTalk Logix Echo controllers, reached through the {EchoDriver} driver; the path uses {path.Driver}.";
        if (!IPAddress.TryParse(path.Address, out var ip))
            return $"'{path.Address}' is not an IP address.";
        if (!isLocal(ip))
            return $"{ip} is not an address of this PC; Logix Echo runs locally.";
        address = ip;
        return null;
    }

    /// <summary>The problem with the device found at the address, or null when it is an emulator.</summary>
    public static string? DeviceProblem(DeviceIdentity identity) =>
        identity.ProductName.StartsWith(EchoProductPrefix, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"The device at that address is a {identity.ProductName}, not a Logix Echo emulated controller.";

    /// <summary>Loopback, or an address one of this PC's network adapters holds.</summary>
    public static bool IsLocalAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.Equals(ip));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }
}
