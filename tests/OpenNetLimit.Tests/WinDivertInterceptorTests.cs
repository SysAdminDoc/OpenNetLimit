using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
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
        Assert.True(limiter.TryReserveWholePc(TokenBucket.MinBurstBytes, isUpload: false, PacketScheduler.MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(TokenBucket.MinBurstBytes, isUpload: true, PacketScheduler.MaxDelay, out _));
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

    [Theory]
    [InlineData("192.168.1.50", RoundTripOutcome.NoDownload)]
    [InlineData("203.0.113.9", RoundTripOutcome.Done)]
    public async Task TheRoundTripCheck_WaitsForADownloadFromTheInternet(string from, RoundTripOutcome outcome)
    {
        var flow = new FlowKey(TransportProtocol.Tcp, Pc, 50123, IPAddress.Parse(from), 443);
        var flows = new FlowTracker();
        flows.RegisterFlow(flow, 4242, "robocopy", null);
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var packet = Segment(flow, outbound: false, 1, 1, payload: 60_000);
        var step = RoundTripStep.WaitingForQuiet;
        var check = new RoundTripCheck(_ => Task.FromResult<long?>(14),
            _ => Task.FromResult(monitor.TakeSnapshot().InternetDownloadBytesPerSecond ?? 0),
            (_, _) =>
            {
                for (int i = 0; i < 10 && step >= RoundTripStep.WaitingForDownload; i++)
                    Assert.True(interceptor.ProcessNetworkPacket(packet, Network(outbound: false)));
                monitor.SampleRates();
                return Task.CompletedTask;
            });

        var report = await check.RunAsync((next, _) => step = next, TestContext.Current.CancellationToken);

        Assert.Equal(outcome, report.Outcome);
        // The app's own speed is all of it, wherever it comes from.
        Assert.True(monitor.TakeSnapshot().TotalDownloadBytesPerSecond > RoundTripCheck.DownloadRuns);
    }

    private sealed record SentReset(bool Outbound, FlowKey From, uint Sequence, uint Acknowledgment);

    /// <summary>Collects the resets the interceptor sends instead, after checking they're whole.</summary>
    private static List<SentReset> CollectResets(WinDivertInterceptor interceptor)
    {
        var sent = new List<SentReset>();
        interceptor.SendReset = (packet, addrs) =>
        {
            int headerLength = packet[0] >> 4 == 4 ? 20 : 40;
            Assert.Equal(headerLength + 20, packet.Length);
            if (headerLength == 20)
                Assert.Equal(0, TcpReset.Checksum(packet[..20], 0));
            Assert.Equal(0, TcpReset.Checksum(packet[(headerLength == 20 ? 12 : 8)..], 6 + 20));
            var parsed = WinDivertInterceptor.ParsePacket(packet.ToArray())!.Value;
            var segment = TcpSegment.Read(packet, parsed.payloadLength);
            Assert.Equal(TcpSegment.Rst | TcpSegment.Ack, segment.Flags);
            sent.Add(new SentReset(addrs[0].Outbound, parsed.flowKey, segment.Sequence, segment.Acknowledgment));
        };
        return sent;
    }

    private static byte[] Segment(FlowKey flow, bool outbound, uint sequence, uint acknowledgment, int payload)
    {
        var (from, fromPort, to, toPort) = outbound
            ? (flow.LocalAddress, flow.LocalPort, flow.RemoteAddress, flow.RemotePort)
            : (flow.RemoteAddress, flow.RemotePort, flow.LocalAddress, flow.LocalPort);
        bool ipv6 = from.AddressFamily == AddressFamily.InterNetworkV6;
        var packet = ipv6 ? Ipv6Tcp(from, fromPort, to, toPort, payload) : Ipv4Tcp(from, fromPort, to, toPort, payload);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(ipv6 ? 44 : 24), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(ipv6 ? 48 : 28), acknowledgment);
        return packet;
    }

    [Theory]
    [InlineData("192.168.1.27", "203.0.113.9")]
    [InlineData("2001:db8:1::27", "2001:db8:2::9")]
    public void ABlockThatStarts_ResetsBothEndsOfTheConnectionsItCovers(string pc, string server)
    {
        var flows = new FlowTracker();
        var rules = new RuleEngine();
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var resets = CollectResets(interceptor);
        var covered = new FlowKey(TransportProtocol.Tcp, IPAddress.Parse(pc), 50123, IPAddress.Parse(server), 443);
        var other = covered with { LocalPort = 50124, RemotePort = 8080 };
        foreach (var flow in new[] { covered, other })
        {
            flows.RegisterFlow(flow, 4242, "game", null);
            Assert.True(interceptor.ProcessNetworkPacket(Segment(flow, outbound: true, 1000, 5000, 100), Network(outbound: true)));
            Assert.True(interceptor.ProcessNetworkPacket(Segment(flow, outbound: false, 5000, 1100, 200), Network(outbound: false)));
        }
        interceptor.CloseBlockedConnections();
        Assert.Empty(resets);

        var block = new BandwidthRule { ProcessName = "game", Action = RuleAction.Block, RemotePortFilter = PortFilter.Parse("443") };
        rules.AddRule(block);
        interceptor.CloseBlockedConnections();

        // Each from where the other end left off, so both take it at once.
        var fromServer = new FlowKey(TransportProtocol.Tcp, covered.RemoteAddress, 443, covered.LocalAddress, 50123);
        Assert.Equal([new SentReset(false, fromServer, 5200, 1100), new SentReset(true, covered, 1100, 5200)], resets);

        // What was still on its way is answered too, once for all that acknowledges the same data.
        resets.Clear();
        Assert.False(interceptor.ProcessNetworkPacket(Segment(covered, outbound: false, 5300, 1100, 500), Network(outbound: false)));
        Assert.False(interceptor.ProcessNetworkPacket(Segment(covered, outbound: false, 5800, 1100, 500), Network(outbound: false)));
        Assert.Equal([new SentReset(false, fromServer, 5300, 1100), new SentReset(true, covered, 1100, 5300)], resets);

        // The connection the rule doesn't match stays up, and taking the rule away closes nothing.
        resets.Clear();
        Assert.True(interceptor.ProcessNetworkPacket(Segment(other, outbound: false, 5200, 1100, 500), Network(outbound: false)));
        rules.RemoveRule(block.Id);
        interceptor.CloseBlockedConnections();
        Assert.Empty(resets);
    }

    [Theory]
    [InlineData("192.168.1.27", "203.0.113.9", "rule")]
    [InlineData("2001:db8:1::27", "2001:db8:2::9", "rule")]
    [InlineData("192.168.1.27", "203.0.113.9", "data cap")]
    [InlineData("192.168.1.27", "203.0.113.9", "Ask mode")]
    public void ABlockedAppsNewConnection_IsRefusedAtOnce_AndNoOtherIs(string pc, string server, string heldBy)
    {
        var flows = new FlowTracker();
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter();
        var gate = new AskGate();
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, limiter, rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts(), gate);
        if (heldBy == "rule")
            rules.AddRule(new BandwidthRule { ProcessName = "game", Action = RuleAction.Block });
        else if (heldBy == "data cap")
            limiter.Block(4242);
        else
            gate.SetEnabled(true);
        var resets = CollectResets(interceptor);
        bool Passes(FlowKey flow, bool outbound)
        {
            flows.RegisterFlow(flow, 4242, "game", @"C:\Games\game.exe");
            var syn = Segment(flow, outbound, uint.MaxValue, 0, payload: 0);
            syn[flow.LocalAddress.AddressFamily == AddressFamily.InterNetworkV6 ? 53 : 33] = 0x02;
            return interceptor.ProcessNetworkPacket(syn, Network(outbound));
        }

        var opened = new FlowKey(TransportProtocol.Tcp, IPAddress.Parse(pc), 50123, IPAddress.Parse(server), 443);
        Assert.False(Passes(opened, outbound: true));

        // What a closed port on the server would answer.
        var refusal = new SentReset(false, new FlowKey(TransportProtocol.Tcp, opened.RemoteAddress, 443, opened.LocalAddress, 50123), 0, 0);
        Assert.Equal(heldBy == "Ask mode" ? [] : [refusal], resets);

        // Someone outside who tries a port of the app's hears nothing.
        resets.Clear();
        Assert.False(Passes(opened with { LocalPort = 8080, RemotePort = 40123 }, outbound: false));
        Assert.Empty(resets);
    }

    [Fact]
    public void WhenAskModeComesOn_AnAppKeepsTheConnectionItHad_AndItsNextOneWaits()
    {
        var flows = new FlowTracker();
        var gate = new AskGate(flows);
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts(), gate);
        var session = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        var next = session with { LocalPort = 50124 };
        flows.RegisterFlow(session, 4242, "remote", @"C:\Tools\remote.exe");

        gate.SetEnabled(true);
        flows.RegisterFlow(next, 4242, "remote", @"C:\Tools\remote.exe");

        Assert.True(interceptor.ProcessNetworkPacket(Segment(session, outbound: false, 5000, 1100, 200), Network(outbound: false)));
        Assert.False(interceptor.ProcessNetworkPacket(Segment(next, outbound: true, 1000, 0, 100), Network(outbound: true)));
        Assert.Equal("remote", Assert.Single(gate.Pending()).ProcessName);
    }

    [Fact]
    public void ClosingOneConnection_LeavesTheAppsOthersOpen()
    {
        var flows = new FlowTracker();
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var resets = CollectResets(interceptor);
        var closedByWindows = new List<FlowKey>();
        interceptor.CloseInWindows = closedByWindows.Add;
        var one = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        var other = one with { LocalPort = 50124 };
        var quiet = one with { LocalPort = 50125 };
        foreach (var flow in new[] { one, other, quiet })
            flows.RegisterFlow(flow, 4242, "game", null);
        Assert.True(interceptor.ProcessNetworkPacket(Segment(one, outbound: false, 5000, 1100, 200), Network(outbound: false)));
        OpenConnection Listed(FlowKey flow) =>
            Assert.Single(WinDivertInterceptor.OpenConnections(flows.GetActiveConnections(), interceptor.DnsCache),
                c => c.LocalPort == flow.LocalPort);

        Assert.True(interceptor.CloseOpenConnection(Listed(one)));
        // Nothing has gone by on this one, so only Windows knows where it is.
        Assert.True(interceptor.CloseOpenConnection(Listed(quiet)));
        Assert.False(interceptor.CloseOpenConnection(new OpenConnection
        {
            ProcessId = 4242, Protocol = "Tcp", LocalAddress = Pc.ToString(), LocalPort = 50126, RemoteAddress = Server.ToString(), RemotePort = 443
        }));

        Assert.Equal([one.LocalPort, one.RemotePort], [resets[1].From.LocalPort, resets[1].From.RemotePort]);
        Assert.Equal(2, resets.Count);
        Assert.Equal([quiet], closedByWindows);
        Assert.False(interceptor.ProcessNetworkPacket(Segment(one, outbound: true, 1100, 5200, 100), Network(outbound: true)));
        Assert.Equal(4, resets.Count);
        Assert.True(interceptor.ProcessNetworkPacket(Segment(other, outbound: true, 1100, 5200, 100), Network(outbound: true)));
        Assert.Equal(4, resets.Count);
    }

    [Fact]
    public void ARule_CountsEachConnectionItDecidesOnce()
    {
        var flows = new FlowTracker();
        var rules = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "game", Action = RuleAction.Block, RemotePortFilter = PortFilter.Parse("443") };
        rules.AddRule(rule);
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var one = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        void Send(FlowKey flow) => interceptor.ProcessNetworkPacket(Segment(flow, outbound: true, 1000, 5000, 100), Network(outbound: true));

        Assert.Null(rules.MatchesOf(rule.Id));
        foreach (var flow in new[] { one, one with { RemotePort = 8080 } })
        {
            flows.RegisterFlow(flow, 4242, "game", null);
            Send(flow);
            Send(flow);
        }
        Assert.Equal(1, rules.MatchesOf(rule.Id)!.Connections);

        // Edited, gone quiet and back, or named again, it's the same rule and the same connection.
        var edited = rule.Clone();
        edited.Name = "No game";
        rules.UpdateRule(edited);
        Send(one);
        flows.EndQuietFlow(one);
        flows.RegisterFlow(one, 4242, "game", null);
        Send(one);
        Assert.Equal(1, rules.MatchesOf(rule.Id)!.Connections);

        // Closed and opened again on the same ports, it's another one.
        flows.UnregisterFlow(one);
        flows.RegisterFlow(one, 4242, "game", null);
        Send(one);
        Assert.Equal(2, rules.MatchesOf(rule.Id)!.Connections);
    }

    [Fact]
    public void ADomainRule_CountsTheConnectionsItsAppOpenedWithoutAName()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        var rules = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "browser", Action = RuleAction.Block, DnsDomainFilter = "*.video.example" };
        rules.AddRule(rule);
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        void Send(FlowKey flow, bool opens)
        {
            var packet = Segment(flow, outbound: true, 1000, 5000, payload: 0);
            if (opens)
                packet[33] = 0x02; // SYN
            interceptor.ProcessNetworkPacket(packet, Network(outbound: true));
        }
        long CountedFor(string app, IPAddress remote, bool opens = true)
        {
            long before = rules.UnnamedOf(rule.Id);
            var flow = new FlowKey(TransportProtocol.Tcp, Pc, 50123, remote, 443);
            flows.RegisterFlow(flow, 4242, app, null);
            Send(flow, opens);
            // The report of a lookup can still come in.
            Assert.Equal(before, rules.UnnamedOf(rule.Id));
            tick += (long)FlowTracker.NamesSettleAfter.TotalMilliseconds;
            Send(flow, opens: false);
            Send(flow, opens: false);
            flows.UnregisterFlow(flow);
            return rules.UnnamedOf(rule.Id) - before;
        }

        Assert.Equal(1, CountedFor("browser", Server));
        Assert.Equal(0, CountedFor("game", Server));
        // A printer on the local network has no name to miss, and one open since before the engine
        // started had its lookup before anyone listened.
        Assert.Equal(0, CountedFor("browser", IPAddress.Parse("192.168.1.40")));
        Assert.Equal(0, CountedFor("browser", Server, opens: false));
        interceptor.DnsCache.RecordMapping(Server, "www.other.example", TimeSpan.FromMinutes(1));
        Assert.Equal(0, CountedFor("browser", Server));
    }

    [Fact]
    public void ADomainRule_HoldsForAConnectionThatOutlivesTheLookup()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "game", Action = RuleAction.Block, DnsDomainFilter = "*.updates.example" });
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var updates = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        bool Passes() => interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, Pc, 50123, 1000), Network(outbound: false));

        interceptor.DnsCache.RecordMapping(Server, "cdn.updates.example", TimeSpan.FromMinutes(1));
        flows.RegisterFlow(updates, 4242, "game", null);
        Assert.False(Passes());

        // The answer's time runs out, and the game goes on downloading.
        interceptor.DnsCache.RecordMapping(Server, "cdn.updates.example", TimeSpan.FromMinutes(-1));
        Assert.False(Passes());

        // The address is looked up again for something else, long after this connection opened.
        tick += (long)FlowTracker.NamesSettleAfter.TotalMilliseconds;
        interceptor.DnsCache.RecordMapping(Server, "www.other.example", TimeSpan.FromMinutes(1));
        Assert.False(Passes());

        // A connection opened now is for the new name.
        flows.UnregisterFlow(updates);
        flows.RegisterFlow(updates, 4242, "game", null);
        Assert.True(Passes());
    }

    [Fact]
    public void ALookupReportedAfterTheFirstPackets_StillNamesTheConnection()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        var cache = new DnsDomainCache();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443), 4242, "game", null);
        var connection = flows.LookupConnection(new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443))!;
        Assert.Null(flows.NamesOf(connection, cache, Server));

        cache.RecordMapping(Server, "old.example");
        Assert.Equal(["old.example"], flows.NamesOf(connection, cache, Server));
        cache.RecordMapping(Server, "right.example");
        Assert.Equal(["right.example"], flows.NamesOf(connection, cache, Server));

        // Never named yet, it takes a name whenever one comes.
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50124, Server, 443), 4242, "game", null);
        var second = flows.LookupConnection(new FlowKey(TransportProtocol.Tcp, Pc, 50124, Server, 443))!;
        tick += 60_000;
        Assert.Equal(["right.example"], flows.NamesOf(second, cache, Server));
    }

    [Fact]
    public void AConnectionWithNoLookupOfItsOwn_NeverKeepsALaterOnesName()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        long dnsNow = 0;
        var cache = new DnsDomainCache(() => dnsNow);
        var key = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        flows.RegisterFlow(key, 4242, "game", null);
        var connection = flows.LookupConnection(key)!;
        Assert.Null(flows.NamesOf(connection, cache, Server));

        // An hour in, some other app looks up a name on the same address.
        tick += 3_600_000;
        cache.RecordMapping(Server, "other.example", TimeSpan.FromMinutes(1));
        Assert.Equal(["other.example"], flows.NamesOf(connection, cache, Server));
        cache.RecordMapping(Server, "other.example", TimeSpan.FromMinutes(-1));
        // A name is kept an hour past a shorter TTL.
        dnsNow += DnsDomainCache.KeptAtLeastMs;

        Assert.Null(flows.NamesOf(connection, cache, Server));
    }

    [Fact]
    public void AConnectionOpenThroughAPause_KeepsTheNameItWasOpenedWith()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        long dnsNow = 0;
        var cache = new DnsDomainCache(() => dnsNow);
        var key = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        IReadOnlyList<string>? Names() => flows.NamesOf(flows.LookupConnection(key)!, cache, Server);
        cache.RecordMapping(Server, "updates.example", TimeSpan.FromMinutes(1));
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["updates.example"], Names());

        flows.Clear();
        cache.RecordMapping(Server, "updates.example", TimeSpan.FromMinutes(-1));
        cache.RecordMapping(Server, "other.example", TimeSpan.FromMinutes(1));
        tick += 3_600_000;
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["updates.example"], Names());

        // The flow layer and the socket table can both report it.
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["updates.example"], Names());

        // Closed and opened again, it's for the new name.
        flows.UnregisterFlow(key);
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["other.example"], Names());

        // And one that wasn't open anymore, or is another program's, takes nothing from before.
        flows.UnregisterFlow(key);
        flows.Clear();
        flows.RegisterFlow(key, 4242, "game", null);
        flows.Clear();
        cache.RecordMapping(Server, "other.example", TimeSpan.FromMinutes(-1));
        // A name is kept an hour past a shorter TTL.
        dnsNow += DnsDomainCache.KeptAtLeastMs;
        flows.RegisterFlow(key, 5353, "browser", null);
        Assert.Null(Names());
    }

    [Fact]
    public void AConnectionWithNoLookupOfItsOwn_KeepsNoneThroughAPauseEither()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        long dnsNow = 0;
        var cache = new DnsDomainCache(() => dnsNow);
        var key = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        flows.RegisterFlow(key, 4242, "game", null);
        tick += 60_000;

        cache.RecordMapping(Server, "other.example", TimeSpan.FromMinutes(1));
        flows.Clear();
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["other.example"], flows.NamesOf(flows.LookupConnection(key)!, cache, Server));
        cache.RecordMapping(Server, "other.example", TimeSpan.FromMinutes(-1));
        // A name is kept an hour past a shorter TTL.
        dnsNow += DnsDomainCache.KeptAtLeastMs;

        Assert.Null(flows.NamesOf(flows.LookupConnection(key)!, cache, Server));
    }

    [Fact]
    public void ANameFromBeforeAPause_IsGoneAWhileAfterIt()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        var cache = new DnsDomainCache();
        var key = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        cache.RecordMapping(Server, "first.example", TimeSpan.FromMinutes(1));
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["first.example"], flows.NamesOf(flows.LookupConnection(key)!, cache, Server));

        // It closes during the pause, and much later the game uses the port again for something else.
        flows.Clear();
        tick += 3_600_000;
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50124, Server, 443), 4242, "game", null);
        tick += (long)FlowTracker.KeptFor.TotalMilliseconds;
        cache.RecordMapping(Server, "first.example", TimeSpan.FromMinutes(-1));
        cache.RecordMapping(Server, "second.example", TimeSpan.FromMinutes(1));
        flows.RegisterFlow(key, 4242, "game", null);

        Assert.Equal(["second.example"], flows.NamesOf(flows.LookupConnection(key)!, cache, Server));
    }

    [Fact]
    public void AnotherProgramOnThePortsOfAnOpenConnection_StartsWithoutItsNames()
    {
        long tick = 1_000;
        var flows = new FlowTracker(() => DateTime.UtcNow, () => tick);
        long dnsNow = 0;
        var cache = new DnsDomainCache(() => dnsNow);
        var key = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        cache.RecordMapping(Server, "game.example", TimeSpan.FromMinutes(1));
        // System first: Windows can name the connection before it says whose it is.
        flows.RegisterFlow(key, 4, "System", null);
        Assert.Equal(["game.example"], flows.NamesOf(flows.LookupConnection(key)!, cache, Server));
        cache.RecordMapping(Server, "game.example", TimeSpan.FromMinutes(-1));
        // A name is kept an hour past a shorter TTL.
        dnsNow += DnsDomainCache.KeptAtLeastMs;
        flows.RegisterFlow(key, 4242, "game", null);
        Assert.Equal(["game.example"], flows.NamesOf(flows.LookupConnection(key)!, cache, Server));

        flows.RegisterFlow(key, 5353, "browser", null);

        Assert.Null(flows.NamesOf(flows.LookupConnection(key)!, cache, Server));
    }

    [Fact]
    public void AStoppedEngine_ListsNoOpenConnections()
    {
        var flows = new FlowTracker();
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443), 4242, "game", null);

        Assert.Empty(interceptor.GetOpenConnections(null));
        Assert.Empty(interceptor.GetOpenConnections(4242));
    }

    [Fact]
    public void APacketTheLimitDrops_CountsForNothing_AtTheDoorOrOutOfTheQueue()
    {
        var flow = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        var flows = new FlowTracker();
        flows.RegisterFlow(flow, 4242, "game", null);
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(4242, 1_000_000, 0);
        long tick = 0;
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, tickMs: () => tick);
        using var interceptor = new WinDivertInterceptor(flows, limiter, new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var scheduler = interceptor.Scheduler;
        long released = 0;
        scheduler.SetSender((_, sent) => Interlocked.Add(ref released, sent.Length));
        var packet = Ipv4Tcp(Server, 443, Pc, 50123, 1400);

        // More than the queue takes at once, so some are dropped at the door. What it took waits
        // 200 ms, and past 100 ms it loses some of those too.
        long atOnce = 0;
        for (int i = 0; i < 1000; i++)
            if (interceptor.ProcessNetworkPacket(packet, Network(outbound: false)))
                atOnce++;
        long atTheDoor = interceptor.TotalDropped;
        scheduler.CommitStaged();
        // Named again while its packets wait.
        flows.RegisterFlow(flow, 4242, "game", null);
        Assert.True(SpinWait.SpinUntil(() => scheduler.TotalSent + interceptor.TotalDropped - atTheDoor == scheduler.TotalDelayed,
            TimeSpan.FromSeconds(10)));

        Assert.InRange(atTheDoor, 1, 999);
        Assert.True(interceptor.TotalDropped > atTheDoor, "The queue dropped nothing.");
        long bytes = (atOnce + Interlocked.Read(ref released)) * 1400;
        Assert.Equal(bytes, Assert.Single(flows.GetActiveConnections()).BytesReceived);
        Assert.Equal(bytes, Assert.Single(monitor.GetUsageTotals()).TotalBytesReceived);
        monitor.SampleRates();
        Assert.Equal(bytes, Assert.Single(monitor.GetAllProcesses()).CurrentDownloadBytesPerSecond);
        tick = 10_000;
        var usage = monitor.TakeUsage();
        // The line carries the headers too: 20 of IP, 20 of TCP and 14 of Ethernet.
        Assert.Equal((bytes, bytes / 1400 * 1454 / 10), (usage.TotalBytesReceived, usage.LineDownloadBytesPerSecond));
    }

    [Fact]
    public void APacketThatNeverLeavesThePc_ShowsInTheSpeed_AndInNoTotal()
    {
        var flows = new FlowTracker();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50123, Pc, 8080), 4242, "game", null);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, tickMs: () => 0);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        var samePc = Network(outbound: true);
        samePc.Loopback = true;

        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Pc, 50123, Pc, 8080, 1400), samePc));
        monitor.SampleRates();

        // The history takes TakeUsage, and a data cap sums GetUsageTotals.
        Assert.Equal(0, monitor.TakeUsage().TotalBytesSent);
        Assert.Equal(0, Assert.Single(monitor.GetUsageTotals()).TotalBytesSent);
        Assert.Equal(1400, Assert.Single(monitor.GetAllProcesses()).CurrentUploadBytesPerSecond);
    }

    [Fact]
    public void WhatGoesThroughAVpn_CountsOnceForThePc_AndInFullForTheAppAndTheVpn()
    {
        var inTunnel = IPAddress.Parse("10.8.0.2");
        var office = IPAddress.Parse("10.20.0.5");
        var vpnServer = IPAddress.Parse("198.51.100.20");
        var flows = new FlowTracker();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, inTunnel, 50123, Server, 443), 4242, "chrome", null);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, inTunnel, 50124, office, 445), 4242, "chrome", null);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 51820, vpnServer, 51820), 5353, "vpn", null);
        var adapters = new TunnelAdapters(() => [new(5, 6, "Ethernet"), new(70, 53, "WireGuard Tunnel")], () => 0, work => work());
        adapters.SideOf(5);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, tickMs: () => 0);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts(), adapters);
        WinDivertAddress ReceivedOn(uint adapter)
        {
            var address = Network(outbound: false);
            address.Network.IfIdx = adapter;
            return address;
        }

        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(Server, 443, inTunnel, 50123, 1000), ReceivedOn(70)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Tcp(office, 445, inTunnel, 50124, 200), ReceivedOn(70)));
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(vpnServer, 51820, Pc, 51820, new byte[1300]), ReceivedOn(5)));
        monitor.SampleRates();

        var snapshot = monitor.TakeSnapshot();
        Assert.Equal([("chrome", 1200, 1200), ("vpn", 1300, 1300)], snapshot.Processes.OrderBy(p => p.ProcessName)
            .Select(p => (p.ProcessName, p.CurrentDownloadBytesPerSecond, p.TotalBytesReceived)));
        Assert.Equal((1300, 1300), (snapshot.TotalDownloadBytesPerSecond, snapshot.InternetDownloadBytesPerSecond));
        var usage = monitor.TakeUsage();
        Assert.Equal((1300, 0), (usage.TotalBytesReceived, usage.Processes.Sum(p => p.LocalBytesReceived)));
        // A cap on a local-only rule still counts what that rule covers.
        var app = Assert.Single(monitor.GetUsageTotals(), p => p.ProcessName == "chrome");
        Assert.Equal((0, 200), (app.LocalBytesReceived, app.RepeatedLocalBytes));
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

    /// <summary>
    /// NetBalancer fixed a new UDP flow's first packet going past its limits in December 2026.
    /// Here the first datagram takes what the app's limit lets through at once, so the next waits.
    /// </summary>
    [Fact]
    public void TheFirstDatagramOfANewUdpFlow_IsChargedToTheAppsLimit()
    {
        long now = 1_000;
        var flows = new FlowTracker();
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter(() => now);
        var reconciler = new RuleReconciler(rules, limiter, flows);
        rules.AddRule(new BandwidthRule
        {
            ProcessName = "game",
            Action = RuleAction.Limit,
            Direction = RuleDirection.Upload,
            UploadBytesPerSecond = 100_000
        });
        using var monitor = NewMonitor();
        using var interceptor = new WinDivertInterceptor(flows, limiter, rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 50123, Server, 27015), 4242, "game", null);
        reconciler.Reconcile();

        // 50 ms of the limit goes at once.
        Assert.True(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 50123, Server, 27015, new byte[5_000]), Network(outbound: true)));
        Assert.False(interceptor.ProcessNetworkPacket(Ipv4Udp(Pc, 50123, Server, 27015, new byte[1_000]), Network(outbound: true)));

        Assert.Equal(1, interceptor.TotalDelayed);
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

    [Fact]
    public void Charge_ConnectionFilteredLimitRule_PacesMatchingPackets()
    {
        long now = 1_000;
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter(() => now);
        var flows = new FlowTracker();
        var reconciler = new RuleReconciler(rules, limiter, flows);
        using var scheduler = new PacketScheduler();

        var portRule = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            Direction = RuleDirection.Download,
            DownloadBytesPerSecond = 1_000,
            RemotePortFilter = 443
        };
        rules.AddRule(portRule);
        reconciler.Reconcile();

        Assert.True(limiter.HasRuleRateLimit(portRule.Id, isUpload: false));
        Assert.False(limiter.HasRuleRateLimit(portRule.Id, isUpload: true));

        var remote = IPAddress.Parse("93.184.216.34");
        var matched = rules.FindMatchingRule("chrome", null, remote, 443, "Tcp");
        Assert.NotNull(matched);

        // The first packet uses up what a new limit lets through at once, so the next one waits.
        var first = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out var d1, matchingRule: matched);
        var second = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 150, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out var d2, matchingRule: matched);

        Assert.Equal(WinDivertInterceptor.PacketFate.Send, first);
        Assert.Equal(TimeSpan.Zero, d1);
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, second);
        Assert.True(d2 > TimeSpan.Zero);

        // Upload packet on the same download-only rule passes without delay.
        var upload = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: true, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dUp, matchingRule: matched);
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, upload);
        Assert.Equal(TimeSpan.Zero, dUp);

        // Non-matching port (80) has no matching rule and passes unthrottled.
        var unmatched = rules.FindMatchingRule("chrome", null, remote, 80, "Tcp");
        Assert.Null(unmatched);
        var port80 = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 80, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out var d80, matchingRule: unmatched);
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, port80);
        Assert.Equal(TimeSpan.Zero, d80);
    }

    [Fact]
    public void Charge_ConnectionFilteredAllowRule_BypassesLowerPriorityProcessLimit()
    {
        long now = 1_000;
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter(() => now);
        var flows = new FlowTracker();
        var reconciler = new RuleReconciler(rules, limiter, flows);
        using var scheduler = new PacketScheduler();

        var allowLan = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Allow,
            RemoteAddressFilter = "192.168.0.0/16",
            Priority = 10
        };
        var limitAll = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1_000,
            Priority = 0
        };
        rules.AddRule(allowLan);
        rules.AddRule(limitAll);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.5"), 50000,
            IPAddress.Parse("93.184.216.34"), 443), 42, "chrome", null);
        reconciler.Reconcile();

        var wan = IPAddress.Parse("93.184.216.34");
        var lan = IPAddress.Parse("192.168.1.50");
        var wanRule = rules.FindMatchingRule("chrome", null, wan, 443, "Tcp");
        var lanRule = rules.FindMatchingRule("chrome", null, lan, 443, "Tcp");
        Assert.Equal(limitAll.Id, wanRule?.Id);
        Assert.Equal(allowLan.Id, lanRule?.Id);

        // Uses up what the process's limit lets through at once.
        WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, wan,
            loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: wanRule);
        var wanDelayed = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 150, closesFlow: false, isOutbound: false, wan,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dWan, matchingRule: wanRule);
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, wanDelayed);
        Assert.True(dWan > TimeSpan.Zero);

        // LAN packet matches the higher-priority Allow rule and bypasses the process-wide limit.
        var lanAllowed = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, lan,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dLan, matchingRule: lanRule);
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, lanAllowed);
        Assert.Equal(TimeSpan.Zero, dLan);
    }

    [Fact]
    public void Charge_ConnectionFilteredLimitRule_RespectsProtectedProcessAndWholePcLimit()
    {
        long now = 1_000;
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter(() => now);
        var flows = new FlowTracker();
        var reconciler = new RuleReconciler(rules, limiter, flows);
        using var scheduler = new PacketScheduler();

        var domainRule = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1_000,
            DnsDomainFilter = "*.example.com",
            Priority = 10
        };
        rules.AddRule(domainRule);
        reconciler.Reconcile();

        var remote = IPAddress.Parse("93.184.216.34");
        var matched = rules.FindMatchingRule("chrome", null, remote, 443, "Tcp", resolvedDomain: "cdn.example.com");
        Assert.Equal(domainRule.Id, matched?.Id);

        // Protected Windows process is never app-limited even when a connection-filtered rule matches.
        for (int i = 0; i < 4; i++)
        {
            var fate = WinDivertInterceptor.Charge(limiter, scheduler, 99, ProcessProtection.Windows,
                TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, remote,
                loopback: false, TunnelAdapters.Side.Ordinary, out var d, matchingRule: matched);
            Assert.Equal(WinDivertInterceptor.PacketFate.Send, fate);
            Assert.Equal(TimeSpan.Zero, d);
        }

        // Whole-PC limit still applies alongside a connection-filtered Limit rule on an ordinary app.
        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = 500 });
        WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: matched);
        var combined = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 150, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dCombined, matchingRule: matched);
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, combined);
        // 150 B at 500 B/s whole-PC takes 0.3 s (longer than 0.15 s from the 1000 B/s rule bucket).
        Assert.Equal(TimeSpan.FromSeconds(0.3), dCombined);

        // Removing the rule cleans up its per-rule bucket on reconcile.
        rules.RemoveRule(domainRule.Id);
        reconciler.Reconcile();
        Assert.False(limiter.HasRuleRateLimit(domainRule.Id, isUpload: false));
    }

    [Fact]
    public void Charge_UsedUpQuotaThrottle_StillAppliesUnderConnectionFilteredAllowAndLimitRules()
    {
        long now = 1_000;
        var rules = new RuleEngine();
        var monitor = new TrafficMonitor();
        var quotas = new QuotaTracker(rules, monitor);
        var limiter = new ProcessRateLimiter(() => now);
        var flows = new FlowTracker();
        var reconciler = new RuleReconciler(rules, limiter, flows, quotas);
        using var scheduler = new PacketScheduler();

        var allowLan = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Allow,
            RemoteAddressFilter = "192.168.0.0/16",
            Priority = 20
        };
        var fastPort = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            Direction = RuleDirection.Download,
            DownloadBytesPerSecond = 1_000_000,
            RemotePortFilter = 443,
            Priority = 10
        };
        var quotaRule = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Allow,
            Priority = 0,
            Quota = new QuotaConfig
            {
                LimitBytes = 1_000,
                OnExceeded = QuotaAction.Throttle,
                ThrottleBytesPerSecond = 1_000
            }
        };
        rules.AddRule(allowLan);
        rules.AddRule(fastPort);
        rules.AddRule(quotaRule);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.5"), 50000,
            IPAddress.Parse("93.184.216.34"), 443), 42, "chrome", null);
        monitor.RecordBytes(42, "chrome", 2_000, false);
        quotas.Update();
        reconciler.Reconcile();
        Assert.True(limiter.HasQuotaThrottle(42));

        // Connection-filtered Allow rule still respects the exceeded quota throttle.
        var lan = IPAddress.Parse("192.168.1.50");
        WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 80, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, lan,
            loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: allowLan);
        var lanThrottled = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 80, 150, closesFlow: false, isOutbound: false, lan,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dLan, matchingRule: allowLan);
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, lanThrottled);
        Assert.True(dLan >= TimeSpan.FromMilliseconds(120));

        // Download-only fast connection-filtered Limit rule still enforces quota throttle on uploads too.
        var wan = IPAddress.Parse("93.184.216.34");
        WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: true, wan,
            loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: fastPort);
        var upThrottled = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 150, closesFlow: false, isOutbound: true, wan,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dUp, matchingRule: fastPort);
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, upThrottled);
        Assert.True(dUp >= TimeSpan.FromMilliseconds(120));

        // Process-wide traffic shares the same quota-throttle bucket (no 2x burst across mixed paths).
        var wanMixed = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 80, 150, closesFlow: false, isOutbound: false, wan,
            loopback: false, TunnelAdapters.Side.Ordinary, out var dMixed, matchingRule: null);
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, wanMixed);
        Assert.True(dMixed >= TimeSpan.FromMilliseconds(270));

        // IPv4-mapped IPv6 matches IPv4 CIDR filters without allocating.
        Assert.True(allowLan.MatchesConnection(IPAddress.Parse("::ffff:192.168.1.50"), 443, "Tcp"));
    }

    [Fact]
    public void Charge_ConnectionFilteredAllow_DoesNotStallBehindDelayedProcessWideQueueWithWholePc()
    {
        long now = 1_000;
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter(() => now);
        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = 100_000_000, IncludeLan = true });
        var flows = new FlowTracker();
        var reconciler = new RuleReconciler(rules, limiter, flows);
        using var scheduler = new PacketScheduler();

        var allowLan = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Allow,
            RemoteAddressFilter = "192.168.0.0/16",
            Priority = 10
        };
        var slowAll = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1_000,
            Priority = 0
        };
        rules.AddRule(allowLan);
        rules.AddRule(slowAll);
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.5"), 50000,
            IPAddress.Parse("93.184.216.34"), 443), 42, "chrome", null);
        reconciler.Reconcile();

        // Stage a delayed packet into the process-wide queue lane (Guid.Empty).
        var dummyPacket = Ipv4Tcp(IPAddress.Parse("93.184.216.34"), 443, IPAddress.Parse("192.168.1.5"), 50000, 10);
        var addr = new WinDivertAddress { Outbound = false };
        scheduler.Stage(42, dummyPacket, addr, PacketScheduler.MaxDelay);
        Assert.True(scheduler.HasQueued(42, isOutbound: false));

        // Even with a WholePcLimit active and the process-wide lane queued, the Allow rule uses its own lane and sends now.
        var lan = IPAddress.Parse("192.168.1.50");
        var fate = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 1_000, closesFlow: false, isOutbound: false, lan,
            loopback: false, TunnelAdapters.Side.Ordinary, out var delay, matchingRule: allowLan);
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, fate);
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Fact]
    public void Charge_NewlyActivatedScheduledConnectionFilteredLimit_EnforcesBeforeNextReconcile()
    {
        long now = 1_000;
        var limiter = new ProcessRateLimiter(() => now);
        using var scheduler = new PacketScheduler();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1_000,
            RemotePortFilter = 443
        };
        // RuleReconciler.Reconcile() has NOT run since the rule activated.
        var remote = IPAddress.Parse("93.184.216.34");
        WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, TokenBucket.MinBurstBytes, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: rule);
        var second = WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 150, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out var delay, matchingRule: rule);

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, second);
        Assert.True(delay > TimeSpan.Zero);
    }

    [Fact]
    public void ConnectionFilteredRuleLookupAndCharge_AllocatesZeroBytesPerPacket()
    {
        long now = 1_000;
        var rules = new RuleEngine();
        var limiter = new ProcessRateLimiter(() => now);
        var flows = new FlowTracker();
        var reconciler = new RuleReconciler(rules, limiter, flows);
        using var scheduler = new PacketScheduler();

        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 10_000_000,
            RemoteAddressFilter = "93.184.216.0/24",
            RemotePortFilter = 443,
            ProtocolFilter = "Tcp",
            DnsDomainFilter = "*.example.com",
            CountryFilter = ["US", "CA"]
        };
        rules.AddRule(rule);
        reconciler.Reconcile();

        var remote = IPAddress.Parse("93.184.216.34");
        // Warm up JIT and static caches.
        var warm = rules.FindMatchingRuleReadOnly("chrome", null, remote, 443, "Tcp", "US", "cdn.example.com");
        Assert.NotNull(warm);
        WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
            TransportProtocol.Tcp, 443, 1_000, closesFlow: false, isOutbound: false, remote,
            loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: warm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            var matched = rules.FindMatchingRuleReadOnly("chrome", null, remote, 443, "Tcp", "US", "cdn.example.com");
            WinDivertInterceptor.Charge(limiter, scheduler, 42, ProcessProtection.None,
                TransportProtocol.Tcp, 443, 1_000, closesFlow: false, isOutbound: false, remote,
                loopback: false, TunnelAdapters.Side.Ordinary, out _, matchingRule: matched);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void TryReserveRule_DefaultInterfaceMethod_RejectsBlockedProcessEvenWithWholePc()
    {
        OpenNetLimit.Core.Interfaces.IRateLimiter fake = new BlockedWholePcFakeLimiter();
        bool ok = fake.TryReserveRule(Guid.NewGuid(), 7, 100, isUpload: false, wholePc: true,
            TimeSpan.FromSeconds(1), out var delay);
        Assert.False(ok);
        Assert.Equal(TimeSpan.Zero, delay);
        Assert.Equal(0, ((BlockedWholePcFakeLimiter)fake).WholePcCalls);
    }

    private sealed class BlockedWholePcFakeLimiter : OpenNetLimit.Core.Interfaces.IRateLimiter
    {
        public int WholePcCalls { get; private set; }
        public WholePcLimit? PcLimit => null;
        public bool TryConsume(uint processId, int byteCount, bool isUpload) => false;
        public TimeSpan GetDelay(uint processId, int byteCount, bool isUpload) => TimeSpan.Zero;
        public bool TryReserve(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay) { delay = TimeSpan.Zero; return false; }
        public bool TryReserve(uint processId, int byteCount, bool isUpload, bool wholePc, TimeSpan maxDelay, out TimeSpan delay, int headerBytes = 0) { delay = TimeSpan.Zero; return false; }
        public bool TryReserveWholePc(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay) { WholePcCalls++; delay = TimeSpan.Zero; return true; }
        public void SetPriority(uint processId, TrafficPriority priority) { }
        public TrafficPriority PriorityOf(uint processId) => TrafficPriority.Normal;
        public void SetPcLimit(WholePcLimit? limit) { }
        public bool TryGetLimit(uint processId, out long dl, out long ul) { dl = ul = 0; return false; }
        public void SetLimit(uint processId, long dl, long ul) { }
        public void Block(uint processId) { }
        public bool IsBlocked(uint processId) => true;
        public void RemoveLimit(uint processId) { }
        public void RemoveAll() { }
        public bool HasLimit(uint processId) => true;
    }

    [Fact]
    public void TryReserveRule_RefundsRuleBucketWhenWholePcRejectsAndRespectsQuotaBlock()
    {
        long now = 1_000;
        var limiter = new ProcessRateLimiter(() => now);
        var ruleId = Guid.NewGuid();
        limiter.SetRuleLimit(ruleId, 10_000, 0);
        // The whole-PC limit is used up, and at 100 B/s it needs 30 s for the next packet.
        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = 100 });
        Assert.True(limiter.TryReserveWholePc(TokenBucket.MinBurstBytes, isUpload: false, TimeSpan.Zero, out _));

        bool ok = limiter.TryReserveRule(ruleId, 7, TokenBucket.MinBurstBytes, isUpload: false, wholePc: true,
            TimeSpan.FromSeconds(1), out var delay);
        Assert.False(ok);
        Assert.Equal(TimeSpan.Zero, delay);

        // The rule got its share back, so without the whole-PC limit the same packet goes at once.
        bool afterRefund = limiter.TryReserveRule(ruleId, 7, TokenBucket.MinBurstBytes, isUpload: false, wholePc: false,
            TimeSpan.FromSeconds(1), out var d2);
        Assert.True(afterRefund);
        Assert.Equal(TimeSpan.Zero, d2);

        // A quota-blocked process is also rejected by TryReserveRule.
        limiter.Block(7);
        bool blocked = limiter.TryReserveRule(ruleId, 7, 100, isUpload: false, wholePc: false,
            TimeSpan.FromSeconds(1), out _);
        Assert.False(blocked);
    }
}
