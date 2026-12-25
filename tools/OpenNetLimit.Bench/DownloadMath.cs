namespace OpenNetLimit.Bench;

/// <summary>How a limited download's 1 s throughput spread around its limit.</summary>
internal sealed record Spread(double MeanBytesPerSecond, double MinBytesPerSecond, double MaxBytesPerSecond,
    double WorstOffShare, int SecondsWithin, int Seconds)
{
    /// <summary>Every second landed within <see cref="DownloadMath.Tolerance"/> of the limit.</summary>
    public bool AllWithin => Seconds > 0 && SecondsWithin == Seconds;
}

/// <summary>Round trips on a second connection to the server, before the download and during it.</summary>
internal sealed record AddedDelay(int Samples, int Lost, double IdleMedianMs, double LoadedP99Ms)
{
    /// <summary>The middle round trip while the download ran: how long a small request took beside it.</summary>
    public double LoadedMedianMs { get; init; }

    /// <summary>What the limiter's queue added to the slowest round trip in a hundred.</summary>
    public double P99Ms => Math.Max(0, LoadedP99Ms - IdleMedianMs);
}

/// <summary>One limit's run: its spread, the packets the service dropped meanwhile, and the delay its queue added.</summary>
internal sealed record DownloadResult(int LimitKilobytesPerSecond, Spread Spread, long Drops, AddedDelay Delay)
{
    /// <summary>
    /// The average is within 5% of the limit, and every second within 10%. Drops don't fail a run:
    /// one now and then is how the limit tells the server to slow down.
    /// </summary>
    public bool Passed => Spread.AllWithin
        && Math.Abs(Spread.MeanBytesPerSecond / (LimitKilobytesPerSecond * 1024.0) - 1) <= DownloadMath.MeanTolerance;

    public override string ToString() =>
        $"mean {Kb(Spread.MeanBytesPerSecond)}, 1 s from {Kb(Spread.MinBytesPerSecond)} to {Kb(Spread.MaxBytesPerSecond)} " +
        $"({Spread.SecondsWithin}/{Spread.Seconds} s within {DownloadMath.Tolerance:P0}, worst {Spread.WorstOffShare:P1} off), " +
        $"{Drops} dropped, a small request took {Delay.LoadedMedianMs:F0} ms at the median ({Delay.IdleMedianMs:F0} ms with nothing else running), " +
        $"added delay p99 {Delay.P99Ms:F0} ms" +
        $"{(Delay.Lost > 0 ? $", {Delay.Lost} probes lost" : "")}: {(Passed ? "pass" : "FAIL")}";

    private static string Kb(double bytesPerSecond) => $"{bytesPerSecond / 1024:F1} KB/s";
}

/// <summary>The arithmetic behind a download run, kept apart so it can be checked without a network.</summary>
internal static class DownloadMath
{
    /// <summary>A second may land this far from the limit, either way, and still pass.</summary>
    public const double Tolerance = 0.10;

    /// <summary>The average over the whole run may be this far off.</summary>
    public const double MeanTolerance = 0.05;

    /// <summary>
    /// The bytes that arrived in each whole second of the window, which starts
    /// <paramref name="startSeconds"/> in and lasts <paramref name="seconds"/>. A read counts in
    /// the second it returned in. Reads before the window (the warmup) or after it are left out.
    /// </summary>
    public static long[] PerSecond(IEnumerable<(double AtSeconds, long Bytes)> reads, double startSeconds, int seconds)
    {
        var perSecond = new long[seconds];
        foreach (var (at, bytes) in reads)
        {
            var into = at - startSeconds;
            if (into >= 0 && into < seconds)
                perSecond[(int)into] += bytes;
        }
        return perSecond;
    }

    /// <summary>How the seconds spread around the limit.</summary>
    public static Spread SpreadOf(IReadOnlyList<long> perSecond, double limitBytesPerSecond)
    {
        if (perSecond.Count == 0)
            return new Spread(0, 0, 0, 0, 0, 0);
        double worst = 0;
        var within = 0;
        foreach (var bytes in perSecond)
        {
            var off = Math.Abs(bytes - limitBytesPerSecond) / limitBytesPerSecond;
            worst = Math.Max(worst, off);
            if (off <= Tolerance)
                within++;
        }
        return new Spread(perSecond.Average(), perSecond.Min(), perSecond.Max(), worst, within, perSecond.Count);
    }

    /// <summary>The nearest-rank percentile: the smallest value at least <paramref name="share"/> of them are at or under.</summary>
    public static double Percentile(IReadOnlyList<double> values, double share)
    {
        if (values.Count == 0)
            throw new ArgumentException("There's nothing to take a percentile of.", nameof(values));
        var sorted = values.Order().ToArray();
        // The tiny allowance keeps 0.99 of 100 at rank 99 when the product lands a hair over.
        var rank = (int)Math.Ceiling(share * sorted.Length - 1e-9);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }
}
