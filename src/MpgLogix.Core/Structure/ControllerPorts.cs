using System.Net;
using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Structure;

/// <summary>
/// The controller's own ports live on its <c>Local</c> module: the built-in Ethernet port carries the IP
/// address, and the backplane port's <c>Bus</c> carries the chassis size. Editing them means exporting
/// <c>Controller/Modules</c>, changing <c>Local</c>, and importing just that module back.
/// </summary>
public static class ControllerPorts
{
    /// <summary>True for a dotted-quad IPv4 address such as <c>192.168.1.10</c>.</summary>
    public static bool IsIPv4(string text)
    {
        var parts = text.Split('.');
        return parts.Length == 4 && IPAddress.TryParse(text, out var ip) &&
               ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
               parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
    }

    /// <summary>
    /// Changes <paramref name="modulesExport"/> so it imports only <c>Local</c>, with the given IP address and chassis
    /// size. Returns the requests the controller cannot take (no built-in Ethernet, no chassis); empty when all applied.
    /// </summary>
    public static List<string> Set(XDocument modulesExport, string? ipAddress, int? chassisSize)
    {
        var all = modulesExport.Descendants("Module").ToList();
        var local = all.FirstOrDefault(m => m.NameIs("Local"))
                    ?? throw new InvalidOperationException("The modules export does not contain the controller (Local).");
        foreach (var other in all.Where(m => m != local)) other.Remove();

        var skipped = new List<string>();
        var ports = local.Elements("Ports").Elements("Port").ToList();

        if (ipAddress is not null)
        {
            if (ports.FirstOrDefault(p => p.Attr("Type") == "Ethernet") is { } ethernet)
                ethernet.SetAttributeValue("Address", ipAddress);
            else
                skipped.Add("the controller has no built-in Ethernet port, so no IP address was set; add an Ethernet module for it");
        }

        if (chassisSize is { } slots)
        {
            var backplane = ports.FirstOrDefault(p => p.Attr("Type") != "Ethernet" && p.Element("Bus") is not null);
            if (backplane is not null)
                backplane.Element("Bus")!.SetAttributeValue("Size", slots);
            else
                skipped.Add("the controller has no backplane, so the chassis size was not set");
        }
        return skipped;
    }
}
