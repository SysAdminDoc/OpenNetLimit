using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.RateLimiting;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class FairShareTests
{
    private const long Limit = 1_000_000;
    private const int Packet = 1500;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(50);
    private const long AsFastAsItCan = long.MaxValue;
    private long _now;

    [Fact]
    public void Split_AppsThatWantEverything_ShareByWeight()
    {
        var shares = FairShare.Split(1700, [(16, double.PositiveInfinity), (1, double.PositiveInfinity)]);

        Assert.Equal(1600, shares[0], 3);
        Assert.Equal(100, shares[1], 3);
    }

    [Fact]
    public void Split_AnAppThatWantsLess_GetsWhatItWantsAndTheOtherTheRest()
    {
        var shares = FairShare.Split(1000, [(4, 100), (4, double.PositiveInfinity)]);

        Assert.Equal(100, shares[0], 3);
        Assert.Equal(900, shares[1], 3);
    }

    [Fact]
    public void Split_WhenEveryoneHasWhatTheyWant_TheRestGoesRoundByWeight()
    {
        var shares = FairShare.Split(1000, [(4, 100), (1, 100)]);

        Assert.Equal(100 + 800 * 4 / 5.0, shares[0], 3);
        Assert.Equal(100 + 800 * 1 / 5.0, shares[1], 3);
        Assert.Equal(1000, shares.Sum(), 3);
    }

    [Fact]
    public void Split_AHighPriorityAppThatWantsLittle_LeavesTheRestToTheLowOne()
    {
        var shares = FairShare.Split(1000, [(16, 50), (1, double.PositiveInfinity)]);

        Assert.Equal(50, shares[0], 3);
        Assert.Equal(950, shares[1], 3);
    }

    [Fact]
    public void TwoDownloadsAtNormalPriority_GetHalfEach()
    {
        // The reason shares exist: one bucket for everyone gave a nearby server 510 KB/s and a far
        // one 46 KB/s under 1 MB/s. Here the first app always asks first, as the nearby one did.
        var got = Run(NewLimiter(), new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 10);

        Assert.InRange(got[1], Limit * 0.45, Limit * 0.55);
        Assert.InRange(got[2], Limit * 0.45, Limit * 0.55);
    }

    [Fact]
    public void HighAgainstLow_SplitSixteenToOne()
    {
        var limiter = NewLimiter();
        limiter.SetPriority(1, TrafficPriority.Low);
        limiter.SetPriority(2, TrafficPriority.High);

        var got = Run(limiter, new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 10);

        Assert.InRange(got[2] / (double)got[1], 12, 21);
        Assert.InRange(got[1] + got[2], Limit * 0.95, Limit * 1.05);
    }

    [Fact]
    public void ALowPriorityAppAlone_GetsTheWholeLimit()
    {
        var limiter = NewLimiter();
        limiter.SetPriority(1, TrafficPriority.Low);

        var got = Run(limiter, new() { [1] = AsFastAsItCan }, seconds: 5);

        Assert.InRange(got[1], Limit * 0.95, Limit * 1.05);
    }

    [Fact]
    public void ASmallStreamBesideABigDownload_KeepsItsPace()
    {
        var got = Run(NewLimiter(), new() { [1] = AsFastAsItCan, [2] = 100_000 }, seconds: 10);

        Assert.InRange(got[2], 100_000 * 0.95, 100_000 * 1.05);
        // What's held back for the small one to grow into is a quarter of what it uses.
        Assert.InRange(got[1], Limit * 0.85, Limit * 0.92);
    }

    [Fact]
    public void ANewcomer_GetsItsShareRightAway()
    {
        var limiter = NewLimiter();
        Run(limiter, new() { [1] = AsFastAsItCan }, seconds: 2);

        var got = Run(limiter, new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 1, measureFrom: 0);

        Assert.InRange(got[2], Limit * 0.4, Limit * 0.6);
    }

    [Fact]
    public void RaisingAPriority_TakesHoldWithinAPeriod()
    {
        var limiter = NewLimiter();
        Run(limiter, new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 3);

        limiter.SetPriority(2, TrafficPriority.High);
        var got = Run(limiter, new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 3, measureFrom: 1);

        Assert.InRange(got[2] / (double)got[1], 3, 5);
    }

    [Fact]
    public void APriority_SurvivesALimitChangeAndGoesWithTheLimit()
    {
        var limiter = NewLimiter();
        limiter.SetPriority(7, TrafficPriority.High);
        limiter.SetLimit(7, 50_000, 0);
        Assert.Equal(TrafficPriority.High, limiter.PriorityOf(7));

        limiter.Block(7);
        Assert.Equal(TrafficPriority.High, limiter.PriorityOf(7));

        limiter.RemoveLimit(7);
        Assert.Equal(TrafficPriority.Normal, limiter.PriorityOf(7));
    }

    [Fact]
    public void APriorityAlone_LimitsNothing()
    {
        var limiter = NewLimiter();
        limiter.SetPriority(7, TrafficPriority.Low);

        Assert.True(limiter.TryReserve(7, 10_000_000, isUpload: false, wholePc: false, MaxDelay, out var delay));
        Assert.Equal(TimeSpan.Zero, delay);
        Assert.True(limiter.TryGetLimit(7, out var down, out var up));
        Assert.Equal(0, down);
        Assert.Equal(0, up);
        Assert.False(limiter.HasRateLimit(7));
    }

    [Fact]
    public void RemoveLimit_ClearsFairShareStateForExitedProcess()
    {
        var limiter = NewLimiter();
        limiter.SetPriority(7, TrafficPriority.High);
        // A second app makes 7's share 800 KB/s, less than the limit, so 7 runs up debt on its share
        // while the limit itself still has room.
        Assert.True(limiter.TryReserveWholePc(8, Packet, isUpload: false, MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(7, 800_000, isUpload: false, MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(7, 16_000, isUpload: false, MaxDelay, out var owed));
        Assert.True(owed > TimeSpan.Zero, "PID 7 should owe its share before it exits.");

        limiter.RemoveLimit(7);

        // A new process reusing PID 7 starts fresh at Normal priority with no lingering share debt.
        Assert.Equal(TrafficPriority.Normal, limiter.PriorityOf(7));
        Assert.True(limiter.TryReserveWholePc(7, Packet, isUpload: false, MaxDelay, out var delay));
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Fact]
    public void ChangingTheLimit_CarriesShareDebtOver()
    {
        // A new rate used to start every share afresh, so an app that owed its share sent its next
        // packets at once, ahead of the ones it had queued.
        var limiter = NewLimiter();
        Assert.True(limiter.TryReserveWholePc(8, Packet, isUpload: false, MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(7, 500_000, isUpload: false, MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(7, 10_000, isUpload: false, MaxDelay, out var queued));
        Assert.True(queued > TimeSpan.Zero);

        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit * 2 });

        Assert.True(limiter.TryReserveWholePc(7, Packet, isUpload: false, MaxDelay, out var next));
        Assert.True(next >= queued, $"The next packet waits {next}, less than the {queued} queued ahead of it.");
    }

    [Fact]
    public void RemovingEveryAppLimit_KeepsTheSharesOfAppsWithoutOne()
    {
        var limiter = NewLimiter();
        limiter.SetLimit(9, 5_000_000, 0);
        Assert.True(limiter.TryReserveWholePc(8, Packet, isUpload: false, MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(7, 500_000, isUpload: false, MaxDelay, out _));
        Assert.True(limiter.TryReserveWholePc(7, 10_000, isUpload: false, MaxDelay, out var queued));

        limiter.RemoveAll();

        Assert.False(limiter.HasLimit(9));
        Assert.True(limiter.TryReserveWholePc(7, Packet, isUpload: false, MaxDelay, out var next));
        Assert.True(next >= queued, $"PID 7 had no limit to remove, yet its share debt went: {next} < {queued}.");
    }

    [Fact]
    public void AnAppBackFromAPause_GetsItsShareRightAway()
    {
        // Quiet for a period but not yet idle, its share was down to 1 KB/s, so a burst when it
        // came back got a few packets through and the rest dropped until the next re-share.
        var limiter = NewLimiter();
        Run(limiter, new() { [1] = AsFastAsItCan, [2] = 100_000 }, seconds: 3);
        // Half a second without a packet from 2: two periods, short of IdleMs.
        Run(limiter, new() { [1] = AsFastAsItCan }, seconds: 0.5);

        var got = Run(limiter, new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 0.25, measureFrom: 0);

        // Its share from the first packet on. It gets more than that for now, since the 64 KB its
        // bucket saved while it was quiet goes out on top, so only the floor is checked here.
        Assert.True(got[2] >= Limit * 0.4, $"got {got[2]:N0} B/s");

        var settled = Run(limiter, new() { [1] = AsFastAsItCan, [2] = AsFastAsItCan }, seconds: 2);
        Assert.InRange(settled[2], Limit * 0.4, Limit * 0.6);
    }

    private ProcessRateLimiter NewLimiter()
    {
        var limiter = new ProcessRateLimiter(() => _now);
        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        return limiter;
    }

    /// <summary>
    /// Every 10 ms each app sends what it wants to, or as much as goes through, packet by packet
    /// in the same order each time. Returns bytes per second each got from
    /// <paramref name="measureFrom"/> seconds on (by default the last half, once shares settled).
    /// </summary>
    private Dictionary<uint, double> Run(ProcessRateLimiter limiter, Dictionary<uint, long> wants, double seconds,
        double? measureFrom = null)
    {
        double from = measureFrom ?? seconds / 2.0;
        var sent = wants.Keys.ToDictionary(pid => pid, _ => 0L);
        var owed = wants.Keys.ToDictionary(pid => pid, _ => 0.0);
        int ticks = (int)Math.Round(seconds * 100);
        for (int tick = 0; tick < ticks; tick++)
        {
            _now += 10;
            foreach (var (pid, rate) in wants)
            {
                if (rate != AsFastAsItCan)
                    owed[pid] += rate / 100.0;
                while (rate == AsFastAsItCan || owed[pid] >= Packet)
                {
                    if (!limiter.TryReserveWholePc(pid, Packet, isUpload: false, MaxDelay, out _))
                        break;
                    owed[pid] -= Packet;
                    if (tick >= from * 100)
                        sent[pid] += Packet;
                }
            }
        }
        return sent.ToDictionary(kv => kv.Key, kv => kv.Value / (seconds - from));
    }
}
