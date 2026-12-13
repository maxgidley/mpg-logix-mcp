using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;

namespace MpgLogix.Core.Modules;

/// <summary>A port of a module already in the project.</summary>
public sealed record PortState(int Id, string Type, string? Address, bool Upstream, int? BusSize)
{
    public bool IsEthernet => Type.Equals("Ethernet", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A module already in the project: where it is connected and its ports.</summary>
public sealed record ModuleState(string Name, string CatalogNumber, string? Parent, int? ParentPort, IReadOnlyList<PortState> Ports)
{
    public PortState? UpstreamPort => Ports.FirstOrDefault(p => p.Upstream);

    public static ModuleState From(XElement m) => new(
        m.Attr("Name") ?? "", m.Attr("CatalogNumber") ?? "", m.Attr("ParentModule"), m.IntAttr("ParentModPortId"),
        m.Element("Ports")?.Elements("Port")
            .Select(p => new PortState(p.IntAttr("Id") ?? 0, p.Attr("Type") ?? "", p.Attr("Address"), p.BoolAttr("Upstream"),
                                       p.Element("Bus")?.IntAttr("Size")))
            .ToList() ?? []);
}

/// <summary>A module to add, as the user describes it.</summary>
/// <param name="Slot">Slot in the parent's chassis or Point I/O / 5069 bus.</param>
/// <param name="IpAddress">IP address: of the module itself when it sits on an Ethernet network, or of its own
/// Ethernet port when it sits in a slot (a communication module such as a 1756-EN2T).</param>
/// <param name="ParentPort">The parent's port to connect to, when it has more than one that fits.</param>
/// <param name="ChassisSize">Size of the module's own backplane, for adapters such as a 1734-AENT.</param>
/// <param name="ProductCode">Picks one profile when several share the catalog number (e.g. a drive reached through different adapters).</param>
public sealed record ModuleSpec(
    string Name, string CatalogNumber, string Parent = "Local", int? Slot = null, string? IpAddress = null, int? Major = null,
    int? ParentPort = null, int? ChassisSize = null, string? Description = null, bool Inhibited = false, int? ProductCode = null);

public sealed record ModulePlan(XElement? Module, string Summary, IReadOnlyList<string> Notes, string? Refusal)
{
    public bool Ok => Refusal is null;
    internal static ModulePlan Refuse(string why) => new(null, "", [], why + " Nothing was changed.");
}

/// <summary>
/// Turns a <see cref="ModuleSpec"/> into the <c>Module</c> element to import. The element carries only the
/// identity and the ports; Logix Designer fills in the profile's default connections and configuration on import.
/// Checks what can be checked from the project first, so a refusal names the problem plainly.
/// </summary>
public static class ModulePlanner
{
    public static ModulePlan Plan(ModuleSpec spec, IReadOnlyList<ModuleProfile> profiles, IReadOnlyList<ModuleState> existing)
    {
        if (!LogixNames.IsValid(spec.Name)) return ModulePlan.Refuse($"'{spec.Name}' is not a valid module name. {LogixNames.Rule}");
        if (existing.Any(m => m.Name.Equals(spec.Name, StringComparison.OrdinalIgnoreCase)))
            return ModulePlan.Refuse($"A module named {spec.Name} already exists.");
        if (spec.Description is { Length: > 128 }) return ModulePlan.Refuse("The description is longer than 128 characters.");

        // ── which profile and revision ──
        if (profiles.Count == 0)
            return ModulePlan.Refuse($"No module profile for '{spec.CatalogNumber}' is installed. Search with logix_find_module_profiles.");
        if (spec.ProductCode is { } code)
        {
            var picked = profiles.Where(p => p.ProductCode == code).ToList();
            if (picked.Count == 0)
                return ModulePlan.Refuse($"No {profiles[0].CatalogNumber} profile has product code {code}. Choices: {Choices(profiles)}.");
            profiles = picked;
        }
        if (profiles.Select(p => (p.ProductType, p.ProductCode)).Distinct().Count() > 1)
            return ModulePlan.Refuse($"Several profiles share the catalog number {profiles[0].CatalogNumber}; pass productCode to pick one: {Choices(profiles)}.");
        var (_, series) = ProfileCatalog.SplitSeries(spec.CatalogNumber);
        var choices = profiles.SelectMany(p => p.Variants.Select(v => (Profile: p, Variant: v)))
            .Where(c => series is null || string.Equals(c.Variant.Series, series, StringComparison.OrdinalIgnoreCase)).ToList();
        if (choices.Count == 0)
            return ModulePlan.Refuse($"No installed revision of {profiles[0].CatalogNumber} is series {series}. " +
                                     $"Installed: {Revisions(profiles)}.");
        if (spec.Major is { } major)
        {
            choices = choices.Where(c => c.Variant.Major == major).ToList();
            if (choices.Count == 0)
                return ModulePlan.Refuse($"{profiles[0].CatalogNumber} has no major revision {major} installed. Installed: {Revisions(profiles)}.");
        }
        var (profile, variant) = choices.MaxBy(c => c.Variant.Major);

        // ── where it plugs in ──
        var parent = existing.FirstOrDefault(m => m.Name.Equals(spec.Parent, StringComparison.OrdinalIgnoreCase));
        if (parent is null) return ModulePlan.Refuse($"No module named {spec.Parent} to connect it to.");
        if (spec.Slot is null && spec.IpAddress is null)
            return ModulePlan.Refuse("Give a slot (for a chassis or bus) or an ipAddress (for an Ethernet network).");
        if (spec.IpAddress is { } ip0 && !ControllerPorts.IsIPv4(ip0)) return ModulePlan.Refuse($"'{ip0}' is not an IPv4 address.");

        var link = Connect(profile.Ports, parent, existing, spec.Slot is not null, spec.ParentPort, out var linkProblem, out var linkNote);
        if (link is null) return ModulePlan.Refuse(linkProblem!);
        var (modPort, parentPort) = link.Value;

        var notes = new List<string>();
        if (linkNote is not null) notes.Add(linkNote);
        string upstreamAddress;
        string? ownIp = null;
        if (modPort.IsEthernet)
        {
            upstreamAddress = spec.IpAddress!;
            if (spec.Slot is not null) return ModulePlan.Refuse("It connects over Ethernet, so give only ipAddress, not slot.");
        }
        else
        {
            upstreamAddress = spec.Slot!.Value.ToString();
            if (SlotProblem(spec.Slot.Value, parent, parentPort, existing) is { } slotProblem) return ModulePlan.Refuse(slotProblem);
            ownIp = spec.IpAddress;
            if (ownIp is not null && !profile.Ports.Any(p => p.IsEthernet && p.Number != modPort.Number))
                return ModulePlan.Refuse($"{profile.CatalogNumber} has no Ethernet port of its own for ipAddress {ownIp}.");
        }
        foreach (var ip in new[] { modPort.IsEthernet ? upstreamAddress : null, ownIp }.OfType<string>())
            if (IpOwner(ip, existing) is { } owner) return ModulePlan.Refuse($"IP address {ip} is already used by module {owner}.");

        var backplane = profile.Ports.FirstOrDefault(p => p.Number != modPort.Number && !p.IsEthernet && !p.UpstreamOnly && !p.Hidden);
        if (spec.ChassisSize is { } size)
        {
            if (backplane is null) return ModulePlan.Refuse($"{profile.CatalogNumber} has no chassis or bus of its own to size.");
            if (size is < 1 or > 100) return ModulePlan.Refuse("chassisSize must be between 1 and 100.");
        }

        // ── the element ──
        var ports = new XElement("Ports");
        foreach (var p in profile.Ports.OrderBy(p => p.Number))
        {
            if (p.Number == modPort.Number)
            {
                ports.Add(PortElement(p, upstreamAddress, upstream: true, busSize: null));
                continue;
            }
            if (p.UpstreamOnly) continue; // another way to connect upward, not used here
            var address = p.IsEthernet ? ownIp : "0";
            ports.Add(PortElement(p, address, upstream: false, busSize: p == backplane ? spec.ChassisSize : null));
        }
        if (profile.Ports.Any(p => p.IsEthernet && p.Number != modPort.Number) && ownIp is null && !modPort.IsEthernet)
            notes.Add("Its Ethernet port has no IP address yet; set one in Studio or add the module again with ipAddress.");

        var module = new XElement("Module",
            new XAttribute("Name", spec.Name),
            new XAttribute("CatalogNumber", profile.CatalogFor(variant)),
            new XAttribute("Vendor", profile.Vendor),
            new XAttribute("ProductType", profile.ProductType),
            new XAttribute("ProductCode", profile.ProductCode),
            new XAttribute("Major", variant.Major),
            new XAttribute("Minor", 1),
            new XAttribute("ParentModule", parent.Name),
            new XAttribute("ParentModPortId", parentPort.Id),
            new XAttribute("Inhibited", spec.Inhibited ? "true" : "false"),
            new XAttribute("MajorFault", "false"),
            spec.Description is { Length: > 0 } d ? new XElement("Description", new XCData(d)) : null,
            new XElement("EKey", new XAttribute("State", "CompatibleModule")),
            ports);

        var where = modPort.IsEthernet
            ? $"at {upstreamAddress} on {parent.Name}'s Ethernet port {parentPort.Id}"
            : $"in {parent.Name} slot {upstreamAddress}" + (ownIp is null ? "" : $", IP {ownIp}");
        var summary = $"{spec.Name}: {profile.CatalogFor(variant)} major revision {variant.Major} {where}" +
                      (spec.ChassisSize is null ? "" : $", chassis size {spec.ChassisSize}") + (spec.Inhibited ? ", inhibited" : "");
        if (spec.Major is null && profile.Variants.Count > 1)
            notes.Add($"Used the newest installed major revision, {variant.Major}; pass majorRevision to match the hardware's firmware.");
        return new ModulePlan(module, summary, notes, null);
    }

    /// <summary>
    /// The module port and parent port that connect, given how the module is addressed (by slot or by IP).
    /// When the parent has more than one fitting port, prefers <paramref name="wantedParentPort"/>, then the port its
    /// other children already use, then the lowest-numbered.
    /// </summary>
    internal static (ProfilePort Module, PortState Parent)? Connect(
        IReadOnlyList<ProfilePort> modulePorts, ModuleState parent, IReadOnlyList<ModuleState> existing, bool bySlot,
        int? wantedParentPort, out string? problem, out string? note)
    {
        problem = note = null;
        var parentDown = parent.Ports.Where(p => !p.Upstream).ToList();
        var pairs = (from mp in modulePorts
                     where !mp.DownstreamOnly && mp.IsEthernet != bySlot
                     from pp in parentDown
                     where pp.Type.Equals(mp.Type, StringComparison.OrdinalIgnoreCase)
                     select (Module: mp, Parent: pp)).ToList();
        if (pairs.Count == 0)
        {
            var how = bySlot ? "in a slot" : "over Ethernet";
            var moduleKinds = string.Join(", ", modulePorts.Where(p => !p.DownstreamOnly).Select(p => p.Type).Distinct());
            var parentKinds = string.Join(", ", parentDown.Select(p => $"{p.Type} (port {p.Id})"));
            problem = $"It cannot connect to {parent.Name} {how}: the module connects through {(moduleKinds.Length > 0 ? moduleKinds : "no port")}, " +
                      $"and {parent.Name} offers {(parentKinds.Length > 0 ? parentKinds : "no downstream port")}." +
                      (bySlot ? " Use ipAddress instead of slot?" : " Use slot instead of ipAddress?");
            return null;
        }
        if (wantedParentPort is { } wanted)
        {
            pairs = pairs.Where(p => p.Parent.Id == wanted).ToList();
            if (pairs.Count == 0)
            {
                problem = $"{parent.Name} has no fitting port {wanted}.";
                return null;
            }
        }
        var parentPorts = pairs.Select(p => p.Parent).Distinct().ToList();
        if (parentPorts.Count == 1) return pairs[0];

        var used = existing.Where(m => string.Equals(m.Parent, parent.Name, StringComparison.OrdinalIgnoreCase) && m.ParentPort is not null &&
                                       !m.Name.Equals(parent.Name, StringComparison.OrdinalIgnoreCase))
                           .GroupBy(m => m.ParentPort!.Value).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        var pick = pairs.FirstOrDefault(p => p.Parent.Id == used);
        if (pick == default) pick = pairs.OrderBy(p => p.Parent.Id).First();
        note = $"{parent.Name} has {pick.Parent.Type} ports {string.Join(" and ", parentPorts.Select(p => p.Id))}; used port {pick.Parent.Id}" +
               (used == pick.Parent.Id ? ", where its other modules are" : "") + ". Pass parentPort to choose.";
        return pick;
    }

    internal static string? SlotProblem(int slot, ModuleState parent, PortState parentPort, IReadOnlyList<ModuleState> existing)
    {
        if (slot < 0) return "slot cannot be negative.";
        if (parentPort.BusSize is { } size && slot >= size)
            return $"{parent.Name}'s {parentPort.Type} bus has {size} slots (0–{size - 1}); slot {slot} is outside it.";
        if (parentPort.Address == slot.ToString())
            return $"Slot {slot} is {parent.Name} itself.";
        var taken = existing.FirstOrDefault(m =>
            string.Equals(m.Parent, parent.Name, StringComparison.OrdinalIgnoreCase) && m.ParentPort == parentPort.Id &&
            !m.Name.Equals(parent.Name, StringComparison.OrdinalIgnoreCase) && m.UpstreamPort?.Address == slot.ToString());
        return taken is null ? null : $"Slot {slot} of {parent.Name} is already used by {taken.Name} ({taken.CatalogNumber}).";
    }

    internal static string? IpOwner(string ip, IReadOnlyList<ModuleState> existing) =>
        existing.FirstOrDefault(m => m.Ports.Any(p => p.IsEthernet && p.Address == ip))?.Name;

    private static XElement PortElement(ProfilePort p, string? address, bool upstream, int? busSize) =>
        new("Port",
            new XAttribute("Id", p.Number),
            address is null ? null : new XAttribute("Address", address),
            new XAttribute("Type", p.Type),
            new XAttribute("Upstream", upstream ? "true" : "false"),
            upstream ? null : new XElement("Bus", busSize is null ? null : new XAttribute("Size", busSize)));

    private static string Choices(IEnumerable<ModuleProfile> profiles) =>
        string.Join("; ", profiles.DistinctBy(p => (p.ProductType, p.ProductCode)).Select(p => $"{p.ProductCode} = {p.Description ?? "(no description)"}"));

    private static string Revisions(IEnumerable<ModuleProfile> profiles) =>
        string.Join(", ", profiles.SelectMany(p => p.Variants).DistinctBy(v => v.Major)
            .Select(v => v.Series is null ? $"{v.Major}" : $"{v.Major} (series {v.Series})"));
}
