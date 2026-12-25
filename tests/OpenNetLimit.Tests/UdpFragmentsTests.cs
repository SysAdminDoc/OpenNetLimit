using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

public class UdpFragmentsTests
{
    private const int DatagramBytes = 8192;

    [Theory]
    [InlineData("203.0.113.9", "192.168.1.27")]
    [InlineData("2001:db8::9", "fd00::27")]
    public void AnAppLimit_HoldsForDatagramsThatComeInFragments(string server, string pc)
    {
        // One of 8 KB every 9 ms is 9% under a limit of 1 MB/s, and one every 7.5 ms is 9% over.
        Assert.Equal(0, WaitsIn10Seconds(9, 9));
        Assert.NotEqual(0, WaitsIn10Seconds(7, 8));

        long WaitsIn10Seconds(int gap, int nextGap)
        {
            long now = 0;
            var limiter = new ProcessRateLimiter(() => now);
            limiter.SetLimit(4242, 1_000_000, 0);
            var flows = Flows(server, pc);
            using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
            using var interceptor = NewInterceptor(flows, limiter, monitor);
            uint sent = 0;
            while (now < 10_000 && interceptor.TotalDelayed == 0)
            {
                foreach (var part in Fragments(server, pc, ++sent))
                    interceptor.ProcessNetworkPacket(part, new WinDivertAddress { Layer = WinDivert.Layer.Network });
                now += sent % 2 == 0 ? gap : nextGap;
            }
            if (interceptor.TotalDelayed == 0)
                Assert.Equal(sent * DatagramBytes, Assert.Single(flows.GetActiveConnections()).BytesReceived);
            return interceptor.TotalDelayed;
        }
    }

    [Fact]
    public void AFragment_IsItsAppsOnlyWithItsOwnFirstOneSeenJustBefore()
    {
        const string server = "203.0.113.9", pc = "192.168.1.27";
        long now = 0;
        var fragments = new UdpFragments(() => now);
        var parts = Fragments(server, pc, 7).ToList();
        var flow = new FlowKey(TransportProtocol.Udp, IPAddress.Parse(server), 4433, IPAddress.Parse(pc), 50123);
        Assert.False(fragments.TryFind(parts[1], out _, out _));

        fragments.Saw(parts[0], flow);
        Assert.True(fragments.TryFind(parts[^1], out var found, out int bytes));
        Assert.Equal((flow, DatagramBytes + 8 - 5 * 1480), (found, bytes));
        // Another datagram's, another sender's, and one cut off inside its header.
        Assert.False(fragments.TryFind(Fragments(server, pc, 8).Last(), out _, out _));
        Assert.False(fragments.TryFind(Fragments("203.0.113.10", pc, 7).Last(), out _, out _));
        Assert.False(fragments.TryFind(parts[1].AsSpan(0, 19), out _, out _));

        now = UdpFragments.ForgottenAfterMs;
        Assert.False(fragments.TryFind(parts[1], out _, out _));
    }

    private static FlowTracker Flows(string server, string pc)
    {
        var flows = new FlowTracker();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, IPAddress.Parse(pc), 50123, IPAddress.Parse(server), 4433),
            4242, "game", null);
        return flows;
    }

    private static WinDivertInterceptor NewInterceptor(FlowTracker flows, ProcessRateLimiter limiter, TrafficMonitor monitor) =>
        new(flows, limiter, new RuleEngine(), monitor, new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());

    /// <summary>A datagram from port 4433 to port 50123 the way it crosses a 1,500 byte link.</summary>
    private static IEnumerable<byte[]> Fragments(string from, string to, uint identification)
    {
        var (source, destination) = (IPAddress.Parse(from), IPAddress.Parse(to));
        bool ipv6 = source.AddressFamily == AddressFamily.InterNetworkV6;
        var datagram = new byte[8 + DatagramBytes];
        BinaryPrimitives.WriteUInt16BigEndian(datagram, 4433);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), 50123);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);

        int headers = ipv6 ? 48 : 20;
        int most = ipv6 ? 1448 : 1480;
        for (int at = 0; at < datagram.Length; at += most)
        {
            var part = datagram.AsSpan(at, Math.Min(most, datagram.Length - at));
            bool more = at + part.Length < datagram.Length;
            var packet = new byte[headers + part.Length];
            part.CopyTo(packet.AsSpan(headers));
            if (ipv6)
            {
                packet[0] = 0x60;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(packet.Length - 40));
                packet[6] = 44;
                packet[40] = 17;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(42), (ushort)(at | (more ? 1 : 0)));
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(44), identification);
            }
            else
            {
                packet[0] = 0x45;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)identification);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), (ushort)(at / 8 | (more ? 0x2000 : 0)));
                packet[9] = 17;
            }
            source.GetAddressBytes().CopyTo(packet, ipv6 ? 8 : 12);
            destination.GetAddressBytes().CopyTo(packet, ipv6 ? 24 : 16);
            yield return packet;
        }
    }
}
