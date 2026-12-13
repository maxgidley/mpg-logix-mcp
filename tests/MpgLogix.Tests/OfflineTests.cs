using System.Xml.Linq;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Logic;
using MpgLogix.Core.Structure;

namespace MpgLogix.Tests;

public class OfflineTests
{
    private static ProjectReader NewReader() =>
        new(L5xText.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "Sample.L5X")));

    private static XElement Data(ProjectReader r, string tag, string scope = "Controller") =>
        new(r.TagElement(tag, scope)!.Elements("Data").First(d => d.Attr("Format") == "Decorated"));

    // ── tag values ────────────────────────────────────────────────────────────

    [Fact]
    public void Sets_members_array_elements_bools_and_strings()
    {
        var r = NewReader();
        var motor = Data(r, "Motor1");
        Assert.Null(DecoratedEditor.Set(motor, ".Speed", "3.25", out var before));
        Assert.Equal("12.5", before);
        Assert.Null(DecoratedEditor.Set(motor, ".Hist[2]", "99", out before));
        Assert.Equal("3", before);
        Assert.Null(DecoratedEditor.Set(motor, ".Run", "false", out _));
        Assert.Equal("3.25", DecoratedEditor.Get(motor, ".Speed", out _));
        Assert.Equal("99", DecoratedEditor.Get(motor, ".Hist[2]", out _));
        Assert.Equal("0", DecoratedEditor.Get(motor, ".Run", out _));

        var banner = Data(r, "Banner");
        Assert.Null(DecoratedEditor.Set(banner, "", "It's $5", out before));
        Assert.Equal("Hello", before);
        Assert.Equal("7", banner.Descendants("DataValueMember").First(m => m.NameIs("LEN")).Attr("Value"));
        Assert.Equal("'It$'s $$5'", banner.Descendants("DataValueMember").First(m => m.NameIs("DATA")).CData());

        var counter = Data(r, "Counter");
        Assert.Null(DecoratedEditor.Set(counter, "", "16#10", out before));
        Assert.Equal("42", before);
        Assert.Equal("16", DecoratedEditor.Get(counter, "", out _));
    }

    [Theory]
    [InlineData(".Nope", "has no member Nope")]
    [InlineData(".Hist[9]", "has no element [9]")]
    [InlineData(".Hist", "is an array")]
    [InlineData("", "structure; set one of its members")]
    [InlineData(".Speed[0]", "is not an array")]
    [InlineData(".Speed", "is not a REAL")]
    [InlineData(".Hist[0]", "does not fit a DINT")]
    [InlineData(".Run", "is not a BOOL")]
    [InlineData("..x", "is not a member or index path")]
    public void Refuses_bad_paths_and_values(string path, string expected)
    {
        var value = path switch { ".Speed" => "fast", ".Hist[0]" => "3000000000", ".Run" => "2", _ => "1" };
        var problem = DecoratedEditor.Set(Data(NewReader(), "Motor1"), path, value, out _);
        Assert.NotNull(problem);
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void Strings_are_limited_to_their_size()
    {
        var problem = DecoratedEditor.Set(Data(NewReader(), "Banner"), "", new string('x', 83), out _);
        Assert.Contains("holds 82", problem);
    }

    [Theory]
    [InlineData("SINT", "Decimal", "-128", "-128")]
    [InlineData("INT", "Hex", "-1", "16#ffff")]
    [InlineData("DINT", "Hex", "255", "16#0000_00ff")]
    [InlineData("DINT", "Binary", "5", "2#0000_0000_0000_0000_0000_0000_0000_0101")]
    [InlineData("USINT", "Decimal", "2#1010", "10")]
    [InlineData("BOOL", "Decimal", "on", "1")]
    [InlineData("REAL", "Exponential", "1.5", "1.50000000e+000")]
    [InlineData("LREAL", "Float", "-0.125", "-0.125")]
    public void Formats_values_in_the_elements_radix(string type, string radix, string value, string expected) =>
        Assert.Equal(expected, DecoratedEditor.Format(type, radix, value, out _));

    [Theory]
    [InlineData("SINT", "128")]
    [InlineData("USINT", "-1")]
    [InlineData("UINT", "16#1_0000")]
    [InlineData("DINT", "1.5")]
    [InlineData("REAL", "1e40")]
    public void Refuses_values_that_do_not_fit(string type, string value)
    {
        Assert.Null(DecoratedEditor.Format(type, "Decimal", value, out var problem));
        Assert.NotNull(problem);
    }

    // ── project check ─────────────────────────────────────────────────────────

    [Fact]
    public void Project_check_passes_the_sample_and_notes_what_it_skipped()
    {
        var report = ProjectCheck.Run(NewReader());
        Assert.Empty(report.Findings);
        Assert.Equal(3 + 1, report.RungsChecked); // MainRoutine + Valve_AOI's Logic
        Assert.Contains(report.Notes, n => n.Contains("Spare"));
        Assert.Contains(report.Notes, n => n.Contains("not checked"));
    }

    [Fact]
    public void Project_check_finds_broken_rungs_and_missing_main_routines()
    {
        var doc = L5xText.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "Sample.L5X"));
        var main = doc.Descendants("Routine").First(r => r.Attr("Name") == "MainRoutine" && r.Attr("Type") == "RLL");
        main.Descendants("Text").First().ReplaceNodes(new XCData("XIC(Ghost)Valve_AOI(Counter,LocalFlag,?,Extra);"));
        doc.Descendants("Program").First(p => p.Attr("Name") == "Spare").SetAttributeValue("MainRoutineName", "Gone");
        var report = ProjectCheck.Run(new ProjectReader(doc));

        var rung = Assert.Single(report.Findings, f => f.Where == "MainProgram/MainRoutine rung 0");
        Assert.Contains("Ghost", rung.Problem);
        Assert.Contains("Valve_AOI takes 2 operand(s)", rung.Problem);
        Assert.Contains("operand(s) 3 are ?", rung.Problem);
        Assert.Contains(report.Findings, f => f.Where == "program Spare" && f.Problem.Contains("Gone"));

        var one = ProjectCheck.Run(new ProjectReader(doc), "spare");
        Assert.Single(one.Findings);
        Assert.Throws<ProjectLookupException>(() => ProjectCheck.Run(new ProjectReader(doc), "Nope"));
    }

    [Fact]
    public void Aoi_operand_counts_include_the_instance()
    {
        var counts = NewReader().AoiOperandCounts();
        Assert.Equal(2, counts["Valve_AOI"]);
    }

    // ── delete ────────────────────────────────────────────────────────────────

    [Fact]
    public void Deleting_routines_and_program_tags_rewrites_the_program_only()
    {
        var plan = DeletePlanner.Plan([new("routine", "Hidden", "MainProgram"), new("tag", "LocalFlag", "MainProgram")], NewReader());
        // LocalFlag is used by MainRoutine rung 0.
        Assert.False(plan.Ok);
        Assert.Contains("MainProgram/MainRoutine rung 0", plan.Refusal);

        plan = DeletePlanner.Plan([new("routine", "Hidden", "mainprogram")], NewReader());
        Assert.True(plan.Ok, plan.Refusal);
        Assert.False(plan.NeedsRebuild);
        Assert.Equal(["MainProgram"], plan.ProgramsToRewrite);
    }

    [Theory]
    [InlineData("routine", "Calc", "MainProgram", "still called (JSR): MainProgram/MainRoutine rung 1")]
    [InlineData("routine", "MainRoutine", "MainProgram", "main routine")]
    [InlineData("routine", "Calc", null, "give its program")]
    [InlineData("tag", "Motor1", null, "alias tag Motor1_Run")]
    [InlineData("tag", "Motor1", null, "MainProgram/Calc line 0")]
    [InlineData("datatype", "Motor_UDT", null, "tag Motor1")]
    [InlineData("datatype", "ALARM_SET_CONTROL", null, "built-in")]
    [InlineData("module", "Local", null, "controller itself")]
    [InlineData("tag", "Nope", null, "There is no tag Nope")]
    [InlineData("widget", "X", null, "is not something this tool deletes")]
    public void Refuses_deletes_of_things_still_in_use(string kind, string name, string? program, string expected)
    {
        var plan = DeletePlanner.Plan([new(kind, name, program)], NewReader());
        Assert.False(plan.Ok);
        Assert.Contains(expected, plan.Refusal);
        Assert.EndsWith("Nothing was deleted.", plan.Refusal);
    }

    [Fact]
    public void A_shadowed_controller_tag_can_go()
    {
        // MainProgram's own Counter (INT) hides the controller's Counter, so the ST line does not use it.
        var plan = DeletePlanner.Plan([new("tag", "Counter")], NewReader());
        Assert.True(plan.Ok, plan.Refusal);
        Assert.True(plan.NeedsRebuild);
    }

    [Fact]
    public void Deleting_together_what_uses_each_other_is_allowed()
    {
        var plan = DeletePlanner.Plan([new("program", "MainProgram"), new("tag", "Motor1"), new("tag", "Motor1_Run"), new("task", "MainTask")], NewReader());
        Assert.True(plan.Ok, plan.Refusal);
        Assert.Contains(plan.Notes, n => n.Contains("rebuilt"));

        plan = DeletePlanner.Plan([new("tag", "Motor1"), new("tag", "Motor1_Run")], NewReader());
        Assert.False(plan.Ok); // MainProgram still uses Motor1
        Assert.DoesNotContain("alias", plan.Refusal);

        plan = DeletePlanner.Plan([new("program", "MainProgram"), new("task", "Fast"), new("aoi", "Valve_AOI"), new("module", "DI_Card")], NewReader());
        Assert.True(plan.Ok, plan.Refusal);
        Assert.True(plan.NeedsRebuild);

        var doc = L5xText.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", "Sample.L5X"));
        DeletePlanner.ApplyToProject(doc, [new("program", "MainProgram"), new("task", "Fast"), new("aoi", "Valve_AOI"), new("module", "DI_Card")]);
        var after = new ProjectReader(doc);
        Assert.DoesNotContain(after.Summary().Programs, p => p.Name == "MainProgram");
        Assert.Empty(after.Summary().Tasks.Single(t => t.Name == "MainTask").Programs);
        Assert.DoesNotContain("Valve_AOI", after.AoiNames());
        Assert.DoesNotContain(after.ModuleStates(), m => m.Name == "DI_Card");
    }

    [Fact]
    public void Tag_names_match_whole_names_only()
    {
        Assert.True(DeletePlanner.NamesTag("XIC(Motor1.Run)", "Motor1"));
        Assert.True(DeletePlanner.NamesTag("Motor1 := 3;", "motor1"));
        Assert.False(DeletePlanner.NamesTag("XIC(Motor10)", "Motor1"));
        Assert.False(DeletePlanner.NamesTag("XIC(Pump.Motor1)", "Motor1"));
        Assert.False(DeletePlanner.NamesTag("XIC(Local:1:I.Data)", "Local"));
        Assert.True(DeletePlanner.Jsr("JSR(Calc,0);", "Calc"));
        Assert.True(DeletePlanner.Jsr("JSR (Calc);", "calc"));
        Assert.False(DeletePlanner.Jsr("JSR(Calc2,0);", "Calc"));
    }
}
