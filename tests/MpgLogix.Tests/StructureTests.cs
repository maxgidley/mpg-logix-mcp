using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;
using MpgLogix.Server;
using MpgLogix.Server.Tools;

namespace MpgLogix.Tests;

public class LogixNamesTests
{
    [Theory]
    [InlineData("MainProgram")] [InlineData("_x1")] [InlineData("A_B_C")] [InlineData("a")]
    public void Valid(string name) => Assert.True(LogixNames.IsValid(name));

    [Theory]
    [InlineData("")] [InlineData("1abc")] [InlineData("a__b")] [InlineData("ab_")] [InlineData("a b")] [InlineData("a-b")]
    [InlineData("x']/../*[@Name='y")]
    [InlineData("A23456789012345678901234567890123456789012")]
    public void Invalid(string name) => Assert.False(LogixNames.IsValid(name));
}

public class ControllerPortsTests
{
    private const string Export = """
        <RSLogix5000Content TargetType="Controller"><Controller Name="C"><Modules>
        <Module Name="Local" CatalogNumber="1756-L85E"><Ports>
          <Port Id="1" Address="0" Type="ICP" Upstream="false"><Bus Size="10"/></Port>
          <Port Id="2" Type="Ethernet" Upstream="false"><Bus/></Port>
        </Ports></Module>
        <Module Name="Card" ParentModule="Local"/>
        </Modules></Controller></RSLogix5000Content>
        """;

    [Fact]
    public void Sets_ip_and_chassis_and_keeps_only_Local()
    {
        var doc = L5xText.Parse(Export);
        Assert.Empty(ControllerPorts.Set(doc, "192.168.1.10", 13));
        var ports = doc.Descendants("Port").ToList();
        Assert.Equal("13", ports[0].Element("Bus")!.Attr("Size"));
        Assert.Equal("192.168.1.10", ports[1].Attr("Address"));
        Assert.Equal(["Local"], doc.Descendants("Module").Select(m => m.Attr("Name")));
    }

    [Fact]
    public void Reports_what_the_controller_lacks()
    {
        var doc = L5xText.Parse("""
            <RSLogix5000Content><Controller><Modules><Module Name="Local"><Ports>
            <Port Id="1" Address="0" Type="Compact" Upstream="false"/></Ports></Module></Modules></Controller></RSLogix5000Content>
            """);
        Assert.Equal(2, ControllerPorts.Set(doc, "10.0.0.1", 4).Count);
    }

    [Theory]
    [InlineData("192.168.1.10", true)] [InlineData("10.0.0", false)] [InlineData("::1", false)]
    [InlineData("300.1.1.1", false)] [InlineData("1.2.3.4x", false)]
    public void IPv4_check(string ip, bool ok) => Assert.Equal(ok, ControllerPorts.IsIPv4(ip));
}

public class ProgramPlannerTests
{
    [Fact]
    public void A_program_in_the_safety_task_is_a_safety_program()
    {
        var safety = Task("SafetyTask", "PERIODIC", "20");
        safety.SetAttributeValue("Class", "Safety");
        var plan = ProgramPlanner.Plan(new ProgramSpec("SafetyProgram", new TaskChoice("SafetyTask")), [safety, Task("MainTask", "CONTINUOUS")], []);
        Assert.True(plan.Ok);
        Assert.Equal("Safety", plan.Program!.Attribute("Class")?.Value);
        var standard = ProgramPlanner.Plan(new ProgramSpec("P2", new TaskChoice("MainTask")), [safety, Task("MainTask", "CONTINUOUS")], []);
        Assert.Null(standard.Program!.Attribute("Class"));
    }

    private static XElement Task(string name, string type, string? rate = null)
    {
        var t = new XElement("Task", new XAttribute("Name", name), new XAttribute("Type", type));
        if (rate is not null) t.Add(new XAttribute("Rate", rate));
        return t;
    }

    [Fact]
    public void Main_task_for_a_new_project()
    {
        var plan = ProgramPlanner.Plan(new ProgramSpec("MainProgram", new TaskChoice("MainTask", "continuous")), [], []);
        Assert.True(plan.Ok);
        Assert.True(plan.NewTask);
        Assert.Equal("CONTINUOUS", plan.Task!.Attr("Type"));
        Assert.Null(plan.Task.Attr("Rate"));
        Assert.Equal("MainProgram", plan.Task.Descendants("ScheduledProgram").Single().Attr("Name"));
        Assert.Equal("MainRoutine", plan.Program!.Attr("MainRoutineName"));
        Assert.NotNull(plan.Program.Descendants("RLLContent").SingleOrDefault());
    }

    [Fact]
    public void New_periodic_task_with_structured_text()
    {
        var plan = ProgramPlanner.Plan(new ProgramSpec("Calc", new TaskChoice("Fast", PeriodMs: 20, Priority: 3), Language: "structured text"), [], []);
        Assert.True(plan.Ok);
        Assert.Equal("PERIODIC", plan.Task!.Attr("Type"));
        Assert.Equal("20", plan.Task.Attr("Rate"));
        Assert.Equal("3", plan.Task.Attr("Priority"));
        Assert.NotNull(plan.Program!.Descendants("STContent").SingleOrDefault());
    }

    [Fact]
    public void Refusals()
    {
        XElement[] tasks = [Task("MainTask", "CONTINUOUS")];
        XElement[] programs = [new("Program", new XAttribute("Name", "MainProgram"))];
        Assert.False(ProgramPlanner.Plan(new ProgramSpec("P2", new TaskChoice("Other", "continuous")), tasks, []).Ok);
        Assert.False(ProgramPlanner.Plan(new ProgramSpec("mainprogram"), tasks, programs).Ok);
        Assert.False(ProgramPlanner.Plan(new ProgramSpec("Bad__Name"), [], []).Ok);
        Assert.False(ProgramPlanner.Plan(new ProgramSpec("P3", new TaskChoice("E", "event")), [], []).Ok);
        Assert.False(ProgramPlanner.Plan(new ProgramSpec("P4", new TaskChoice("T", Priority: 16)), [], []).Ok);
        Assert.False(ProgramPlanner.Plan(new ProgramSpec("P5", Language: "FBD"), [], []).Ok);
        Assert.EndsWith("Nothing was changed.", ProgramPlanner.Plan(new ProgramSpec("Bad__Name"), [], []).Refusal);
    }

    [Fact]
    public void Schedules_into_an_existing_task_and_keeps_its_settings()
    {
        var plan = ProgramPlanner.Plan(new ProgramSpec("P2", new TaskChoice("fast", PeriodMs: 50)), [Task("Fast", "PERIODIC", "10")], []);
        Assert.True(plan.Ok);
        Assert.False(plan.NewTask);
        Assert.Equal("10", plan.Task!.Attr("Rate"));
        Assert.Single(plan.Notes);
    }

    [Fact]
    public void Unscheduled_program_gets_a_note()
    {
        var plan = ProgramPlanner.Plan(new ProgramSpec("Spare"), [], []);
        Assert.True(plan.Ok);
        Assert.Null(plan.Task);
        Assert.Single(plan.Notes);
    }

    [Fact]
    public void Envelope_keeps_root_and_replaces_items()
    {
        var export = L5xText.Parse("""
            <RSLogix5000Content SchemaRevision="1.0" TargetType="Controller"><Controller Use="Context" Name="C">
            <Tasks Use="Context"><Task Name="Old"/></Tasks></Controller></RSLogix5000Content>
            """);
        var doc = L5xEnvelope.WithOnly(export, "Tasks", new XElement("Task", new XAttribute("Name", "New")));
        Assert.Equal("1.0", doc.Root!.Attr("SchemaRevision"));
        Assert.Equal(["New"], doc.Descendants("Task").Select(t => t.Attr("Name")));
        Assert.Equal(["Old"], export.Descendants("Task").Select(t => t.Attr("Name"))); // the export itself is untouched
    }
}

public class FileToolHelpersTests
{
    [Fact]
    public void Component_xpaths()
    {
        Assert.Equal("Controller/Programs/Program[@Name='P']/Routines/Routine[@Name='R']",
            FileTools.ComponentXPath("routine", "R", "P").XPath);
        Assert.Equal("Controller/AddOnInstructionDefinitions/AddOnInstructionDefinition[@Name='Valve']",
            FileTools.ComponentXPath("AOI", "Valve", null).XPath);
        Assert.Equal("Controller/Programs/Program[@Name='P']/Tags/Tag[@Name='T']",
            FileTools.ComponentXPath("tag", "T", "P").XPath);
    }

    [Fact]
    public void Component_names_cannot_inject_xpath()
    {
        Assert.Throws<ToolException>(() => FileTools.ComponentXPath("aoi", "x']|//*[@Name='y", null));
        Assert.Throws<ToolException>(() => FileTools.ComponentXPath("routine", "R", null));
        Assert.Throws<ToolException>(() => FileTools.ComponentXPath("widget", "R", null));
    }

    [Fact]
    public void Paths_must_be_full()
    {
        Assert.Throws<ToolException>(() => FileTools.FullPath(@"relative\x.ACD", "path"));
        Assert.Equal(@"C:\x\y.ACD", FileTools.FullPath(" \"C:\\x\\y.ACD\" ", "path"));
    }

    [Fact]
    public void Backup_path_keeps_the_extension_and_never_collides()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = Path.Combine(dir, "Line1.ACD");
            var first = FileTools.BackupPath(file);
            Assert.EndsWith(".ACD", first);
            Assert.Contains("Line1.backup-", first);
            File.WriteAllText(first, "x");
            Assert.NotEqual(first, FileTools.BackupPath(file));
        }
        finally { Directory.Delete(dir, true); }
    }
}
