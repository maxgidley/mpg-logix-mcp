using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Xml.Linq;
using MpgLogix.Core.Online;

namespace MpgLogix.Tests;

public class OnlineTests
{
    // ── ListIdentity ──────────────────────────────────────────────────────────

    private static byte[] IdentityReply(string name, ushort product = 288, byte major = 36, byte minor = 11)
    {
        var item = new List<byte>();
        item.AddRange(BitConverter.GetBytes((ushort)1));          // encapsulation protocol version
        item.AddRange(new byte[16]);                               // socket address
        item.AddRange(BitConverter.GetBytes((ushort)1));           // vendor
        item.AddRange(BitConverter.GetBytes((ushort)14));          // device type
        item.AddRange(BitConverter.GetBytes(product));
        item.Add(major); item.Add(minor);
        item.AddRange(BitConverter.GetBytes((ushort)0x3060));      // status
        item.AddRange(BitConverter.GetBytes(0x6020AB0Cu));         // serial
        item.Add((byte)name.Length); item.AddRange(Encoding.ASCII.GetBytes(name));
        item.Add(3);                                               // state
        var body = new List<byte>();
        body.AddRange(BitConverter.GetBytes((ushort)1));           // item count
        body.AddRange(BitConverter.GetBytes((ushort)0x0C));
        body.AddRange(BitConverter.GetBytes((ushort)item.Count));
        body.AddRange(item);
        var header = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(header, 0x63);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), (ushort)body.Count);
        return [.. header, .. body];
    }

    [Fact]
    public void Parses_a_list_identity_reply()
    {
        var id = ListIdentity.Parse(IdentityReply("Emulate 5580 Controller"));
        Assert.Equal("Emulate 5580 Controller", id.ProductName);
        Assert.Equal(288, id.ProductCode);
        Assert.Equal(36, id.MajorRevision);
        Assert.Equal(11, id.MinorRevision);
        Assert.Equal(0x6020AB0Cu, id.SerialNumber);
        Assert.Equal(3, id.State);
        Assert.Equal(24, ListIdentity.Request().Length);
        Assert.Equal(0x63, ListIdentity.Request()[0]);
    }

    [Fact]
    public void Refuses_replies_that_are_not_list_identity()
    {
        var reply = IdentityReply("X");
        reply[0] = 0x65;
        Assert.Throws<FormatException>(() => ListIdentity.Parse(reply));
        Assert.Throws<FormatException>(() => ListIdentity.Parse(new byte[10]));
    }

    // ── Echo-only rules ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(@"EmulateEthernet\127.0.0.1", null)]
    [InlineData(@"EmulateEthernet\127.0.0.1\Backplane\0", null)]
    [InlineData(@"emulateethernet/127.0.0.1", null)]
    [InlineData(@"AB_ETHIP-1\192.168.1.10\Backplane\0", "EmulateEthernet driver")]
    [InlineData(@"EmulateEthernet\10.1.2.3", "not an address of this PC")]
    [InlineData(@"EmulateEthernet\plc1", "not an IP address")]
    [InlineData(@"", "No communications path")]
    public void Paths_must_lead_to_a_local_emulator(string path, string? expected)
    {
        var problem = EchoCheck.PathProblem(CommPath.Parse(path), ip => IPAddress.IsLoopback(ip), out var address);
        if (expected is null)
        {
            Assert.Null(problem);
            Assert.Equal(IPAddress.Loopback, address);
        }
        else Assert.Contains(expected, problem);
    }

    [Fact]
    public void Devices_must_name_themselves_as_emulators()
    {
        Assert.Null(EchoCheck.DeviceProblem(ListIdentity.Parse(IdentityReply("Emulate 5570 Controller"))));
        Assert.Contains("1756-L85E", EchoCheck.DeviceProblem(ListIdentity.Parse(IdentityReply("1756-L85E/B"))));
        Assert.Equal(@"EmulateEthernet\127.0.0.1\Backplane\0", CommPath.Parse(@" EmulateEthernet\127.0.0.1\Backplane\0 ")!.ToString());
    }

    // ── layout ────────────────────────────────────────────────────────────────

    private const string Controller = """
        <Controller Name="C">
          <DataTypes>
            <DataType Name="STRING" Family="StringFamily" Class="ProductDefined"><Members>
              <Member Name="LEN" DataType="DINT" Dimension="0" Hidden="false"/>
              <Member Name="DATA" DataType="SINT" Dimension="82" Hidden="false"/>
            </Members></DataType>
            <DataType Name="TIMER" Family="NoFamily" Class="ProductDefined"><Members>
              <Member Name="Control" DataType="DINT" Dimension="0" Hidden="true"/>
              <Member Name="PRE" DataType="DINT" Dimension="0" Hidden="false"/>
              <Member Name="ACC" DataType="DINT" Dimension="0" Hidden="false"/>
              <Member Name="EN" DataType="BIT" Dimension="0" Hidden="false" Target="Control" BitNumber="31"/>
              <Member Name="DN" DataType="BIT" Dimension="0" Hidden="false" Target="Control" BitNumber="29"/>
            </Members></DataType>
            <DataType Name="Motor" Family="NoFamily" Class="User"><Members>
              <Member Name="ZZZZZZZZZZMotor0" DataType="SINT" Dimension="0" Hidden="true"/>
              <Member Name="Run" DataType="BIT" Dimension="0" Hidden="false" Target="ZZZZZZZZZZMotor0" BitNumber="0"/>
              <Member Name="Fault" DataType="BIT" Dimension="0" Hidden="false" Target="ZZZZZZZZZZMotor0" BitNumber="1"/>
              <Member Name="Speed" DataType="REAL" Dimension="0" Hidden="false"/>
              <Member Name="Hist" DataType="DINT" Dimension="3" Hidden="false"/>
              <Member Name="Flags" DataType="BOOL" Dimension="32" Hidden="false"/>
              <Member Name="Code" DataType="INT" Dimension="0" Hidden="false"/>
              <Member Name="Name" DataType="STRING" Dimension="0" Hidden="false"/>
              <Member Name="Total" DataType="LINT" Dimension="0" Hidden="false"/>
            </Members></DataType>
          </DataTypes>
          <AddOnInstructionDefinitions>
            <AddOnInstructionDefinition Name="Pulse">
              <Parameters>
                <Parameter Name="EnableIn" DataType="BOOL" Usage="Input"/>
                <Parameter Name="EnableOut" DataType="BOOL" Usage="Output"/>
                <Parameter Name="Pre" DataType="DINT" Usage="Input"/>
                <Parameter Name="Acc" TagType="Alias" Usage="Output" AliasFor="Ton.ACC"/>
                <Parameter Name="Out" DataType="BOOL" Usage="Output"/>
                <Parameter Name="Ref" DataType="DINT" Usage="InOut"/>
                <Parameter Name="Rate" DataType="REAL" Usage="Output"/>
              </Parameters>
              <LocalTags><LocalTag Name="Ton" DataType="TIMER"/></LocalTags>
            </AddOnInstructionDefinition>
          </AddOnInstructionDefinitions>
          <Tags>
            <Tag Name="P1" TagType="Base" DataType="Pulse">
              <Data Format="L5K"><![CDATA[[3,3000,2.50000000e+000,[0,3000,5]]]]></Data>
              <Data Format="Decorated"><Structure DataType="Pulse">
                <DataValueMember Name="EnableIn" DataType="BOOL" Value="1"/>
                <DataValueMember Name="Pre" DataType="DINT" Value="3000"/>
                <DataValueMember Name="Rate" DataType="REAL" Value="2.5"/>
              </Structure></Data>
            </Tag>
          </Tags>
        </Controller>
        """;

    private static TagLayout Layout(string xml = Controller) => new(XElement.Parse(xml));

    [Fact]
    public void Lays_out_udts_with_packed_bools_arrays_strings_and_lints()
    {
        var motor = Assert.IsType<StructShape>(Layout().ShapeOf("Motor"));
        int Off(string n) => motor.Fields.First(f => f.Name == n).Offset;
        Assert.Equal(0, Off("Run"));
        Assert.Equal(4, Off("Speed"));
        Assert.Equal(8, Off("Hist"));
        Assert.Equal(20, Off("Flags"));
        Assert.Equal(24, Off("Code"));
        Assert.Equal(28, Off("Name"));     // STRING is DINT-aligned: 88 bytes
        Assert.Equal(120, Off("Total"));   // LINT aligns to 8
        Assert.Equal(128, motor.Size);
        Assert.Equal(8, motor.Align);
        Assert.Equal(88, Layout().ShapeOf("STRING").Size);
        Assert.Equal(12, Layout().ShapeOf("TIMER").Size);
        Assert.Equal(8, Layout().TagSize("BOOL", [64]));
        Assert.Equal(12 * 4, Layout().TagSize("TIMER", [2, 2]));
    }

    private static byte[] MotorBytes()
    {
        var b = new byte[128];
        b[0] = 0b10;                                                          // Run 0, Fault 1
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(4), 12.5f);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), 7);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), -9);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20), 1 << 5);        // Flags[5]
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(24), 0x0108);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), 2);
        Encoding.ASCII.GetBytes("Hi").CopyTo(b, 32);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(120), 1L << 40);
        return b;
    }

    [Theory]
    [InlineData(".Speed", "12.5")]
    [InlineData(".Fault", "1")]
    [InlineData(".Run", "0")]
    [InlineData(".Hist[2]", "-9")]
    [InlineData(".Flags[5]", "1")]
    [InlineData(".Flags[4]", "0")]
    [InlineData(".Code.3", "1")]
    [InlineData(".Code.8", "1")]
    [InlineData(".Code", "264")]
    [InlineData(".Name", "Hi")]
    [InlineData(".Name.LEN", "2")]
    [InlineData(".Total", "1099511627776")]
    public void Reads_members_elements_and_bits(string member, string expected)
    {
        var value = Layout().Read(MotorBytes(), "Motor", [], member);
        Assert.Equal(expected, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Reads_whole_structures_without_hidden_members_and_arrays_of_them()
    {
        var whole = Assert.IsType<Dictionary<string, object?>>(Layout().Read(MotorBytes(), "Motor", [], ""));
        Assert.DoesNotContain("ZZZZZZZZZZMotor0", whole.Keys);
        Assert.Equal(new List<object?> { 7L, 0L, -9L }, whole["Hist"]);

        var two = new byte[256];
        MotorBytes().CopyTo(two, 128);
        Assert.Equal(12.5, Layout().Read(two, "Motor", [2], "[1].Speed"));
        Assert.Equal(0.0, Layout().Read(two, "Motor", [2], "[0].Speed"));
        var bools = new byte[8];
        bools[4] = 1;
        Assert.Equal(1L, Layout().Read(bools, "BOOL", [64], "[32]"));
    }

    [Theory]
    [InlineData(".Nope", "has no member Nope")]
    [InlineData(".Hist[3]", "out of range")]
    [InlineData(".Hist", null)]
    [InlineData(".Speed.1", "not an integer")]
    [InlineData(".Code.16", "out of range")]
    [InlineData(".Hist.Foo", "give an index")]
    [InlineData("[0]", "is not an array")]
    [InlineData(".Speed[0]", "is not an array")]
    [InlineData("!x", "is not a member path")]
    public void Explains_paths_that_do_not_fit(string member, string? expected)
    {
        if (expected is null) { Assert.NotNull(Layout().Read(MotorBytes(), "Motor", [], member)); return; }
        var ex = Assert.Throws<LayoutException>(() => Layout().Read(MotorBytes(), "Motor", [], member));
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData(".Speed", "3.25", "12.5")]
    [InlineData(".Fault", "0", "1")]
    [InlineData(".Run", "true", "0")]
    [InlineData(".Hist[2]", "16#FF", "-9")]
    [InlineData(".Flags[31]", "1", "0")]
    [InlineData(".Code.15", "1", "0")]
    [InlineData(".Code", "-2", "264")]
    [InlineData(".Name", "Pump 7", "Hi")]
    [InlineData(".Total", "-5", "1099511627776")]
    public void Writes_members_elements_bits_and_strings_into_the_tag(string member, string value, string before)
    {
        var bytes = MotorBytes();
        var original = (byte[])bytes.Clone();
        var (was, now) = Layout().Write(bytes, "Motor", [], member, value);
        Assert.Equal(before, was);
        Assert.Equal(now, Convert.ToString(Layout().Read(bytes, "Motor", [], member), System.Globalization.CultureInfo.InvariantCulture));

        // Only that member's bytes changed (a bit write changes its host's byte only).
        var changed = Enumerable.Range(0, bytes.Length).Where(i => bytes[i] != original[i]).ToList();
        var motor = (StructShape)Layout().ShapeOf("Motor");
        var field = motor.Fields.First(f => f.Name == member.TrimStart('.').Split('[', '.')[0]);
        Assert.All(changed, i => Assert.InRange(i, field.Offset, field.Offset + Math.Max(field.Shape.Size * Math.Max(field.Count, 1), 4) - 1 + (field.Shape is StructShape ? 0 : 0)));
    }

    [Fact]
    public void A_string_write_clears_the_old_text()
    {
        var bytes = MotorBytes();
        Layout().Write(bytes, "Motor", [], ".Name", "Hello there");
        Layout().Write(bytes, "Motor", [], ".Name", "Yo");
        Assert.Equal("Yo", Layout().Read(bytes, "Motor", [], ".Name"));
        Assert.All(bytes[34..(32 + 82)], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(".Speed", "fast", "not a REAL")]
    [InlineData(".Code", "40000", "does not fit a INT")]
    [InlineData(".Run", "2", "not a BOOL")]
    [InlineData(".Hist", "1", "is an array")]
    [InlineData("", "1", "structure; write its members")]
    public void Refuses_writes_that_do_not_fit(string member, string value, string expected)
    {
        var ex = Assert.Throws<LayoutException>(() => Layout().Write(MotorBytes(), "Motor", [], member, value, "M1"));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Writes_into_aois_follow_aliases_and_are_refused_when_the_order_is_in_doubt()
    {
        var b = new byte[24];
        Layout().Write(b, "Pulse", [], ".Acc", "77");
        Assert.Equal(77, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(20)));
        Layout().Write(b, "Pulse", [], ".Out", "1");
        Assert.Equal(0b100, BinaryPrimitives.ReadInt32LittleEndian(b));

        var reordered = Layout(Controller.Replace("[3,3000,2.50000000e+000,[0,3000,5]]", "[3,2.50000000e+000,3000,[0,3000,5]]"));
        Assert.Throws<LayoutException>(() => reordered.Write(new byte[24], "Pulse", [], ".Pre", "5"));
    }

    [Fact]
    public void Errors_name_the_tag_when_given()
    {
        var ex = Assert.Throws<LayoutException>(() => Layout().Read(new byte[256], "Motor", [2], "[1].Hist[5]", "Line"));
        Assert.Contains("Line[1].Hist[5] is out of range", ex.Message);
    }

    [Fact]
    public void Too_few_bytes_means_the_project_does_not_match()
    {
        var ex = Assert.Throws<LayoutException>(() => Layout().Read(new byte[16], "Motor", [], ".Total"));
        Assert.Contains("may not match", ex.Message);
    }

    [Fact]
    public void Aoi_bools_are_packed_first_inout_takes_no_space_and_aliases_point_at_their_target()
    {
        var layout = Layout();
        var pulse = Assert.IsType<StructShape>(layout.ShapeOf("Pulse"));
        Assert.Equal(4 + 4 + 4 + 12, pulse.Size);
        Assert.Null(layout.AoiDoubt("Pulse"));

        var b = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(b, 0b101);                  // EnableIn, Out
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 3000);
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(8), 2.5f);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 3000);        // Ton.PRE
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20), 1234);        // Ton.ACC
        Assert.Equal(1L, layout.Read(b, "Pulse", [], ".Out"));
        Assert.Equal(0L, layout.Read(b, "Pulse", [], ".EnableOut"));
        Assert.Equal(1234L, layout.Read(b, "Pulse", [], ".Acc"));
        var whole = Assert.IsType<Dictionary<string, object?>>(layout.Read(b, "Pulse", [], ""));
        Assert.Equal(1234L, whole["Acc"]);
        Assert.Equal(2.5, whole["Rate"]);
        Assert.False(whole.ContainsKey("Ref"));
    }

    [Fact]
    public void Aois_stored_in_another_order_are_refused()
    {
        // The instance's L5K data has Rate before Pre: the parameters were created in that order.
        var reordered = Controller.Replace("[3,3000,2.50000000e+000,[0,3000,5]]", "[3,2.50000000e+000,3000,[0,3000,5]]");
        var layout = Layout(reordered);
        Assert.Contains("different order", layout.AoiDoubt("Pulse"));
        var ex = Assert.Throws<LayoutException>(() => layout.Read(new byte[24], "Pulse", [], ".Pre"));
        Assert.Contains("different order", ex.Message);

        // With no instance to check against, the order cannot be confirmed.
        var unconfirmed = Layout(Controller.Replace("DataType=\"Pulse\">\n", "DataType=\"DINT\">\n").Replace("<Tag Name=\"P1\" TagType=\"Base\" DataType=\"Pulse\">", "<Tag Name=\"P1\" TagType=\"Base\" DataType=\"DINT\">"));
        Assert.Contains("cannot be confirmed", unconfirmed.AoiDoubt("Pulse"));

        // Inside a structure, the AOI member is marked rather than decoded; the rest still reads.
        var holder = reordered.Replace("<DataTypes>", """
            <DataTypes>
            <DataType Name="Holder" Family="NoFamily" Class="User"><Members>
              <Member Name="Count" DataType="DINT" Dimension="0" Hidden="false"/>
              <Member Name="P" DataType="Pulse" Dimension="0" Hidden="false"/>
            </Members></DataType>
            """);
        var bytes = new byte[28];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 42);
        var whole = Assert.IsType<Dictionary<string, object?>>(Layout(holder).Read(bytes, "Holder", [], ""));
        Assert.Equal(42L, whole["Count"]);
        Assert.StartsWith("(not decoded", Assert.IsType<string>(whole["P"]));
    }

    [Fact]
    public void Splits_l5k_lists_at_the_top_level_only()
    {
        Assert.Equal(["3", "[1,2]", "'a,b$'c'", "4.0"], TagLayout.L5kItems("[3,[1,2],'a,b$'c',4.0]"));
        Assert.Empty(TagLayout.L5kItems("[]"));
    }
}
