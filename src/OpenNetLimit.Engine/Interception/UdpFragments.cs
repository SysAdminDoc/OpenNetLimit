using System.Buffers.Binary;
using System.Net;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Which flow the later fragments of a UDP datagram belong to. Only the first one has the ports,
/// so its flow is kept by what every fragment has: where it's from and to, and the
/// identification its sender gave the datagram. Not thread-safe: only the packet loop uses it.
/// </summary>
internal sealed class UdpFragments
{
    /// <summary>
    /// The most datagrams kept. Each has one place it can go, and a newer one there replaces it,
    /// so a flood of first fragments costs others their flow at worst and never any memory.
    /// </summary>
    internal const int MaxDatagrams = 1024;

    /// <summary>
    /// How long after the first fragment the others can come. They're sent in one go, and the
    /// identification is only 16 bits in IPv4, so a busy sender soon uses it again.
    /// </summary>
    internal const long ForgottenAfterMs = 5_000;

    private const int Udp = 17;
    private const int MaxExtensionHeaders = 8;

    private readonly record struct Datagram(uint Identification, FlowKey Flow, long SeenAtMs);

    private readonly Datagram?[] _datagrams = new Datagram?[MaxDatagrams];
    private readonly Func<long> _nowMs;

    public UdpFragments()
        : this(() => Environment.TickCount64)
    {
    }

    internal UdpFragments(Func<long> nowMs) => _nowMs = nowMs;

    /// <summary>Keeps the flow of a packet that turns out to be a datagram's first fragment.</summary>
    public void Saw(ReadOnlySpan<byte> packet, in FlowKey packetKey)
    {
        if (TryRead(packet, out uint identification, out bool first, out _) && first)
            _datagrams[PlaceOf(packetKey.LocalAddress, packetKey.RemoteAddress, identification)] =
                new Datagram(identification, packetKey, _nowMs());
    }

    /// <summary>
    /// The flow a later fragment belongs to, and how many of the datagram's bytes it has. False
    /// for any other packet, and when its first fragment wasn't seen.
    /// </summary>
    public bool TryFind(ReadOnlySpan<byte> packet, out FlowKey packetKey, out int payloadLength)
    {
        packetKey = default;
        if (!TryRead(packet, out uint identification, out bool first, out payloadLength) || first)
            return false;
        bool ipv4 = packet[0] >> 4 == 4;
        var source = new IPAddress(ipv4 ? packet.Slice(12, 4) : packet.Slice(8, 16));
        var destination = new IPAddress(ipv4 ? packet.Slice(16, 4) : packet.Slice(24, 16));
        if (_datagrams[PlaceOf(source, destination, identification)] is not { } datagram
            || datagram.Identification != identification
            || !datagram.Flow.LocalAddress.Equals(source) || !datagram.Flow.RemoteAddress.Equals(destination)
            || _nowMs() - datagram.SeenAtMs >= ForgottenAfterMs)
            return false;
        packetKey = datagram.Flow;
        return true;
    }

    private static int PlaceOf(IPAddress source, IPAddress destination, uint identification) =>
        (int)((uint)HashCode.Combine(source, destination, identification) % MaxDatagrams);

    /// <summary>
    /// Reads what a fragment of a UDP datagram says about itself. False for a whole one, and for
    /// a packet whose lengths don't add up.
    /// </summary>
    private static bool TryRead(ReadOnlySpan<byte> packet, out uint identification, out bool first, out int payloadLength)
    {
        identification = 0;
        first = false;
        payloadLength = 0;
        if (packet.Length >= 20 && packet[0] >> 4 == 4)
        {
            // The last 13 bits are where in the datagram it starts, the one before says more follow.
            int place = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) & 0x3FFF;
            if (packet[9] != Udp || place == 0)
                return false;
            int headerLength = (packet[0] & 0x0F) * 4;
            int totalLength = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(packet[2..]), packet.Length);
            if (headerLength < 20 || totalLength < headerLength)
                return false;
            identification = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
            first = (place & 0x1FFF) == 0;
            payloadLength = totalLength - headerLength;
            return true;
        }
        if (packet.Length < 40 || packet[0] >> 4 != 6)
            return false;

        int end = Math.Min(40 + BinaryPrimitives.ReadUInt16BigEndian(packet[4..]), packet.Length);
        int next = packet[6];
        int at = 40;
        // Hop-by-hop options, routing and destination options can come before the fragment header.
        for (int i = 0; i < MaxExtensionHeaders && next is 0 or 43 or 60; i++)
        {
            if (at + 2 > end)
                return false;
            next = packet[at];
            at += (packet[at + 1] + 1) * 8;
        }
        if (next != 44 || at + 8 > end || packet[at] != Udp)
            return false;
        // The first 13 bits are where it starts, the last one says more follow.
        int part = BinaryPrimitives.ReadUInt16BigEndian(packet[(at + 2)..]) & 0xFFF9;
        if (part == 0)
            return false;
        identification = BinaryPrimitives.ReadUInt32BigEndian(packet[(at + 4)..]);
        first = part >> 3 == 0;
        payloadLength = end - at - 8;
        return true;
    }
}
