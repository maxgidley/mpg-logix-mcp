using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Modules;

namespace MpgLogix.Tests;

public class ModuleTests
{
    // ── profiles ──────────────────────────────────────────────────────────────

    private const string ProfileXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <ModuleTypeInstall><ModuleTypes>
          <ModuleType Version="1">
            <Identity>
              <CatalogNumber>1734-AENT</CatalogNumber>
              <Description LCID="1036">Adaptateur</Description>
              <Description LCID="1033">1734 Ethernet Adapter</Description>
              <VendorID>1</VendorID><ProductType>12</ProductType>
              <ProductName ProductCode="108">1734-AENT</ProductName>
              <Variant MajorRev="3"><Series>A</Series></Variant>
              <Variant MajorRev="7"><Series>C</Series></Variant>
            </Identity>
            <Ports>
              <Port Number="1"><Type>PointIO</Type><Label>Chassis</Label><ExtendedProperties><DownstreamOnly/></ExtendedProperties></Port>
              <Port Number="2"><Type>Ethernet</Type><Label>ENet</Label></Port>
            </Ports>
            <Categories><Communication/></Categories>
          </ModuleType>
        </ModuleTypes></ModuleTypeInstall>
        """;

    [Fact]
    public void Profile_xml_is_read()
    {
        var p = ProfileCatalog.Parse(XDocument.Parse(ProfileXml), "x.xml").Single();
        Assert.Equal("1734-AENT", p.CatalogNumber);
        Assert.Equal("1734 Ethernet Adapter", p.Description);
        Assert.Equal((1, 12, 108), (p.Vendor, p.ProductType, p.ProductCode));
        Assert.Equal("1734-AENT/C", p.CatalogFor(p.Variants[1]));
        Assert.True(p.Ports[0].DownstreamOnly);
        Assert.Equal(["Communication"], p.Categories);
    }

    [Theory]
    [InlineData("1734-AENT/C", "1734-AENT", "C")]
    [InlineData("PowerFlex 525-EENET", "PowerFlex 525-EENET", null)]
    [InlineData("1756-IB16", "1756-IB16", null)]
    public void Series_is_split_off(string text, string bare, string? series) =>
        Assert.Equal((bare, series), ProfileCatalog.SplitSeries(text));

    [Fact]
    public void Catalog_finds_with_or_without_series_and_searches_words()
    {
        var c = ProfileCatalog.From([Aent, Ib16, Ib16D]);
        Assert.Single(c.Find("1734-aent/c"));
        Assert.Equal("1756-IB16", c.Search("IB16", null, 10, out var total)[0].CatalogNumber);
        Assert.Equal(2, total);
        Assert.Single(c.Search("ethernet adapter", "communication", 10, out _));
    }

    [Fact]
    public void Cache_round_trips_and_follows_the_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "mpg-profiles-" + Guid.NewGuid().ToString("N")[..8]);
        var family = Path.Combine(root, "RA 1734");
        Directory.CreateDirectory(family);
        try
        {
            File.WriteAllText(Path.Combine(family, "1734_AENT.xml"), ProfileXml);
            File.WriteAllText(Path.Combine(family, "other.xml"), "<SomethingElse/>");
            var cache = Path.Combine(root, "cache.json");
            Assert.Equal(1, ProfileCatalog.LoadCached(root, cache).FilesRead);
            var cached = ProfileCatalog.LoadCached(root, cache);
            Assert.Equal(0, cached.FilesRead); // from the cache
            Assert.Equal("C", cached.All[0].Variants[1].Series);

            Directory.CreateDirectory(Path.Combine(root, "RA New"));
            Assert.Equal(1, ProfileCatalog.LoadCached(root, cache).FilesRead); // folder changed: scanned again
        }
        finally { Directory.Delete(root, true); }
    }

    // ── planning ──────────────────────────────────────────────────────────────

    private static readonly ModuleProfile Ib16 = new("1756-IB16", "16 Point DC Input", 1, 7, 11, [new(2, null), new(3, null)],
        [new(1, "ICP", "Chassis", false, false)], ["Digital"], "");
    private static readonly ModuleProfile Ib16D = new("1756-IB16D", "16 Point Diagnostic Input", 1, 7, 12, [new(3, null)],
        [new(1, "ICP", "Chassis", false, false)], ["Digital"], "");
    private static readonly ModuleProfile En2t = new("1756-EN2T", "Ethernet Bridge", 1, 12, 166, [new(11, null)],
        [new(1, "ICP", null, false, false), new(2, "Ethernet", null, false, false)], ["Communication"], "");
    private static readonly ModuleProfile Aent = new("1734-AENT", "1734 Ethernet Adapter", 1, 12, 108, [new(3, "A"), new(7, "C")],
        [new(1, "PointIO", null, true, false), new(2, "Ethernet", null, false, false)], ["Communication"], "");
    private static readonly ModuleProfile Pf525 = new("PowerFlex 525-EENET", "PowerFlex 525", 1, 150, 9, [new(7, null)],
        [new(1, "DSI", null, true, false, Hidden: true), new(2, "Ethernet", null, false, false)], ["Drive"], "");

    private static readonly ModuleState Local = new("Local", "1756-L85E", "Local", 1,
        [new(1, "ICP", "0", false, 10), new(2, "Ethernet", "192.168.1.10", false, null)]);
    private static readonly ModuleState Local5069 = new("Local", "5069-L320ER", "Local", 1,
        [new(1, "5069", "0", false, 17), new(3, "Ethernet", null, false, null), new(4, "Ethernet", null, false, null)]);
    private static readonly ModuleState Di1 = new("DI_1", "1756-IB16", "Local", 1, [new(1, "ICP", "1", true, null)]);
    private static readonly ModuleState Vfd1 = new("VFD1", "PowerFlex 525-EENET", "Local", 2,
        [new(1, "DSI", "0", false, null), new(2, "Ethernet", "192.168.1.30", true, null)]);

    private static readonly IReadOnlyList<ModuleState> Project = [Local, Di1, Vfd1];

    private static ModulePlan P(ModuleSpec spec, params ModuleProfile[] profiles) => ModulePlanner.Plan(spec, profiles, Project);

    [Fact]
    public void Card_in_a_slot()
    {
        var plan = P(new ModuleSpec("DI_2", "1756-IB16", Slot: 2, Description: "inputs"), Ib16);
        Assert.True(plan.Ok, plan.Refusal);
        var m = plan.Module!;
        Assert.Equal(("1756-IB16", "3", "Local", "1"), (m.Attr("CatalogNumber"), m.Attr("Major"), m.Attr("ParentModule"), m.Attr("ParentModPortId")));
        var port = m.Descendants("Port").Single();
        Assert.Equal(("2", "ICP", "true"), (port.Attr("Address"), port.Attr("Type"), port.Attr("Upstream")));
        Assert.Null(port.Element("Bus"));
        Assert.Equal("inputs", m.ChildText("Description"));
        Assert.Contains(plan.Notes, n => n.Contains("newest installed major revision, 3"));
    }

    [Fact]
    public void Slot_problems_are_refused()
    {
        Assert.Contains("already used by DI_1", P(new ModuleSpec("X", "1756-IB16", Slot: 1), Ib16).Refusal);
        Assert.Contains("is Local itself", P(new ModuleSpec("X", "1756-IB16", Slot: 0), Ib16).Refusal);
        Assert.Contains("10 slots", P(new ModuleSpec("X", "1756-IB16", Slot: 10), Ib16).Refusal);
        Assert.Contains("no Ethernet port of its own", P(new ModuleSpec("X", "1756-IB16", Slot: 3, IpAddress: "10.0.0.1"), Ib16).Refusal);
        Assert.Contains("over Ethernet", P(new ModuleSpec("X", "1756-IB16", IpAddress: "10.0.0.1"), Ib16).Refusal);
        Assert.Contains("already exists", P(new ModuleSpec("di_1", "1756-IB16", Slot: 3), Ib16).Refusal);
        Assert.Contains("no major revision 9", P(new ModuleSpec("X", "1756-IB16", Slot: 3, Major: 9), Ib16).Refusal);
        Assert.Contains("No module profile", P(new ModuleSpec("X", "1756-ZZ", Slot: 3)).Refusal);
        Assert.EndsWith("Nothing was changed.", P(new ModuleSpec("X", "1756-ZZ", Slot: 3)).Refusal);
    }

    [Fact]
    public void Communication_module_in_a_slot_gets_its_own_ip()
    {
        var plan = P(new ModuleSpec("ENET_3", "1756-EN2T", Slot: 3, IpAddress: "192.168.1.20"), En2t);
        Assert.True(plan.Ok, plan.Refusal);
        var ports = plan.Module!.Descendants("Port").ToList();
        Assert.Equal(("3", "true"), (ports[0].Attr("Address"), ports[0].Attr("Upstream")));
        Assert.Equal(("192.168.1.20", "false"), (ports[1].Attr("Address"), ports[1].Attr("Upstream")));
        Assert.NotNull(ports[1].Element("Bus"));

        var noIp = P(new ModuleSpec("ENET_4", "1756-EN2T", Slot: 4), En2t);
        Assert.Null(noIp.Module!.Descendants("Port").Last().Attr("Address"));
        Assert.Contains(noIp.Notes, n => n.Contains("no IP address"));
    }

    [Fact]
    public void Ethernet_devices_and_adapters()
    {
        var drive = P(new ModuleSpec("VFD2", "PowerFlex 525-EENET", IpAddress: "192.168.1.31"), Pf525);
        Assert.True(drive.Ok, drive.Refusal);
        Assert.Equal("2", drive.Module!.Attr("ParentModPortId"));
        var dsi = drive.Module.Descendants("Port").First();
        Assert.Equal(("0", "false"), (dsi.Attr("Address"), dsi.Attr("Upstream")));

        Assert.Contains("already used by module VFD1", P(new ModuleSpec("VFD3", "PowerFlex 525-EENET", IpAddress: "192.168.1.30"), Pf525).Refusal);
        Assert.Contains("already used by module Local", P(new ModuleSpec("VFD3", "PowerFlex 525-EENET", IpAddress: "192.168.1.10"), Pf525).Refusal);
        Assert.Contains("not an IPv4", P(new ModuleSpec("VFD3", "PowerFlex 525-EENET", IpAddress: "192.168.1"), Pf525).Refusal);

        var rio = P(new ModuleSpec("RIO1", "1734-AENT/A", IpAddress: "192.168.1.40", ChassisSize: 5), Aent);
        Assert.True(rio.Ok, rio.Refusal);
        Assert.Equal(("1734-AENT/A", "3"), (rio.Module!.Attr("CatalogNumber"), rio.Module.Attr("Major")));
        Assert.Equal("5", rio.Module.Descendants("Bus").Single().Attr("Size"));
        Assert.Contains("no chassis or bus", P(new ModuleSpec("VFD3", "PowerFlex 525-EENET", IpAddress: "192.168.1.32", ChassisSize: 4), Pf525).Refusal);
    }

    [Fact]
    public void Two_ethernet_ports_prefer_where_devices_already_are()
    {
        var withDevice = new List<ModuleState> { Local5069, new("D1", "PowerFlex 525-EENET", "Local", 4, [new(2, "Ethernet", "10.0.0.5", true, null)]) };
        var plan = ModulePlanner.Plan(new ModuleSpec("D2", "PowerFlex 525-EENET", IpAddress: "10.0.0.6"), [Pf525], withDevice);
        Assert.Equal("4", plan.Module!.Attr("ParentModPortId"));
        Assert.Contains(plan.Notes, n => n.Contains("where its other modules are"));

        var empty = ModulePlanner.Plan(new ModuleSpec("D2", "PowerFlex 525-EENET", IpAddress: "10.0.0.6"), [Pf525], [Local5069]);
        Assert.Equal("3", empty.Module!.Attr("ParentModPortId"));
        var chosen = ModulePlanner.Plan(new ModuleSpec("D2", "PowerFlex 525-EENET", IpAddress: "10.0.0.6", ParentPort: 4), [Pf525], [Local5069]);
        Assert.Equal("4", chosen.Module!.Attr("ParentModPortId"));
    }

    [Fact]
    public void Shared_catalog_numbers_need_a_product_code()
    {
        var other = Pf525 with { ProductCode = 10, Description = "PowerFlex 525 via adapter" };
        Assert.Contains("pass productCode", P(new ModuleSpec("V", "PowerFlex 525-EENET", IpAddress: "192.168.1.50"), Pf525, other).Refusal);
        var plan = P(new ModuleSpec("V", "PowerFlex 525-EENET", IpAddress: "192.168.1.50", ProductCode: 10), Pf525, other);
        Assert.Equal("10", plan.Module!.Attr("ProductCode"));
    }

    // ── copying ───────────────────────────────────────────────────────────────

    private static readonly XElement[] Source =
    [
        XElement.Parse("""<Module Name="Local" CatalogNumber="1756-L85E" ParentModule="Local" ParentModPortId="1"><Ports><Port Id="1" Address="0" Type="ICP" Upstream="false"><Bus Size="10"/></Port><Port Id="2" Address="10.0.0.1" Type="Ethernet" Upstream="false"><Bus/></Port></Ports></Module>"""),
        XElement.Parse("""<Module Name="RIO1" CatalogNumber="1734-AENT/C" ParentModule="Local" ParentModPortId="2"><Ports><Port Id="1" Address="0" Type="PointIO" Upstream="false"><Bus Size="4"/></Port><Port Id="2" Address="10.0.0.40" Type="Ethernet" Upstream="true"/></Ports><Communications><ConfigTag/></Communications></Module>"""),
        XElement.Parse("""<Module Name="RIO1_DI1" CatalogNumber="1734-IB8/C" ParentModule="RIO1" ParentModPortId="1"><Ports><Port Id="1" Address="1" Type="PointIO" Upstream="true"/></Ports></Module>"""),
        XElement.Parse("""<Module Name="Spare_DO" CatalogNumber="1734-OB8/C" ParentModule="RIO1" ParentModPortId="1"><Ports><Port Id="1" Address="2" Type="PointIO" Upstream="true"/></Ports></Module>"""),
        XElement.Parse("""<Module Name="DI_5" CatalogNumber="1756-IB16" ParentModule="Local" ParentModPortId="1"><Ports><Port Id="1" Address="5" Type="ICP" Upstream="true"/></Ports></Module>"""),
    ];

    [Fact]
    public void Copy_brings_children_and_renames_them()
    {
        var plan = ModuleCopier.Plan(Source, [new CopyRequest("RIO1", "RIO2", IpAddress: "192.168.1.41")], true, Project);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.Equal(["RIO2", "RIO2_DI1", "Spare_DO"], plan.Modules.Select(m => m.Attr("Name")));
        Assert.Equal("192.168.1.41", plan.Modules[0].Descendants("Port").Single(p => p.Attr("Upstream") == "true").Attr("Address"));
        Assert.Equal("2", plan.Modules[0].Attr("ParentModPortId"));
        Assert.All(plan.Modules.Skip(1), m => Assert.Equal("RIO2", m.Attr("ParentModule")));
        Assert.NotNull(plan.Modules[0].Element("Communications")); // configuration comes along
        Assert.Equal("RIO1", Source[1].Attr("Name")); // the source is untouched
    }

    [Fact]
    public void Copies_do_not_keep_the_originals_DataExchangeId()
    {
        // Logix Designer v37+ refuses a project file in which two modules share a DataExchangeId.
        var source = Source.Select(m => new XElement(m)).ToArray();
        foreach (var m in source) m.SetAttributeValue("DataExchangeId", "{" + Guid.NewGuid() + "}");
        source[1].Element("Communications")!.Add(new XElement("Tag", new XAttribute("DataExchangeId", "{11111111-1111-1111-1111-111111111111}")));

        var plan = ModuleCopier.Plan(source, [new CopyRequest("RIO1", "RIO2", IpAddress: "192.168.1.41")], true, Project);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.All(plan.Modules, m => Assert.Empty(m.DescendantsAndSelf().Where(e => e.Attribute("DataExchangeId") is not null)));
        Assert.NotNull(source[1].Attribute("DataExchangeId")); // the source keeps its own
    }

    [Fact]
    public void Duplicate_DataExchangeIds_are_found()
    {
        var root = XElement.Parse("""
            <Modules>
              <Module Name="A" DataExchangeId="{AAAA}"/><Module Name="B" DataExchangeId="{aaaa}"/><Module Name="C" DataExchangeId="{CCCC}"/>
            </Modules>
            """);
        var dup = Assert.Single(Identity.Duplicates(root));
        Assert.Equal(["Module A", "Module B"], dup.Names);
    }

    [Fact]
    public void Copy_checks_names_addresses_and_slots()
    {
        Assert.Contains("already exists here", ModuleCopier.Plan(Source, [new CopyRequest("RIO1", "VFD1", IpAddress: "192.168.1.41")], true, Project).Refusal);
        Assert.Contains("10.0.0.40", ModuleCopier.Plan(Source, [new CopyRequest("RIO1")], true, [Local, new("X", "", "Local", 2, [new(2, "Ethernet", "10.0.0.40", true, null)])]).Refusal);
        Assert.Contains("already used by DI_1", ModuleCopier.Plan(Source, [new CopyRequest("DI_5", "DI_9", Slot: 1)], true, Project).Refusal);
        Assert.Contains("give ipAddress, not slot", ModuleCopier.Plan(Source, [new CopyRequest("RIO1", Slot: 3)], true, Project).Refusal);
        Assert.Contains("cannot be copied", ModuleCopier.Plan(Source, [new CopyRequest("Local")], true, Project).Refusal);
        Assert.Contains("no module Nope", ModuleCopier.Plan(Source, [new CopyRequest("Nope")], true, Project).Refusal);

        var alone = ModuleCopier.Plan(Source, [new CopyRequest("RIO1", IpAddress: "192.168.1.42")], false, Project);
        Assert.Single(alone.Modules);
        var slot = ModuleCopier.Plan(Source, [new CopyRequest("DI_5")], true, Project);
        Assert.Equal("5", slot.Modules[0].Descendants("Port").Single().Attr("Address"));
    }

    [Fact]
    public void Unnamed_drive_parts_always_come_along()
    {
        XElement[] source =
        [
            XElement.Parse("""<Module Name="VFD" CatalogNumber="PowerFlex 525-E2P" ParentModule="Local" ParentModPortId="2"><Ports><Port Id="1" Address="0" Type="DSI" Upstream="false"><Bus/></Port><Port Id="2" Address="10.0.0.9" Type="Ethernet" Upstream="true"/></Ports></Module>"""),
            XElement.Parse("""<Module CatalogNumber="DSI-DRIVE-PERIPHERAL-MODULE" ParentModule="VFD" ParentModPortId="1"><Ports><Port Id="1" Address="1" Type="DSI" Upstream="true"/></Ports></Module>"""),
        ];
        var plan = ModuleCopier.Plan(source, [new CopyRequest("VFD", "VFD9", IpAddress: "192.168.1.99")], includeChildren: false, Project);
        Assert.True(plan.Ok, plan.Refusal);
        Assert.Equal(2, plan.Modules.Count);
        Assert.Null(plan.Modules[1].Attr("Name"));
        Assert.Equal("VFD9", plan.Modules[1].Attr("ParentModule"));
        Assert.Contains("1 built-in part", plan.Summary[0]);
    }

    [Fact]
    public void Two_copies_in_one_call_see_each_other()
    {
        var plan = ModuleCopier.Plan(Source, [new CopyRequest("DI_5"), new CopyRequest("DI_5", "DI_6")], true, Project);
        Assert.Contains("Slot 5 of Local is already used by DI_5", plan.Refusal);
    }
}
