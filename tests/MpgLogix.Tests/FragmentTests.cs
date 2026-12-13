using MpgLogix.Core.L5x;
using MpgLogix.Core.Structure;
using MpgLogix.Server.Sessions;

namespace MpgLogix.Tests;

public class FragmentTests
{
    [Fact]
    public void Tag_elements()
    {
        var t = Fragments.Tag(new TagSpec("Count", "DINT", Description: "parts"));
        Assert.Equal("Base", t.Attr("TagType"));
        Assert.Equal("Decimal", t.Attr("Radix"));
        Assert.Equal("parts", t.ChildText("Description"));

        var arr = Fragments.Tag(new TagSpec("Grid", "REAL", "4,8"));
        Assert.Equal("4 8", arr.Attr("Dimensions"));
        Assert.Equal("Float", arr.Attr("Radix"));

        var tmr = Fragments.Tag(new TagSpec("T1", "TIMER"));
        Assert.Null(tmr.Attr("Radix"));

        var alias = Fragments.Tag(new TagSpec("Run", null, AliasFor: "Motor1.Run"));
        Assert.Equal("Alias", alias.Attr("TagType"));
        Assert.Null(alias.Attr("DataType"));
    }

    [Theory]
    [InlineData("Bad__Name", "DINT", null)]
    [InlineData("Ok", null, null)]
    [InlineData("Ok", "DINT", "0")]
    [InlineData("Ok", "DINT", "1,2,3,4")]
    [InlineData("Ok", "DINT; drop", null)]
    public void Tag_checks(string name, string? type, string? dims) =>
        Assert.NotNull(Fragments.CheckTag(new TagSpec(name, type, dims)));

    [Fact]
    public void Rungs_into_an_empty_routine_export()
    {
        var export = L5xText.Parse("""
            <RSLogix5000Content TargetType="Routine"><Controller Use="Context" Name="C"><Programs Use="Context">
            <Program Use="Context" Name="P"><Routines Use="Context"><Routine Use="Target" Name="R" Type="RLL"/></Routines></Program>
            </Programs></Controller></RSLogix5000Content>
            """);
        var doc = Fragments.RoutineWithRungs(export, [new RungSpec(" XIC(A)OTE(B) ", "why"), new RungSpec("NOP();")]);
        var rungs = doc.Descendants("Rung").ToList();
        Assert.Equal(2, rungs.Count);
        Assert.Equal("XIC(A)OTE(B);", rungs[0].Element("Text")!.Value);
        Assert.Equal("why", rungs[0].ChildText("Comment"));
        Assert.Equal("1", rungs[1].Attr("Number"));
        Assert.Empty(export.Descendants("Rung")); // the export itself is untouched
    }

    [Fact]
    public void Rungs_go_into_the_target_routine_not_an_aoi_in_the_context()
    {
        var export = L5xText.Parse("""
            <RSLogix5000Content TargetType="Routine"><Controller Use="Context" Name="C">
            <AddOnInstructionDefinitions Use="Context"><AddOnInstructionDefinition Name="A"><Routines><Routine Name="Logic" Type="RLL"><RLLContent>
              <Rung Number="0" Type="N"><Text><![CDATA[XIC(In)OTE(Out);]]></Text></Rung></RLLContent></Routine></Routines></AddOnInstructionDefinition></AddOnInstructionDefinitions>
            <Programs Use="Context"><Program Use="Context" Name="P"><Routines Use="Context"><Routine Use="Target" Name="R" Type="RLL"><RLLContent>
              <Rung Number="0" Type="N"><Text><![CDATA[A(I1);]]></Text></Rung></RLLContent></Routine></Routines></Program></Programs></Controller></RSLogix5000Content>
            """);
        var doc = Fragments.RoutineWithRungs(export, [new RungSpec("NOP();")]);
        Assert.Equal("NOP();", doc.Descendants("Routine").Single(r => r.Attr("Use") == "Target").Descendants("Text").Single().CData());
        Assert.Equal("XIC(In)OTE(Out);", doc.Descendants("AddOnInstructionDefinition").Single().Descendants("Text").Single().CData());
    }

    [Fact]
    public void Rungs_refuse_non_ladder_routines()
    {
        var export = L5xText.Parse("<RSLogix5000Content><Controller><Routine Use=\"Target\" Name=\"S\" Type=\"ST\"/></Controller></RSLogix5000Content>");
        Assert.Throws<InvalidOperationException>(() => Fragments.RoutineWithRungs(export, [new RungSpec("NOP();")]));
    }

    [Fact]
    public void New_routine_file()
    {
        var root = L5xText.Parse("<RSLogix5000Content SchemaRevision=\"1.0\" SoftwareRevision=\"37.05\" TargetType=\"Controller\" ContainsContext=\"true\"><Controller Name=\"C\"/></RSLogix5000Content>").Root!;
        var doc = Fragments.NewRoutine(root, "C", "MainProgram", "Calc", "ST", "math");
        Assert.Equal("Routine", doc.Root!.Attr("TargetType"));
        Assert.Equal("37.05", doc.Root.Attr("SoftwareRevision"));
        var r = doc.Descendants("Routine").Single();
        Assert.Equal("Target", r.Attr("Use"));
        Assert.NotNull(r.Element("STContent"));
        Assert.Equal("MainProgram", doc.Descendants("Program").Single().Attr("Name"));
    }

    [Fact]
    public void Udt_packs_bools_into_hidden_sints()
    {
        var members = new List<MemberSpec>();
        for (var i = 0; i < 9; i++) members.Add(new MemberSpec($"B{i}", "bool"));
        members.Add(new MemberSpec("Speed", "real"));
        members.Add(new MemberSpec("Flag", "BOOL"));
        members.Add(new MemberSpec("Bits", "BOOL", 32));
        Assert.Null(Fragments.CheckDataType("Motor_UDT", members));

        var dt = Fragments.DataType("Motor_UDT", "a motor", members);
        var list = dt.Descendants("Member").ToList();
        var hosts = list.Where(m => m.Attr("Hidden") == "true").Select(m => m.Attr("Name")).ToList();
        Assert.Equal(["ZZZZZZZZZZMotor_UDT0", "ZZZZZZZZZZMotor_UDT1", "ZZZZZZZZZZMotor_UDT2"], hosts);
        var b8 = list.Single(m => m.Attr("Name") == "B8");
        Assert.Equal("BIT", b8.Attr("DataType"));
        Assert.Equal("ZZZZZZZZZZMotor_UDT1", b8.Attr("Target"));
        Assert.Equal("0", b8.Attr("BitNumber"));
        Assert.Equal("ZZZZZZZZZZMotor_UDT2", list.Single(m => m.Attr("Name") == "Flag").Attr("Target")); // new group after REAL
        Assert.Equal("REAL", list.Single(m => m.Attr("Name") == "Speed").Attr("DataType"));
        var bits = list.Single(m => m.Attr("Name") == "Bits");
        Assert.Equal("BOOL", bits.Attr("DataType"));
        Assert.Equal("32", bits.Attr("Dimension"));
    }

    [Fact]
    public void Udt_checks()
    {
        Assert.NotNull(Fragments.CheckDataType("U", []));
        Assert.NotNull(Fragments.CheckDataType("U", [new("a", "DINT"), new("A", "REAL")]));
        Assert.NotNull(Fragments.CheckDataType("U", [new("Bits", "BOOL", 10)]));
        Assert.NotNull(Fragments.CheckDataType("U", [new("Self", "U")]));
    }

    [Fact]
    public void Hidden_host_name_stays_within_40_characters()
    {
        var name = Fragments.HiddenHostName(new string('A', 40), 12);
        Assert.Equal(40, name.Length);
        Assert.EndsWith("12", name);
    }

    [Fact]
    public void Import_log_text_split_across_lines_is_joined()
    {
        string[] lines =
        [
            "ImportLog <Exception Severity='Error' Mnemonic='RxIOCsE_AOP_MODULE_IMPORT_FAILED' HexCode='80042a82'>",
            "ImportLog     <Text>",
            "ImportLog         <![CDATA[Module import failed]]>",
            "ImportLog     </Text>",
            "ImportLog     <ClientSettableString>",
            "ImportLog         <![CDATA[Module import failed: ",
            "ImportLog The databases for this device are not installed.]]>",
            "ImportLog     </ClientSettableString>",
            "ImportLog </Exception>",
            "ImportLog <Deletion>",
            "ImportLog RSLogix5000Content/Controller/Modules/Module[@Name=&quot;V9&quot;]",
            "ImportLog </Deletion>",
        ];
        Assert.Equal(["Module import failed: The databases for this device are not installed. [RxIOCsE_AOP_MODULE_IMPORT_FAILED]"],
            SdkXml.ProblemsFromImportLog(lines));
    }

    [Fact]
    public void Import_log_problems_are_extracted()
    {
        // The shape the SDK logged for a rung with a syntax error (one status event per line).
        string[] lines =
        [
            "Partial Import Rungs From Xml File started",
            "ImportLog <ImportLog",
            "ImportLog <Collision Resolution=\"Overwritten\">",
            "ImportLog RSLogix5000Content/Controller/Programs/Program[@Name=\"MainProgram\"]/Routines/Routine[@Name=\"MainRoutine\"]",
            "ImportLog </Collision>",
            "ImportLog <Exception Severity='Error' Line='10' Column='56' Mnemonic='XMLSrv_E_PROPERTY_SET_FAILED' HexCode='8004411b' SecondaryMnemonic='RxE_SYNTAX_ERROR' PropertyName='Text'>",
            "ImportLog     <Text>",
            "ImportLog         <![CDATA[Failed to set the 'Text' property (Syntax error found while scanning import file.).]]>",
            "ImportLog     </Text>",
            "ImportLog     <Target>",
            "ImportLog         RSLogix5000Content/Controller/Programs/Program[@Name=&quot;MainProgram&quot;]/Routines/Routine[@Name=&quot;MainRoutine&quot;]/RLLContent/Rung[@Number=&quot;0&quot;]",
            "ImportLog     </Target>",
            "ImportLog </Exception>",
            "ImportLog <Summary Warnings=\"0\" Errors=\"1\"/>",
        ];
        var problems = SdkXml.ProblemsFromImportLog(lines);
        Assert.Equal(["rung 0 of the edit: Failed to set the 'Text' property (Syntax error found while scanning import file.). [RxE_SYNTAX_ERROR]"], problems);
    }
}
