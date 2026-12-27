using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.RateLimiting;
using Xunit;

namespace OpenNetLimit.Tests;

public class TokenBucketTests
{
    [Fact]
    public void NewBucket_HasFullCapacity()
    {
        var bucket = new TokenBucket(1000);
        Assert.True(bucket.AvailableTokens >= 1000);
    }

    [Fact]
    public void TryConsume_WithinCapacity_ReturnsTrue()
    {
        var bucket = new TokenBucket(100_000);
        Assert.True(bucket.TryConsume(1000));
    }

    [Fact]
    public void TryConsume_ExceedsCapacity_ReturnsFalse()
    {
        var bucket = new TokenBucket(100);
        bucket.TryConsume(65536);
        Assert.False(bucket.TryConsume(65536));
    }

    [Fact]
    public void GetDelay_WhenTokensAvailable_ReturnsZero()
    {
        var bucket = new TokenBucket(100_000);
        Assert.Equal(TimeSpan.Zero, bucket.GetDelay(1000));
    }

    [Fact]
    public void GetDelay_WhenTokensDepleted_ReturnsPositiveDelay()
    {
        var bucket = new TokenBucket(1000);
        bucket.TryConsume(65536);
        var delay = bucket.GetDelay(1000);
        Assert.True(delay > TimeSpan.Zero);
    }

    [Theory]
    [InlineData(100, TokenBucket.MinBurstBytes)]
    [InlineData(1_000_000, 50_000)]
    public void Capacity_IsATwentiethOfASecond_ButNeverLessThanTwoPackets(long limit, long capacity) =>
        Assert.Equal(capacity, new TokenBucket(limit).CapacityBytes);

    [Theory]
    [InlineData(1024 * 1024)]
    [InlineData(10 * 1024 * 1024)]
    public void ANewLimit_OrOneThatSatIdle_StartsAtItsOwnSpeed(long limit)
    {
        // It used to pass a whole second's worth at once first, so the sender sped up to the full
        // line and then lost packets.
        const int packet = 1500;
        long now = 0;
        var bucket = new TokenBucket(limit, () => now);
        var left = new List<double>();
        void Download(int milliseconds)
        {
            for (long end = now + milliseconds; now < end; now++)
            {
                // As much as the sender can get in, half a second's worth waiting at a time.
                while (bucket.TryReserve(packet, TimeSpan.FromMilliseconds(500), out var delay))
                    left.Add(now + delay.TotalMilliseconds);
            }
        }

        Download(5000);
        double average = left.Count(at => at < 5000) * packet / 5.0;
        now += 1500;
        Download(1000);

        Assert.InRange(average, limit * 0.95, limit * 1.05);
        int from = 1;
        double most = 0;
        for (int to = 1; to < left.Count; to++)
        {
            while (left[to] - left[from] >= 100)
                from++;
            most = Math.Max(most, (to - from + 1) * packet);
        }
        Assert.True(most <= limit / 10 * 1.5, $"{most:F0} bytes left within 100 ms, {most / (limit / 10):P0} of the limit.");
    }

    [Fact]
    public void AnUploadPieceBiggerThanTheBucket_GoesOnceItsFull_AndTheNextWaitsForIt()
    {
        long now = 0;
        var bucket = new TokenBucket(10_000, () => now);
        Assert.True(bucket.TryReserve(64_000, TimeSpan.FromSeconds(2), out var first));
        Assert.Equal(TimeSpan.Zero, first);
        Assert.False(bucket.TryReserve(1000, TimeSpan.FromSeconds(2), out _));

        // 64,000 bytes at 10,000 a second, less the 3,028 the bucket started with.
        now += 6000;

        Assert.True(bucket.TryReserve(1000, TimeSpan.FromSeconds(2), out var next));
        Assert.Equal(197.2, next.TotalMilliseconds, 3);
        Assert.True(bucket.TryReserve(64_000, TimeSpan.FromSeconds(2), out var again));
        Assert.Equal(500, again.TotalMilliseconds, 3);
    }

    [Fact]
    public void TokensRefill_AfterWait()
    {
        var bucket = new TokenBucket(1_000_000);
        bucket.TryConsume((int)bucket.CapacityBytes);

        Thread.Sleep(50);

        Assert.True(bucket.AvailableTokens > 0);
    }

    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    [Fact]
    public void DelayedPackets_AreCharged_SoABurstLeavesAtTheLimit()
    {
        long now = 0;
        var bucket = new TokenBucket(1000, () => now);
        Assert.True(bucket.TryReserve(TokenBucket.MinBurstBytes, Plenty, out var first));
        Assert.Equal(TimeSpan.Zero, first);

        for (int packet = 1; packet <= 5; packet++)
        {
            Assert.True(bucket.TryReserve(1000, Plenty, out var delay));
            Assert.Equal(TimeSpan.FromSeconds(packet), delay);
        }
    }

    [Fact]
    public void PacketThatWouldWaitTooLong_IsNotCharged()
    {
        long now = 0;
        var bucket = new TokenBucket(1000, () => now);
        bucket.TryReserve(TokenBucket.MinBurstBytes, Plenty, out _);

        Assert.False(bucket.TryReserve(3000, TimeSpan.FromSeconds(2), out _));
        Assert.True(bucket.TryReserve(1000, TimeSpan.FromSeconds(2), out var delay));
        Assert.Equal(TimeSpan.FromSeconds(1), delay);
    }

    [Fact]
    public void Debt_IsPaidOffAtTheRefillRate()
    {
        long now = 0;
        var bucket = new TokenBucket(1000, () => now);
        bucket.TryReserve(TokenBucket.MinBurstBytes, Plenty, out _);
        bucket.TryReserve(2000, Plenty, out _);

        now += 1000;
        Assert.True(bucket.TryReserve(1000, Plenty, out var delay));
        Assert.Equal(TimeSpan.FromSeconds(2), delay);

        now += 5000;
        Assert.True(bucket.TryReserve(1000, Plenty, out delay));
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Fact]
    public void TheBucketClock_MovesInMilliseconds()
    {
        // Environment.TickCount64 moves in 15.6 ms steps, so a packet charged just after a step got
        // a refill the one before it never saw and its send time came out first.
        var outer = System.Diagnostics.Stopwatch.StartNew();
        long before = TokenBucket.MonotonicMilliseconds();
        var inner = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(SpinWait.SpinUntil(() => inner.Elapsed >= TimeSpan.FromMilliseconds(3), TimeSpan.FromSeconds(1)));
        inner.Stop();
        long after = TokenBucket.MonotonicMilliseconds();
        outer.Stop();

        // At least the 3 ms spun, at most what passed in all (each reading rounds down).
        Assert.InRange(after - before, 2, outer.ElapsedMilliseconds + 1);
    }
}

public class ProcessRateLimiterTests
{
    [Fact]
    public void NoLimit_TryConsume_ReturnsTrue()
    {
        var limiter = new ProcessRateLimiter();
        Assert.True(limiter.TryConsume(1234, 5000, false));
    }

    [Fact]
    public void WithLimit_TryConsume_EnforcesLimit()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 1000, 1000);

        limiter.TryConsume(1, 65536, false);
        Assert.False(limiter.TryConsume(1, 65536, false));
    }

    [Fact]
    public void HasLimit_ReturnsCorrectState()
    {
        var limiter = new ProcessRateLimiter();
        Assert.False(limiter.HasLimit(1));

        limiter.SetLimit(1, 1000, 1000);
        Assert.True(limiter.HasLimit(1));

        limiter.RemoveLimit(1);
        Assert.False(limiter.HasLimit(1));
    }

    [Fact]
    public void RemoveAll_ClearsAllLimits()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 1000, 1000);
        limiter.SetLimit(2, 2000, 2000);

        limiter.RemoveAll();

        Assert.False(limiter.HasLimit(1));
        Assert.False(limiter.HasLimit(2));
    }

    [Fact]
    public void GetDelay_NoLimit_ReturnsZero()
    {
        var limiter = new ProcessRateLimiter();
        Assert.Equal(TimeSpan.Zero, limiter.GetDelay(999, 5000, false));
    }

    [Fact]
    public void SeparateUploadDownloadLimits()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 1000, 500);

        limiter.TryConsume(1, 65536, false);
        var downloadDelay = limiter.GetDelay(1, 1000, false);

        limiter.TryConsume(1, 65536, true);
        var uploadDelay = limiter.GetDelay(1, 1000, true);

        Assert.True(downloadDelay > TimeSpan.Zero);
        Assert.True(uploadDelay > TimeSpan.Zero);
    }

    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    [Fact]
    public void TryReserve_SpreadsAProcessesBurstOnlyInItsLimitedDirection()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 1000, 0);
        limiter.TryReserve(1, TokenBucket.MinBurstBytes, isUpload: false, Plenty, out _);

        limiter.TryReserve(1, 1000, isUpload: false, Plenty, out var firstDelay);
        limiter.TryReserve(1, 1000, isUpload: false, Plenty, out var secondDelay);
        Assert.True(firstDelay > TimeSpan.FromSeconds(0.5), $"first delay {firstDelay}");
        Assert.True(secondDelay > firstDelay + TimeSpan.FromSeconds(0.5), $"second delay {secondDelay}");

        Assert.True(limiter.TryReserve(1, 1_000_000, isUpload: true, Plenty, out var uploadDelay));
        Assert.Equal(TimeSpan.Zero, uploadDelay);
        Assert.True(limiter.TryReserve(2, 1_000_000, isUpload: false, Plenty, out var unlimitedDelay));
        Assert.Equal(TimeSpan.Zero, unlimitedDelay);
    }

    [Fact]
    public void SettingTheSameRateAgain_KeepsTheDebtQueuedPacketsWaitBehind()
    {
        // The reconciler re-applies limits on a timer. A fresh bucket would start full and
        // let the next burst through at full speed.
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 1000, 0);
        limiter.TryReserve(1, TokenBucket.MinBurstBytes, isUpload: false, Plenty, out _);

        limiter.SetLimit(1, 1000, 0);

        limiter.TryReserve(1, 1000, isUpload: false, Plenty, out var delay);
        Assert.True(delay > TimeSpan.FromSeconds(0.5), $"delay {delay}");
    }

    [Fact]
    public void SettingANewRate_CarriesDebtScaledToNewRateSoQueuedPacketsStayInOrder()
    {
        long now = 0;
        var limiter = new ProcessRateLimiter(() => now);
        limiter.SetLimit(1, 1000, 0);
        limiter.TryReserve(1, TokenBucket.MinBurstBytes, isUpload: false, Plenty, out _);
        Assert.True(limiter.TryReserve(1, 1000, isUpload: false, Plenty, out var queuedDelay));
        Assert.Equal(TimeSpan.FromSeconds(1), queuedDelay);

        // Doubling the rate must not let the next packet leave ahead of the one queued for 1 s.
        limiter.SetLimit(1, 2000, 0);

        Assert.True(limiter.TryReserve(1, 1000, isUpload: false, Plenty, out var nextDelay));
        Assert.True(nextDelay >= queuedDelay, $"next delay {nextDelay} should be >= queued {queuedDelay}");
        Assert.True(limiter.TryGetLimit(1, out long download, out _));
        Assert.Equal(2000, download);
    }

    [Fact]
    public void BlockedProcess_GetsNoTrafficThrough_UntilALimitReplacesTheBlock()
    {
        // Before Block existed a used-up quota called SetLimit(pid, 0, 0), which means no limit.
        var limiter = new ProcessRateLimiter();
        limiter.Block(1);

        Assert.True(limiter.IsBlocked(1));
        Assert.True(limiter.HasLimit(1));
        Assert.False(limiter.TryReserve(1, 100, isUpload: false, Plenty, out _));
        Assert.False(limiter.TryReserve(1, 100, isUpload: true, Plenty, out _));
        Assert.False(limiter.TryConsume(1, 100, isUpload: false));
        Assert.False(limiter.IsBlocked(2));

        limiter.SetLimit(1, 1000, 0);
        Assert.False(limiter.IsBlocked(1));
        Assert.True(limiter.TryReserve(1, 100, isUpload: false, Plenty, out _));

        limiter.Block(1);
        limiter.RemoveLimit(1);
        Assert.False(limiter.IsBlocked(1));
        Assert.False(limiter.HasLimit(1));

        // A block has no buckets, so it must not pass for an unlimited rate.
        limiter.Block(1);
        limiter.SetLimit(1, 0, 0);
        Assert.False(limiter.IsBlocked(1));
    }

    /// <summary>
    /// Airo 0.5.0 (December 2026) fixed a limit that let a burst out each time it was switched off
    /// and on. Here an app's limit, a rule's and the whole-PC limit carry on from what they still
    /// owed, so the next packet waits behind the one already queued.
    /// </summary>
    [Fact]
    public void ALimitSwitchedOffAndOnAgain_GrantsNoFreshBurst()
    {
        long now = 0;
        var limiter = new ProcessRateLimiter(() => now);
        var rule = Guid.NewGuid();
        var pcLimit = new WholePcLimit { DownloadBytesPerSecond = 1000 };
        void SwitchOn()
        {
            limiter.SetLimit(1, 1000, 0);
            limiter.SetRuleLimit(rule, 1000, 0);
            limiter.SetPcLimit(pcLimit);
        }
        SwitchOn();
        // Each lets one piece out at once, 300 bytes over what it holds.
        int piece = TokenBucket.MinBurstBytes + 300;
        Assert.True(limiter.TryReserve(1, piece, isUpload: false, Plenty, out _));
        Assert.True(limiter.TryReserveRule(rule, 2, piece, isUpload: false, wholePc: false, Plenty, out _));
        Assert.True(limiter.TryReserveWholePc(piece, isUpload: false, Plenty, out _));

        limiter.RemoveLimit(1);
        limiter.SyncRuleLimits(new Dictionary<Guid, (long Download, long Upload)>());
        limiter.SetPcLimit(null);
        now += 100;
        SwitchOn();

        var wait = TimeSpan.FromMilliseconds(300);
        Assert.True(limiter.TryReserve(1, 100, isUpload: false, Plenty, out var app));
        Assert.True(limiter.TryReserveRule(rule, 2, 100, isUpload: false, wholePc: false, Plenty, out var ruled));
        Assert.True(limiter.TryReserveWholePc(100, isUpload: false, Plenty, out var wholePc));
        Assert.Equal((wait, wait), (app, ruled));
        // The whole-PC limit keeps each app's share of it too, which can only add to that.
        Assert.True(wholePc >= wait, $"whole PC {wholePc}");
    }

    [Fact]
    public void TryGetLimit_ReportsTheRatesInForce()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 262_144, 0);

        Assert.True(limiter.TryGetLimit(1, out var download, out var upload));
        Assert.Equal(262_144, download);
        Assert.Equal(0, upload);
        Assert.False(limiter.TryGetLimit(2, out _, out _));
    }
}
