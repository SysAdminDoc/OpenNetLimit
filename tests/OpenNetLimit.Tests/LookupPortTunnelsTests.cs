using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using Xunit;

namespace OpenNetLimit.Tests;

public class LookupPortTunnelsTests
{
    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");

    private static WinDivertInterceptor.PacketEndpoints Flow(int localPort, int remotePort = 53) =>
        new(Pc, localPort, Server, remotePort);

    [Fact]
    public void AFlowOnALookupPort_CountsOnceAPacketGoesPastLookupSize_UntilItsQuietForTwoMinutes()
    {
        long now = 0;
        var tunnels = new LookupPortTunnels(() => now);

        Assert.False(tunnels.Saw(TransportProtocol.Udp, Flow(51820), 100));
        Assert.True(tunnels.Saw(TransportProtocol.Udp, Flow(51820), 1233));
        Assert.True(tunnels.Saw(TransportProtocol.Udp, Flow(51820), 32));
        // Another flow, or the same ports over TCP, is one of its own.
        Assert.False(tunnels.Saw(TransportProtocol.Udp, Flow(51821), 32));
        Assert.False(tunnels.Saw(TransportProtocol.Tcp, Flow(51820), 32));

        // Each packet keeps it going.
        now = 119_999;
        Assert.True(tunnels.Saw(TransportProtocol.Udp, Flow(51820), 32));
        now = 239_998;
        Assert.True(tunnels.Saw(TransportProtocol.Udp, Flow(51820), 32));
        now = 359_998;
        Assert.False(tunnels.Saw(TransportProtocol.Udp, Flow(51820), 32));
        Assert.Equal(0, tunnels.Count);
    }

    [Theory]
    [InlineData(443)]
    [InlineData(67)]
    [InlineData(51820)]
    public void OtherPorts_AreLeftAlone(int remotePort)
    {
        var tunnels = new LookupPortTunnels(() => 0);

        Assert.False(tunnels.Saw(TransportProtocol.Udp, Flow(51820, remotePort), 1400));
        Assert.Equal(0, tunnels.Count);
    }

    [Fact]
    public void OnlyTheFlowsUsedMostRecently_AreKept()
    {
        long now = 0;
        var tunnels = new LookupPortTunnels(() => now);

        for (int port = 1; port <= LookupPortTunnels.MaxFlows + 50; port++, now++)
            Assert.True(tunnels.Saw(TransportProtocol.Udp, Flow(port, 123), 1400));

        Assert.True(tunnels.Count <= LookupPortTunnels.MaxFlows);
        Assert.True(tunnels.Saw(TransportProtocol.Udp, Flow(LookupPortTunnels.MaxFlows + 50, 123), 48));
        Assert.False(tunnels.Saw(TransportProtocol.Udp, Flow(1, 123), 48));
    }
}
