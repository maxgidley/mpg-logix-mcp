using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MpgLogix.Core.Online;

/// <summary>What a device says about itself in an EtherNet/IP ListIdentity reply.</summary>
public sealed record DeviceIdentity(
    ushort VendorId, ushort DeviceType, ushort ProductCode, byte MajorRevision, byte MinorRevision,
    ushort Status, uint SerialNumber, string ProductName, byte State);

/// <summary>
/// EtherNet/IP ListIdentity (encapsulation command 0x63) over TCP port 44818: asks a device who it is without a
/// session or a connection, so it changes nothing on the device.
/// </summary>
public static class ListIdentity
{
    public const int Port = 44818;
    private const ushort Command = 0x0063;
    private const ushort IdentityItem = 0x000C;

    /// <summary>The 24-byte request: the command and an all-zero rest (no data, no session).</summary>
    public static byte[] Request()
    {
        var b = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(b, Command);
        return b;
    }

    public static async Task<DeviceIdentity> QueryAsync(IPAddress address, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var client = new TcpClient(address.AddressFamily);
        await client.ConnectAsync(address, Port, cts.Token).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(Request(), cts.Token).ConfigureAwait(false);

        var header = new byte[24];
        await stream.ReadExactlyAsync(header, cts.Token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
        var reply = new byte[24 + length];
        header.CopyTo(reply, 0);
        await stream.ReadExactlyAsync(reply.AsMemory(24, length), cts.Token).ConfigureAwait(false);
        return Parse(reply);
    }

    /// <summary>Reads a ListIdentity reply (header included).</summary>
    public static DeviceIdentity Parse(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 26) throw new FormatException("The ListIdentity reply is too short.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(reply) != Command) throw new FormatException("The reply is not a ListIdentity reply.");
        var status = BinaryPrimitives.ReadUInt32LittleEndian(reply[8..]);
        if (status != 0) throw new FormatException($"The device answered ListIdentity with status 0x{status:X}.");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(reply[24..]);
        var p = 26;
        for (var i = 0; i < count; i++)
        {
            if (reply.Length < p + 4) break;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(reply[p..]);
            var len = BinaryPrimitives.ReadUInt16LittleEndian(reply[(p + 2)..]);
            var item = reply.Slice(p + 4, Math.Min(len, reply.Length - p - 4));
            p += 4 + len;
            if (type != IdentityItem) continue;
            // protocol version (2), socket address (16), then the identity proper.
            var d = item[18..];
            var nameLength = d[14];
            var name = Encoding.ASCII.GetString(d.Slice(15, nameLength));
            var state = d.Length > 15 + nameLength ? d[15 + nameLength] : (byte)0;
            return new DeviceIdentity(
                VendorId: BinaryPrimitives.ReadUInt16LittleEndian(d),
                DeviceType: BinaryPrimitives.ReadUInt16LittleEndian(d[2..]),
                ProductCode: BinaryPrimitives.ReadUInt16LittleEndian(d[4..]),
                MajorRevision: d[6], MinorRevision: d[7],
                Status: BinaryPrimitives.ReadUInt16LittleEndian(d[8..]),
                SerialNumber: BinaryPrimitives.ReadUInt32LittleEndian(d[10..]),
                ProductName: name, State: state);
        }
        throw new FormatException("The ListIdentity reply has no identity item.");
    }
}
