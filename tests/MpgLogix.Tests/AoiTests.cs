using System.Xml.Linq;
using MpgLogix.Core.Aoi;
using MpgLogix.Core.Import;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;

namespace MpgLogix.Tests;

public class AoiTests
{
    private static XDocument Fixture() => L5xText.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "Sample.L5X"));

    /// <summary>The fixture with a rung in MainProgram/MainRoutine that calls Valve_AOI.</summary>
    private static ProjectReader WithValveCall()
    {
        var doc = Fixture();
        var rll = doc.Descendants("Program").First(p => p.NameIs("MainProgram")).Descendants("RLLContent").First();
        rll.Add(new XElement("Rung", new XAttribute("Number", 3), new XAttribute("Type", "N"), new XElement("Text", new XCData("Valve_AOI(V1,LocalFlag,?);"))));
        return new ProjectReader(doc);
    }

    private static readonly AoiSpec Simple = new("Pump_AOI", "a pump",
        [new("Start", "BOOL", Required: true), new("Running", "BOOL", "Output", Visible: true), new("Speed", "REAL", Default: "2.5"), new("Data", "Motor_UDT", "InOut")],
        [new("Tmr", "TIMER"), new("Count", "DINT", Default: "-3")],
        Rungs: [new RungSpec("XIC(Start)TON(Tmr,1000,0)XIC(Tmr.DN)OTE(Running)", "run after a second"), new RungSpec("XIC(Data.Run)ADD(Count,1,Count)")]);

    [Fact]
    public void Create_builds_a_whole_definition()
    {
        var r = AoiDefinitions.Create(Simple);
        Assert.True(r.Ok, r.Problem);
        var aoi = r.Definition!;
        Assert.Equal(("Pump_AOI", "1.0"), (aoi.Attr("Name"), aoi.Attr("Revision")));
        var ps = aoi.Element("Parameters")!.Elements("Parameter").ToList();
        Assert.Equal(["EnableIn", "EnableOut", "Start", "Running", "Speed", "Data"], ps.Select(p => p.Attr("Name")));
        Assert.Equal(("true", "true", "Read/Write"), (ps[2].Attr("Required"), ps[2].Attr("Visible"), ps[2].Attr("ExternalAccess")));
        Assert.Equal(("false", "true", "Read Only"), (ps[3].Attr("Required"), ps[3].Attr("Visible"), ps[3].Attr("ExternalAccess")));
        Assert.Equal("2.50000000e+000", ps[4].Element("DefaultData")!.CData());
        Assert.Equal(("InOut", "true", null, "false"), (ps[5].Attr("Usage"), ps[5].Attr("Required"), ps[5].Attr("Radix"), ps[5].Attr("Constant")));
        Assert.Equal("-3", aoi.Descendants("LocalTag").Last().Element("DefaultData")!.CData());
        var rungs = aoi.Descendants("Rung").ToList();
        Assert.Equal("XIC(Start)TON(Tmr,1000,0)XIC(Tmr.DN)OTE(Running);", rungs[0].Element("Text")!.CData());
        // child order Logix Designer expects
        Assert.Equal(["Description", "Parameters", "LocalTags", "Routines"], aoi.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(["Start:BOOL:Input", "Data:Motor_UDT:InOut"], AoiDefinitions.CallSignature(aoi));
    }

    [Fact]
    public void St_logic()
    {
        var r = AoiDefinitions.Create(new AoiSpec("Calc_AOI", null, [new("X", "REAL"), new("Y", "REAL", "Output")], [], "ST", StLines: ["Y := X * 2.0;"]));
        Assert.True(r.Ok, r.Problem);
        var line = r.Definition!.Descendants("Line").Single();
        Assert.Equal(("0", "Y := X * 2.0;"), (line.Attr("Number"), line.CData()));
    }

    [Theory]
    [InlineData("Data", "Motor_UDT", "Input", null, "pass Motor_UDT as InOut")]
    [InlineData("Arr", "DINT", "Input", "4", "arrays are passed as InOut")]
    [InlineData("B", "BOOL", "Input", null, "not a BOOL value", "2")]
    [InlineData("EnableIn", "BOOL", "Input", null, "system parameter")]
    [InlineData("X", "DINT", "Sideways", null, "Input, Output or InOut")]
    [InlineData("I", "INT", "Input", null, "not a INT value", "40000")]
    public void Parameter_rules(string name, string type, string usage, string? dims, string expected, string? def = null)
    {
        var r = AoiDefinitions.Create(new AoiSpec("A", null, [new(name, type, usage, Default: def, Dimensions: dims)], []));
        Assert.Contains(expected, r.Problem);
        Assert.EndsWith("Nothing was changed.", r.Problem);
    }

    [Fact]
    public void Logic_may_only_use_its_own_parameters_and_locals()
    {
        var r = AoiDefinitions.Create(Simple with { Rungs = [new RungSpec("XIC(Start)OTE(SomeControllerTag)")] });
        Assert.Contains("not a parameter or local tag: SomeControllerTag", r.Problem);
        Assert.Contains("used for more than one", AoiDefinitions.Create(Simple with { LocalTags = [new("start", "DINT")] }).Problem);
    }

    [Fact]
    public void Edit_changes_a_copy_and_rechecks_the_logic()
    {
        var reader = new ProjectReader(Fixture());
        var valve = reader.AoiElement("Valve_AOI")!;

        var r = AoiDefinitions.Edit(valve, new AoiChanges(Revision: "1.3", SetParameters: [new("Timeout", "DINT", Default: "5000"), new("Open", "BOOL", "Output", Description: "is open")]));
        Assert.True(r.Ok, r.Problem);
        var names = r.Definition!.Descendants("Parameter").Select(p => p.Attr("Name")).ToList();
        Assert.Equal(["EnableIn", "Cmd", "Open", "Timeout"], names); // Open replaced in place, Timeout appended
        Assert.Equal("1.3", r.Definition.Attr("Revision"));
        Assert.Contains("added input parameter Timeout", r.Changes);
        Assert.Contains("changed parameter Open", r.Changes);
        Assert.Equal("1.2", valve.Attr("Revision")); // the project's copy is untouched

        var broken = AoiDefinitions.Edit(valve, new AoiChanges(RemoveParameters: ["Open"]));
        Assert.Contains("Logic rung 0: not a parameter or local tag: Open", broken.Problem);

        var newLogic = AoiDefinitions.Edit(valve, new AoiChanges(RemoveParameters: ["Open"], Rungs: [new RungSpec("XIC(Cmd)TON(Tmr,100,0)")]));
        Assert.True(newLogic.Ok, newLogic.Problem);

        Assert.Contains("no parameter Nope", AoiDefinitions.Edit(valve, new AoiChanges(RemoveParameters: ["Nope"])).Problem);
        Assert.Contains("source-protected", AoiDefinitions.Edit(reader.AoiElement("Secret_AOI")!, new AoiChanges(Description: "x")).Problem);
    }

    [Fact]
    public void Call_sites_and_signature_changes()
    {
        var reader = WithValveCall();
        Assert.Equal(["MainProgram/MainRoutine rung 3"], reader.AoiCallSites("Valve_AOI"));
        var valve = reader.AoiElement("Valve_AOI")!;
        var optional = AoiDefinitions.Edit(valve, new AoiChanges(SetParameters: [new("Timeout", "DINT")]))!.Definition!;
        Assert.Equal(AoiDefinitions.CallSignature(valve), AoiDefinitions.CallSignature(optional)); // an optional input does not change calls
        var required = AoiDefinitions.Edit(valve, new AoiChanges(SetParameters: [new("Timeout", "DINT", Required: true)]))!.Definition!;
        Assert.NotEqual(AoiDefinitions.CallSignature(valve), AoiDefinitions.CallSignature(required));
    }

    [Theory]
    [InlineData("BOOL", "true", "1")]
    [InlineData("DINT", "-7", "-7")]
    [InlineData("USINT", "-1", null)]
    [InlineData("SINT", "127", "127")]
    [InlineData("REAL", "1e3", "1.00000000e+003")]
    [InlineData("REAL", "abc", null)]
    [InlineData("TIMER", "0", null)]
    public void Default_values(string type, string value, string? expected) =>
        Assert.Equal(expected, AoiDefinitions.DefaultValue(type, value));

    [Fact]
    public void Import_document_marks_the_aoi_as_target()
    {
        var reader = new ProjectReader(Fixture());
        var doc = AoiDefinitions.Document(reader.Root, "Sample_PLC", AoiDefinitions.Create(Simple).Definition!);
        Assert.Equal(("AddOnInstructionDefinition", "Pump_AOI", "36.06"), (doc.Root!.Attr("TargetType"), doc.Root.Attr("TargetName"), doc.Root.Attr("SoftwareRevision")));
        Assert.Equal("Target", doc.Descendants("AddOnInstructionDefinition").Single().Attr("Use"));
    }

    // ── generic import ────────────────────────────────────────────────────────

    private static XDocument Export(string targetType, string targetName, XElement controllerContent, string revision = "36.00") =>
        new(new XElement("RSLogix5000Content", new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", revision),
            new XAttribute("TargetName", targetName), new XAttribute("TargetType", targetType), new XAttribute("ContainsContext", "true"),
            new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", "Other_PLC"), controllerContent.Elements())));

    private static XElement Content(params object[] children) => new("x", children);

    private static XElement Aoi(string name, string use = "", string revision = "1.0") =>
        new("AddOnInstructionDefinition", use.Length > 0 ? new XAttribute("Use", use) : null, new XAttribute("Name", name), new XAttribute("Revision", revision),
            new XElement("Parameters", new XElement("Parameter", new XAttribute("Name", "In"), new XAttribute("DataType", "Motor_UDT"), new XAttribute("Usage", "InOut"), new XAttribute("Required", "true"))));

    [Fact]
    public void Import_keeps_the_projects_own_dependencies()
    {
        var file = Export("AddOnInstructionDefinition", "New_AOI", Content(
            new XElement("DataTypes", new XAttribute("Use", "Context"),
                new XElement("DataType", new XAttribute("Name", "Motor_UDT")), new XElement("DataType", new XAttribute("Name", "Fresh_UDT"))),
            new XElement("AddOnInstructionDefinitions", new XAttribute("Use", "Context"), Aoi("Valve_AOI", revision: "2.0"), Aoi("New_AOI", "Target"))));
        var plan = ImportPlanner.Plan(file, new ProjectReader(Fixture()), new ImportOptions());
        Assert.True(plan.Ok, plan.Refusal);
        Assert.Equal(("Controller/AddOnInstructionDefinitions", "AOI", "New_AOI", false), (plan.XPath, plan.Kind, plan.Name, plan.Overwrite));
        Assert.Equal(["data type Motor_UDT", "AOI Valve_AOI"], plan.Kept);
        Assert.Equal(["data type Fresh_UDT"], plan.Added);
        Assert.Contains(plan.Notes, n => n.Contains("Kept the project's AOI Valve_AOI 1.2; the file carries 2.0"));
        Assert.Equal(["Fresh_UDT"], plan.Document!.Descendants("DataType").Select(d => d.Attr("Name")));
        Assert.Single(file.Descendants("DataTypes").Single().Elements().Where(e => e.Attr("Name") == "Motor_UDT")); // the file itself is untouched
    }

    [Fact]
    public void Import_refuses_existing_names_unless_asked()
    {
        var reader = new ProjectReader(Fixture());
        var file = Export("DataType", "Motor_UDT", Content(new XElement("DataTypes", new XAttribute("Use", "Context"),
            new XElement("DataType", new XAttribute("Use", "Target"), new XAttribute("Name", "Motor_UDT")))));
        Assert.Contains("already has data type Motor_UDT", ImportPlanner.Plan(file, reader, new ImportOptions()).Refusal);
        Assert.True(ImportPlanner.Plan(file, reader, new ImportOptions(Overwrite: true)).Overwrite);
        var renamed = ImportPlanner.Plan(file, reader, new ImportOptions(NewName: "Motor2_UDT"));
        Assert.Equal("Motor2_UDT", renamed.Document!.Root!.Attr("TargetName"));
        Assert.Equal("Motor2_UDT", renamed.Document.Descendants("DataType").Single().Attr("Name"));
    }

    [Fact]
    public void Import_under_a_new_name_drops_the_DataExchangeId()
    {
        // A renamed copy beside its original must not share the original's identity (v37+ refuses the project).
        var reader = new ProjectReader(Fixture());
        var file = Export("DataType", "Motor_UDT", Content(new XElement("DataTypes", new XAttribute("Use", "Context"),
            new XElement("DataType", new XAttribute("Use", "Target"), new XAttribute("Name", "Motor_UDT"),
                new XAttribute("DataExchangeId", "{11111111-1111-1111-1111-111111111111}")))));
        var renamed = ImportPlanner.Plan(file, reader, new ImportOptions(NewName: "Motor2_UDT"));
        Assert.Null(renamed.Document!.Descendants("DataType").Single().Attribute("DataExchangeId"));
        var replaced = ImportPlanner.Plan(file, reader, new ImportOptions(Overwrite: true));
        Assert.NotNull(replaced.Document!.Descendants("DataType").Single().Attribute("DataExchangeId")); // same component: kept
    }

    [Fact]
    public void Import_routine_into_a_chosen_program()
    {
        var reader = new ProjectReader(Fixture());
        var file = Export("Routine", "Extra", Content(
            new XElement("Tags", new XAttribute("Use", "Context"), new XElement("Tag", new XAttribute("Name", "Counter")), new XElement("Tag", new XAttribute("Name", "NewTag"))),
            new XElement("Programs", new XAttribute("Use", "Context"),
                new XElement("Program", new XAttribute("Use", "Context"), new XAttribute("Name", "Elsewhere"),
                    new XElement("Tags", new XElement("Tag", new XAttribute("Name", "LocalFlag"))),
                    new XElement("Routines", new XAttribute("Use", "Context"), new XElement("Routine", new XAttribute("Use", "Target"), new XAttribute("Name", "Extra"), new XAttribute("Type", "RLL")))))));
        Assert.Contains("no program Elsewhere", ImportPlanner.Plan(file, reader, new ImportOptions()).Refusal);
        var plan = ImportPlanner.Plan(file, reader, new ImportOptions(Program: "MainProgram"));
        Assert.True(plan.Ok, plan.Refusal);
        Assert.Equal("Controller/Programs/Program[@Name='MainProgram']/Routines", plan.XPath);
        Assert.Equal("MainProgram", plan.Document!.Descendants("Program").Single().Attr("Name"));
        Assert.Equal(["tag Counter", "program tag LocalFlag"], plan.Kept);
        Assert.Equal(["tag NewTag"], plan.Added);
        Assert.Contains("already has routine MainRoutine",
            ImportPlanner.Plan(file, reader, new ImportOptions(Program: "MainProgram", NewName: "MainRoutine")).Refusal);
    }

    [Fact]
    public void Import_refusals()
    {
        var reader = new ProjectReader(Fixture());
        Assert.Contains("whole project", ImportPlanner.Plan(Fixture(), reader, new ImportOptions()).Refusal);
        Assert.Contains("logix_copy_modules", ImportPlanner.Plan(Export("Module", "M", Content()), reader, new ImportOptions()).Refusal);
        var rungs = Export("Rung", "", Content(new XElement("Programs", new XElement("Program", new XElement("Routines", new XElement("Routine",
            new XElement("RLLContent", new XElement("Rung", new XAttribute("Use", "Target"), new XElement("Text", new XCData("XIC(A)OTE(B);"))))))))));
        Assert.Contains("[0] XIC(A)OTE(B);", ImportPlanner.Plan(rungs, reader, new ImportOptions()).Refusal);
        var newer = Export("AddOnInstructionDefinition", "N", Content(new XElement("AddOnInstructionDefinitions", Aoi("N", "Target"))), revision: "38.00");
        Assert.Contains("v38; this project is v36", ImportPlanner.Plan(newer, reader, new ImportOptions()).Refusal);
        Assert.Contains("not a Logix Designer L5X", ImportPlanner.Plan(XDocument.Parse("<x/>"), reader, new ImportOptions()).Refusal);
    }

    [Fact]
    public void Import_of_an_aoi_with_new_required_parameters_names_the_calls()
    {
        var reader = WithValveCall();
        var file = Export("AddOnInstructionDefinition", "Valve_AOI", Content(new XElement("AddOnInstructionDefinitions", Aoi("Valve_AOI", "Target", "2.0"))));
        var plan = ImportPlanner.Plan(file, reader, new ImportOptions(Overwrite: true));
        Assert.Contains("MainProgram/MainRoutine rung 3", plan.Refusal);
        Assert.True(ImportPlanner.Plan(file, reader, new ImportOptions(Overwrite: true, ConfirmBreakingCalls: true)).Ok);
    }
}
