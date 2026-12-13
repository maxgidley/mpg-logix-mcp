using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

/// <summary>
/// Lists a project's <c>Module</c> elements as an I/O tree: the controller (<c>Local</c>) first, then each
/// module followed by the modules connected below it, in file order.
/// </summary>
public static class IoTree
{
    public static IReadOnlyList<ModuleInfo> Build(IReadOnlyList<XElement> modules)
    {
        var known = new HashSet<string>(modules.Select(Name), StringComparer.OrdinalIgnoreCase);
        var below = modules
            .Where(m => ParentName(m) is { } p && known.Contains(p))
            .ToLookup(m => ParentName(m)!, StringComparer.OrdinalIgnoreCase);
        var named = modules.GroupBy(Name, StringComparer.OrdinalIgnoreCase)
                           .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Tops of the tree: the controller first, then anything whose parent is not in the project.
        var tops = modules.Where(m => ParentName(m) is not { } p || !known.Contains(p))
                          .OrderByDescending(m => Name(m).Equals("Local", StringComparison.OrdinalIgnoreCase));

        var listed = new List<ModuleInfo>();
        var seen = new HashSet<XElement>();
        var pending = new Stack<(XElement Module, int Depth)>();

        void Walk(XElement top, int depth)
        {
            pending.Push((top, depth));
            while (pending.Count > 0)
            {
                var (m, d) = pending.Pop();
                if (!seen.Add(m)) continue;
                listed.Add(Describe(m, d, named));
                // Push children in reverse so they come off the stack in file order.
                foreach (var child in below[Name(m)].Reverse()) pending.Push((child, d + 1));
            }
        }

        foreach (var top in tops) Walk(top, 0);
        // Modules only reachable through a parent cycle: still list them.
        foreach (var m in modules) Walk(m, 0);
        return listed;
    }

    private static string Name(XElement m) => m.Attr("Name") ?? "";

    /// <summary>The parent module's name; null for the controller, which names itself as its parent.</summary>
    private static string? ParentName(XElement m)
    {
        var parent = m.Attr("ParentModule");
        return parent is null || parent.Equals(Name(m), StringComparison.OrdinalIgnoreCase) ? null : parent;
    }

    private static ModuleInfo Describe(XElement m, int depth, IReadOnlyDictionary<string, XElement> named)
    {
        var ports = m.Elements("Ports").Elements("Port").ToList();
        var parent = ParentName(m);
        var up = ports.FirstOrDefault(p => p.BoolAttr("Upstream")) ?? ports.FirstOrDefault();
        var upType = up?.Attr("Type");

        string? address = parent is null
            ? ports.FirstOrDefault(p => p.Attr("Type") == "Ethernet")?.Attr("Address")
            : up?.Attr("Address");

        int? chassis = null;
        foreach (var p in ports)
        {
            if (p.BoolAttr("Upstream") || p.Attr("Type") == "Ethernet") continue;
            if (p.Element("Bus")?.IntAttr("Size") is > 0 and var size) { chassis = size; break; }
        }

        return new ModuleInfo(
            Name: Name(m),
            CatalogNumber: m.Attr("CatalogNumber"),
            Revision: m.Attr("Major") is { } major ? $"{major}.{m.Attr("Minor") ?? "0"}" : null,
            Parent: parent,
            ParentPort: parent is null ? null : m.IntAttr("ParentModPortId"),
            Address: address,
            PortType: parent is null ? null : upType,
            ChassisSize: chassis,
            Inhibited: m.BoolAttr("Inhibited"),
            MajorFaultOnConnectionLoss: m.BoolAttr("MajorFault"),
            TagPrefix: parent is null ? null : InputTagPrefix(m, parent, up, named),
            Description: m.ChildText("Description"),
            Depth: depth);
    }

    /// <summary>
    /// The start of the module's input tag names, when the module has an input connection:
    /// Ethernet devices are <c>Name:I</c>; chassis and bus cards are <c>Chassis:Slot:I</c>,
    /// where the chassis is named after the module that owns it (<c>Local</c> for the controller's).
    /// </summary>
    private static string? InputTagPrefix(XElement m, string parent, XElement? up, IReadOnlyDictionary<string, XElement> named)
    {
        var connections = m.Elements("Communications").Elements("Connections").Elements("Connection");
        if (!connections.Any(c => c.Element("InputTag") is not null) || up is null) return null;
        if (up.Attr("Type") == "Ethernet") return Name(m) + ":I";
        var slot = up.Attr("Address");
        if (slot is null) return null;
        var owner = named.TryGetValue(parent, out var p) ? Name(p) : parent;
        return $"{owner}:{slot}:I";
    }
}
