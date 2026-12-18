using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using SharpDivert;
using Xunit;

namespace OpenNetLimit.Tests;

public class WinDivertInterceptorTests
{
    [Fact]
    public void FlowLayer_IsOpenedAsPassiveObserver()
    {
        // WinDivertOpen returns ERROR_INVALID_PARAMETER (87) for the Flow layer unless
        // both Sniff and RecvOnly are set, which kept the engine from ever starting.
        Assert.Equal(WinDivert.Flag.Sniff | WinDivert.Flag.RecvOnly, WinDivertInterceptor.FlowLayerFlags);
    }

    [Fact]
    public void NetworkLayer_DivertsPacketsSoTheyCanBeShaped()
    {
        Assert.False(WinDivertInterceptor.NetworkLayerFlags.HasFlag(WinDivert.Flag.Sniff));
        Assert.False(WinDivertInterceptor.NetworkLayerFlags.HasFlag(WinDivert.Flag.RecvOnly));
    }

    [Fact]
    public void NetworkLayer_QueuesAsManyPacketsAsTheDriverAllows()
    {
        // With the default 4096-packet, 4 MB queue the driver dropped packets whenever a burst
        // arrived faster than the packet loop drained it: about half of a 12,000-datagram
        // loopback burst was lost and fast downloads stalled. At the maximum none were lost.
        Assert.Equal(WinDivert.QueueLengthMax, WinDivertInterceptor.NetworkQueueLength);
        Assert.Equal(WinDivert.QueueSizeMax, WinDivertInterceptor.NetworkQueueBytes);
    }

    [Fact]
    public void ForwardLayer_DivertsPacketsSoTheyCanBeShaped()
    {
        Assert.False(WinDivertInterceptor.ForwardLayerFlags.HasFlag(WinDivert.Flag.Sniff));
        Assert.False(WinDivertInterceptor.ForwardLayerFlags.HasFlag(WinDivert.Flag.RecvOnly));
    }

    // Packets no program owns. Windows' NAT hands what it translates for WSL and Hyper-V's
    // Default Switch back to the network layer, where no socket owns it; what the PC routes
    // without NAT only crosses the forward layer; and nothing here can read ICMP or fragments.
    // All of it went past the whole-PC limit uncounted.
    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Vm = IPAddress.Parse("172.20.0.2");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");

    private static ProcessRateLimiter LimiterWithThePcLimitUsedUp(bool includeLan = false)
    {
        var limiter = new ProcessRateLimiter(() => 0);
        limiter.SetPcLimit(new WholePcLimit
        {
            DownloadBytesPerSecond = 10_000,
            UploadBytesPerSecond = 10_000,
            IncludeLan = includeLan
        });
        // A new bucket starts full at 64 KB.
        Assert.True(limiter.TryReserveWholePc(65_536, isUpload: false, PacketScheduler.MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(65_536, isUpload: true, PacketScheduler.MaxDelay, out _));
        return limiter;
    }

    private static WinDivertInterceptor NewInterceptor(ProcessRateLimiter limiter, TrafficMonitor monitor) =>
        new(new FlowTracker(), limiter, new RuleEngine(), monitor, new DriverPreflightTests.FakeDriverService(),
            new FakeServiceHosts());

    private static TrafficMonitor NewMonitor() => new(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);

    private static WinDivertAddress Network(bool outbound) => new() { Layer = WinDivert.Layer.Network, Outbound = outbound };

    private static WinDivertAddress Forwarded() => new() { Layer = WinDivert.Layer.NetworkForward };

    [Fact]
    public void APacketNoProgramOwns_WaitsForTheWholePcLimit()
    {
        using var monitor = NewMonitor();
        using var interceptor = NewInterceptor(LimiterWithThePcLimitUsedUp(), monitor);

        // A WSL download as Windows' NAT hands it back on the way in, and its upload on the way out.
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, 50123, 1000), Network(outbound: false)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(Pc, 50123, Server, 443, 1000), Network(outbound: true)));

        Assert.Equal(2, interceptor.TotalDelayed);
        // No app gets it on its row.
        Assert.Empty(monitor.GetAllProcesses());
    }

    [Fact]
    public void APacketNoProgramOwns_LeavesLookupsAcksAndTheLocalNetworkFree()
    {
        using var monitor = NewMonitor();
        using var interceptor = NewInterceptor(LimiterWithThePcLimitUsedUp(includeLan: true), monitor);

        // A VM's lookup, as Windows' own are.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(IPAddress.Parse("1.1.1.1"), 53, Pc, 51000, new byte[100]),
            Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, 50123, 0), Network(outbound: false)));
        // Even with the local network included: a VM's packets cross between the PC and the VM
        // as well, and chatter on the local network nobody takes shouldn't use the limit up.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(IPAddress.Parse("192.168.1.50"), 445, Pc, 50124, 1000),
            Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Vm, 40000, 1000), Network(outbound: true)));

        Assert.Equal(0, interceptor.TotalDelayed);
    }

    [Fact]
    public void APacketNothingCanRead_CountsBySize_ButNotAVpnsCarrierOrIcmp()
    {
        using var monitor = NewMonitor();
        using var interceptor = NewInterceptor(LimiterWithThePcLimitUsedUp(), monitor);
        var fragment = Ipv4(Server, Pc, 17, new byte[1000]);
        BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(6), 185);

        Assert.False(interceptor.ProcessNetworkPacket(fragment, Network(outbound: false)));
        // What a VPN's ESP carries counts inside its tunnel instead.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4(Server, Pc, 50, new byte[1000]), Network(outbound: false)));
        // Path MTU and unreachable messages are never held up.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4(Server, Pc, 1, new byte[1000]), Network(outbound: false)));

        Assert.Equal(1, interceptor.TotalDelayed);
    }

    [Fact]
    public void ARoutedPacket_CountsTowardTheWholePcLimit_ByWhereItsFarEndIs()
    {
        using var monitor = NewMonitor();
        using var interceptor = NewInterceptor(LimiterWithThePcLimitUsedUp(includeLan: true), monitor);

        Assert.False(interceptor.ProcessForwardPacket(Ipv4Tcp(Server, 443, Vm, 40000, 1000), Forwarded()));
        Assert.False(interceptor.ProcessForwardPacket(Ipv4Tcp(Vm, 40000, Server, 443, 1000), Forwarded()));
        // A VPN inside the VM sends ESP nothing else here sees, so its carrier is what counts.
        Assert.False(interceptor.ProcessForwardPacket(Ipv4(Server, Vm, 50, new byte[1000]), Forwarded()));
        Assert.Equal(3, interceptor.TotalDelayed);

        // The VM's lookups, its ACKs and what it says to the local network go straight through.
        Assert.True(interceptor.ProcessForwardPacket(Ipv4Udp(IPAddress.Parse("1.1.1.1"), 53, Vm, 40001, new byte[100]),
            Forwarded()));
        Assert.True(interceptor.ProcessForwardPacket(Ipv4Tcp(Server, 443, Vm, 40000, 0), Forwarded()));
        Assert.True(interceptor.ProcessForwardPacket(Ipv4Tcp(IPAddress.Parse("192.168.1.50"), 445, Vm, 40002, 1000),
            Forwarded()));
        Assert.True(interceptor.ProcessForwardPacket(Ipv4(Server, Vm, 1, new byte[1000]), Forwarded()));
        Assert.Equal(3, interceptor.TotalDelayed);
    }

    private static readonly IPAddress RasServer = IPAddress.Parse("198.51.100.20");

    [Fact]
    public void AServiceHostCarryingAWindowsVpn_LeavesWhatGoesToItsServerOutOfTheWholePcLimit()
    {
        using var monitor = NewMonitor();
        var flows = new FlowTracker();
        var hosts = new FakeServiceHosts();
        // Under 3.5 GB of RAM Windows hosts SSTP in one svchost with BITS. No process has these IDs.
        const uint grouped = 0x7FFF_FF00;
        const uint app = 0x7FFF_FF04;
        hosts.Set(grouped, "BITS", "SstpSvc", "RasMan");
        var svchost = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50123, RasServer, 443), grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50124, Server, 443), grouped, "svchost", svchost);
        // IKEv2 and L2TP behind NAT send their IPsec as the kernel's UDP.
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 4500, RasServer, 4500), SocketOwners.SystemProcessId,
            "System", null);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50125, RasServer, 443), app, "chrome",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe");
        var adapters = new TunnelAdapters(() => [], () => [RasServer], () => 0, work => work());
        adapters.SideOf(0);
        using var interceptor = new WinDivertInterceptor(flows, LimiterWithThePcLimitUsedUp(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), hosts, adapters);

        // The VPN's PPP link counts what it carries, so its encrypted side doesn't count again.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Pc, 50123, RasServer, 443, 1000), Network(outbound: true)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(RasServer, 443, Pc, 50123, 1000), Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 4500, RasServer, 4500, new byte[1000]),
            Network(outbound: true)));
        Assert.Equal(0, interceptor.TotalDelayed);

        // BITS in the same svchost still counts, and so does an app that talks to that address.
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, 50124, 1000), Network(outbound: false)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(RasServer, 443, Pc, 50125, 1000), Network(outbound: false)));
        Assert.Equal(2, interceptor.TotalDelayed);
    }

    private static readonly IPAddress TeredoServer = IPAddress.Parse("65.54.227.120");
    private static readonly IPAddress IpHttpsServer = IPAddress.Parse("198.51.100.44");

    [Fact]
    public void AServiceHostRunningIpHelper_LeavesWhatGoesToTheTransitionServersOutOfTheWholePcLimit()
    {
        using var monitor = NewMonitor();
        var flows = new FlowTracker();
        var hosts = new FakeServiceHosts();
        // Under 3.5 GB of RAM Windows hosts IP Helper in one svchost with the Task Scheduler and
        // BITS. No process has these IDs.
        const uint grouped = 0x7FFF_FF00;
        const uint app = 0x7FFF_FF04;
        hosts.Set(grouped, "Schedule", "iphlpsvc", "BITS");
        var svchost = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 50200, TeredoServer, 3544), grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 50201, IPAddress.Parse("65.54.227.121"), 3544),
            grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50202, IpHttpsServer, 443), grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50203, IpHttpsServer, 443), SocketOwners.SystemProcessId,
            "System", null);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50204, Server, 443), grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50205, IpHttpsServer, 443), app, "chrome",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe");
        var teredo = new TunnelAdapters.Adapter(70, 131, "Teredo Tunneling Pseudo-Interface",
            [IPAddress.Parse("2001:0:4136:e378:8000:63bf:3fff:fdd2")]);
        var adapters = new TunnelAdapters(() => [teredo], () => [], () => [IpHttpsServer], () => 0, work => work());
        adapters.SideOf(0);
        using var interceptor = new WinDivertInterceptor(flows, LimiterWithThePcLimitUsedUp(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), hosts, adapters);

        // What crosses Teredo and IP-HTTPS counts on their interfaces, so what carries it to their
        // servers doesn't count again.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 50200, TeredoServer, 3544, new byte[1000]),
            Network(outbound: true)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(TeredoServer, 3544, Pc, 50200, new byte[1000]),
            Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(IPAddress.Parse("65.54.227.121"), 3544, Pc, 50201,
            new byte[1000]), Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Pc, 50202, IpHttpsServer, 443, 1000), Network(outbound: true)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(IpHttpsServer, 443, Pc, 50202, 1000), Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(IpHttpsServer, 443, Pc, 50203, 1000), Network(outbound: false)));
        Assert.Equal(0, interceptor.TotalDelayed);

        // The Task Scheduler and BITS in the same svchost still count, and so does an app that
        // talks to that server.
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, 50204, 1000), Network(outbound: false)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(IpHttpsServer, 443, Pc, 50205, 1000), Network(outbound: false)));
        Assert.Equal(2, interceptor.TotalDelayed);
    }

    [Fact]
    public void TeredoThroughARelay_StaysOutOfTheWholePcLimit_ByTheTeredoClientsPort()
    {
        using var monitor = NewMonitor();
        var flows = new FlowTracker();
        var hosts = new FakeServiceHosts();
        // IP Helper grouped with the Task Scheduler and BITS, as under 3.5 GB of RAM. No process
        // has this ID.
        const uint grouped = 0x7FFF_FF00;
        hosts.Set(grouped, "Schedule", "iphlpsvc", "BITS");
        var svchost = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        const ushort teredoPort = 61964;
        var relay = IPAddress.Parse("203.0.113.80");
        var peer = IPAddress.Parse("198.51.100.90");
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, teredoPort, relay, 3544), grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, teredoPort, peer, 51413), SocketOwners.SystemProcessId,
            "System", null);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 50300, relay, 3544), grouped, "svchost", svchost);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, teredoPort, Server, 443), grouped, "svchost", svchost);
        var teredo = new TunnelAdapters.Adapter(70, 131, "Teredo Tunneling Pseudo-Interface",
            [IPAddress.Parse("2001:0:4136:e378:8000:63bf:3fff:fdd2")]);
        var adapters = new TunnelAdapters(() => [teredo], () => [], () => [], () => teredoPort, () => 0, work => work());
        adapters.SideOf(0);
        using var interceptor = new WinDivertInterceptor(flows, LimiterWithThePcLimitUsedUp(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), hosts, adapters);

        // Teredo's data goes to relays and peers anywhere, not its server, from the client's port.
        // What crosses the tunnel counts on its interface, so what carries it doesn't count again.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, teredoPort, relay, 3544, new byte[1000]),
            Network(outbound: true)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(relay, 3544, Pc, teredoPort, new byte[1000]),
            Network(outbound: false)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(peer, 51413, Pc, teredoPort, new byte[1000]),
            Network(outbound: false)));
        Assert.Equal(0, interceptor.TotalDelayed);

        // The svchost's UDP from another port, and TCP on the same number, still count.
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 50300, relay, 3544, new byte[1000]),
            Network(outbound: true)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, teredoPort, 1000), Network(outbound: false)));
        Assert.Equal(2, interceptor.TotalDelayed);
    }

    [Fact]
    public void AKernelFlowOnALookupPort_CountsOnceItCarriesMoreThanLookups()
    {
        using var monitor = NewMonitor();
        var flows = new FlowTracker();
        // Kernel WireGuard moved to port 53, past a firewall that only lets lookups out.
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 51820, Server, 53), SocketOwners.SystemProcessId,
            "System", null);
        using var interceptor = NewInterceptor(flows, LimiterWithThePcLimitUsedUp(), monitor);

        // A packet a lookup's size goes through, and a full one counts.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 51820, Server, 53, new byte[100]), Network(outbound: true)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 51820, Server, 53, new byte[1300]), Network(outbound: true)));
        // From then on its keepalives and ACKs count too, both ways.
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 51820, Server, 53, new byte[32]), Network(outbound: true)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Server, 53, Pc, 51820, new byte[100]), Network(outbound: false)));

        // The same for one no program owns, as a VM's tunnel would be.
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 40000, Server, 123, new byte[1300]), Network(outbound: true)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 40000, Server, 123, new byte[48]), Network(outbound: true)));

        // A lookup on a flow of its own still goes straight through.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 51000, IPAddress.Parse("1.1.1.1"), 53, new byte[100]),
            Network(outbound: true)));
    }

    private static WinDivertInterceptor NewInterceptor(FlowTracker flows, ProcessRateLimiter limiter,
        TrafficMonitor monitor) =>
        new(flows, limiter, new RuleEngine(), monitor, new DriverPreflightTests.FakeDriverService(),
            new FakeServiceHosts());

    [Fact]
    public void ARoutedPacket_WithNoWholePcLimit_GoesStraightThrough()
    {
        using var monitor = NewMonitor();
        using var interceptor = NewInterceptor(new ProcessRateLimiter(() => 0), monitor);

        Assert.True(interceptor.ProcessForwardPacket(Ipv4Tcp(Server, 443, Vm, 40000, 1000), Forwarded()));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, 50123, 1000), Network(outbound: false)));
    }

    [Theory]
    [InlineData("::ffff:192.168.1.27", "192.168.1.27")]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1")]
    [InlineData("::ffff:104.20.23.154", "104.20.23.154")]
    [InlineData("::1", "::1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("fe80::1234:5678:9abc:def0", "fe80::1234:5678:9abc:def0")]
    public void FlowAddress_MatchesWinDivertsOwnParser(string native, string expected)
    {
        // IPv6Addr.Parse runs WinDivert's native parser, so it produces exactly the
        // host-byte-order layout the Flow layer reports.
        var addr = IPv6Addr.Parse(native);

        Assert.Equal(IPAddress.Parse(expected), FlowAddress.ToIPAddress(addr));
    }

    [Fact]
    public void FlowAddress_UnmapsIPv4SoItEqualsPacketHeaderAddress()
    {
        var ip = FlowAddress.ToIPAddress(IPv6Addr.Parse("::ffff:10.0.0.5"));

        Assert.Equal(AddressFamily.InterNetwork, ip.AddressFamily);
    }

    [Theory]
    [InlineData((byte)6, TransportProtocol.Tcp)]
    [InlineData((byte)17, TransportProtocol.Udp)]
    [InlineData((byte)1, TransportProtocol.Other)]
    public void FlowAddress_MapsProtocolNumbers(byte number, TransportProtocol expected)
    {
        Assert.Equal(expected, FlowAddress.ToProtocol(number));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ipv4Packets_AreAttributedToTheFlowOwner(bool outbound)
    {
        var tracker = new FlowTracker();
        var flow = new WinDivertDataFlow
        {
            ProcessId = 4242,
            Protocol = 6,
            LocalAddr = IPv6Addr.Parse("::ffff:192.168.1.27"),
            LocalPort = 50123,
            RemoteAddr = IPv6Addr.Parse("::ffff:104.20.23.154"),
            RemotePort = 443
        };
        tracker.RegisterFlow(FlowAddress.ToFlowKey(flow), flow.ProcessId, "browser", null);

        var local = IPAddress.Parse("192.168.1.27");
        var remote = IPAddress.Parse("104.20.23.154");
        var packet = outbound
            ? Ipv4Tcp(local, 50123, remote, 443, 100)
            : Ipv4Tcp(remote, 443, local, 50123, 100);
        var parsed = WinDivertInterceptor.ParsePacket(packet);

        Assert.NotNull(parsed);
        Assert.Equal(100, parsed.Value.payloadLength);
        Assert.Equal((uint)4242, tracker.LookupProcessId(parsed.Value.flowKey));
    }

    [Theory]
    [InlineData(0x10, false)] // ACK
    [InlineData(0x02, false)] // SYN
    [InlineData(0x18, false)] // PSH ACK
    [InlineData(0x11, true)]  // FIN ACK
    [InlineData(0x14, true)]  // RST ACK
    [InlineData(0x04, true)]  // RST
    public void TcpFinAndRst_AreMarkedAsClosingTheFlow(byte flags, bool closes)
    {
        var packet = Ipv4Tcp(IPAddress.Parse("192.168.1.27"), 50123, IPAddress.Parse("104.20.23.154"), 443, 0);
        packet[20 + 13] = flags;

        var parsed = WinDivertInterceptor.ParsePacket(packet);

        Assert.NotNull(parsed);
        Assert.Equal(0, parsed.Value.payloadLength);
        Assert.Equal(closes, parsed.Value.closesFlow);
    }

    [Fact]
    public void UdpPackets_NeverCloseAFlow()
    {
        var packet = Ipv4Udp(IPAddress.Parse("192.168.1.27"), 50000, IPAddress.Parse("8.8.8.8"), 53, new byte[] { 0x05 });

        Assert.False(WinDivertInterceptor.ParsePacket(packet)!.Value.closesFlow);
    }

    [Fact]
    public void Ipv6Packets_AreAttributedToTheFlowOwner()
    {
        var tracker = new FlowTracker();
        var flow = new WinDivertDataFlow
        {
            ProcessId = 777,
            Protocol = 6,
            LocalAddr = IPv6Addr.Parse("2001:db8::10"),
            LocalPort = 61000,
            RemoteAddr = IPv6Addr.Parse("2001:db8:1::20"),
            RemotePort = 80
        };
        tracker.RegisterFlow(FlowAddress.ToFlowKey(flow), flow.ProcessId, "curl", null);

        var packet = Ipv6Tcp(IPAddress.Parse("2001:db8:1::20"), 80, IPAddress.Parse("2001:db8::10"), 61000, 32);
        var parsed = WinDivertInterceptor.ParsePacket(packet);

        Assert.NotNull(parsed);
        Assert.Equal((uint)777, tracker.LookupProcessId(parsed.Value.flowKey));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(87)]
    [InlineData(433)]
    [InlineData(577)]
    [InlineData(1275)]
    public void OpenFailure_ExplainsKnownWindowsErrors(int code)
    {
        Assert.NotEqual(WinDivertOpenException.DescribeError(-1), WinDivertOpenException.DescribeError(code));
    }

    [Fact]
    public void OpenFailure_MessageNamesLayerFlagsAndCode()
    {
        var ex = new WinDivertOpenException(WinDivert.Layer.Flow, WinDivert.Flag.Sniff, 87, "The parameter is incorrect.");

        Assert.Contains("Flow", ex.Message);
        Assert.Contains("Sniff", ex.Message);
        Assert.Contains("87", ex.Message);
        Assert.Equal(87, ex.NativeErrorCode);
    }

    [Fact]
    public void OpenFailureWithAFoundCause_GivesThatCauseInsteadOfTheGeneralOne()
    {
        const string found = "The shared WinDivert driver service points at C:\\Old\\WinDivert64.sys, which no longer exists.";
        var inner = new InvalidOperationException("from the driver");
        var ex = new WinDivertOpenException(WinDivert.Layer.Flow, WinDivert.Flag.Sniff | WinDivert.Flag.RecvOnly, 2,
            "The system cannot find the file specified.", inner);

        var detailed = ex.WithDetail(found);

        Assert.Equal(found, detailed.Reason);
        Assert.Contains(found, detailed.Message);
        Assert.DoesNotContain(WinDivertOpenException.DescribeError(2), detailed.Message);
        Assert.Equal(2, detailed.NativeErrorCode);
        Assert.Equal(WinDivert.Layer.Flow, detailed.Layer);
        Assert.Equal(WinDivert.Flag.Sniff | WinDivert.Flag.RecvOnly, detailed.Flags);
        Assert.Equal("The system cannot find the file specified.", detailed.NativeMessage);
        Assert.Same(inner, detailed.InnerException);
    }

    [Fact]
    public void DriverFolder_IsWhereTheLoadedWinDivertDllIs()
    {
        const string native = @"C:\Program Files\OpenNetLimit\runtimes\win-x64\native";
        string[] modules =
        [
            @"C:\Program Files\OpenNetLimit\OpenNetLimit.Service.exe",
            @"C:\Windows\System32\ntdll.dll",
            native + @"\WINDIVERT.DLL"
        ];

        Assert.Equal(native, WinDivertInterceptor.DriverFolder(modules));
    }

    [Fact]
    public void DriverFolder_WithoutWinDivertLoaded_IsTheAppFolder()
    {
        Assert.Equal(AppContext.BaseDirectory, WinDivertInterceptor.DriverFolder([@"C:\Windows\System32\ntdll.dll"]));
    }

    [Fact]
    public void AnAnswerToALookupThisPcSent_IsCached()
    {
        var cache = new DnsDomainCache();
        var answer = IPAddress.Parse("93.184.216.34");
        var query = WinDivertInterceptor.ParsePacket(Ipv4Udp(IPAddress.Parse("192.168.1.27"), 51000,
            IPAddress.Parse("1.1.1.1"), 53, DnsDomainTests.Query(0x3412, "example.com")))!.Value;
        var reply = WinDivertInterceptor.ParsePacket(Ipv4Udp(IPAddress.Parse("1.1.1.1"), 53,
            IPAddress.Parse("192.168.1.27"), 51000, DnsDomainTests.BuildDnsResponse("example.com", answer)))!.Value;

        Assert.False(WinDivertInterceptor.TryCacheDnsResponse(cache, query.flowKey, isOutbound: true, query.payloadData.Span));
        Assert.True(WinDivertInterceptor.TryCacheDnsResponse(cache, reply.flowKey, isOutbound: false, reply.payloadData.Span));
        Assert.Equal("example.com", cache.LookupDomain(answer));
    }

    [Fact]
    public void AnAnswerNobodyAskedFor_IsNotCached()
    {
        // Anyone who can get a UDP packet from port 53 to this PC could tie any address to any
        // name, and with it steer a domain rule.
        var cache = new DnsDomainCache();
        var reply = WinDivertInterceptor.ParsePacket(Ipv4Udp(IPAddress.Parse("1.1.1.1"), 53,
            IPAddress.Parse("192.168.1.27"), 51000,
            DnsDomainTests.BuildDnsResponse("example.com", IPAddress.Parse("93.184.216.34"))))!.Value;

        Assert.False(WinDivertInterceptor.TryCacheDnsResponse(cache, reply.flowKey, isOutbound: false, reply.payloadData.Span));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void OutboundDnsQuery_IsNotParsedAsAResponse()
    {
        var cache = new DnsDomainCache();
        var packet = Ipv4Udp(IPAddress.Parse("192.168.1.27"), 51000, IPAddress.Parse("1.1.1.1"), 53,
            DnsDomainTests.BuildDnsResponse("example.com", IPAddress.Parse("93.184.216.34")));
        var parsed = WinDivertInterceptor.ParsePacket(packet)!.Value;

        Assert.False(WinDivertInterceptor.TryCacheDnsResponse(cache, parsed.flowKey, isOutbound: true, parsed.payloadData.Span));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void InboundUdpFromOtherPorts_IsNotParsedAsDns()
    {
        var cache = new DnsDomainCache();
        var packet = Ipv4Udp(IPAddress.Parse("1.1.1.1"), 5353, IPAddress.Parse("192.168.1.27"), 53,
            DnsDomainTests.BuildDnsResponse("example.com", IPAddress.Parse("93.184.216.34")));
        var parsed = WinDivertInterceptor.ParsePacket(packet)!.Value;

        Assert.False(WinDivertInterceptor.TryCacheDnsResponse(cache, parsed.flowKey, isOutbound: false, parsed.payloadData.Span));
    }

    [Fact]
    public void PacketEndpoints_PutTheRemoteSideFirstForInboundPackets()
    {
        var local = IPAddress.Parse("192.168.1.27");
        var remote = IPAddress.Parse("104.20.23.154");
        var inbound = WinDivertInterceptor.ParsePacket(Ipv4Tcp(remote, 443, local, 50123, 10))!.Value.flowKey;
        var outbound = WinDivertInterceptor.ParsePacket(Ipv4Tcp(local, 50123, remote, 443, 10))!.Value.flowKey;

        var fromInbound = WinDivertInterceptor.PacketEndpoints.From(inbound, isOutbound: false);
        var fromOutbound = WinDivertInterceptor.PacketEndpoints.From(outbound, isOutbound: true);

        Assert.Equal(fromOutbound, fromInbound);
        Assert.Equal(remote, fromInbound.RemoteAddress);
        Assert.Equal(443, fromInbound.RemotePort);
        Assert.Equal(local, fromInbound.LocalAddress);
        Assert.Equal(50123, fromInbound.LocalPort);
    }

    internal static byte[] Ipv4Tcp(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, int payload) =>
        Ipv4(src, dst, 6, Tcp(srcPort, dstPort, payload));

    internal static byte[] Ipv4Udp(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, byte[] payload) =>
        Ipv4(src, dst, 17, Udp(srcPort, dstPort, payload));

    private static byte[] Ipv6Tcp(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, int payload)
    {
        var transport = Tcp(srcPort, dstPort, payload);
        var packet = new byte[40 + transport.Length];
        packet[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)transport.Length);
        packet[6] = 6;
        packet[7] = 64;
        src.GetAddressBytes().CopyTo(packet, 8);
        dst.GetAddressBytes().CopyTo(packet, 24);
        transport.CopyTo(packet, 40);
        return packet;
    }

    private static byte[] Ipv4(IPAddress src, IPAddress dst, byte protocol, byte[] transport)
    {
        var packet = new byte[20 + transport.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = protocol;
        src.GetAddressBytes().CopyTo(packet, 12);
        dst.GetAddressBytes().CopyTo(packet, 16);
        transport.CopyTo(packet, 20);
        return packet;
    }

    private static byte[] Tcp(ushort srcPort, ushort dstPort, int payload)
    {
        var segment = new byte[20 + payload];
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(0), srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), dstPort);
        segment[12] = 0x50;
        segment[13] = 0x18;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(14), 65535);
        return segment;
    }

    private static byte[] Udp(ushort srcPort, ushort dstPort, byte[] payload)
    {
        var datagram = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0), srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
        payload.CopyTo(datagram, 8);
        return datagram;
    }

    [Fact]
    public void BatchConstants_AreWithinWinDivertBatchMax()
    {
        Assert.InRange(WinDivertInterceptor.NetworkBatchSize, 16, WinDivert.BatchMax);
        Assert.InRange(WinDivertInterceptor.FlowBatchSize, 16, WinDivert.BatchMax);
        Assert.True(WinDivertInterceptor.NetworkBufferBytes >= WinDivertInterceptor.NetworkBatchSize * WinDivert.MTUMax);
    }

    [Fact]
    public void SlicePacketLength_SplitsConcatenatedIpv4AndIpv6Packets()
    {
        var p1 = Ipv4Tcp(IPAddress.Parse("10.0.0.1"), 1234, IPAddress.Parse("10.0.0.2"), 443, 100);
        var p2 = Ipv6Tcp(IPAddress.Parse("2001:db8::1"), 5678, IPAddress.Parse("2001:db8::2"), 80, 50);
        var p3 = Ipv4Udp(IPAddress.Parse("10.0.0.1"), 5000, IPAddress.Parse("8.8.8.8"), 53, new byte[24]);

        var combined = new byte[p1.Length + p2.Length + p3.Length];
        p1.CopyTo(combined, 0);
        p2.CopyTo(combined, p1.Length);
        p3.CopyTo(combined, p1.Length + p2.Length);

        Assert.Equal(p1.Length, WinDivertInterceptor.SlicePacketLength(combined));
        Assert.Equal(p2.Length, WinDivertInterceptor.SlicePacketLength(combined.AsSpan(p1.Length)));
        Assert.Equal(p3.Length, WinDivertInterceptor.SlicePacketLength(combined.AsSpan(p1.Length + p2.Length)));
    }

    private static byte[] Concat(params byte[][] packets)
    {
        var buffer = new byte[packets.Sum(p => p.Length)];
        int pos = 0;
        foreach (var p in packets)
        {
            p.CopyTo(buffer, pos);
            pos += p.Length;
        }
        return buffer;
    }

    private static WinDivertAddress[] Numbered(int count)
    {
        var addrs = new WinDivertAddress[count];
        for (int i = 0; i < count; i++)
            addrs[i].Timestamp = i + 1;
        return addrs;
    }

    private static byte[] Packet(ushort srcPort, int payload) =>
        Ipv4Tcp(IPAddress.Parse("10.0.0.1"), srcPort, IPAddress.Parse("10.0.0.2"), 443, payload);

    [Fact]
    public void FilterBatch_APacketWhoseHandlingThrows_IsDroppedAlone()
    {
        // A throw used to end the whole batch: the packets already kept and the ones not yet
        // looked at were all lost.
        var p1 = Packet(1001, 10);
        var p2 = Packet(1002, 25);
        var p3 = Packet(1003, 40);
        var p4 = Packet(1004, 15);
        var buf = Concat(p1, p2, p3, p4);
        var addrs = Numbered(4);
        var errors = new List<Exception>();

        var kept = WinDivertInterceptor.FilterBatch(buf, buf.Length, addrs, 4,
            (_, addr) => addr.Timestamp == 2 ? throw new InvalidOperationException("boom") : true, errors.Add);

        Assert.Single(errors);
        Assert.Equal(new WinDivertInterceptor.KeptPackets(p1.Length + p3.Length + p4.Length, 3, 0, 0), kept);
        Assert.Equal(new long[] { 1, 3, 4 }, addrs.Take(3).Select(a => a.Timestamp).ToArray());
        Assert.True(buf.AsSpan(0, kept.Bytes).SequenceEqual(Concat(p1, p3, p4)));
    }

    [Fact]
    public void FilterBatch_ARemainderItCantSplit_IsSentApartFromTheCleanPackets()
    {
        // Sent in one call with the clean packets, the driver would inject those and then fail on it.
        var p1 = Packet(1001, 10);
        var p2 = Packet(1002, 20);
        byte[] junk = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77];
        var buf = Concat(p1, p2, junk);
        var addrs = Numbered(4);

        var kept = WinDivertInterceptor.FilterBatch(buf, buf.Length, addrs, 4, (_, addr) => addr.Timestamp != 1, _ => { });

        Assert.Equal(new WinDivertInterceptor.KeptPackets(p2.Length, 1, junk.Length, 2), kept);
        Assert.True(buf.AsSpan(0, p2.Length + junk.Length).SequenceEqual(Concat(p2, junk)));
        Assert.Equal(new long[] { 2, 3, 4 }, addrs.Take(3).Select(a => a.Timestamp).ToArray());

        var calls = new List<int>();
        int lost = WinDivertInterceptor.SendKept((_, sent) => calls.Add(sent.Length), buf, addrs, kept, out var error);

        Assert.Equal(new[] { 1, 2 }, calls);
        Assert.Equal(0, lost);
        Assert.Null(error);
    }

    [Fact]
    public void FilterBatch_ALastPacketShorterThanTheBatch_IsNotTakenForAWholePacket()
    {
        var p1 = Packet(1001, 10);
        byte[] trailing = [0xEE, 0xEE];
        var buf = Concat(p1, trailing);
        int handled = 0;

        var kept = WinDivertInterceptor.FilterBatch(buf, buf.Length, Numbered(1), 1, (_, _) => ++handled > 0, _ => { });

        Assert.Equal(0, handled);
        Assert.Equal(new WinDivertInterceptor.KeptPackets(0, 0, buf.Length, 1), kept);
    }

    [Fact]
    public void SendKept_AFailedBatchIsNotRetried_SoNoPacketGoesOutTwice()
    {
        // The driver injects every packet of a batch it can, then fails the call for the one it
        // couldn't. Sending them again one by one put all the others out twice.
        var buf = Concat(Packet(1001, 10), Packet(1002, 20), Packet(1003, 30));
        var addrs = Numbered(3);
        var delivered = new List<long>();
        int calls = 0;

        int lost = WinDivertInterceptor.SendKept((_, sent) =>
        {
            calls++;
            bool rejected = false;
            foreach (var address in sent)
            {
                if (address.Timestamp == 2)
                    rejected = true;
                else
                    delivered.Add(address.Timestamp);
            }
            if (rejected)
                throw new InvalidOperationException("Simulated injection failure");
        }, buf, addrs, new WinDivertInterceptor.KeptPackets(buf.Length, 3, 0, 0), out var error);

        Assert.Equal(1, calls);
        Assert.Equal(new long[] { 1, 3 }, delivered);
        Assert.Equal(1, lost);
        Assert.IsType<InvalidOperationException>(error);
    }

    [Fact]
    public void HandleBatch_SendsItsOwnPacketsBeforeTheOnesItDelayed()
    {
        // A packet delayed by microseconds went to the pacer while the batch was still being
        // worked through, and the pacer sent it before the batch sent the packet ahead of it.
        var buf = Concat(Packet(1001, 10), Packet(1001, 20));
        var addrs = Numbered(2);
        var order = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var scheduler = new PacketScheduler();
        using var delayedSent = new ManualResetEventSlim(false);
        scheduler.SetSender((_, sent) =>
        {
            foreach (var address in sent)
                order.Enqueue(address.Timestamp);
            delayedSent.Set();
        });

        int lost = WinDivertInterceptor.HandleBatch(buf, buf.Length, addrs, 2,
            (packet, addr) =>
            {
                if (addr.Timestamp == 1)
                    return true;
                scheduler.Stage(7, packet.Span, addr, TimeSpan.Zero);
                return false;
            },
            _ => { },
            (_, sent) =>
            {
                // A busy driver takes a while, long enough for the pacer to have sent packet 2.
                Thread.Sleep(100);
                foreach (var address in sent)
                    order.Enqueue(address.Timestamp);
            },
            scheduler, out _);

        Assert.Equal(0, lost);
        Assert.True(delayedSent.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(new long[] { 1, 2 }, order.ToArray());
    }

    [Fact]
    public void HandleBatch_CommitsWhatItDelayed_EvenWhenItThrows()
    {
        var buf = Concat(Packet(1001, 10), Packet(1001, 20));
        var addrs = Numbered(2);
        using var scheduler = new PacketScheduler();
        using var delayedSent = new ManualResetEventSlim(false);
        scheduler.SetSender((_, _) => delayedSent.Set());

        Assert.Throws<InvalidOperationException>(() => WinDivertInterceptor.HandleBatch(buf, buf.Length, addrs, 2,
            (packet, addr) =>
            {
                if (addr.Timestamp == 2)
                    throw new ArgumentException("bad packet");
                scheduler.Stage(7, packet.Span, addr, TimeSpan.Zero);
                return false;
            },
            _ => throw new InvalidOperationException("reporting it failed too"),
            (_, _) => { },
            scheduler, out _));

        Assert.True(delayedSent.Wait(TimeSpan.FromSeconds(2)), "A packet staged before the throw was never sent.");
    }

    [Fact]
    public void FilterBatch_MixedDecisions_CompactsKeptPacketsAndAddressesInPlace()
    {
        var p1 = Ipv4Tcp(IPAddress.Parse("10.0.0.1"), 1001, IPAddress.Parse("10.0.0.2"), 443, 10);
        var p2 = Ipv4Tcp(IPAddress.Parse("10.0.0.1"), 1002, IPAddress.Parse("10.0.0.2"), 443, 25);
        var p3 = Ipv4Tcp(IPAddress.Parse("10.0.0.1"), 1003, IPAddress.Parse("10.0.0.2"), 443, 40);
        var p4 = Ipv4Tcp(IPAddress.Parse("10.0.0.1"), 1004, IPAddress.Parse("10.0.0.2"), 443, 15);

        var buf = new byte[p1.Length + p2.Length + p3.Length + p4.Length];
        int pos = 0;
        foreach (var p in new[] { p1, p2, p3, p4 })
        {
            p.CopyTo(buf, pos);
            pos += p.Length;
        }

        var addrs = new WinDivertAddress[4];
        for (int i = 0; i < 4; i++)
            addrs[i].Timestamp = i + 1;

        // Keep packets 1 and 3, drop/delay packets 2 and 4.
        var kept = WinDivertInterceptor.FilterBatch(buf, buf.Length, addrs, 4,
            (_, addr) => addr.Timestamp is 1 or 3, _ => { });

        Assert.Equal(2, kept.Count);
        Assert.Equal(p1.Length + p3.Length, kept.Bytes);
        Assert.Equal(0, kept.RemainderCount);
        Assert.Equal(1, addrs[0].Timestamp);
        Assert.Equal(3, addrs[1].Timestamp);
        Assert.True(buf.AsSpan(0, p1.Length).SequenceEqual(p1));
        Assert.True(buf.AsSpan(p1.Length, p3.Length).SequenceEqual(p3));
    }

    [Fact]
    public void ParsePacket_Ipv4NonFirstFragment_ReturnsNull()
    {
        var packet = Ipv4Tcp(IPAddress.Parse("10.0.0.1"), 1001, IPAddress.Parse("10.0.0.2"), 443, 20);
        // Set fragment offset to non-zero (offset = 8 bytes -> field = 1)
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), 0x0001);

        Assert.Null(WinDivertInterceptor.ParsePacket(packet));
    }

    [Fact]
    public void ParsePacket_Ipv6WithHopByHopExtensionHeader_ParsesTcp()
    {
        var tcp = Tcp(54321, 443, 30);
        var ext = new byte[8];
        ext[0] = 6; // Next header = TCP
        ext[1] = 0; // Length = (0 + 1) * 8 = 8 bytes
        var packet = new byte[40 + ext.Length + tcp.Length];
        packet[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(ext.Length + tcp.Length));
        packet[6] = 0; // Hop-by-Hop
        packet[7] = 64;
        IPAddress.Parse("2001:db8::1").GetAddressBytes().CopyTo(packet, 8);
        IPAddress.Parse("2001:db8::2").GetAddressBytes().CopyTo(packet, 24);
        ext.CopyTo(packet, 40);
        tcp.CopyTo(packet, 48);

        var parsed = WinDivertInterceptor.ParsePacket(packet);

        Assert.NotNull(parsed);
        Assert.Equal(TransportProtocol.Tcp, parsed.Value.flowKey.Protocol);
        Assert.Equal(54321, parsed.Value.flowKey.LocalPort);
        Assert.Equal(443, parsed.Value.flowKey.RemotePort);
        Assert.Equal(30, parsed.Value.payloadLength);
    }

    [Fact]
    public void ParsePacket_EspPacket_ReturnsNull()
    {
        var esp = Ipv4(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"), 50, new byte[32]);
        Assert.Null(WinDivertInterceptor.ParsePacket(esp));
    }
}
