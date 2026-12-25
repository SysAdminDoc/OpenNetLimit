using System.Buffers;
using System.Diagnostics;
using OpenNetLimit.Engine.RateLimiting;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// A limited connection's packets wait a few milliseconds. They used to pile up for a second or
/// two before any were dropped, and then so many went at once that the sender stalled.
/// </summary>
public sealed class QueueWaitTests
{
    private const int Flow = 1, Packet = 1500, Payload = 1460;
    private static readonly long Ms = Stopwatch.Frequency / 1000;

    private readonly LimitQueue _queue = new(new());
    private readonly long _committed = 0;

    private void Add(long number, long now, long? sendAt, int payload = Payload) =>
        Assert.Equal(EnqueueResult.Added, _queue.TryEnqueue(new QueuedPacket(ArrayPool<byte>.Shared.Rent(Packet),
            Packet - Payload + payload, new() { Timestamp = number }, epoch: 0, now, new PacketTraffic(payload)),
            isOutbound: false, Flow, sendAt, out _));

    /// <summary>What leaves the queue by a moment. A dropped packet comes back too.</summary>
    private IEnumerable<(long Number, long Waited, bool Dropped)> Leaving(long now)
    {
        while (_queue.TryTake(0, now, in _committed, out var packet, out var flow, out _))
        {
            if (flow is not null)
                _queue.MarkSent(0, flow);
            ArrayPool<byte>.Shared.Return(packet.Data);
            yield return (packet.Address.Timestamp, now - packet.QueuedAt, flow is null);
        }
    }

    [Fact]
    public void AQueueThatStays_LosesPacketsFromItsHead_AndTheNextToComeTakeTheirPlace()
    {
        // A packet a millisecond, so the target is 5 ms: past it from the 6th on.
        for (int i = 1; i <= 300; i++)
            Add(i, now: 0, sendAt: i * Ms);
        Assert.False(_queue.TakeDropped(isOutbound: false, Payload));

        var left = Enumerable.Range(1, 250).SelectMany(ms => Leaving(ms * Ms)).ToList();

        // 100 ms later the first one goes, the second 100 ms after that, and then a bit sooner.
        Assert.Equal([106, 207], left.Where(p => p.Dropped).Select(p => p.Number));
        Assert.Equal(107 * Ms - Ms, left.Single(p => p.Number == 107).Waited);
        Assert.Equal(250, left.Count(p => !p.Dropped));

        Assert.True(_queue.TakeDropped(isOutbound: false, Payload));
        Assert.True(_queue.TakeDropped(isOutbound: false, Payload));
        Assert.False(_queue.TakeDropped(isOutbound: false, Payload));
    }

    [Fact]
    public void OneTinyPacketDropped_FreesOnePlace()
    {
        long late = PacketScheduler.ToStopwatchTicks(PacketScheduler.MaxDelay) + 1;
        Add(1, now: 0, sendAt: late, payload: 1);
        Add(2, now: late, sendAt: 2 * late, payload: 1);
        Add(3, now: late, sendAt: 2 * late, payload: 1);

        // The second leaves at the first one's moment, and the third still waits.
        Assert.Equal([(1L, true), (2L, false)], Leaving(late).Select(p => (p.Number, p.Dropped)));

        Assert.True(_queue.TakeDropped(isOutbound: false, bytes: 1));
        Assert.False(_queue.TakeDropped(isOutbound: false, bytes: 1));
    }

    [Theory]
    [InlineData(100 * 1024)]
    [InlineData(1024 * 1024)]
    [InlineData(10 * 1024 * 1024)]
    public void ADownload_GetsAllOfItsLimit_AndHardlyWaits(long limit)
    {
        // The limits onl-bench download runs at, from a server 30 ms away.
        const int seconds = 20, warmup = 3;
        long now = 0, roundTrip = 30 * Ms;
        var bucket = new TokenBucket(limit, () => now / Ms);
        // A TCP sender with CUBIC (RFC 9438), what Windows and Linux use: seven tenths as many on
        // the way after a loss, then back up to where it was, quickly at first.
        var heard = new PriorityQueue<(long Number, bool Arrived), long>();
        double window = 10, before = 0;
        long sent = 0, onTheWay = 0, slowedAt = 0, slowedSince = 0, arrivedBytes = 0;
        var waits = new List<double>();

        void Arrived(long number, long waited)
        {
            heard.Enqueue((number, true), now + roundTrip);
            if (now < warmup * Stopwatch.Frequency)
                return;
            arrivedBytes += Payload;
            waits.Add((double)waited / Ms);
        }

        for (; now < seconds * Stopwatch.Frequency; now += Ms / 10)
        {
            while (heard.TryPeek(out var news, out long at) && at <= now)
            {
                heard.Dequeue();
                onTheWay--;
                if (!news.Arrived)
                {
                    if (news.Number <= slowedAt)
                        continue;
                    before = window;
                    window = Math.Max(2, window * 0.7);
                    (slowedAt, slowedSince) = (sent, now);
                }
                else if (before == 0)
                {
                    window++;
                }
                else
                {
                    double since = (double)(now - slowedSince) / Stopwatch.Frequency;
                    double cubic = before + 0.4 * Math.Pow(since - Math.Cbrt(before * 0.3 / 0.4), 3);
                    double steady = before * 0.7 + 0.53 * since * Stopwatch.Frequency / roundTrip;
                    window += Math.Clamp((Math.Max(cubic, steady) - window) / window, 0, 0.5);
                }
            }
            for (; onTheWay < (long)window; onTheWay++)
            {
                long number = ++sent;
                var longest = _queue.LongestWait(isOutbound: false, Flow, PacketScheduler.MaxDelay);
                if (longest > TimeSpan.Zero && _queue.TakeDropped(isOutbound: false, Payload))
                    Add(number, now, sendAt: null);
                else if (!bucket.TryReserve(Payload, longest, out var delay))
                    heard.Enqueue((number, false), now + roundTrip);
                else if (delay > TimeSpan.Zero || _queue.HasUnsent(isOutbound: false, Flow))
                    Add(number, now, now + PacketScheduler.ToStopwatchTicks(delay));
                else
                    Arrived(number, waited: 0);
            }
            foreach (var (number, waited, dropped) in Leaving(now))
            {
                if (dropped)
                    heard.Enqueue((number, false), now + roundTrip);
                else
                    Arrived(number, waited);
            }
        }

        waits.Sort();
        double share = (double)arrivedBytes / (seconds - warmup) / limit;
        Assert.True(share is >= 0.95 and <= 1.05 && waits[waits.Count / 2] < 50 && waits[^1] <= PacketScheduler.MaxDelay.TotalMilliseconds,
            $"{share:P1} of the limit, waits {waits[waits.Count / 2]:F1} ms at the median, {waits[^1]:F1} ms at most.");
    }
}
