using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;

namespace MpgLogix.Core.Modules;

/// <summary>One module to copy, and where it goes.</summary>
/// <param name="Name">The module's name in the source project.</param>
/// <param name="NewName">Its name in this project (default: the same).</param>
/// <param name="Parent">Module to connect it to here (default: the same parent name as in the source).</param>
/// <param name="Slot">New slot, when it sits in a chassis or bus.</param>
/// <param name="IpAddress">New IP address: the module's own on Ethernet, or its Ethernet port's when it sits in a slot.</param>
public sealed record CopyRequest(string Name, string? NewName = null, string? Parent = null, int? Slot = null,
                                 string? IpAddress = null, int? ParentPort = null);

public sealed record CopyPlan(IReadOnlyList<XElement> Modules, IReadOnlyList<string> Summary, IReadOnlyList<string> Notes, string? Refusal)
{
    public bool Ok => Refusal is null;
    internal static CopyPlan Refuse(string why) => new([], [], [], why + " Nothing was changed.");
}

/// <summary>
/// Copies <c>Module</c> elements, with their configuration, from one project's modules into another's (or within
/// one project). The top module of each copy is renamed and re-addressed as asked; modules below it come along,
/// renamed when their name starts with the top module's old name (RIO1_DI1 → RIO2_DI1 when RIO1 is copied as RIO2).
/// </summary>
public static class ModuleCopier
{
    public static CopyPlan Plan(IReadOnlyList<XElement> sourceModules, IReadOnlyList<CopyRequest> requests, bool includeChildren,
                                IReadOnlyList<ModuleState> target)
    {
        if (requests.Count == 0) return CopyPlan.Refuse("No modules given.");
        var byName = sourceModules.Where(m => m.Attr("Name") is not null)
                                  .GroupBy(m => m.Attr("Name")!, StringComparer.OrdinalIgnoreCase)
                                  .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var children = sourceModules.Where(m => m.Attr("ParentModule") is { } p && !m.NameIs(p))
                                    .ToLookup(m => m.Attr("ParentModule")!, StringComparer.OrdinalIgnoreCase);

        var output = new List<XElement>();
        var summary = new List<string>();
        var notes = new List<string>();
        // What the target will hold once earlier copies in this call are in: later copies may hang below them.
        var planned = target.ToList();
        var newNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var req in requests)
        {
            if (!byName.TryGetValue(req.Name, out var top))
                return CopyPlan.Refuse($"The source has no module {req.Name}. Its modules: {string.Join(", ", byName.Keys.Take(40))}.");
            if (req.Name.Equals("Local", StringComparison.OrdinalIgnoreCase))
                return CopyPlan.Refuse("Local is the controller itself and cannot be copied.");

            // The module and, below it, its children in tree order.
            // Unnamed modules below a module are parts of it (a drive's HIM or comm card on its DSI port): they always come.
            var subtree = new List<XElement> { top };
            for (var i = 0; i < subtree.Count; i++)
                if (subtree[i].Attr("Name") is { } parentOfThese)
                    subtree.AddRange(children[parentOfThese].Where(c => !subtree.Contains(c) && (includeChildren || c.Attr("Name") is null)));

            var oldTop = top.Attr("Name")!;
            var newTop = req.NewName?.Trim() is { Length: > 0 } n ? n : oldTop;
            var rename = subtree.Where(m => m.Attr("Name") is not null).ToDictionary(m => m.Attr("Name")!, m =>
            {
                var name = m.Attr("Name")!;
                if (m == top) return newTop;
                return name.StartsWith(oldTop, StringComparison.OrdinalIgnoreCase) && !newTop.Equals(oldTop, StringComparison.OrdinalIgnoreCase)
                    ? newTop + name[oldTop.Length..] : name;
            }, StringComparer.OrdinalIgnoreCase);

            foreach (var (oldName, newName) in rename)
            {
                if (!LogixNames.IsValid(newName)) return CopyPlan.Refuse($"'{newName}' (for {oldName}) is not a valid module name. {LogixNames.Rule}");
                if (planned.Any(m => m.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)) || !newNames.Add(newName))
                    return CopyPlan.Refuse($"A module named {newName} already exists here" +
                                           (oldName == oldTop ? "; give newName." : $" (it would be the copy of {oldName}); copy {oldTop} under a new name, or without children."));
            }

            // Re-home the top module.
            var copyTop = new XElement(top);
            var parentName = req.Parent?.Trim() is { Length: > 0 } p ? p : copyTop.Attr("ParentModule") ?? "Local";
            var parent = planned.FirstOrDefault(m => m.Name.Equals(parentName, StringComparison.OrdinalIgnoreCase));
            if (parent is null) return CopyPlan.Refuse($"There is no module {parentName} here to connect {newTop} to; give parent.");
            var upstream = copyTop.Element("Ports")?.Elements("Port").FirstOrDefault(x => x.BoolAttr("Upstream"));
            if (upstream is null) return CopyPlan.Refuse($"{oldTop} has no upstream port in the source.");
            var upType = upstream.Attr("Type") ?? "";
            var bySlot = !upType.Equals("Ethernet", StringComparison.OrdinalIgnoreCase);
            var modulePorts = new[] { new ProfilePort(upstream.IntAttr("Id") ?? 1, upType, null, false, true) };
            var link = ModulePlanner.Connect(modulePorts, parent, planned, bySlot, req.ParentPort, out var problem, out var linkNote);
            if (link is null) return CopyPlan.Refuse(problem!);
            if (linkNote is not null) notes.Add($"{newTop}: {linkNote}");
            var parentPort = link.Value.Parent;

            string where;
            if (bySlot)
            {
                if (req.Slot is { } slot) upstream.SetAttributeValue("Address", slot);
                if (int.TryParse(upstream.Attr("Address"), out var s) &&
                    ModulePlanner.SlotProblem(s, parent, parentPort, planned) is { } slotProblem)
                    return CopyPlan.Refuse($"{newTop}: {slotProblem} Give slot.");
                var own = copyTop.Element("Ports")!.Elements("Port").FirstOrDefault(x => !x.BoolAttr("Upstream") &&
                                    string.Equals(x.Attr("Type"), "Ethernet", StringComparison.OrdinalIgnoreCase));
                if (req.IpAddress is { } ip)
                {
                    if (own is null) return CopyPlan.Refuse($"{oldTop} has no Ethernet port of its own for ipAddress {ip}.");
                    own.SetAttributeValue("Address", ip);
                }
                where = $"{parent.Name} slot {upstream.Attr("Address")}" + (own?.Attr("Address") is { Length: > 0 } a ? $", IP {a}" : "");
            }
            else
            {
                if (req.Slot is not null) return CopyPlan.Refuse($"{oldTop} connects over Ethernet; give ipAddress, not slot.");
                if (req.IpAddress is { } ip) upstream.SetAttributeValue("Address", ip);
                where = $"{upstream.Attr("Address")} on {parent.Name}'s Ethernet port {parentPort.Id}";
            }
            copyTop.SetAttributeValue("ParentModule", parent.Name);
            copyTop.SetAttributeValue("ParentModPortId", parentPort.Id);

            // Rename the copies and point children at their renamed parents.
            var copies = subtree.Select(m => m == top ? copyTop : new XElement(m)).ToList();
            foreach (var c in copies)
            {
                Identity.Forget(c); // a copy gets its own DataExchangeId from Logix; a shared one breaks v37+ imports

                if (c.Attr("Name") is { } own) c.SetAttributeValue("Name", rename[own]);
                if (c != copyTop && c.Attr("ParentModule") is { } pm && rename.TryGetValue(pm, out var renamedParent))
                    c.SetAttributeValue("ParentModule", renamedParent);
            }

            // Every IP address in the copies must be new to this project.
            foreach (var c in copies)
                foreach (var port in c.Element("Ports")?.Elements("Port") ?? [])
                    if (string.Equals(port.Attr("Type"), "Ethernet", StringComparison.OrdinalIgnoreCase) && port.Attr("Address") is { Length: > 0 } ip &&
                        (ModulePlanner.IpOwner(ip, planned) ?? (output.Any(o => HasIp(o, ip)) ? "another copied module" : null)) is { } owner)
                        return CopyPlan.Refuse($"IP address {ip} of {c.Attr("Name")} is already used by {owner}. Give ipAddress" +
                                               (c == copyTop ? "." : $", or copy {oldTop} without children."));

            output.AddRange(copies);
            planned.AddRange(copies.Select(ModuleState.From));
            var named = copies.Skip(1).Select(c => c.Attr("Name")).OfType<string>().ToList();
            var parts = copies.Count(c => c.Attr("Name") is null);
            summary.Add($"{newTop} ({copyTop.Attr("CatalogNumber")}) at {where}" +
                        (named.Count > 0 ? $", with {named.Count} module(s) below it: {string.Join(", ", named)}" : "") +
                        (parts > 0 ? $" (and {parts} built-in part(s))" : ""));
        }
        return new CopyPlan(output, summary, notes, null);
    }

    private static bool HasIp(XElement module, string ip) =>
        module.Element("Ports")?.Elements("Port").Any(p => string.Equals(p.Attr("Type"), "Ethernet", StringComparison.OrdinalIgnoreCase) && p.Attr("Address") == ip) ?? false;
}
