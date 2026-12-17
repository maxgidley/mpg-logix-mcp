using System.Xml.Linq;
using MpgLogix.Core.Downgrade;
using MpgLogix.Core.L5x;

namespace MpgLogix.Tests;

public class DowngradeTests
{
    private static XDocument Project(int major, string type = "1756-L83ES", string programs = "", string extra = "") => XDocument.Parse($"""
        <RSLogix5000Content SchemaRevision="1.0" SoftwareRevision="{major}.05" TargetName="P" TargetType="Controller" ContainsContext="false">
        <Controller Use="Target" Name="P" ProcessorType="{type}" MajorRev="{major}" MinorRev="11" WebServerEnabled="false" DataExchangeId="{"{"}A{"}"}">
        <DataTypes>
        <DataType Name="OPCUA_SERVER_ADDRESS" Family="NoFamily" Class="ProductDefined"><Members/></DataType>
        <DataType Name="STRING_16" Family="StringFamily" Class="ProductDefined"><Members/></DataType>
        <DataType Name="MyUdt" Family="NoFamily" Class="User"><Members/></DataType>
        </DataTypes>
        <Modules>
        <Module Name="Local" CatalogNumber="{type}" Major="{major}" Minor="11" ParentModule="Local" ParentModPortId="1" AutoDiagsEnabled="true"/>
        <Module Name="P:Partner" CatalogNumber="1756-L8SP" Major="{major}" Minor="11" ParentModule="Local" ParentModPortId="1"/>
        <Module Name="Drive" CatalogNumber="X" ParentModule="Local" ParentModPortId="2" AutoDiagsEnabled="false" DataExchangeId="{"{"}B{"}"}">
        <Communications><Connections>
        <Connection Name="Out" Type="SafetyOutput"/>
        <Connection Name="Std" Type="Input"><InputTag><Data Format="L5K"><![CDATA[[0,0,0.00000000e+000]]]></Data><Data Format="Decorated"/></InputTag>
        <OutputTag><Data Format="L5K"><![CDATA[[0,5]]]></Data></OutputTag></Connection>
        </Connections></Communications>
        </Module>
        </Modules>
        <AddOnInstructionDefinitions/>
        <Tags><Tag Name="T1" DataType="DINT" OpcUaAccess="None"/></Tags>
        <Programs>{programs}
        <Program Name="Main" Type="Normal"><Routines><Routine Name="R" Type="RLL"><RLLContent>
        <Rung Number="0" Type="N"><Text><![CDATA[MOVE(1,T1)[EQ(T1,1) ,NE(T1,2)]OTE(MOVE_Bit);]]></Text></Rung>
        </RLLContent></Routine></Routines></Program>
        </Programs>
        <Tasks><Task Name="SafetyTask" Type="PERIODIC" Rate="20" Class="Safety"/></Tasks>
        <OpcUaInfo EnabledPorts=""/>{extra}
        </Controller>
        </RSLogix5000Content>
        """);

    private static readonly DowngradeTarget V32 = new(32, "32.05", "11", "32", "11", "1756-L8SP", "32", "11");

    [Fact]
    public void Taking_v37_to_v32_applies_every_step()
    {
        var doc = Project(37);
        var log = Downgrader.Apply(doc, V32);
        var c = doc.Root!.Element("Controller")!;

        Assert.Equal(6, log.Count); // five steps and the version line
        Assert.Equal("32.05", doc.Root!.Attr("SoftwareRevision"));
        Assert.Equal("32", c.Attr("MajorRev"));
        Assert.All(c.Elements("Modules").Elements("Module").Where(m => m.Attr("ParentModule") == "Local" && m.Attr("ParentModPortId") == "1"),
            m => Assert.Equal("32", m.Attr("Major")));
        Assert.Empty(c.DescendantsAndSelf().Where(e => e.Attribute("DataExchangeId") is not null));
        Assert.Empty(c.Descendants("OpcUaInfo"));
        Assert.DoesNotContain(c.Descendants("DataType"), d => d.Attr("Name") == "OPCUA_SERVER_ADDRESS");
        Assert.Equal("20000", c.Descendants("Connection").First(x => x.Attr("Type") == "SafetyOutput").Attr("RPI"));
        Assert.Empty(c.DescendantsAndSelf().Where(e => e.Attribute("OpcUaAccess") is not null || e.Attribute("AutoDiagsEnabled") is not null));
        Assert.Null(c.Attribute("WebServerEnabled"));
        Assert.Equal("MOV(1,T1)[EQU(T1,1) ,NEQ(T1,2)]OTE(MOVE_Bit);", c.Descendants("Rung").Single().Element("Text")!.CData());
        Assert.Empty(c.Descendants("InputTag").Elements("Data"));      // all zero: left to the profile
        Assert.Single(c.Descendants("OutputTag").Elements("Data"));    // has values: kept
        Assert.Equal("User", c.Descendants("DataType").First(d => d.Attr("Name") == "STRING_16").Attr("Class"));
    }

    [Fact]
    public void One_step_touches_only_its_own_rules()
    {
        var doc = Project(35);
        var log = Downgrader.Apply(doc, V32 with { Major = 34, SoftwareRevision = "34.05" });
        var c = doc.Root!.Element("Controller")!;
        Assert.Equal("v35 to v34: version numbers only", log[0]);
        Assert.Contains("MOVE(", c.Descendants("Rung").Single().Element("Text")!.CData()); // the v36 rename is not this step's
        Assert.NotNull(c.Attribute("WebServerEnabled"));
    }

    [Fact]
    public void Phases_on_a_5580_cannot_go_below_v32()
    {
        var phase = """<Program Name="Blend" Type="EquipmentPhase"><Routines/></Program>""";
        var check = Downgrader.Check(Project(37, programs: phase), 31);
        Assert.False(check.Ok);
        Assert.Contains("1756-L7", check.Blocking.Single());
        Assert.True(Downgrader.Check(Project(37, programs: phase), 32).Ok);
        Assert.True(Downgrader.Check(Project(37, "1756-L73S", programs: phase), 31).Ok);
    }

    [Theory]
    [InlineData(37, 37, "older version")]
    [InlineData(37, 30, "v31 and later")]
    [InlineData(38, 36, "not supported yet")]
    public void Impossible_targets_are_refused(int from, int to, string why)
    {
        var check = Downgrader.Check(Project(from), to);
        Assert.False(check.Ok);
        Assert.Contains(check.Blocking, b => b.Contains(why));
    }

    [Fact]
    public void Drive_datalink_types_are_warned_about_below_v33()
    {
        var type = """<DataType Name="AB:PowerFlex755_E_6DD1AD81:I:0" Family="NoFamily" Class="IO"><Members/></DataType>""";
        var doc = Project(37);
        doc.Root!.Element("Controller")!.Element("DataTypes")!.Add(XElement.Parse(type));
        Assert.Contains(Downgrader.Check(doc, 32).Warnings, w => w.Contains("datalinks"));
        Assert.DoesNotContain(Downgrader.Check(doc, 33).Warnings, w => w.Contains("datalinks"));
    }

    [Fact]
    public void The_target_numbers_come_from_an_empty_project()
    {
        var empty = Project(31);
        empty.Root!.SetAttributeValue("SoftwareRevision", "31.02");
        var t = DowngradeTarget.FromEmptyProject(empty);
        Assert.Equal(31, t.Major);
        Assert.Equal("31.02", t.SoftwareRevision);
        Assert.Equal("1756-L8SP", t.PartnerCatalog);
    }

    [Fact]
    public void The_diagnosis_copy_is_components_only_without_the_partner()
    {
        var d = Downgrader.ForDiagnosis(Project(32));
        var c = d.Root!.Element("Controller")!;
        Assert.Equal("Context", c.Attr("Use"));
        Assert.Null(c.Element("OpcUaInfo"));
        Assert.DoesNotContain(c.Descendants("Module"), m => m.Attr("Name") == "P:Partner");
    }

    [Fact]
    public void The_comparison_finds_changed_rungs_and_lost_types()
    {
        var before = Project(32);
        var after = Project(32);
        var a = after.Root!.Element("Controller")!;
        a.Descendants("Rung").Single().Element("Text")!.ReplaceNodes(new XCData("NOP();"));
        a.Descendants("DataType").First(d => d.Attr("Name") == "MyUdt").Remove();
        a.Element("Tags")!.Element("Tag")!.SetAttributeValue("DataType", "INT");

        var cmp = ProjectComparison.Compare(before, after);
        Assert.False(cmp.LogicUnchanged);
        Assert.Equal(1, cmp.ChangedRungCount);
        Assert.Equal(["MyUdt"], cmp.DataTypesGone);
        Assert.Equal(1, cmp.TagTypeChangeCount);
        Assert.True(ProjectComparison.Compare(before, Project(32)).LogicUnchanged);
    }
}
