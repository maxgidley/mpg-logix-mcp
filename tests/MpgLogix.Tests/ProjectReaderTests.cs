using MpgLogix.Core.L5x;

namespace MpgLogix.Tests;

public class ProjectReaderTests
{
    private static readonly ProjectReader Reader =
        new(L5xText.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "Sample.L5X")));

    [Fact]
    public void Summary_reads_controller_tasks_and_programs()
    {
        var s = Reader.Summary();
        Assert.Equal("Sample_PLC", s.Controller.Name);
        Assert.Equal("1756-L85E", s.Controller.ProcessorType);
        Assert.Equal("36.11", s.Controller.Revision);
        Assert.Equal(@"EmulateEthernet\127.0.0.1\Backplane\0", s.Controller.CommPath);
        Assert.Equal("Sample controller for unit tests", s.Controller.Description);
        Assert.Equal(4, s.ControllerTags);
        Assert.Equal(2, s.ProgramTags);
        Assert.Equal(1, s.DataTypes); // product-defined types are not counted
        Assert.Equal(3, s.AddOnInstructions);

        var main = Assert.Single(s.Tasks, t => t.Name == "MainTask");
        Assert.Equal(["MainProgram"], main.Programs);
        var fast = Assert.Single(s.Tasks, t => t.Name == "Fast");
        Assert.Equal(10, fast.RateMs);
        Assert.True(fast.Inhibited);

        var prog = Assert.Single(s.Programs, p => p.Name == "MainProgram");
        Assert.Equal("MainTask", prog.Task);
        Assert.Equal(3, prog.Routines.Single(r => r.Name == "MainRoutine").Rungs);
        Assert.Equal(2, prog.Routines.Single(r => r.Name == "Calc").Lines);
        Assert.True(prog.Routines.Single(r => r.Name == "Hidden").Protected);
        Assert.Equal(["Spare"], s.UnscheduledPrograms);
    }

    [Fact]
    public void Routine_returns_rungs_with_comments_and_pages()
    {
        var r = Reader.Routine("mainprogram", "MAINROUTINE");
        Assert.Equal(3, r.Total);
        Assert.Equal("XIC(LocalFlag)OTE(Motor1.Run);", r.Rungs![0].Text);
        Assert.Equal("Start the motor", r.Rungs[0].Comment);
        Assert.Null(r.Note);

        var page = Reader.Routine("MainProgram", "MainRoutine", offset: 1, limit: 1);
        Assert.Single(page.Rungs!);
        Assert.Equal(1, page.Rungs![0].Number);
        Assert.Contains("offset=2", page.Note);
    }

    [Fact]
    public void Routine_reads_structured_text_and_flags_others()
    {
        var st = Reader.Routine("MainProgram", "Calc");
        Assert.Equal("Counter := Counter + 1;", st.Lines![1].Text);
        Assert.Equal("Speed calc", st.Description);

        Assert.Contains("source-protected", Reader.Routine("MainProgram", "Hidden").Note);
        Assert.Contains("FBD", Reader.Routine("Spare", "MainRoutine").Note);
    }

    [Fact]
    public void Missing_names_list_what_exists()
    {
        var ex = Assert.Throws<ProjectLookupException>(() => Reader.Routine("MainProgram", "Nope"));
        Assert.Contains("MainRoutine, Calc, Hidden", ex.Message);
        Assert.Throws<ProjectLookupException>(() => Reader.Routine("NoProgram", "MainRoutine"));
    }

    [Fact]
    public void FindTags_filters_by_name_scope_type_and_description()
    {
        Assert.Equal(6, Reader.FindTags().Total);
        Assert.Equal(["Motor1", "Motor1_Run"], Reader.FindTags(name: "motor").Tags.Select(t => t.Name));
        Assert.Equal(["Motor1"], Reader.FindTags(name: "Mot*1").Tags.Select(t => t.Name));
        Assert.Equal(["LocalFlag", "Counter"], Reader.FindTags(scope: "MainProgram").Tags.Select(t => t.Name));
        Assert.Equal(["Banner"], Reader.FindTags(dataType: "string").Tags.Select(t => t.Name));
        Assert.Equal(["Counter"], Reader.FindTags(description: "cycle").Tags.Select(t => t.Name));

        var counter = Reader.FindTags(name: "Counter", scope: "Controller").Tags.Single();
        Assert.Equal("42", counter.Value);
        Assert.Equal("Controller", counter.Scope);

        var alias = Reader.FindTags(name: "Motor1_Run").Tags.Single();
        Assert.Equal("Alias", alias.TagType);
        Assert.Equal("Motor1.Run", alias.AliasFor);

        Assert.Throws<ProjectLookupException>(() => Reader.FindTags(scope: "Nowhere"));
    }

    [Fact]
    public void Tag_returns_structured_values()
    {
        var motor = Reader.Tag("motor1");
        var data = Assert.IsType<Dictionary<string, object?>>(motor.Data);
        Assert.Equal("1", data["Run"]);
        Assert.Equal("12.5", data["Speed"]);
        Assert.Equal(new List<object?> { "1", "2", "3", "4" }, data["Hist"]);

        Assert.Equal("Hello", Reader.Tag("Banner").Data);

        var ex = Assert.Throws<ProjectLookupException>(() => Reader.Tag("Counter"));
        Assert.Contains("several scopes", ex.Message);
        Assert.Equal("INT", Reader.Tag("Counter", "MainProgram").Tag.DataType);
    }

    [Fact]
    public void DataTypes_hide_product_types_and_backing_members()
    {
        Assert.Equal(["Motor_UDT"], Reader.ListDataTypes().Select(d => d.Name));
        Assert.Equal(2, Reader.ListDataTypes(includeAll: true).Count);

        var udt = Reader.DataType("motor_udt");
        Assert.Equal(["Run", "Speed", "Hist"], udt.Members.Select(m => m.Name));
        Assert.Equal(0, udt.Members[0].BitNumber);
        Assert.Equal("Run command", udt.Members[0].Description);
        Assert.Equal(4, udt.Members[2].Dimension);
        Assert.Null(udt.Members[1].Dimension);
    }

    [Fact]
    public void Aoi_reads_parameters_locals_and_logic()
    {
        var list = Reader.ListAois();
        Assert.True(list.Single(a => a.Name == "Secret_AOI").Protected);
        var lib = list.Single(a => a.Name == "Lib_AOI"); // stored as <EncodedData EncodedType="AddOnInstructionDefinition">
        Assert.True(lib.Protected);
        Assert.Equal(2, lib.Parameters);
        Assert.Equal("MODULE", Reader.Aoi("Lib_AOI").Parameters[1].DataType);
        Assert.Contains("Lib_AOI", Reader.AoiNames());
        Assert.Contains("DI_Card", Reader.TagNamesVisibleTo("MainProgram")); // module names are valid operands

        var aoi = Reader.Aoi("valve_aoi");
        Assert.Equal("1.2", aoi.Revision);
        Assert.Equal("Added timeout", aoi.RevisionNote);
        var cmd = aoi.Parameters.Single(p => p.Name == "Cmd");
        Assert.True(cmd.Required);
        Assert.Equal("0", cmd.Default);
        Assert.Equal("Open command", cmd.Description);
        Assert.Equal("TIMER", aoi.LocalTags.Single().DataType);
        Assert.Equal("XIC(Cmd)OTE(Open);", aoi.Routines.Single().Rungs!.Single().Text);

        Assert.Empty(Reader.Aoi("Secret_AOI").Routines);
        Assert.Empty(Reader.Aoi("Valve_AOI", includeLogic: false).Routines);
    }

    [Fact]
    public void Modules_form_a_tree_from_Local()
    {
        var m = Reader.ListModules();
        Assert.Equal(["Local", "DI_Card", "Drive1", "Orphan"], m.Select(x => x.Name));
        Assert.Equal(0, m[0].Depth);
        Assert.Null(m[0].Parent);
        Assert.Equal("192.168.1.10", m[0].Address); // controller's built-in Ethernet port
        Assert.Equal(10, m[0].ChassisSize);
        Assert.Null(m[1].ChassisSize);

        var di = m[1];
        Assert.Equal(1, di.Depth);
        Assert.Equal("3", di.Address);
        Assert.Equal("Local:3:I", di.TagPrefix);
        Assert.Equal("3.1", di.Revision);

        var drive = m[2];
        Assert.Equal("192.168.1.50", drive.Address);
        Assert.Equal("Drive1:I", drive.TagPrefix);
        Assert.True(drive.Inhibited);

        Assert.Equal(0, m[3].Depth); // parent missing: still listed
    }

    [Fact]
    public void Rejects_files_that_are_not_L5X()
    {
        Assert.Throws<ArgumentException>(() => new ProjectReader(L5xText.Parse("<Other/>")));
        var partial = new ProjectReader(L5xText.Parse(
            "<RSLogix5000Content TargetType=\"Routine\"><Controller Name=\"x\"/></RSLogix5000Content>"));
        Assert.Equal("Routine", partial.Partial);
    }

    [Fact]
    public void Doctype_is_refused()
    {
        Assert.ThrowsAny<System.Xml.XmlException>(() => L5xText.Parse(
            "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]><RSLogix5000Content>&e;</RSLogix5000Content>"));
    }
}
