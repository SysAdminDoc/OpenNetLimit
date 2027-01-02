using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// A flow's first packets used to go before anything said whose they were, so a blocked app's
/// first datagram, or its SYN, got out.
/// </summary>
public sealed class FirstPacketHoldTests
{
    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");

    [Theory]
    [InlineData("rule")]
    [InlineData("Ask mode")]
    [InlineData("no one")]
    public void AFirstDatagram_WaitsForItsFlowToBeNamed_ThenIsJudged(string namedAs)
    {
        var flows = new FlowTracker();
        var rules = new RuleEngine();
        var gate = new AskGate();
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts(), gate);
        if (namedAs == "Ask mode")
            gate.SetEnabled(true);
        else
            rules.AddRule(new BandwidthRule { ProcessName = "game", Action = RuleAction.Block });
        long now = 0;
        interceptor.HoldFirstPackets(() => now);
        var sent = new List<int>();
        PacketBatchSender send = (_, addrs) => sent.Add(addrs.Length);

        var flow = new FlowKey(TransportProtocol.Udp, Pc, 50123, Server, 3478);
        var datagram = WinDivertInterceptorTests.Ipv4Udp(Pc, 50123, Server, 3478, new byte[100]);
        var outbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };
        Assert.False(interceptor.ProcessNetworkPacket(datagram, outbound));
        now += FirstPacketHold.MaxWaitMs - 1;
        Assert.Equal(0, interceptor.ReleaseHeld(send));
        Assert.Empty(sent);

        if (namedAs == "no one")
        {
            // A NAT's packets have no socket behind them, so they go once the wait is up, and
            // the rest of the flow isn't held.
            now++;
            Assert.Equal(0, interceptor.ReleaseHeld(send));
            Assert.Equal([1], sent);
            Assert.True(interceptor.ProcessNetworkPacket(datagram, outbound));
            return;
        }

        // The flow layer's report lands inside the wait.
        flows.RegisterFlow(flow, 4242, "game", @"C:\Games\game.exe");
        Assert.Equal(1, interceptor.ReleaseHeld(send));
        Assert.Empty(sent);
        Assert.Equal(namedAs == "rule" ? 1 : 0, interceptor.TotalBlocked);
    }

    [Fact]
    public void ADatagramAfterItsFlowWasNamed_StillWaitsBehindTheHeldFirstOne()
    {
        var flows = new FlowTracker();
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        long now = 0;
        interceptor.HoldFirstPackets(() => now);
        int sent = 0;
        PacketBatchSender send = (_, addrs) => sent += addrs.Length;

        var flow = new FlowKey(TransportProtocol.Udp, Pc, 50123, Server, 3478);
        var datagram = WinDivertInterceptorTests.Ipv4Udp(Pc, 50123, Server, 3478, new byte[100]);
        var outbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };
        Assert.False(interceptor.ProcessNetworkPacket(datagram, outbound));

        // The flow layer names it before the hold lets the first one go.
        flows.RegisterFlow(flow, 4242, "game", @"C:\Games\game.exe");
        Assert.False(interceptor.ProcessNetworkPacket(datagram, outbound));
        Assert.Equal(0, sent);
        Assert.Equal(1, interceptor.ReleaseHeld(send));
        Assert.Equal(2, sent);
        Assert.True(interceptor.ProcessNetworkPacket(datagram, outbound));
    }

    /// <summary>An outgoing SYN, which the packet builder otherwise marks as data.</summary>
    private static byte[] Syn(ushort localPort)
    {
        var packet = WinDivertInterceptorTests.Ipv4Tcp(Pc, localPort, Server, 443, 0);
        packet[20 + 13] = 0x02;
        return packet;
    }

    /// <summary>The socket layer's report of a connect() by this test's own process, so it's named for real.</summary>
    private static WinDivertAddress Connect(ushort localPort) => new()
    {
        Layer = WinDivert.Layer.Socket,
        Event = WinDivert.Event.SocketConnect,
        Timestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
        Socket = new WinDivertDataSocket
        {
            ProcessId = (uint)Environment.ProcessId,
            LocalAddr = IPv6Addr.Parse("::ffff:" + Pc),
            LocalPort = localPort,
            RemoteAddr = IPv6Addr.Parse("::ffff:" + Server),
            RemotePort = 443,
            Protocol = 6
        }
    };

    /// <summary>What Windows' NAT sends for WSL or a VM: new flows no socket here owns, none of them due yet.</summary>
    private static void Flood(WinDivertInterceptor interceptor, int flows)
    {
        var outbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };
        for (int i = 0; i < flows; i++)
            interceptor.ProcessNetworkPacket(
                WinDivertInterceptorTests.Ipv4Udp(Pc, (ushort)(30_000 + i), Server, 47000, new byte[40]), outbound);
    }

    [Fact]
    public void UnderANatFlood_ABlockedAppsSyn_IsDroppedOnItsConnectReport_WithNoTableRead()
    {
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule
        {
            ProcessName = System.Diagnostics.Process.GetCurrentProcess().ProcessName,
            Action = RuleAction.Block
        });
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        using var interceptor = new WinDivertInterceptor(new FlowTracker(), new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        long now = 0;
        interceptor.HoldFirstPackets(() => now);
        var outbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };

        // The flood fills the hold, so a SYN nothing has named goes straight out.
        Flood(interceptor, FirstPacketHold.MaxPackets);
        Assert.True(interceptor.ProcessNetworkPacket(Syn(50200), outbound));

        // With the connect() reported, the next one is judged as it arrives. Nothing here reads
        // the socket tables: that's the first-packet thread's job, and it isn't running.
        interceptor.HandleFlowEvent(Connect(50201));
        Assert.False(interceptor.ProcessNetworkPacket(Syn(50201), outbound));
        Assert.Equal(1, interceptor.TotalBlocked);
    }

    [Fact]
    public void AnAllowedAppsHeldSyn_GoesWhenItsConnectReportLands_AheadOfTheFloodsWait()
    {
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        using var interceptor = new WinDivertInterceptor(new FlowTracker(), new ProcessRateLimiter(), new RuleEngine(),
            monitor, new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        long now = 0;
        interceptor.HoldFirstPackets(() => now);
        var sent = new List<int>();
        PacketBatchSender send = (_, addrs) => sent.Add(addrs.Length);
        var outbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };

        Flood(interceptor, 100);
        // The SYN can beat its report, which comes from another thread.
        Assert.False(interceptor.ProcessNetworkPacket(Syn(50202), outbound));
        interceptor.HandleFlowEvent(Connect(50202));

        Assert.Equal(1, interceptor.ReleaseHeld(send));
        Assert.Equal([1], sent);
    }

    [Fact]
    public void AThousandUnknownFlowsASecond_ReadTheSocketTablesAtMostFourTimes()
    {
        long now = 0;
        var hold = new FirstPacketHold(() => now);
        var gone = new List<FirstPacketHold.Held>();
        int reads = 0;
        for (int i = 0; i < 1000; i++, now++)
        {
            var key = new FlowKey(TransportProtocol.Udp, Pc, (ushort)(20_000 + i), Server, 53);
            Assert.True(hold.TryHold(key, new byte[60], default, opensFlow: true));
            hold.TakeReleasable(_ => false, gone);
            if (hold.TakeReadDue())
            {
                reads++;
                hold.ReadNamed(false);
            }
        }

        Assert.InRange(reads, 1, 4);
        // Each went once its wait was up, and its flow isn't held again.
        Assert.Equal(950, gone.Count);
        Assert.False(hold.TryHold(gone[0].Key, new byte[60], default, opensFlow: true));
    }

    [Fact]
    public void ADatagramTheFlowLayerNamed_SpendsNoRead_SoTheAppsSynRightAfterGetsOneInItsWait()
    {
        long now = 1_000;
        var hold = new FirstPacketHold(() => now);
        var gone = new List<FirstPacketHold.Held>();
        var datagram = new FlowKey(TransportProtocol.Udp, Pc, 50123, Server, 47811);
        var syn = new FlowKey(TransportProtocol.Tcp, Pc, 50124, Server, 47812);

        // The interceptor's loop: let go what's named, then read the tables if a read is due.
        Assert.True(hold.TryHold(datagram, new byte[60], default, opensFlow: true));
        Assert.Equal(1, hold.TakeReleasable(key => key == datagram, gone));
        if (hold.TakeReadDue())
            hold.ReadNamed(false);

        // The same app's SYN 140 ms later: only a table read names a TCP flow before it's set up.
        now += 140;
        Assert.True(hold.TryHold(syn, new byte[60], default, opensFlow: true));
        Assert.True(hold.TakeReadDue());
    }
}
