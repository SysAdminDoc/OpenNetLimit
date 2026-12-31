using System.Runtime.InteropServices;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Whether a packet loop is stuck in a batch. Every packet on the PC waits on the network loop, so
/// one that stops answering holds the whole PC's network. A crash closes the handle and traffic
/// goes by, but a stall doesn't. Timed on the unbiased interrupt time, which leaves out sleep, so a
/// laptop that sleeps in the middle of a batch doesn't count the night.
/// </summary>
internal sealed class LoopWatch(string name, Func<long>? nowMs = null)
{
    /// <summary>How long one batch may take before the loop's traffic is let go past it.</summary>
    internal const long StallMs = 3000;

    private const long Waiting = long.MinValue;

    private readonly Func<long> _nowMs = nowMs ?? UnbiasedMs;
    private long _busySinceMs = Waiting;
    private volatile bool _stalled;
    private volatile bool _returned;

    public string Name { get; } = name;

    /// <summary>Its traffic was let go past it for taking too long over a batch.</summary>
    public bool Stalled => _stalled;

    /// <summary>It came back from the batch it was stuck in, so nothing of it still runs.</summary>
    public bool Returned => _returned;

    /// <summary>The loop starts on a batch.</summary>
    public void Busy() => Volatile.Write(ref _busySinceMs, _nowMs());

    /// <summary>
    /// The loop is done with a batch. False once it stalled: its handle no longer takes packets,
    /// so the loop ends there.
    /// </summary>
    public bool Done()
    {
        Volatile.Write(ref _busySinceMs, Waiting);
        if (!_stalled)
            return true;
        _returned = true;
        return false;
    }

    /// <summary>True once, when the loop has been on one batch for <see cref="StallMs"/>.</summary>
    public bool CheckStalled()
    {
        long since = Volatile.Read(ref _busySinceMs);
        if (_stalled || since == Waiting || _nowMs() - since < StallMs)
            return false;
        _stalled = true;
        return true;
    }

    private static long UnbiasedMs() => QueryUnbiasedInterruptTime(out ulong time) ? (long)(time / 10_000) : Environment.TickCount64;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
