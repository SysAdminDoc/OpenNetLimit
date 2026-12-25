using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Interception;

/// <summary>What a TCP header says that closing its connection needs.</summary>
internal readonly record struct TcpSegment(uint Sequence, uint Acknowledgment, byte Flags, int PayloadLength)
{
    private const byte Fin = 0x01;
    private const byte Syn = 0x02;
    internal const byte Rst = 0x04;
    internal const byte Ack = 0x10;

    /// <summary>A reset with nothing else in it.</summary>
    public bool IsReset => (Flags & Rst) != 0 && PayloadLength == 0;

    /// <summary>
    /// It's part of a connection both ends have a say in, so it has the number each of them expects
    /// next. The SYN that asks for a new one doesn't, and nothing answers a reset.
    /// </summary>
    public bool CanBeAnswered => (Flags & (Rst | Ack)) == Ack;

    /// <summary>The SYN that asks for a new connection.</summary>
    public bool AsksToConnect => (Flags & (Fin | Syn | Rst | Ack)) == Syn;

    /// <summary>The number its sender goes on from. SYN and FIN take one up each.</summary>
    public uint Next => unchecked(Sequence + (uint)PayloadLength + ((Flags & Syn) != 0 ? 1u : 0u) + ((Flags & Fin) != 0 ? 1u : 0u));

    /// <summary>Reads the header of a packet that's known to be TCP with a whole header.</summary>
    public static TcpSegment Read(ReadOnlySpan<byte> packet, int payloadLength)
    {
        if (!TunnelAdapters.TryReadCarried(packet, out _, out int at) || at < 0 || packet.Length < at + 14)
            return default;
        return new TcpSegment(BinaryPrimitives.ReadUInt32BigEndian(packet[(at + 4)..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[(at + 8)..]), packet[at + 13], payloadLength);
    }
}

/// <summary>
/// Where an open TCP connection has got to, kept with its flow so it can be closed while it's
/// quiet. The packet loop writes it, and a close reads it from another thread: numbers a packet
/// out of date only mean the reset is sent again when the connection's next packet comes by.
/// </summary>
internal sealed class TcpState
{
    public uint LocalNext { get; private set; }
    public uint RemoteNext { get; private set; }
    public uint InterfaceIndex { get; private set; }
    public uint SubInterfaceIndex { get; private set; }
    public bool Loopback { get; private set; }

    private volatile bool _seen;

    /// <summary>A packet has gone by, so the rest of this is known.</summary>
    public bool Seen => _seen;

    private volatile bool _closing;

    /// <summary>Someone asked for this one connection to be closed, so whatever still comes by on it gets a reset.</summary>
    public bool Closing { get => _closing; set => _closing = value; }

    /// <summary>The app was seen opening it, and whether its name turned up hasn't been looked at yet.</summary>
    public bool NameUnchecked { get; set; }

    /// <summary>Reads the first data the app sends for the host name in it. Null once that's done.</summary>
    public TlsHello? Hello { get; set; } = new();

    /// <summary>The host name the app's TLS hello asked for, when no lookup had given the address one by then.</summary>
    public IReadOnlyList<string>? HelloNames { get; set; }

    /// <summary>The number the far end's last reset went out with, and when by the tick count.</summary>
    public uint AnsweredWith { get; set; }
    public long AnsweredAtMs { get; set; }

    public void Saw(in TcpSegment segment, in WinDivertAddress addr)
    {
        if (!segment.CanBeAnswered)
            return;
        (LocalNext, RemoteNext) = addr.Outbound
            ? (segment.Next, segment.Acknowledgment)
            : (segment.Acknowledgment, segment.Next);
        InterfaceIndex = addr.Network.IfIdx;
        SubInterfaceIndex = addr.Network.SubIfIdx;
        Loopback = addr.Loopback;
        _seen = true;
    }
}

/// <summary>Makes the packets that close a TCP connection from outside it.</summary>
internal static class TcpReset
{
    private const int TcpHeaderLength = 20;

    /// <summary>
    /// A reset as <paramref name="from"/> would send it. The other end takes it only when
    /// <paramref name="sequence"/> is the number it expects next (RFC 5961). One a little off gets an
    /// ACK back with the right number, which the packet loop answers with a reset that has it.
    /// </summary>
    public static byte[] Packet(IPAddress from, int fromPort, IPAddress to, int toPort, uint sequence, uint acknowledgment)
    {
        bool ipv6 = from.AddressFamily == AddressFamily.InterNetworkV6;
        int headerLength = ipv6 ? 40 : 20;
        int addressLength = ipv6 ? 16 : 4;
        int addressesAt = ipv6 ? 8 : 12;
        var packet = new byte[headerLength + TcpHeaderLength];
        var ip = packet.AsSpan(0, headerLength);
        from.TryWriteBytes(ip[addressesAt..], out _);
        to.TryWriteBytes(ip[(addressesAt + addressLength)..], out _);
        if (ipv6)
        {
            ip[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(ip[4..], TcpHeaderLength);
            ip[6] = (byte)ProtocolType.Tcp;
            ip[7] = 128;
        }
        else
        {
            ip[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(ip[2..], (ushort)packet.Length);
            ip[6] = 0x40; // Don't fragment.
            ip[8] = 128;
            ip[9] = (byte)ProtocolType.Tcp;
            BinaryPrimitives.WriteUInt16BigEndian(ip[10..], Checksum(ip, 0));
        }

        var tcp = packet.AsSpan(headerLength);
        BinaryPrimitives.WriteUInt16BigEndian(tcp, (ushort)fromPort);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[2..], (ushort)toPort);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[4..], sequence);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[8..], acknowledgment);
        tcp[12] = TcpHeaderLength / 4 << 4;
        tcp[13] = TcpSegment.Rst | TcpSegment.Ack;
        // The TCP checksum covers both addresses, the protocol and the length as well.
        BinaryPrimitives.WriteUInt16BigEndian(tcp[16..],
            Checksum(packet.AsSpan(addressesAt), (uint)ProtocolType.Tcp + TcpHeaderLength));
        return packet;
    }

    /// <summary>The Internet checksum (RFC 1071) of an even number of bytes.</summary>
    internal static ushort Checksum(ReadOnlySpan<byte> bytes, uint sum)
    {
        for (int i = 0; i < bytes.Length; i += 2)
            sum += BinaryPrimitives.ReadUInt16BigEndian(bytes[i..]);
        while (sum > 0xFFFF)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    /// <summary>
    /// Has Windows close a connection nothing has moved on since the engine started, so its numbers
    /// aren't known. Windows only offers this for IPv4. It resets the far end as well.
    /// </summary>
    public static void CloseInWindows(FlowKey flow)
    {
        if (flow.LocalAddress.AddressFamily != AddressFamily.InterNetwork)
            return;
        var row = new TcpRow
        {
            State = DeleteTcb,
            LocalAddress = MemoryMarshal.Read<uint>(flow.LocalAddress.GetAddressBytes()),
            LocalPort = BinaryPrimitives.ReverseEndianness(flow.LocalPort),
            RemoteAddress = MemoryMarshal.Read<uint>(flow.RemoteAddress.GetAddressBytes()),
            RemotePort = BinaryPrimitives.ReverseEndianness(flow.RemotePort)
        };
        uint error = SetTcpEntry(ref row);
        if (error != 0 && error != NotFound)
            Trace.TraceWarning($"Windows didn't close a connection (error {error}), so its next packet will");
    }

    private const uint DeleteTcb = 12;

    /// <summary>ERROR_MR_MID_NOT_FOUND, which SetTcpEntry gives for a connection that's gone already.</summary>
    private const uint NotFound = 317;

    /// <summary>MIB_TCPROW, with addresses and ports in network byte order.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint SetTcpEntry(ref TcpRow row);
}
