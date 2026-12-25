using OpenNetLimit.Bench;
using Xunit;

namespace OpenNetLimit.Tests;

public class BenchDownloadMathTests
{
    [Fact]
    public void PerSecond_CountsEachReadInTheSecondItReturnedIn_AfterTheWarmup()
    {
        (double, long)[] reads =
        [
            (0.5, 64_000), (2.99, 1_000),   // the warmup
            (3.0, 50_000), (3.6, 52_000),   // second 0
            (4.2, 99_000),                  // second 1
            // nothing in second 2: a stall
            (6.999, 7_000),                 // second 3
            (7.0, 5_000)                    // past the window
        ];

        Assert.Equal(new long[] { 102_000, 99_000, 0, 7_000 }, DownloadMath.PerSecond(reads, startSeconds: 3, seconds: 4));
    }

    [Fact]
    public void SpreadOf_SaysHowFarTheSecondsLandFromTheLimit()
    {
        var spread = DownloadMath.SpreadOf([95_000, 109_000, 100_000, 88_000], limitBytesPerSecond: 100_000);

        Assert.Equal(98_000, spread.MeanBytesPerSecond);
        Assert.Equal(88_000, spread.MinBytesPerSecond);
        Assert.Equal(109_000, spread.MaxBytesPerSecond);
        Assert.Equal(0.12, spread.WorstOffShare, precision: 9);
        Assert.Equal(3, spread.SecondsWithin);
        Assert.Equal(4, spread.Seconds);
        Assert.False(spread.AllWithin);

        Assert.True(DownloadMath.SpreadOf([95_000, 109_000, 100_000], 100_000).AllWithin);
        // No seconds measured is no pass.
        Assert.False(DownloadMath.SpreadOf([], 100_000).AllWithin);
    }

    [Fact]
    public void Percentile_IsTheNearestRank()
    {
        var hundred = Enumerable.Range(1, 100).Select(n => (double)n).Reverse().ToList();

        Assert.Equal(99, DownloadMath.Percentile(hundred, 0.99));
        Assert.Equal(50, DownloadMath.Percentile(hundred, 0.50));
        Assert.Equal(100, DownloadMath.Percentile(hundred, 1));
        // With few samples the slowest one is the p99.
        Assert.Equal(40, DownloadMath.Percentile([10, 40, 20], 0.99));
        Assert.Equal(20, DownloadMath.Percentile([10, 40, 20], 0.50));
        Assert.Throws<ArgumentException>(() => DownloadMath.Percentile([], 0.5));
    }

    [Fact]
    public void ADownload_PassesWithItsAverageWithinFivePercentAndEverySecondWithinTen()
    {
        var steady = DownloadMath.SpreadOf([101_000, 99_500, 100_200], 100_000);
        var uneven = DownloadMath.SpreadOf([101_000, 80_000, 100_200], 100_000);
        var slow = DownloadMath.SpreadOf([95_000, 94_000, 96_000], 100_000);
        var delay = new AddedDelay(Samples: 80, Lost: 0, IdleMedianMs: 21, LoadedP99Ms: 400);

        // The drops are how the limit slows the server down.
        Assert.True(new DownloadResult(100, steady, Drops: 9, delay).Passed);
        Assert.False(new DownloadResult(100, uneven, Drops: 0, delay).Passed);
        Assert.True(slow.AllWithin);
        Assert.False(new DownloadResult(100, slow, Drops: 0, delay).Passed);

        // The queue's share of a round trip, never below nothing.
        Assert.Equal(379, delay.P99Ms);
        Assert.Equal(0, new AddedDelay(80, 0, IdleMedianMs: 25, LoadedP99Ms: 22).P99Ms);
    }
}
