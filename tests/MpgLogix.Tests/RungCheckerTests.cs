using MpgLogix.Core.Logic;

namespace MpgLogix.Tests;

public class RungCheckerTests
{
    private static readonly RungScope Scope = new(
        new HashSet<string>(["Start", "Stop", "Motor1", "Count", "Hist", "Idx", "T1", "Msg1", "Fault"], StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(["Valve_AOI"], StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(["MainRoutine", "Calc"], StringComparer.OrdinalIgnoreCase));

    private static RungCheck C(string text) => RungChecker.Check(text, Scope);

    [Theory]
    [InlineData("XIC(Start)XIO(Stop)OTE(Motor1.Run);")]
    [InlineData("[XIC(Start),XIC(Motor1.Run)]XIO(Stop)OTE(Motor1.Run);")]
    [InlineData("TON(T1,1000,0);")]
    [InlineData("MOV(Hist[Idx],Count);")]
    [InlineData("MOV(Hist[Idx + 1].0,Count)")]
    [InlineData("CPT(Count,ABS(Count) * 2 + SQR(Hist[0]) MOD 3);")]
    [InlineData("JSR(Calc,0);")]
    [InlineData("XIC(Local:1:I.Data.0)OTE(Fault);")]
    [InlineData("GSV(Program,MainProgram,MajorFaultRecord,Hist[0]);")]
    [InlineData("MOV(16#FF,Count)MOV(2#0101,Count)MOV(1.5e3,Count);")]
    [InlineData("Valve_AOI(Motor1,Start,?);")]
    [InlineData("XIC(S:FS)OTE(Fault);")]
    [InlineData("XIC(\\Other_Program.Some_Tag)OTE(Fault);")]
    [InlineData("NOP();")]
    [InlineData("MSG(Msg1);")]
    public void Valid_rungs_pass(string text) => Assert.True(C(text).Ok, string.Join(";", C(text).UnknownTags.Concat(C(text).UnknownInstructions)));

    [Fact]
    public void Unknown_tags_are_named()
    {
        var c = C("XIC(NoSuchTag)OTE(Other.Member);");
        Assert.Equal(["NoSuchTag", "Other"], c.UnknownTags);
    }

    [Fact]
    public void Unknown_instructions_are_named() =>
        Assert.Equal(["FOO"], C("FOO(1);").UnknownInstructions);

    [Fact]
    public void Index_tags_are_checked() =>
        Assert.Equal(["Missing"], C("MOV(Hist[Missing],Count);").UnknownTags);

    [Fact]
    public void Jsr_targets_are_checked() =>
        Assert.Equal(["Nowhere"], C("JSR(Nowhere,0);").UnknownRoutines);

    [Fact]
    public void Unbalanced_text_is_reported()
    {
        Assert.NotNull(C("XIC(Start)OTE(;").SyntaxProblem);
        Assert.NotNull(C("[XIC(Start),XIC(Stop)OTE(Fault);").SyntaxProblem);
    }

    private static readonly RungScope Safety = new(
        new HashSet<string>(["EStop", "ChA", "ChB", "Status", "Reset", "Manual_Mode"], StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    [Theory]
    [InlineData("DCS(EStop,Emergency Stop,Equivalent - Active High,500,Manual,Manual,ChA,ChB,Status,Reset);")]
    [InlineData("DCS(EStop,EMERGENCY_STOP,EQUIVALENT_ACTIVE_HIGH,500,MANUAL,AUTOMATIC,ChA,ChB,Status,Reset);")]
    [InlineData("DCS(EStop,EmergencyStop,Complementary,500,Manual,Manual,ChA,ChB,Status,Reset);")]
    [InlineData("DCS(EStop,0,0,500,0,0,ChA,ChB,Status,Reset);")]
    public void Safety_instruction_choices_are_not_tags(string rung)
    {
        var check = RungChecker.Check(rung, Safety);
        Assert.True(check.Ok, string.Join(", ", check.UnknownTags));
    }

    [Fact]
    public void Safety_instructions_still_check_their_tags()
    {
        Assert.Equal(["ChX"], RungChecker.Check("DCS(EStop,Emergency Stop,Complementary,500,Manual,Manual,ChX,ChB,Status,Reset);", Safety).UnknownTags);
        Assert.Equal(["Banana"], RungChecker.Check("DCS(EStop,Banana,Complementary,500,Manual,Manual,ChA,ChB,Status,Reset);", Safety).UnknownTags);
        Assert.Equal(["Manual"], RungChecker.Check("DCS(Manual,Emergency Stop,Complementary,500,Manual,Manual,ChA,ChB,Status,Reset);", Safety).UnknownTags);
        Assert.Equal(["Manual"], RungChecker.Check("XIC(Manual)OTE(Reset);", Safety).UnknownTags);
    }
}
