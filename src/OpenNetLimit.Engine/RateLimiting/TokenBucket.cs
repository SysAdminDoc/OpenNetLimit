using System.Diagnostics;

namespace OpenNetLimit.Engine.RateLimiting;

public class TokenBucket
{
    /// <summary>
    /// Milliseconds on the high-resolution monotonic clock the pacer sends by. Environment.TickCount64
    /// moves in 15.6 ms steps, so a packet charged just after a step saw a refill that one charged
    /// just before it never did, and its send time came out ahead of the earlier packet's.
    /// </summary>
    internal static long MonotonicMilliseconds()
    {
        long ticks = Stopwatch.GetTimestamp();
        long frequency = Stopwatch.Frequency;
        return ticks / frequency * 1000 + ticks % frequency * 1000 / frequency;
    }

    /// <summary>The least a bucket holds, two full Ethernet frames, so a slow limit still passes whole packets.</summary>
    internal const int MinBurstBytes = 2 * 1514;

    private readonly object _lock = new();
    private readonly Func<long> _clockMs;
    private double _tokens;
    private long _lastRefillTicks;

    /// <summary>
    /// What goes out at once after a pause: 50 ms of the limit. A whole second's worth let the
    /// sender speed up to the full line first, and then lose packets once the limit took hold.
    /// </summary>
    public long CapacityBytes { get; }
    public long RefillBytesPerSecond { get; }

    public TokenBucket(long bytesPerSecond) : this(bytesPerSecond, MonotonicMilliseconds)
    {
    }

    /// <param name="clockMs">Milliseconds on a monotonic clock; tests pass their own.</param>
    internal TokenBucket(long bytesPerSecond, Func<long> clockMs)
    {
        _clockMs = clockMs;
        RefillBytesPerSecond = bytesPerSecond;
        CapacityBytes = Math.Max(bytesPerSecond / 20, MinBurstBytes);
        _tokens = CapacityBytes;
        _lastRefillTicks = clockMs();
    }

    /// <summary>
    /// Charges a packet and says how long it must wait so traffic leaves at the refill rate.
    /// The balance can go below zero: that debt is what the packets after it wait behind, so a
    /// burst is spread out instead of every packet waiting for the same single packet's worth
    /// of tokens. A packet that would wait longer than <paramref name="maxDelay"/> is not
    /// charged and returns false; the caller drops it and TCP slows down.
    /// </summary>
    /// <remarks>
    /// Uploads come in pieces of up to 64 KB, more than a slow limit's bucket ever holds. One that
    /// big goes once the bucket is full, and the packets after it wait for the rest.
    /// </remarks>
    public bool TryReserve(int byteCount, TimeSpan maxDelay, out TimeSpan delay)
    {
        lock (_lock)
        {
            Refill();
            delay = WaitFor(byteCount);
            if (delay > maxDelay)
                return false;
            _tokens -= byteCount;
            return true;
        }
    }

    /// <summary>
    /// The same bucket at another rate. Any debt carries over scaled to the new rate so the next
    /// packet waits at least as long as packets already queued behind the old bucket, preventing
    /// TCP reordering right after a limit change. Positive balance carries over capped at capacity.
    /// </summary>
    internal TokenBucket WithRate(long bytesPerSecond)
    {
        lock (_lock)
        {
            Refill();
            var bucket = new TokenBucket(bytesPerSecond, _clockMs);
            if (_tokens < 0 && RefillBytesPerSecond > 0)
                bucket._tokens = _tokens * ((double)bytesPerSecond / RefillBytesPerSecond);
            else
                bucket._tokens = Math.Min(_tokens, bucket.CapacityBytes);
            return bucket;
        }
    }

    /// <summary>
    /// Leaves this bucket as short as the other one is, in time, when that's the shorter. A process
    /// that joins a shared limit brings along what it still had to wait for.
    /// </summary>
    internal void WaitLike(TokenBucket? other)
    {
        if (other is null)
            return;
        double seconds = other.AvailableTokens / other.RefillBytesPerSecond;
        lock (_lock)
        {
            Refill();
            _tokens = Math.Min(_tokens, seconds * RefillBytesPerSecond);
        }
    }

    /// <summary>Gives back a reservation for a packet another limit dropped after all.</summary>
    public void Refund(int byteCount)
    {
        lock (_lock)
        {
            Refill();
            _tokens = Math.Min(_tokens + byteCount, CapacityBytes);
        }
    }

    public bool TryConsume(int byteCount)
    {
        lock (_lock)
        {
            Refill();
            if (WaitFor(byteCount) > TimeSpan.Zero)
                return false;
            _tokens -= byteCount;
            return true;
        }
    }

    public TimeSpan GetDelay(int byteCount)
    {
        lock (_lock)
        {
            Refill();
            return WaitFor(byteCount);
        }
    }

    private TimeSpan WaitFor(int byteCount)
    {
        double missing = Math.Min(byteCount, CapacityBytes) - _tokens;
        return missing <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(missing / RefillBytesPerSecond);
    }

    public double AvailableTokens
    {
        get
        {
            lock (_lock)
            {
                Refill();
                return _tokens;
            }
        }
    }

    private void Refill()
    {
        long now = _clockMs();
        long elapsed = now - _lastRefillTicks;
        if (elapsed <= 0) return;

        double tokensToAdd = (elapsed / 1000.0) * RefillBytesPerSecond;
        _tokens = Math.Min(_tokens + tokensToAdd, CapacityBytes);
        _lastRefillTicks = now;
    }
}
