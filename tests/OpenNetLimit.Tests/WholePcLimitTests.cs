using System.Net;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Storage;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

public sealed class WholePcLimitTests
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(2);
    private long _now;

    private ProcessRateLimiter NewLimiter() => new(() => _now);

    private static WholePcLimit Down(long bytesPerSecond) => new() { DownloadBytesPerSecond = bytesPerSecond };

    [Fact]
    public void SharedLimit_SpreadsEveryAppsTrafficOverOneBudget()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));

        // 50 ms of the limit goes at once.
        Assert.True(limiter.TryReserve(7, 5_000, isUpload: false, wholePc: true, MaxDelay, out var first));
        Assert.True(limiter.TryReserve(8, 2_500, isUpload: false, wholePc: true, MaxDelay, out var second));

        Assert.Equal(TimeSpan.Zero, first);
        Assert.Equal(TimeSpan.FromSeconds(0.025), second);
    }

    [Fact]
    public void SharedLimit_RefillsAtItsRate()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));
        limiter.TryReserve(7, 5_000, isUpload: false, wholePc: true, MaxDelay, out _);

        _now += 25;

        Assert.True(limiter.TryReserve(7, 2_500, isUpload: false, wholePc: true, MaxDelay, out var halfRefilled));
        Assert.True(limiter.TryReserve(7, 2_500, isUpload: false, wholePc: true, MaxDelay, out var overThat));
        Assert.Equal(TimeSpan.Zero, halfRefilled);
        Assert.Equal(TimeSpan.FromSeconds(0.025), overThat);
    }

    [Fact]
    public void PacketTheLimitDoesntCover_WaitsOnlyForItsApp()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));
        limiter.TryReserve(7, 150_000, isUpload: false, wholePc: true, MaxDelay, out _);

        Assert.True(limiter.TryReserve(8, 50_000, isUpload: false, wholePc: false, MaxDelay, out var local));
        Assert.True(limiter.TryReserve(8, 500_000, isUpload: true, wholePc: true, MaxDelay, out var upload));

        Assert.Equal(TimeSpan.Zero, local);
        Assert.Equal(TimeSpan.Zero, upload);
    }

    [Fact]
    public void AppWithItsOwnLimit_WaitsForWhicheverLimitNeedsLonger()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));
        limiter.SetLimit(1, 50_000, 0);

        limiter.TryReserve(1, TokenBucket.MinBurstBytes, isUpload: false, wholePc: true, MaxDelay, out _);

        // That used up the app's bucket. The PC's still has 1,972 of its 5,000 bytes.
        Assert.True(limiter.TryReserve(1, 1_000, isUpload: false, wholePc: true, MaxDelay, out var appLonger));
        // Now it has 972, and this app has no limit of its own.
        Assert.True(limiter.TryReserve(2, 3_972, isUpload: false, wholePc: true, MaxDelay, out var pcLonger));

        Assert.Equal(TimeSpan.FromSeconds(1_000 / 50_000.0), appLonger);
        Assert.Equal(TimeSpan.FromSeconds(3_000 / 100_000.0), pcLonger);
    }

    [Fact]
    public void PacketThePcLimitDrops_GivesTheAppItsShareBack()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(10_000));
        limiter.SetLimit(1, 50_000, 0);
        limiter.TryReserve(1, 1_000, isUpload: false, wholePc: true, MaxDelay, out _);
        limiter.TryReserveWholePc(2, 25_000, isUpload: false, MaxDelay, out _);

        // The PC would need 2.4 s for it, past the 2 s anything may wait.
        Assert.False(limiter.TryReserve(1, 1_000, isUpload: false, wholePc: true, MaxDelay, out var dropped));
        // So the app still has the 2,028 bytes it had before it.
        Assert.True(limiter.TryReserve(1, TokenBucket.MinBurstBytes - 1_000, isUpload: false, wholePc: false, MaxDelay, out var next));

        Assert.Equal(TimeSpan.Zero, dropped);
        Assert.Equal(TimeSpan.Zero, next);
    }

    [Fact]
    public void PacketItsAppDrops_IsNotChargedToThePc()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(1_000_000));
        limiter.SetLimit(1, 10_000, 0);
        // Two seconds more than the app's bucket holds.
        limiter.TryReserve(1, TokenBucket.MinBurstBytes + 20_000, isUpload: false, wholePc: true, MaxDelay, out _);

        Assert.False(limiter.TryReserve(1, 1_000, isUpload: false, wholePc: true, MaxDelay, out _));
        // Neither the PC's limit nor the app's share of it was charged for the dropped packet.
        Assert.True(limiter.TryReserveWholePc(1, 50_000 - TokenBucket.MinBurstBytes - 20_000, isUpload: false, MaxDelay, out var rest));

        Assert.Equal(TimeSpan.Zero, rest);
    }

    [Fact]
    public void BlockedApp_IsDroppedWithoutUsingThePcsBudget()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));
        limiter.Block(1);

        Assert.False(limiter.TryReserve(1, 50_000, isUpload: false, wholePc: true, MaxDelay, out _));
        Assert.True(limiter.TryReserve(2, 100_000, isUpload: false, wholePc: true, MaxDelay, out var rest));

        Assert.Equal(TimeSpan.Zero, rest);
    }

    [Fact]
    public void ChangingOneDirection_KeepsTheOthersQueue()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));
        limiter.TryReserve(1, 150_000, isUpload: false, wholePc: true, MaxDelay, out _);

        limiter.SetPcLimit(Down(100_000) with { UploadBytesPerSecond = 5_000 });
        limiter.TryReserve(1, 1, isUpload: false, wholePc: true, MaxDelay, out var unchanged);
        limiter.SetPcLimit(Down(200_000));
        limiter.TryReserve(1, 1, isUpload: false, wholePc: true, MaxDelay, out var changed);
        limiter.TryReserve(1, 100_000, isUpload: false, wholePc: true, MaxDelay, out _);
        limiter.TryReserve(1, 1, isUpload: false, wholePc: true, MaxDelay, out var atNewRate);

        Assert.True(unchanged > TimeSpan.Zero);
        // Changing the rate preserves the queued debt so new packets don't overtake already-queued ones,
        // while subsequent bytes are paced at the new 200 KB/s rate (+0.5 s for 100 KB).
        Assert.True(changed >= unchanged, $"changed {changed} should be >= unchanged {unchanged}");
        Assert.InRange((atNewRate - changed).TotalSeconds, 0.49, 0.51);
    }

    [Fact]
    public void RemovingEveryAppLimit_KeepsThePcLimit()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));
        limiter.SetLimit(1, 1000, 0);

        limiter.RemoveAll();

        Assert.Equal(Down(100_000), limiter.PcLimit);
        Assert.False(limiter.HasLimit(1));
    }

    [Fact]
    public void ZeroBothWays_TurnsItOff()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000));

        limiter.SetPcLimit(new WholePcLimit { IncludeLan = true });

        Assert.Null(limiter.PcLimit);
        Assert.True(limiter.TryReserve(1, 1_000_000, isUpload: false, wholePc: true, MaxDelay, out var delay));
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Fact]
    public void Refund_NeverFillsTheBucketPastItsSize()
    {
        var bucket = new TokenBucket(100_000, () => _now);
        bucket.TryReserve(150_000, MaxDelay, out _);
        _now += 1_500;

        bucket.Refund(150_000);

        Assert.Equal(bucket.CapacityBytes, bucket.AvailableTokens);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("172.15.255.255", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:127.1.2.3", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.251", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("febf:ffff::1", false)]
    [InlineData("fec0::1", false)]
    [InlineData("feff::1", false)]
    [InlineData("ff02::fb", false)]
    public void InternetOnly_CountsTrafficThatLeavesTheLocalNetwork(string remote, bool counts)
    {
        Assert.Equal(counts, PcLimitScope.Applies(Down(1000), isUpload: false, IPAddress.Parse(remote), loopback: false));
    }

    /// <summary>
    /// NetBalancer fixed local IPv6 escaping its limits in December 2026. Here link-local and
    /// unique local addresses are the local network for rules and the history as well. Past a VPN a
    /// unique local address is the company's network, but a link-local one never leaves the link.
    /// </summary>
    [Theory]
    [InlineData("fe80::1", TrafficScope.Local)]
    [InlineData("fe80::1c2d:3e4f:5a6b:7c8d", TrafficScope.Local)]
    [InlineData("fd12:3456:789a::20", TrafficScope.Internet)]
    [InlineData("fc00::1", TrafficScope.Internet)]
    public void LinkLocalAndUniqueLocalIpv6_AreTheLocalNetwork(string remote, TrafficScope pastAVpn)
    {
        var address = IPAddress.Parse(remote);
        var localOnly = new BandwidthRule { ProcessName = "nas", TrafficScope = TrafficScope.Local };
        var internetOnly = new BandwidthRule { ProcessName = "nas", TrafficScope = TrafficScope.Internet };

        Assert.Equal(TrafficScope.Local, PcLimitScope.ScopeOf(address, loopback: false, pastALink: false));
        Assert.True(localOnly.MatchesConnection(address, 445, "Tcp"));
        Assert.False(internetOnly.MatchesConnection(address, 445, "Tcp"));
        Assert.Equal(pastAVpn, PcLimitScope.ScopeOf(address, loopback: false, pastALink: true));
    }

    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.1.2.3", false)]
    public void WithLan_CountsEverythingButThisPc(string remote, bool counts)
    {
        var limit = Down(1000) with { IncludeLan = true };

        Assert.Equal(counts, PcLimitScope.Applies(limit, isUpload: false, IPAddress.Parse(remote), loopback: false));
    }

    [Theory]
    [InlineData("192.168.1.27")]
    [InlineData("203.0.113.9")]
    public void PacketThatNeverLeavesThePc_NeverCounts(string ownAddress)
    {
        // Traffic to the PC's own LAN or public address is loopback to Windows, not just 127/8.
        var limit = Down(1000) with { IncludeLan = true };

        Assert.False(PcLimitScope.Applies(limit, isUpload: false, IPAddress.Parse(ownAddress), loopback: true));
        Assert.True(PcLimitScope.Applies(limit, isUpload: false, IPAddress.Parse(ownAddress), loopback: false));
    }

    [Theory]
    // Windows Update, BITS, Delivery Optimization and SMB copies run in svchost or System over TCP.
    [InlineData(ProcessProtection.Windows, TransportProtocol.Tcp, 443, true)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Tcp, 445, true)]
    // Kernel VPN tunnels leave as System's UDP: WireGuard, OpenVPN's DCO, IPsec behind NAT.
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 51820, true)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 1194, true)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 4500, true)]
    // DNS, DHCP and NTP stay free, DNS that falls back to TCP for a big answer too.
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 53, false)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 123, false)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Tcp, 53, false)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 67, false)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 68, false)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 546, false)]
    [InlineData(ProcessProtection.Windows, TransportProtocol.Udp, 547, false)]
    [InlineData(ProcessProtection.None, TransportProtocol.Tcp, 443, true)]
    [InlineData(ProcessProtection.None, TransportProtocol.Tcp, 53, true)]
    [InlineData(ProcessProtection.None, TransportProtocol.Udp, 443, true)]
    // A svchost with only networking in it counts for nothing: its DNS over HTTPS used to.
    [InlineData(ProcessProtection.Networking, TransportProtocol.Tcp, 443, false)]
    [InlineData(ProcessProtection.Networking, TransportProtocol.Udp, 53, false)]
    public void WindowsServices_CountTowardTheWholePcLimit_ButNotDnsDhcpOrNtp(ProcessProtection protection, TransportProtocol protocol,
        int remotePort, bool counts)
    {
        var limits = WinDivertInterceptor.LimitsFor(protection, protocol, remotePort, payloadLength: 1400,
            closesFlow: false, pcLimitCounts: true, hasAppLimit: false);

        Assert.Equal(counts, limits.WholePc);
        Assert.False(limits.App);
    }

    [Theory]
    // A WireGuard server on port 53 or 123 gets past firewalls that only let DNS or NTP out.
    [InlineData(TransportProtocol.Udp, 53)]
    [InlineData(TransportProtocol.Udp, 123)]
    [InlineData(TransportProtocol.Udp, 67)]
    // OpenVPN's DCO runs over TCP as well.
    [InlineData(TransportProtocol.Tcp, 53)]
    [InlineData(TransportProtocol.Tcp, 123)]
    public void TheKernel_FullPacketsOnTheDnsDhcpOrNtpPorts_Count(TransportProtocol protocol, int remotePort)
    {
        var kernel = WinDivertInterceptor.LimitsFor(ProcessProtection.Windows, protocol, remotePort, payloadLength: 1400,
            closesFlow: false, pcLimitCounts: true, hasAppLimit: false, kernel: true);
        var service = WinDivertInterceptor.LimitsFor(ProcessProtection.Windows, protocol, remotePort, payloadLength: 1400,
            closesFlow: false, pcLimitCounts: true, hasAppLimit: false, kernel: false);

        Assert.True(kernel.WholePc);
        Assert.False(service.WholePc);
    }

    [Theory]
    // Lookups the socket tables missed get pinned on System, so the kernel keeps the pass for
    // anything a lookup's size: up to 1232 bytes, the most DNS sends over UDP since Flag Day 2020.
    [InlineData(TransportProtocol.Udp, 53, 60, false)]
    [InlineData(TransportProtocol.Udp, 53, 1232, false)]
    [InlineData(TransportProtocol.Udp, 53, 1233, true)]
    [InlineData(TransportProtocol.Udp, 123, 48, false)]
    [InlineData(TransportProtocol.Udp, 67, 300, false)]
    [InlineData(TransportProtocol.Tcp, 53, 512, false)]
    [InlineData(TransportProtocol.Tcp, 53, 1232, false)]
    [InlineData(TransportProtocol.Tcp, 53, 1233, true)]
    // Its other ports count at any size.
    [InlineData(TransportProtocol.Tcp, 443, 60, true)]
    [InlineData(TransportProtocol.Udp, 51820, 60, true)]
    public void TheKernel_ALookupSizedPacketOnThosePorts_StaysFree(TransportProtocol protocol, int remotePort,
        int payloadLength, bool counts)
    {
        var limits = WinDivertInterceptor.LimitsFor(ProcessProtection.Windows, protocol, remotePort, payloadLength,
            closesFlow: false, pcLimitCounts: true, hasAppLimit: false, kernel: true);

        Assert.Equal(counts, limits.WholePc);
    }

    [Theory]
    [InlineData(TransportProtocol.Udp, 53)]
    [InlineData(TransportProtocol.Udp, 123)]
    [InlineData(TransportProtocol.Tcp, 53)]
    public void TheKernel_ATunnelsSmallPacketsOnALookupPort_Count(TransportProtocol protocol, int remotePort)
    {
        // Once a flow there has sent more than a lookup, its keepalives and ACKs are a tunnel's.
        var kernel = WinDivertInterceptor.LimitsFor(ProcessProtection.Windows, protocol, remotePort, payloadLength: 32,
            closesFlow: false, pcLimitCounts: true, hasAppLimit: false, kernel: true, tunnelOnLookupPort: true);
        var lookup = WinDivertInterceptor.LimitsFor(ProcessProtection.Windows, protocol, remotePort, payloadLength: 32,
            closesFlow: false, pcLimitCounts: true, hasAppLimit: false, kernel: true);

        Assert.True(kernel.WholePc);
        Assert.False(lookup.WholePc);
    }

    [Fact]
    public void DnsServerReplies_DontCountTowardTheWholePcLimit()
    {
        // A DNS server's TCP answer goes from its local port 53 to the client's ephemeral port,
        // so the remote-port exemption never sees it.
        var dnsServer = Path.Combine(Environment.SystemDirectory, "dns.exe");
        var limits = WinDivertInterceptor.LimitsFor(ProtectedProcesses.Of("dns", null, dnsServer), TransportProtocol.Tcp,
            remotePort: 51234, payloadLength: 1400, closesFlow: false, pcLimitCounts: true, hasAppLimit: false);

        Assert.False(limits.Any);
    }

    [Fact]
    public void AProgramCopiedToDnsExe_StillCountsTowardTheWholePcLimit()
    {
        var copy = Path.Combine(Path.GetTempPath(), "dns.exe");
        var limits = WinDivertInterceptor.LimitsFor(ProtectedProcesses.Of("dns", null, copy), TransportProtocol.Tcp,
            remotePort: 443, payloadLength: 1400, closesFlow: false, pcLimitCounts: true, hasAppLimit: false);

        Assert.True(limits.WholePc);
    }

    [Fact]
    public void WindowsServices_NeverGetAnAppLimit()
    {
        var service = WinDivertInterceptor.LimitsFor(ProcessProtection.Windows, TransportProtocol.Tcp, 443, 1400, closesFlow: false,
            pcLimitCounts: false, hasAppLimit: true);
        var networking = WinDivertInterceptor.LimitsFor(ProcessProtection.Networking, TransportProtocol.Tcp, 443, 1400,
            closesFlow: false, pcLimitCounts: false, hasAppLimit: true);
        var app = WinDivertInterceptor.LimitsFor(ProcessProtection.None, TransportProtocol.Tcp, 443, 1400, closesFlow: false,
            pcLimitCounts: false, hasAppLimit: true);

        Assert.False(service.Any);
        Assert.False(networking.Any);
        Assert.True(app.App);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, true, true)]
    [InlineData(1, false, true)]
    public void PacketWithNoData_WaitsOnlyWhenItClosesTheFlow(int payloadLength, bool closesFlow, bool waits)
    {
        // An upload's ACKs come in on the download side. Holding them behind a download cap's
        // queue slowed the upload too.
        var limits = WinDivertInterceptor.LimitsFor(ProcessProtection.None, TransportProtocol.Tcp, 443, payloadLength, closesFlow,
            pcLimitCounts: true, hasAppLimit: true);

        Assert.Equal(waits, limits.WholePc);
        Assert.Equal(waits, limits.App);
    }

    // The packet loop's own step, from a packet's facts to whether it goes, waits or is dropped.
    // The parts above were tested, but how the loop joined them wasn't: dropping WinDivert's
    // loopback flag or charging the wrong bucket there failed no test.
    private const uint ServicePid = 1_204;
    private const uint KernelPid = SocketOwners.SystemProcessId;
    private const uint AppPid = 1;

    private WinDivertInterceptor.PacketFate ChargeDownload(ProcessRateLimiter limiter, uint processId, ProcessProtection protection,
        string remote, bool loopback = false, int remotePort = 443, TransportProtocol protocol = TransportProtocol.Tcp,
        TunnelAdapters.Side side = TunnelAdapters.Side.Ordinary, int payloadLength = 1000)
    {
        using var scheduler = new PacketScheduler();
        var fate = WinDivertInterceptor.Charge(limiter, scheduler, processId, protection, protocol,
            remotePort, payloadLength, closesFlow: false, isOutbound: false, IPAddress.Parse(remote), loopback, side,
            out var delay);
        Assert.Equal(fate == WinDivertInterceptor.PacketFate.Delay, delay > TimeSpan.Zero);
        return fate;
    }

    private ProcessRateLimiter LimiterWithItsPcLimitUsedUp(WholePcLimit limit)
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(limit);
        Assert.True(limiter.TryReserveWholePc(TokenBucket.MinBurstBytes, isUpload: false, MaxDelay, out _));
        return limiter;
    }

    [Fact]
    public void Charge_AnAppLeftOut_GoesWhileOthersWaitAndItsOwnLimitStillHolds()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(50_000));
        var flows = new FlowTracker();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), 40_001,
            IPAddress.Parse("93.184.216.34"), 443), AppPid, "game", @"C:\Games\game.exe");
        var rules = new RuleEngine();
        var reconciler = new RuleReconciler(rules, limiter, flows);
        rules.OnRulesChanged += reconciler.ReconcileAfterRuleChange;
        var rule = new BandwidthRule { ProcessName = "game", Action = RuleAction.Allow, SkipPcLimit = true };

        rules.AddRule(rule);

        Assert.Equal(WinDivertInterceptor.PacketFate.Send, ChargeDownload(limiter, AppPid, ProcessProtection.None, "93.184.216.34"));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, ChargeDownload(limiter, ServicePid, ProcessProtection.None, "93.184.216.34"));

        // The same rule with a limit of its own, used up.
        var limited = rule.Clone();
        limited.Action = RuleAction.Limit;
        limited.DownloadBytesPerSecond = 50_000;
        rules.UpdateRule(limited);
        Assert.True(limiter.TryReserve(AppPid, TokenBucket.MinBurstBytes, isUpload: false, MaxDelay, out _));

        Assert.True(limiter.SkipsPcLimit(AppPid));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, ChargeDownload(limiter, AppPid, ProcessProtection.None, "93.184.216.34"));
    }

    [Theory]
    [InlineData("93.184.216.34", "192.168.1.20")]
    [InlineData("2606:2800:220:1::1", "fd12:3456::20")]
    [InlineData("2606:2800:220:1::1", "fe80::20")]
    [InlineData("93.184.216.34", "::ffff:10.0.0.20")]
    public void AnInternetOnlyLimit_HoldsADownloadAndLeavesTheNasAlone(string server, string nas)
    {
        const long rate = 1_048_576;
        var limiter = NewLimiter();
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "backup", DownloadBytesPerSecond = rate, TrafficScope = TrafficScope.Internet });
        rules.AddRule(new BandwidthRule { ProcessName = "player", Action = RuleAction.Block, TrafficScope = TrafficScope.Local });
        new RuleReconciler(rules, limiter, new FlowTracker()).ReconcileAfterRuleChange();
        using var scheduler = new PacketScheduler();
        BandwidthRule? RuleFor(string app, string remote, bool loopback = false, bool pastALink = false) =>
            rules.FindMatchingRuleReadOnly(app, null, IPAddress.Parse(remote), 443, "Tcp", loopback: loopback, pastALink: pastALink);
        (long Sent, bool Waited) Copy(string remote)
        {
            var rule = RuleFor("backup", remote);
            long sent = 0;
            bool waited = false;
            for (int i = 0; i < 1_000; i++)
            {
                var fate = WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None, TransportProtocol.Tcp,
                    443, 1460, closesFlow: false, isOutbound: false, IPAddress.Parse(remote), loopback: false,
                    TunnelAdapters.Side.Ordinary, out _, matchingRule: rule);
                if (fate != WinDivertInterceptor.PacketFate.Drop)
                    sent += 1460;
                waited |= fate != WinDivertInterceptor.PacketFate.Send;
            }
            return (sent, waited);
        }

        var download = Copy(server);
        Assert.True(download.Waited);
        // What the limit lets through in the longest wait, and its 50 ms burst.
        double most = rate * (PacketScheduler.MaxDelay.TotalSeconds + 0.05);
        Assert.InRange(download.Sent, most - 1460, most);
        Assert.Equal((1_460_000, false), Copy(nas));

        Assert.Null(RuleFor("player", server));
        Assert.Equal(RuleAction.Block, RuleFor("player", nas)?.Action);
        // Between two programs on this PC it's neither.
        Assert.Null(RuleFor("player", nas, loopback: true));
        Assert.Null(RuleFor("backup", server, loopback: true));
    }

    [Fact]
    public void Charge_AWindowsServiceDownload_WaitsForTheWholePcLimit()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, ChargeDownload(limiter, ServicePid, ProcessProtection.Windows, "203.0.113.9"));
        // A kernel VPN tunnel's carrier is System's UDP.
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, KernelPid, ProcessProtection.Windows, "203.0.113.9", remotePort: 51820,
                protocol: TransportProtocol.Udp));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, ServicePid, ProcessProtection.Windows, "203.0.113.9", remotePort: 123,
                protocol: TransportProtocol.Udp));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, ServicePid, ProcessProtection.Windows, "203.0.113.9", remotePort: 53));
    }

    [Fact]
    public void Charge_AKernelVpnOnTheNtpOrDnsPort_StillWaitsForTheWholePcLimit()
    {
        // Its tunnel side doesn't count, so letting this through would count it nowhere.
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, KernelPid, ProcessProtection.Windows, "203.0.113.9", remotePort: 123,
                protocol: TransportProtocol.Udp, payloadLength: 1400));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, KernelPid, ProcessProtection.Windows, "203.0.113.9", remotePort: 53,
                protocol: TransportProtocol.Udp, payloadLength: 1400));
    }

    [Fact]
    public void Charge_APacketOnAVpnTunnel_CountsOnlyWhenItLeavesEncrypted()
    {
        // An app's download crosses WinDivert twice with a VPN up: on the tunnel adapter as the
        // app's, and on the real one as the VPN's encrypted UDP. Only the second one counts.
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));

        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "203.0.113.9",
                side: TunnelAdapters.Side.CountedOnItsCarrier));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, KernelPid, ProcessProtection.Windows, "198.51.100.7", remotePort: 51820,
                protocol: TransportProtocol.Udp));
    }

    [Fact]
    public void Charge_PastADialUpOrWindowsVpnLink_APrivateAddressIsNoLocalTraffic()
    {
        // A company network behind a VPN uses private addresses. Past Windows' own VPN link,
        // that's the only place its traffic counts, local network or not.
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "10.20.30.40", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "fd12:3456::1", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "10.20.30.40"));
        // Link-local and multicast never get past the link, and traffic within the PC never counts.
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "169.254.10.1", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "224.0.0.251", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "fe80::1", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "127.0.0.5", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "10.20.30.40", loopback: true,
                side: TunnelAdapters.Side.PastALink));
    }

    [Fact]
    public void Charge_OnATunnelCountedHere_ThePrivateAddressesInsideStayLocal()
    {
        // Every tunnel counts here while some uncounted carrier is out, IPsec domain isolation
        // included, so a WireGuard tunnel to 10.x would count inside and again as its UDP.
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));

        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "10.20.30.40", side: TunnelAdapters.Side.CountsHere));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "203.0.113.9", side: TunnelAdapters.Side.CountsHere));
    }

    [Fact]
    public void Charge_OnATunnelCountedOnItsCarrier_NothingCountsEvenWithTheLocalNetworkIncluded()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000) with { IncludeLan = true });

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "10.20.30.40"));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "10.20.30.40",
                side: TunnelAdapters.Side.CountedOnItsCarrier));
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.15.255.255", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("fec0::1", true)]
    [InlineData("feff::1", true)]
    [InlineData("::ffff:10.1.2.3", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("169.254.1.1", false)]
    [InlineData("::ffff:169.254.1.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("febf:ffff::1", false)]
    [InlineData("224.0.0.251", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("ff02::1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("127.0.0.5", false)]
    [InlineData("::1", false)]
    public void PastALink_PrivateAddressesCount_ButNotWhatStaysOnTheLink(string remote, bool counts)
    {
        Assert.Equal(counts, PcLimitScope.Applies(Down(1000), isUpload: false, IPAddress.Parse(remote), loopback: false,
            pastALink: true));
    }

    [Fact]
    public void Charge_AnAppWithItsOwnLimit_IsHeldToItOnAVpnTunnelToo()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(10_000));
        limiter.SetLimit(AppPid, downloadBytesPerSecond: 1_000, uploadBytesPerSecond: 0);
        Assert.True(limiter.TryReserve(AppPid, TokenBucket.MinBurstBytes, isUpload: false, wholePc: false, MaxDelay, out _));

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, "203.0.113.9",
                side: TunnelAdapters.Side.CountedOnItsCarrier, payloadLength: 100));
        // The whole-PC limit's bucket is still full: the packet counts there on its way out encrypted.
        Assert.True(limiter.TryReserveWholePc(TokenBucket.MinBurstBytes, isUpload: false, MaxDelay, out var pcDelay));
        Assert.Equal(TimeSpan.Zero, pcDelay);
    }

    [Fact]
    public void Charge_ASvchostWithOnlyNetworkingInIt_IsNeverHeld()
    {
        // DNS over HTTPS from Dnscache waited behind a big download and stalled every lookup.
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));
        limiter.SetLimit(ServicePid, downloadBytesPerSecond: 1, uploadBytesPerSecond: 1);

        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, ServicePid, ProcessProtection.Networking, "203.0.113.9"));
    }

    [Theory]
    [InlineData("192.168.1.27")]
    [InlineData("203.0.113.9")]
    public void Charge_TrafficThatNeverLeavesThePc_GoesStraightThrough(string ownAddress)
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000) with { IncludeLan = true });

        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, ownAddress, loopback: true));
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeDownload(limiter, AppPid, ProcessProtection.None, ownAddress, loopback: false));
    }

    private WinDivertInterceptor.PacketFate ChargeUnownedDownload(ProcessRateLimiter limiter, string remote,
        bool loopback = false, TunnelAdapters.Side side = TunnelAdapters.Side.Ordinary, int remotePort = 443)
    {
        using var scheduler = new PacketScheduler();
        var fate = WinDivertInterceptor.ChargeUnowned(limiter, scheduler, remotePort, payloadLength: 1000,
            closesFlow: false, isOutbound: false, IPAddress.Parse(remote), loopback, side, out var delay);
        Assert.Equal(fate == WinDivertInterceptor.PacketFate.Delay, delay > TimeSpan.Zero);
        return fate;
    }

    [Fact]
    public void Charge_APacketNoProgramOwns_CountsLikeTheKernelsOwnWithNoAppLimit()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));
        // Nothing names it, so no app limit can reach it, whatever has one.
        limiter.SetLimit(WinDivertInterceptor.UnownedTrafficId, downloadBytesPerSecond: 1, uploadBytesPerSecond: 1);

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, ChargeUnownedDownload(limiter, "203.0.113.9"));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, ChargeUnownedDownload(limiter, "203.0.113.9", remotePort: 53));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, ChargeUnownedDownload(limiter, "203.0.113.9", loopback: true));
        // A tunnel's own side counts on its carrier, as the PC's own packets do.
        Assert.Equal(WinDivertInterceptor.PacketFate.Send,
            ChargeUnownedDownload(limiter, "203.0.113.9", side: TunnelAdapters.Side.CountedOnItsCarrier));
        // Past a Windows VPN link a private address is the company network, which counts.
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay,
            ChargeUnownedDownload(limiter, "10.20.30.40", side: TunnelAdapters.Side.PastALink));
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, ChargeUnownedDownload(limiter, "10.20.30.40"));
    }

    [Fact]
    public void Charge_AnAppWithItsOwnLimit_WaitsForItsOwnLimitToo()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(100_000_000));
        limiter.SetLimit(AppPid, downloadBytesPerSecond: 10_000, uploadBytesPerSecond: 0);
        Assert.True(limiter.TryReserve(AppPid, TokenBucket.MinBurstBytes, isUpload: false, wholePc: false, MaxDelay, out _));

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, ChargeDownload(limiter, AppPid, ProcessProtection.None, "203.0.113.9"));
    }

    [Fact]
    public void Charge_AnUploadUnderADownloadCap_GoesStraightOut()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));

        using var scheduler = new PacketScheduler();
        var fate = WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None,
            TransportProtocol.Tcp, 443, payloadLength: 1000, closesFlow: false, isOutbound: true,
            IPAddress.Parse("203.0.113.9"), loopback: false, side: TunnelAdapters.Side.Ordinary, out var delay);

        Assert.Equal(WinDivertInterceptor.PacketFate.Send, fate);
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Fact]
    public void Charge_AnAppWithItsOwnLimit_StillWaitsForTheWholePcLimit()
    {
        // Its own limit has room. Charging only that one would let it past the shared one.
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));
        limiter.SetLimit(AppPid, downloadBytesPerSecond: 100_000_000, uploadBytesPerSecond: 0);

        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, ChargeDownload(limiter, AppPid, ProcessProtection.None, "203.0.113.9"));
    }

    [Fact]
    public void Charge_WithItsAppsQueueFull_IsDroppedAndChargesNothing()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(10_000));
        using var scheduler = new PacketScheduler();
        var address = new WinDivertAddress[1];
        for (var i = 0; i < PacketScheduler.MaxQueuePerProcess; i++)
            scheduler.Enqueue(AppPid, new byte[40], address, PacketScheduler.MaxDelay);

        var full = WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None, TransportProtocol.Tcp,
            443, payloadLength: 1000, closesFlow: false, isOutbound: false, IPAddress.Parse("203.0.113.9"),
            loopback: false, side: TunnelAdapters.Side.Ordinary, out var noDelay);
        var other = WinDivertInterceptor.Charge(limiter, scheduler, AppPid + 1, ProcessProtection.None, TransportProtocol.Tcp,
            443, payloadLength: 1000, closesFlow: false, isOutbound: false, IPAddress.Parse("203.0.113.9"),
            loopback: false, side: TunnelAdapters.Side.Ordinary, out var otherDelay);

        Assert.Equal(WinDivertInterceptor.PacketFate.Drop, full);
        Assert.Equal(TimeSpan.Zero, noDelay);
        // Another app's packet waits for its own 1000 bytes only.
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, other);
        Assert.Equal(TimeSpan.FromSeconds(0.1), otherDelay);
    }

    [Fact]
    public void Charge_APacketFreeToGo_StillWaitsBehindItsAppsQueuedPackets()
    {
        // A bucket can have room again before the packets charged ahead of it have left. Sent at
        // once, the next packet overtook them, and TCP read that as loss.
        var limiter = NewLimiter();
        limiter.SetLimit(AppPid, downloadBytesPerSecond: 100_000_000, uploadBytesPerSecond: 100_000_000);
        using var scheduler = new PacketScheduler();
        scheduler.Enqueue(AppPid, new byte[40], new WinDivertAddress[1], PacketScheduler.MaxDelay);

        var behind = WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None, TransportProtocol.Tcp,
            443, payloadLength: 1000, closesFlow: false, isOutbound: false, IPAddress.Parse("203.0.113.9"),
            loopback: false, side: TunnelAdapters.Side.Ordinary, out var behindDelay);
        var otherWay = WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None, TransportProtocol.Tcp,
            443, payloadLength: 1000, closesFlow: false, isOutbound: true, IPAddress.Parse("203.0.113.9"),
            loopback: false, side: TunnelAdapters.Side.Ordinary, out _);

        // It joins the queue with no wait of its own, behind the packet already there.
        Assert.Equal(WinDivertInterceptor.PacketFate.Delay, behind);
        Assert.Equal(TimeSpan.Zero, behindDelay);
        // Nothing is queued the other way, so an upload isn't held behind a download.
        Assert.Equal(WinDivertInterceptor.PacketFate.Send, otherWay);
    }

    [Fact]
    public void Charge_PastTheLongestWait_IsDropped()
    {
        var limiter = LimiterWithItsPcLimitUsedUp(Down(1_000));

        using var scheduler = new PacketScheduler();
        var fate = WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None,
            TransportProtocol.Tcp, 443, payloadLength: 60_000, closesFlow: false, isOutbound: false,
            IPAddress.Parse("203.0.113.9"), loopback: false, side: TunnelAdapters.Side.Ordinary, out _);

        Assert.Equal(WinDivertInterceptor.PacketFate.Drop, fate);
    }

    // A 200 KB/s limit, an app sending 200-byte frames as fast as it can, and a download's ACKs.
    [Theory]
    [InlineData(1, 0.95, 1.05)]
    // More ACKs than the limit has room for: they all go, and data keeps its quarter.
    [InlineData(8, 2.3, 2.5)]
    public void Charge_SmallPacketsAndAcks_CountAsTheyAreOnTheWire(int acksPerMs, double low, double high)
    {
        const int limit = 200_000;
        const int seconds = 10;
        var limiter = NewLimiter();
        limiter.SetPcLimit(new WholePcLimit { UploadBytesPerSecond = limit });
        using var scheduler = new PacketScheduler();
        WinDivertInterceptor.PacketFate Send(int payload, int packet, out TimeSpan delay) =>
            WinDivertInterceptor.Charge(limiter, scheduler, AppPid, ProcessProtection.None, TransportProtocol.Tcp, 443, payload,
                closesFlow: false, isOutbound: true, IPAddress.Parse("203.0.113.9"), loopback: false,
                side: TunnelAdapters.Side.Ordinary, out delay, headerBytes: WinDivertInterceptor.HeaderBytes(packet, payload));

        long onTheWire = 0;
        for (_now = 0; _now < (seconds + 2) * 1000; _now++)
        {
            bool counted = _now >= 2000;
            for (int i = 0; i < acksPerMs; i++)
            {
                Assert.Equal(WinDivertInterceptor.PacketFate.Send, Send(0, 40, out var ackDelay));
                Assert.Equal(TimeSpan.Zero, ackDelay);
                onTheWire += counted ? 54 : 0;
            }
            for (int i = 0; i < 3; i++)
            {
                double leaves = _now;
                if (Send(146, 186, out var delay) != WinDivertInterceptor.PacketFate.Drop
                    && (leaves += delay.TotalMilliseconds) is >= 2000 and < (seconds + 2) * 1000)
                    onTheWire += 200;
            }
        }

        Assert.InRange(onTheWire / (double)(limit * seconds), low, high);
    }

    [Fact]
    public void WholePcOnly_ChargesTheSharedLimitAndNotTheApps()
    {
        var limiter = NewLimiter();
        limiter.SetLimit(1, downloadBytesPerSecond: 1000, uploadBytesPerSecond: 0);
        limiter.SetPcLimit(Down(100_000));

        Assert.True(limiter.TryReserveWholePc(5_000, isUpload: false, MaxDelay, out var first));
        Assert.True(limiter.TryReserveWholePc(2_500, isUpload: false, MaxDelay, out var second));
        Assert.True(limiter.TryReserve(1, 60_000, isUpload: false, wholePc: false, MaxDelay, out var appsOwn));

        Assert.Equal(TimeSpan.Zero, first);
        Assert.Equal(TimeSpan.FromSeconds(0.025), second);
        Assert.Equal(TimeSpan.Zero, appsOwn);
    }

    [Fact]
    public void WholePcOnly_PastTheLongestWait_IsDroppedAndChargesNothing()
    {
        var limiter = NewLimiter();
        limiter.SetPcLimit(Down(1_000));
        limiter.TryReserveWholePc(TokenBucket.MinBurstBytes, isUpload: false, MaxDelay, out _);

        Assert.False(limiter.TryReserveWholePc(3_000, isUpload: false, MaxDelay, out var dropped));
        Assert.True(limiter.TryReserveWholePc(100, isUpload: false, MaxDelay, out var next));

        Assert.Equal(TimeSpan.Zero, dropped);
        Assert.Equal(TimeSpan.FromSeconds(0.1), next);
    }

    [Fact]
    public void WholePcOnly_WithNoLimitThatWay_NeverWaits()
    {
        var limiter = NewLimiter();
        Assert.True(limiter.TryReserveWholePc(1_000_000, isUpload: false, MaxDelay, out var none));
        limiter.SetPcLimit(Down(1000));
        Assert.True(limiter.TryReserveWholePc(1_000_000, isUpload: true, MaxDelay, out var otherWay));

        Assert.Equal(TimeSpan.Zero, none);
        Assert.Equal(TimeSpan.Zero, otherWay);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"includeLan":true}""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("1024")]
    [InlineData("")]
    public void Parse_WithNoRate_SaysWhatsMissing(string json)
    {
        Assert.Null(WholePcLimit.Parse(json, out var problem));
        Assert.NotNull(problem);
    }

    [Theory]
    [InlineData("DownloadBytes")]
    [InlineData("download")]
    [InlineData("uploadKBps")]
    public void Parse_WithAMisspelledField_NamesIt(string field)
    {
        var json = $"{{\"{field}\":1024,\"uploadBytesPerSecond\":0}}";

        Assert.Null(WholePcLimit.Parse(json, out var problem));
        Assert.Contains($"\"{field}\"", problem);
    }

    [Fact]
    public void Parse_TakesFieldNamesInAnyCase()
    {
        var limit = WholePcLimit.Parse("""{"DownloadBytesPerSecond":2048,"INCLUDELAN":true}""", out var problem);

        Assert.Null(problem);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2048, IncludeLan = true }, limit);
    }

    [Theory]
    [InlineData("""{"downloadBytesPerSecond":"fast"}""", "invalid JSON")]
    [InlineData("""{"downloadBytesPerSecond":null}""", "invalid JSON")]
    [InlineData("""{"downloadBytesPerSecond":-1}""", "negative")]
    [InlineData("""{"downloadBytesPerSecond":""", "invalid JSON")]
    public void Parse_WithABadValue_SaysWhy(string json, string why)
    {
        Assert.Null(WholePcLimit.Parse(json, out var problem));
        Assert.Contains(why, problem);
    }

    [Theory]
    // The last copy won, so a second spelling set to 0 switched the limit off.
    [InlineData("""{"downloadBytesPerSecond":1048576,"DownloadBytesPerSecond":0}""", "downloadBytesPerSecond")]
    [InlineData("""{"uploadBytesPerSecond":1024,"uploadBytesPerSecond":0}""", "uploadBytesPerSecond")]
    [InlineData("""{"downloadBytesPerSecond":1024,"includeLan":true,"INCLUDELAN":false}""", "includeLan")]
    public void Parse_WithAFieldGivenTwice_SaysWhich(string json, string field)
    {
        Assert.Null(WholePcLimit.Parse(json, out var problem));
        Assert.Contains($"{field} is in it more than once", problem);
    }

    [Fact]
    public void Parse_ReadsWhatTheServiceSaves()
    {
        var saved = new WholePcLimit { DownloadBytesPerSecond = 1_000_000, UploadBytesPerSecond = 65_536, IncludeLan = true };
        var json = System.Text.Json.JsonSerializer.Serialize(saved,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true });

        Assert.Equal(saved, WholePcLimit.Parse(json, out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public void DirectionWithoutACap_CountsNothing()
    {
        Assert.False(PcLimitScope.Applies(Down(1000), isUpload: true, IPAddress.Parse("8.8.8.8"), loopback: false));
        Assert.False(PcLimitScope.Applies(null, isUpload: false, IPAddress.Parse("8.8.8.8"), loopback: false));
    }

    [Fact]
    public void NegativeRate_IsAProblem()
    {
        Assert.NotNull(Down(-1).Problem());
        Assert.NotNull(new WholePcLimit { UploadBytesPerSecond = -1 }.Problem());
        Assert.Null(Down(0).Problem());
    }

    [Fact]
    public void ReadingTheLimit_IsOpenToEveryone_SettingItNeedsAdmin()
    {
        Assert.True(IpcProtocol.IsValidCommand("PC_LIMIT"));
        Assert.False(IpcProtocol.RequiresAdmin("PC_LIMIT"));
        Assert.True(IpcProtocol.RequiresAdmin("SET_PC_LIMIT"));
    }

    [Fact]
    public void Cli_Set_TurnsKilobytesIntoBytes()
    {
        var error = new StringWriter();

        var down = Cli.PcLimitBody(["--download", "1024"], error);
        var up = Cli.PcLimitBody(["--upload", "64", "--include-lan"], error);

        Assert.NotNull(down);
        Assert.Equal(1_048_576L, down["downloadBytesPerSecond"]);
        Assert.Equal(0L, down["uploadBytesPerSecond"]);
        Assert.False((bool)down["includeLan"]);
        Assert.NotNull(up);
        Assert.Equal(0L, up["downloadBytesPerSecond"]);
        Assert.Equal(65_536L, up["uploadBytesPerSecond"]);
        Assert.True((bool)up["includeLan"]);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public void Cli_SetWithNoRate_PointsAtOff()
    {
        var error = new StringWriter();

        Assert.Null(Cli.PcLimitBody(["--include-lan"], error));
        Assert.Contains("onl pc-limit off", error.ToString());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("abc")]
    [InlineData("9007199254740993")]
    public void Cli_SetWithABadRate_SaysWhichOne(string value)
    {
        var error = new StringWriter();

        Assert.Null(Cli.PcLimitBody(["--download", value], error));
        Assert.Contains($"--download value '{value}'", error.ToString());
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData(" 12 ", true)]
    [InlineData("-1", false)]
    [InlineData("1.5", false)]
    [InlineData("abc", false)]
    [InlineData("9007199254740993", false)]
    public void Dialog_TakesWholeKilobytesThatFitInBytes(string text, bool valid)
    {
        Assert.Equal(valid, SetLimitDialog.TryParseKBps(text, out _));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(1500, 1)]
    [InlineData(2048, 2)]
    public void Dialog_ShowsTheLimitInKilobytes(long bytesPerSecond, long kilobytes)
    {
        Assert.Equal(kilobytes, PcLimitText.Kilobytes(bytesPerSecond));
    }

    [Fact]
    public void Dialog_LeftAlone_SendsOnlyWhatWasTypedIn()
    {
        // The dialog showed 1 MB/s, then the CLI set 2 MB/s and counted the local network. OK
        // after typing only an upload rate sent the 1 MB/s the dialog last read, which put the
        // old download rate back whenever the app hadn't polled since.
        var sent = PcLimitText.FromDialog(downloadBytes: null, uploadBytes: 512 * 1024, includeLan: null);

        Assert.Equal("""{"uploadBytesPerSecond":524288}""", JsonSerializer.Serialize(sent, CamelCase));
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2_097_152, UploadBytesPerSecond = 524_288, IncludeLan = true },
            sent.ApplyTo(new WholePcLimit { DownloadBytesPerSecond = 2_097_152, IncludeLan = true }));
        Assert.False(PcLimitText.FromDialog(null, null, includeLan: false).ApplyTo(Down(1) with { IncludeLan = true }).IncludeLan);
        Assert.True(PcLimitText.FromDialog(null, null, null).IsEmpty);
    }

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public void Change_ReadsWhatTheAppSends()
    {
        var change = PcLimitText.FromDialog(1024, null, includeLan: true);

        var read = WholePcLimitChange.Parse(JsonSerializer.Serialize(change, CamelCase), out var problem);

        Assert.Null(problem);
        Assert.Equal(change, read);
    }

    [Theory]
    [InlineData("""{"includeLan":true}""")]
    [InlineData("""{"downloadBytesPerSecond":0}""")]
    public void Change_TakesAnyOneField(string json)
    {
        Assert.NotNull(WholePcLimitChange.Parse(json, out var problem));
        Assert.Null(problem);
    }
}

[Collection(CultureSwitchingCollection.Name)]
public sealed class PcLimitTextTests
{
    [Theory]
    // Left alone, a rate set in bytes elsewhere stays exact.
    [InlineData(null, 1_000_000, 1_000_000)]
    [InlineData(null, 500, 500)]
    [InlineData(null, 0, 0)]
    // Typed in, it's what was typed.
    [InlineData("977", 1_000_000, 1_000_448)]
    [InlineData("2", 500, 2048)]
    [InlineData("0", 1_000_000, 0)]
    [InlineData("64", 0, 65_536)]
    [InlineData("20 Mbps", 1_000_000, 2_500_000)]
    // Even the number it showed. Matching what it showed used to keep the old rate, so these
    // two rates couldn't be set over these limits at all.
    [InlineData("976", 1_000_000, 999_424)]
    [InlineData("1", 500, 1024)]
    public void Dialog_KeepsTheExactRateUnlessItWasTypedIn(string? typed, long now, long bytes) => WpfApp.Run(() =>
    {
        var current = new WholePcLimit { DownloadBytesPerSecond = now, UploadBytesPerSecond = now };
        var dialog = SetLimitDialog.ForWholePc(current);
        try
        {
            if (typed is not null)
            {
                // Cleared first, the way retyping the number that's there goes.
                dialog.DownloadBox.Text = dialog.UploadBox.Text = "";
                dialog.DownloadBox.Text = dialog.UploadBox.Text = typed;
            }
            Assert.True(dialog.ReadRates());

            var limit = PcLimitText.FromDialog(
                dialog.DownloadEdited ? dialog.DownloadBytesPerSecond : null,
                dialog.UploadEdited ? dialog.UploadBytesPerSecond : null,
                includeLan: null).ApplyTo(current);

            Assert.Equal(bytes, limit.DownloadBytesPerSecond);
            Assert.Equal(bytes, limit.UploadBytesPerSecond);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void Dialog_SaysWhichLimitItChanges_AndShowsThatOne() => WpfApp.Run(() =>
    {
        var usual = new WholePcLimit { DownloadBytesPerSecond = 2_048_000 };
        var gaming = new WholePcLimit { DownloadBytesPerSecond = 512_000, IncludeLan = true };
        var dialog = SetLimitDialog.ForWholePc(usual, profile: "Gaming", own: gaming);
        try
        {
            Assert.True(dialog.IsForProfile);
            Assert.Equal("500", dialog.DownloadBox.Text);
            Assert.Contains("Gaming", dialog.ProcessLabel);

            dialog.ProfileBox.IsChecked = false;
            Assert.Equal("2000", dialog.DownloadBox.Text);
            Assert.False(dialog.IncludeLan);
            Assert.DoesNotContain("Gaming", dialog.ProcessLabel);
            // Filling in the other limit isn't typing one.
            Assert.False(dialog.DownloadEdited || dialog.IncludeLanChanged);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void Suggest_FillsInNinetyPercentOfTheHighestSpeedInTheHistory()
    {
        long tick = 0;
        var limiter = new ProcessRateLimiter();
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), limiter, sampleOnTimer: false, tickMs: () => tick);
        TrafficUsageDelta Interval(int megabytes, long ms = 10_000)
        {
            monitor.RecordInternetBytes(megabytes * 1024 * 1024, megabytes * 1024 * 1024, isUpload: false);
            tick += ms;
            return monitor.TakeUsage();
        }
        var folder = Directory.CreateTempSubdirectory("onl-suggest").FullName;
        try
        {
            using var db = new TrafficStatsDb(Path.Combine(folder, "traffic.db"));
            db.RecordUsage(Interval(100));
            db.RecordUsage(Interval(40));
            // A burst read after a moment, and a line the limit was holding, say nothing about its speed.
            db.RecordUsage(Interval(400, ms: 1000));
            limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = 1 });
            db.RecordUsage(Interval(4000));

            var suggestion = db.SuggestPcLimit();

            Assert.Equal(10 * 1024 * 1024, suggestion.HighestDownloadBytesPerSecond);
            Assert.Equal(9 * 1024 * 1024, suggestion.DownloadBytesPerSecond);
            Assert.Equal(0, suggestion.HighestUploadBytesPerSecond);

            WpfApp.Run(() =>
            {
                var help = new PcLimitHelp(() => Task.FromResult<PcLimitSuggestion?>(suggestion),
                    () => throw new InvalidOperationException("the check only runs from its button"));
                var dialog = SetLimitDialog.ForWholePc(new WholePcLimit { UploadBytesPerSecond = 256 * 1024 }, help);
                try
                {
                    dialog.SuggestAsync().GetAwaiter().GetResult();

                    Assert.Equal("9216", dialog.DownloadBox.Text);
                    Assert.True(dialog.DownloadEdited);
                    Assert.Equal("256", dialog.UploadBox.Text);
                    Assert.False(dialog.UploadEdited);
                    Assert.Equal(PcLimitHelp.TextOf(suggestion), dialog.HelpText.Text);
                }
                finally { dialog.Close(); }
            });
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task RoundTripCheck_MeasuresTheQuietLine_ThenWaitsForTheUsersDownload()
    {
        const long fast = 12_000_000;
        var steps = new List<RoundTripStep>();
        long speed = fast;
        int waits = 0, pings = 0;
        var check = new RoundTripCheck(
            _ => Task.FromResult<long?>(++pings % 7 == 0 ? null : speed >= fast ? 180 : 14),
            _ => Task.FromResult(speed),
            (_, _) =>
            {
                // The user stops one download, then starts another once asked.
                if (steps[^1] == RoundTripStep.WaitingForQuiet && ++waits == 3)
                    speed = 0;
                if (steps[^1] == RoundTripStep.WaitingForDownload && ++waits == 9)
                    speed = fast;
                return Task.CompletedTask;
            });

        var report = await check.RunAsync((step, _) => steps.Add(step), TestContext.Current.CancellationToken);

        Assert.Equal(new RoundTripReport(RoundTripOutcome.Done, 14, 180, fast), report);
        Assert.Equal([RoundTripStep.WaitingForQuiet, RoundTripStep.MeasuringQuiet, RoundTripStep.WaitingForDownload, RoundTripStep.MeasuringDownload], steps);
        Assert.Equal(40, pings);

        speed = 0;
        var alone = await new RoundTripCheck(_ => Task.FromResult<long?>(14), _ => Task.FromResult(speed), (_, _) => Task.CompletedTask)
            .RunAsync((_, _) => { }, TestContext.Current.CancellationToken);
        Assert.Equal(new RoundTripReport(RoundTripOutcome.NoDownload, 14), alone);
    }

    [Fact]
    public void Off_SaysSo()
    {
        Assert.Equal(LocalizationManager.Text("PcLimit_Off"), PcLimitText.Rates(WholePcLimit.Off));
        Assert.Equal(LocalizationManager.Text("PcLimit_OffHint"), PcLimitText.Scope(WholePcLimit.Off with { IncludeLan = true }));
    }

    [Fact]
    public void On_ShowsEachCappedDirection()
    {
        var both = new WholePcLimit { DownloadBytesPerSecond = 2 * 1024 * 1024, UploadBytesPerSecond = 512 * 1024 };
        var upOnly = new WholePcLimit { UploadBytesPerSecond = 512 * 1024, IncludeLan = true };

        Assert.Equal($"↓ {ProcessViewModel.FormatBytes(2 * 1024 * 1024)}  ↑ {ProcessViewModel.FormatBytes(512 * 1024)}",
            PcLimitText.Rates(both));
        Assert.Equal($"↑ {ProcessViewModel.FormatBytes(512 * 1024)}", PcLimitText.Rates(upOnly));
        Assert.Equal(LocalizationManager.Text("PcLimit_InternetOnly"), PcLimitText.Scope(both));
        Assert.Equal(LocalizationManager.Text("PcLimit_WithLan"), PcLimitText.Scope(upOnly));
    }
}

// The card's state used to live in the main window's view model, which tests can't build, so
// nothing caught a regression in what it shows after a change fails.
[Collection(CultureSwitchingCollection.Name)]
public sealed class PcLimitCardTests
{
    private static readonly WholePcLimit OneMeg = new() { DownloadBytesPerSecond = 1_048_576 };

    [Fact]
    public void AChangeWithNoService_SaysSoAndKeepsTheLimit()
    {
        var card = new PcLimitCard();

        card.Answered(null, OneMeg);

        Assert.Equal(WholePcLimit.Off, card.Limit);
        Assert.Equal(LocalizationManager.Text("Rules_NoService"), card.Error);
        Assert.Equal(card.Error, card.Hint);
    }

    [Fact]
    public void AppsLeftOut_AreCountedOnceEachWhileALimitIsOn()
    {
        var card = new PcLimitCard();
        ProcessTrafficInfo[] apps =
        [
            new() { ProcessId = 1, ProcessName = "game", ProcessPath = @"C:\Games\game.exe", SkipsPcLimit = true },
            new() { ProcessId = 2, ProcessName = "game", ProcessPath = @"C:\Games\GAME.exe", SkipsPcLimit = true },
            new() { ProcessId = 3, ProcessName = "steam", ProcessPath = @"C:\Games\steam.exe" }
        ];

        Assert.True(card.ReportLeftOut(apps));
        Assert.Equal(LocalizationManager.Text("PcLimit_OffHint"), card.Hint);

        card.Report(OneMeg);

        Assert.False(card.ReportLeftOut(apps));
        Assert.Equal(LocalizationManager.Format("PcLimit_InternetOnlyLeftOut", 1), card.Hint);
    }

    [Fact]
    public void AChangeTheServiceTurnsDown_GivesItsReason()
    {
        var card = new PcLimitCard();

        card.Answered("""{"error":"no rate in it"}""", OneMeg);

        Assert.Equal(LocalizationManager.Format("Rules_ServiceError", "no rate in it"), card.Hint);
        Assert.Equal(WholePcLimit.Off, card.Limit);
    }

    [Fact]
    public void AChangeThatTakes_ShowsWhatTheServiceSaysItSet()
    {
        var card = new PcLimitCard();
        card.Answered(null, OneMeg);

        card.Answered("""{"downloadBytesPerSecond":1000000,"uploadBytesPerSecond":0,"includeLan":true}""", OneMeg);

        Assert.Null(card.Error);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 1_000_000, IncludeLan = true }, card.Limit);
        Assert.Equal(PcLimitText.Scope(card.Limit), card.Hint);
    }

    // A reply with a field it doesn't know isn't a limit, so the one sent showed instead. Someone
    // else's change can be in the reply too.
    [Fact]
    public void AChangeThatCouldntBeSaved_StillShowsWhatTheServiceSaysItSet()
    {
        var card = new PcLimitCard();

        card.Answered("""
            {"downloadBytesPerSecond":1000000,"uploadBytesPerSecond":0,"includeLan":true,
             "notSaved":{"kind":"change","file":"pc-limit.json","reason":"The disk is full.","message":"m"}}
            """, OneMeg);

        Assert.Null(card.Error);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 1_000_000, IncludeLan = true }, card.Limit);
    }

    [Theory]
    [InlineData("OK")]
    // Any JSON object read as a limit, with what it lacked as 0, so these showed it as off.
    [InlineData("{}")]
    [InlineData("""{"ok":true}""")]
    public void AnAnswerThatIsntALimit_ShowsTheOneSent(string reply)
    {
        var card = new PcLimitCard();

        card.Answered(reply, OneMeg);

        Assert.Null(card.Error);
        Assert.Equal(OneMeg, card.Limit);
    }

    [Fact]
    public void TheSameLimitPolledAgain_LeavesTheErrorUp()
    {
        var card = new PcLimitCard();
        card.Answered(null, OneMeg);

        Assert.False(card.Report(WholePcLimit.Off));
        Assert.False(card.ReportReply("""{"downloadBytesPerSecond":0,"uploadBytesPerSecond":0,"includeLan":false}"""));
        Assert.NotNull(card.Error);
    }

    [Fact]
    public void ALimitChangedFromElsewhere_ClearsTheError()
    {
        var card = new PcLimitCard();
        card.Answered(null, OneMeg);

        Assert.True(card.ReportReply("""{"downloadBytesPerSecond":2097152,"uploadBytesPerSecond":0,"includeLan":true}"""));

        Assert.Null(card.Error);
        Assert.Equal(2_097_152, card.Limit.DownloadBytesPerSecond);
    }

    [Fact]
    public void Reconnecting_ClearsTheErrorOnce()
    {
        var card = new PcLimitCard();
        card.Answered(null, OneMeg);

        Assert.True(card.Reconnected());
        Assert.False(card.Reconnected());
        Assert.Null(card.Error);
    }

    [Theory]
    // A service from before the whole-PC limit doesn't know the command.
    [InlineData("""{"error":"unknown command"}""")]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"ok":true}""")]
    public void APollWithNoLimitInIt_ChangesNothing(string? reply)
    {
        var card = new PcLimitCard();
        card.Report(OneMeg);

        Assert.False(card.ReportReply(reply));
        Assert.Equal(OneMeg, card.Limit);
        Assert.Null(card.Error);
    }
}
