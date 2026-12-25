using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// A dropped packet costs nothing. Charged all the same, it used up room under the limit that
/// nothing was sent for, and the app ran slower than its limit says.
/// </summary>
public sealed class RefusedPacketTests
{
    private const uint App = 4242;
    private const int Payload = 1460;
    /// <summary>One byte takes one tick, so a wait says to the byte what was charged.</summary>
    private const long Rate = TimeSpan.TicksPerSecond;
    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");
    private static readonly TimeSpan MaxDelay = PacketScheduler.MaxDelay;

    private static void Fill(PacketScheduler scheduler, PacketLine line, int bytes)
    {
        for (int size; bytes > 0; bytes -= size)
        {
            size = Math.Min(bytes, 60_000);
            scheduler.Stage(line, new byte[size], default, MaxDelay);
        }
    }

    private static int Capacity => (int)new TokenBucket(Rate).CapacityBytes;

    [Theory]
    [InlineData("app")]
    [InlineData("data cap")]
    [InlineData("whole PC")]
    [InlineData("app, data cap, whole PC")]
    [InlineData("connection rule")]
    [InlineData("connection rule, data cap, whole PC")]
    public void AtAQueueThatFillsUp_OnlyWhatGetsInIsChargedAndCounted(string limits)
    {
        var limiter = new ProcessRateLimiter(() => 0);
        var rules = new RuleEngine();
        BandwidthRule? rule = null;
        if (limits.Contains("app"))
            limiter.SetLimit(App, Rate, 0);
        if (limits.Contains("data cap"))
            limiter.SetQuotaThrottle(App, Rate);
        if (limits.Contains("whole PC"))
            limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Rate });
        if (limits.Contains("connection rule"))
        {
            rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Rate, RemotePortFilter = 443 };
            rules.AddRule(rule);
            limiter.SetRuleLimit(rule.Id, Rate, 0);
        }
        TimeSpan Next(int bytes)
        {
            Assert.True(rule is null
                ? limiter.TryReserve(App, bytes, isUpload: false, wholePc: true, MaxDelay, out var delay)
                : limiter.TryReserveRule(rule.Id, App, bytes, isUpload: false, wholePc: true, MaxDelay, out delay));
            return delay;
        }

        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var flows = new FlowTracker();
        using var interceptor = new WinDivertInterceptor(flows, limiter, rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        // Nothing drains the queue, and 1000 bytes of room are left in it.
        var line = WinDivertInterceptor.LineOf(limiter, App, rule, isOutbound: false, flow: 1);
        Fill(interceptor.Scheduler, line, LimitQueue.MaxBytes - 1000);
        interceptor.Scheduler.CommitStaged();
        long before = interceptor.Scheduler.TotalDelayed;
        Next(Capacity);

        const int connections = 5;
        for (ushort port = 50_001; port <= 50_000 + connections; port++)
        {
            flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, port, Server, 443), App, "browser", null);
            Assert.False(interceptor.ProcessNetworkPacket(WinDivertInterceptorTests.Ipv4Tcp(Server, 443, Pc, port, Payload),
                new WinDivertAddress { Layer = WinDivert.Layer.Network }));
        }
        interceptor.Scheduler.CommitStaged();

        long queued = interceptor.Scheduler.TotalDelayed - before;
        Assert.Equal(connections, queued + interceptor.Scheduler.TotalDropped);
        Assert.InRange(interceptor.Scheduler.TotalDropped, 1, connections);
        // The whole-PC limit is charged the whole frame, 54 bytes of headers with it.
        Assert.Equal(queued * (limits.Contains("whole PC") ? 1514 : Payload), Next(1).Ticks - 1);
        // They count as they leave.
        Assert.Equal(0, monitor.GetUsageTotals().Sum(u => u.TotalBytesReceived));
        interceptor.Scheduler.SetSender((_, _) => { });
        interceptor.Scheduler.Detach();
        Assert.Equal(queued * Payload, monitor.GetUsageTotals().Sum(u => u.TotalBytesReceived));
    }

    [Fact]
    public void APacketThatWasCharged_GetsAPlaceInAQueueThatFilledUpSince()
    {
        // Its connection waited in another limit's queue when the room was checked, and that one
        // was empty again by the time it was added.
        using var scheduler = new PacketScheduler();
        var line = new PacketLine(App, Guid.Empty, IsOutbound: false, Flow: 2);
        Fill(scheduler, line with { Flow = 1 }, LimitQueue.MaxBytes);
        Assert.Equal(TimeSpan.Zero, scheduler.LongestWait(line));

        scheduler.Stage(line, new byte[Payload], default, MaxDelay);

        Assert.Equal(0, scheduler.TotalDropped);
        Assert.True(scheduler.HasQueued(line));
    }

    /// <summary>
    /// One limit has nothing left and refuses packets that may not wait. The ones asked before it
    /// had room and were charged by then, and get it all back.
    /// </summary>
    [Theory]
    [InlineData("app", false)]
    [InlineData("data cap", false)]
    [InlineData("share of the whole PC", false)]
    [InlineData("whole PC", false)]
    [InlineData("connection rule", true)]
    [InlineData("data cap", true)]
    [InlineData("share of the whole PC", true)]
    [InlineData("whole PC", true)]
    public void PastTheLongestWait_EveryLimitIsWholeAgain(string refusedBy, bool underAConnectionRule) =>
        Assert.Equal(WaitsAfter(refusals: 0, refusedBy, underAConnectionRule), WaitsAfter(refusals: 1000, refusedBy, underAConnectionRule));

    /// <summary>
    /// What a packet would wait for each limit after some were refused, through processes that share
    /// only that one with the app.
    /// </summary>
    private static string WaitsAfter(int refusals, string refusedBy, bool underAConnectionRule)
    {
        const uint sharesLimit = 1, sharesCap = 2, sharesShare = 3, other = 4;
        var anyWait = TimeSpan.FromMinutes(1);
        var ruleId = Guid.NewGuid();
        var limiter = new ProcessRateLimiter(() => 0);
        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Rate });
        limiter.SetLimit(App, Rate, 0, "limit");
        limiter.SetLimit(sharesLimit, Rate, 0, "limit");
        limiter.SetQuotaThrottle(App, Rate, "cap");
        limiter.SetQuotaThrottle(sharesCap, Rate, "cap");
        limiter.SetApp(App, "browser");
        limiter.SetApp(sharesShare, "browser");
        limiter.SetRuleLimit(ruleId, Rate, 0);
        OfTheShare(1);
        OfThePc(1);

        _ = refusedBy switch
        {
            "app" => OfTheApp(Capacity),
            "data cap" => OfTheCap(Capacity),
            "connection rule" => OfTheRule(Capacity),
            // More than its half of the limit holds, with some of the whole left.
            "share of the whole PC" => OfTheShare(Capacity * 4 / 5),
            _ => OfThePc(Capacity)
        };
        for (int i = 0; i < refusals; i++)
        {
            Assert.False(underAConnectionRule
                ? limiter.TryReserveRule(ruleId, App, Payload, isUpload: false, wholePc: true, TimeSpan.Zero, out _)
                : limiter.TryReserve(App, Payload, isUpload: false, wholePc: true, TimeSpan.Zero, out _));
        }

        return $"app {OfTheApp(Capacity + 1)}, cap {OfTheCap(Capacity + 1)}, rule {OfTheRule(Capacity + 1)}, "
            + $"share {OfTheShare(Capacity / 2)}, PC {OfThePc(Capacity / 4)}, then app {OfTheApp(1)}, cap {OfTheCap(1)}, "
            + $"rule {OfTheRule(1)}, share {OfTheShare(1)}, PC {OfThePc(1)}";

        TimeSpan OfTheApp(int bytes) => Of(sharesLimit, bytes);
        TimeSpan OfTheCap(int bytes) => Of(sharesCap, bytes);
        TimeSpan Of(uint processId, int bytes)
        {
            Assert.True(limiter.TryReserve(processId, bytes, isUpload: false, anyWait, out var delay));
            return delay;
        }
        TimeSpan OfTheRule(int bytes)
        {
            Assert.True(limiter.TryReserveRule(ruleId, other, bytes, isUpload: false, wholePc: false, anyWait, out var delay));
            return delay;
        }
        TimeSpan OfTheShare(int bytes) => WholePc(sharesShare, bytes);
        TimeSpan OfThePc(int bytes) => WholePc(other, bytes);
        TimeSpan WholePc(uint processId, int bytes)
        {
            Assert.True(limiter.TryReserveWholePc(processId, bytes, isUpload: false, anyWait, out var delay));
            return delay;
        }
    }
}
