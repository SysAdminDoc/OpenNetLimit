using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// Connections under one limit take turns. Packets used to leave in the order they came, so a
/// small answer waited behind everything a long download had queued.
/// </summary>
public sealed class ConnectionTurnsTests
{
    private const int Full = 1500;
    private const int Big = 1, Small = 2, Third = 3;
    private const uint App = 4242;
    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");

    private readonly ConcurrentDictionary<(int, bool), LimitQueue> _waitingIn = new();
    private long _committed;

    private LimitQueue NewQueue() => new(_waitingIn);

    /// <summary>Queues a packet whose sequence number rides in its address. False when it doesn't fit.</summary>
    private static bool Add(LimitQueue queue, int flow, long number, long sendAt, int length = Full, long epoch = 0) =>
        queue.TryEnqueue(new QueuedPacket(new byte[length], length, new WinDivertAddress { Timestamp = number }, epoch),
            isOutbound: false, flow, sendAt, out _) == EnqueueResult.Added;

    /// <summary>Everything that leaves at a moment, as (connection, number).</summary>
    private List<(int Flow, long Number, int Length)> Leaving(LimitQueue queue, long now, out long nextDue)
    {
        var left = new List<(int, long, int)>();
        while (queue.TryTake(0, now, in _committed, out var packet, out var flow, out nextDue))
        {
            left.Add((flow!.Id, packet.Address.Timestamp, packet.Length));
            queue.MarkSent(0, flow);
        }
        return left;
    }

    [Fact]
    public void OneConnection_LeavesExactlyWhenTheLimitHasRoomForEachPacket()
    {
        var queue = NewQueue();
        for (int i = 1; i <= 50; i++)
            Assert.True(Add(queue, Big, i, sendAt: i * 10, length: 100 + i * 20));

        for (int i = 1; i <= 50; i++)
        {
            Assert.Empty(Leaving(queue, i * 10 - 1, out long next));
            Assert.Equal(i * 10, next);
            Assert.Equal(i, Assert.Single(Leaving(queue, i * 10, out _)).Number);
        }
        Assert.Empty(_waitingIn);
    }

    [Fact]
    public void ANewConnection_GetsTheNextTurn_AndTheRateStaysTheSame()
    {
        var queue = NewQueue();
        for (int i = 1; i <= 100; i++)
            Assert.True(Add(queue, Big, i, sendAt: i * 10));
        Assert.Equal(20, Leaving(queue, 200, out _).Count);

        // The limit has no room for it before 1010, behind the 80 the download has waiting.
        Assert.True(Add(queue, Small, 1, sendAt: 1010));

        Assert.Equal((Small, 1, Full), Assert.Single(Leaving(queue, 210, out _)));
        // The download gives up one place and nothing more leaves for it.
        for (int i = 21; i <= 100; i++)
            Assert.Equal((Big, i, Full), Assert.Single(Leaving(queue, (i + 1) * 10, out _)));
        Assert.Empty(Leaving(queue, long.MaxValue, out _));
    }

    [Fact]
    public void Turns_GoByBytes_NotByPackets()
    {
        var queue = NewQueue();
        for (int i = 1; i <= 100; i++)
            Assert.True(Add(queue, Big, i, sendAt: i));
        for (int i = 1; i <= 500; i++)
            Assert.True(Add(queue, Small, i, sendAt: 100 + i, length: 300));

        var left = Leaving(queue, 100, out _);

        long big = left.Where(p => p.Flow == Big).Sum(p => p.Length), small = left.Where(p => p.Flow == Small).Sum(p => p.Length);
        Assert.InRange((double)big / small, 0.95, 1.05);
        Assert.InRange(big + small, 99 * Full, 100 * Full);
    }

    [Fact]
    public void ABigSegment_TakesNoMoreThanItsShare()
    {
        // Uploads reach the driver before the network card splits them, up to 64 KB at a time.
        var queue = NewQueue();
        for (int i = 1; i <= 20; i++)
            Assert.True(Add(queue, Big, i, sendAt: i, length: 60_000));
        for (int i = 1; i <= 800; i++)
            Assert.True(Add(queue, Small, i, sendAt: 20 + i));

        var left = Leaving(queue, 20, out _);

        long big = left.Where(p => p.Flow == Big).Sum(p => p.Length), small = left.Where(p => p.Flow == Small).Sum(p => p.Length);
        Assert.InRange(Math.Abs(big - small), 0, 60_000 + 2 * Full);
    }

    [Fact]
    public void ManyConnections_NeverSendMoreThanTheLimitHasRoomFor()
    {
        var random = new Random(7);
        var queue = NewQueue();
        long due = 0, room = 0, sent = 0;
        var moments = new Queue<(long At, int Bytes)>();
        for (long now = 0; now < 20_000; now++)
        {
            while (random.Next(3) == 0)
            {
                int length = random.Next(41, Full);
                due = Math.Max(due, now) + random.Next(0, 30);
                if (Add(queue, random.Next(1, 40), now, due, length))
                    moments.Enqueue((due, length));
            }
            while (moments.TryPeek(out var moment) && moment.At <= now)
                room += moments.Dequeue().Bytes;
            sent += Leaving(queue, now, out long next).Sum(p => p.Length);
            Assert.True(sent <= room, $"At {now}, {sent} bytes had left where {room} had room.");
            // What's still behind is less than the one packet whose turn it is.
            Assert.True(room - sent < Full);
            Assert.True(moments.Count == 0 ? next == long.MaxValue : next == moments.Peek().At || room - sent > 0);
        }
        Assert.Equal(room, sent + Leaving(queue, long.MaxValue, out _).Sum(p => p.Length) - moments.Sum(m => m.Bytes));
        Assert.Empty(_waitingIn);
    }

    [Fact]
    public void OneConnection_FillsHalfTheRoom_AndLeavesTheRestForOthers()
    {
        var queue = NewQueue();
        var max = PacketScheduler.MaxDelay;
        Assert.Equal(max, queue.LongestWait(false, Big, max));

        long bytes = 0;
        for (int i = 1; queue.LongestWait(false, Big, max) > TimeSpan.Zero; i++)
        {
            Assert.True(Add(queue, Big, i, sendAt: i));
            bytes += Full;
            // Half the wait while under half the room is its own, then none.
            Assert.Equal(bytes < LimitQueue.MaxBytes / 2 ? max / 2 : TimeSpan.Zero, queue.LongestWait(false, Big, max));
            Assert.Equal(max, queue.LongestWait(false, Small, max));
        }

        Assert.InRange(bytes, LimitQueue.MaxBytes / 2, LimitQueue.MaxBytes / 2 + Full);
        // The other direction has room of its own.
        Assert.Equal(max, queue.LongestWait(true, Big, max));
    }

    [Fact]
    public void AFullQueue_TakesNothingMore_HoweverManyConnectionsAsk()
    {
        var queue = NewQueue();
        int added = 0;
        while (Add(queue, 1 + added, 1, sendAt: 1))
            added++;

        Assert.Equal(LimitQueue.MaxBytes / Full, added);
        Assert.Equal(TimeSpan.Zero, queue.LongestWait(false, 1, PacketScheduler.MaxDelay));
    }

    [Fact]
    public void StagedPackets_GetNoTurnBeforeTheirBatchIsOut()
    {
        var queue = NewQueue();
        Assert.True(Add(queue, Big, 1, sendAt: 1));
        Assert.Equal(EnqueueResult.Added, queue.TryEnqueue(
            new QueuedPacket(new byte[Full], Full, new WinDivertAddress { Timestamp = 1 }, epoch: 1), false, Small, 2, out var small));

        Assert.Equal((Big, 1, Full), Assert.Single(Leaving(queue, 100, out long next)));
        Assert.Equal(long.MaxValue, next);
        Assert.True(queue.HasUnsent(false, Small));

        _committed = 1;
        queue.GiveTurn(false, small!);
        Assert.Equal((Small, 1, Full), Assert.Single(Leaving(queue, 100, out _)));
        Assert.False(queue.HasUnsent(false, Small));
    }

    [Fact]
    public void AReleasedConnection_LeavesAtOnceInOrder_AndTheOthersKeepTheirPace()
    {
        var queue = NewQueue();
        for (int i = 1; i <= 20; i++)
        {
            Assert.True(Add(queue, Big, i, sendAt: i * 20 - 10));
            Assert.True(Add(queue, Small, i, sendAt: i * 20));
        }

        // Nothing of the third waits, so its packet has nothing to stay behind.
        var packet = new QueuedPacket(new byte[Full], Full, new WinDivertAddress { Timestamp = 21 }, epoch: 0);
        Assert.False(queue.TryAddReleased(packet, false, Third, out _));
        Assert.True(queue.TryAddReleased(packet, false, Small, out _));

        Assert.Equal(Enumerable.Range(1, 21).Select(n => (Small, (long)n, Full)), Leaving(queue, 0, out _));
        for (int i = 1; i <= 20; i++)
        {
            Assert.Empty(Leaving(queue, i * 10 - 1, out _));
            Assert.Equal((Big, i, Full), Assert.Single(Leaving(queue, i * 10, out _)));
        }
        Assert.Empty(_waitingIn);
    }

    [Fact]
    public void ARetiredQueue_TakesNothingMore_NotEvenBehindAPacketOnItsWayOut()
    {
        var queue = NewQueue();
        Assert.True(Add(queue, Small, 1, sendAt: 1));
        Assert.True(Add(queue, Small, 2, sendAt: 1));
        Assert.True(queue.TryTake(0, 1, in _committed, out _, out var flow, out _));

        Assert.Equal(2, Assert.Single(queue.Retire()).Address.Timestamp);

        var packet = new QueuedPacket(new byte[Full], Full, default, epoch: 0);
        Assert.True(queue.HasUnsent(false, Small));
        Assert.False(queue.TryAddReleased(packet, false, Small, out _));
        Assert.Equal(EnqueueResult.Retired, queue.TryEnqueue(packet, false, Small, 1, out _));
        queue.MarkSent(0, flow!);
        Assert.False(queue.HasUnsent(false, Small));
        Assert.Empty(_waitingIn);
    }

    [Fact]
    public void AnIdleQueue_RetiresOnlyOnceItsLastPacketIsOut()
    {
        var queue = NewQueue();
        Assert.True(Add(queue, Small, 1, sendAt: 1));
        Assert.False(queue.TryRetireIfIdle(long.MaxValue, idleTicks: 0));
        Assert.True(queue.TryTake(0, 1, in _committed, out _, out var flow, out _));
        Assert.False(queue.TryRetireIfIdle(long.MaxValue, idleTicks: 0));
        queue.MarkSent(0, flow!);

        Assert.True(queue.TryRetireIfIdle(long.MaxValue, idleTicks: 0));
        Assert.Equal(EnqueueResult.Retired, queue.TryEnqueue(new QueuedPacket(new byte[Full], Full, default, epoch: 0),
            isOutbound: false, Small, 1, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AConnectionThatOutlivesItsQueue_GoesOnInOrder(bool limited)
    {
        using var sending = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        using var scheduler = new PacketScheduler();
        var wire = new ConcurrentQueue<long>();
        scheduler.SetSender((_, sent) =>
        {
            sending.Set();
            goOn.Wait(TimeSpan.FromSeconds(10));
            foreach (var address in sent)
                wire.Enqueue(address.Timestamp);
        });
        var line = new PacketLine(App, Guid.Empty, IsOutbound: false, Small);
        scheduler.Stage(line, new byte[60], new WinDivertAddress { Timestamp = 1 }, TimeSpan.Zero);
        scheduler.CommitStaged();
        Assert.True(sending.Wait(TimeSpan.FromSeconds(10)));

        // The process exits with its first packet on its way out, and another one has the connection too.
        scheduler.RemoveProcess(App);
        for (int number = 2; number <= 3; number++)
        {
            var address = new WinDivertAddress { Timestamp = number };
            if (limited)
                scheduler.Stage(line, new byte[60], address, TimeSpan.Zero);
            else
                Assert.True(scheduler.StageBehindItsOwn(line, new byte[60], address));
        }
        scheduler.CommitStaged();
        goOn.Set();

        SpinWait.SpinUntil(() => wire.Count == 3, TimeSpan.FromSeconds(3));
        Assert.Equal([1, 2, 3], wire);
        Assert.True(SpinWait.SpinUntil(() => !scheduler.HasQueued(line), TimeSpan.FromSeconds(3)));
        Assert.False(scheduler.StageBehindItsOwn(line, new byte[60], default));
        Assert.Equal(0, scheduler.TotalDropped);
    }

    [Fact]
    public void APacketQueuedWhileTheHandleIsLetGo_LeavesThroughTheNextOne()
    {
        using var scheduler = new PacketScheduler();
        var line = new PacketLine(App, Guid.Empty, IsOutbound: false, Small);
        scheduler.Stage(line, new byte[60], new WinDivertAddress { Timestamp = 1 }, PacketScheduler.MaxDelay);
        scheduler.CommitStaged();
        var first = new ConcurrentQueue<long>();
        scheduler.SetSender((_, sent) =>
        {
            foreach (var address in sent)
                first.Enqueue(address.Timestamp);
            // The queue has just been emptied, and the packet loop hasn't stopped yet.
            scheduler.Stage(line, new byte[60], new WinDivertAddress { Timestamp = 2 }, TimeSpan.Zero);
            scheduler.CommitStaged();
        });

        scheduler.Detach();

        Assert.Equal([1], first);
        var next = new ConcurrentQueue<long>();
        scheduler.SetSender((_, sent) =>
        {
            foreach (var address in sent)
                next.Enqueue(address.Timestamp);
        });
        SpinWait.SpinUntil(() => !next.IsEmpty, TimeSpan.FromSeconds(3));
        Assert.Equal([2], next);
        Assert.True(SpinWait.SpinUntil(() => !scheduler.HasQueued(line), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void EveryQueuedPacket_LeavesOrIsCountedAsDropped_WhileQueuesComeAndGo()
    {
        using var scheduler = new PacketScheduler();
        PacketBatchSender send = (_, _) => { };
        scheduler.SetSender(send);
        bool done = false;
        var closing = new Thread(() =>
        {
            var random = new Random(5);
            while (!Volatile.Read(ref done))
            {
                if (random.Next(10) == 0)
                {
                    scheduler.Detach();
                    scheduler.SetSender(send);
                }
                else
                {
                    scheduler.RemoveProcess((uint)random.Next(1, 4));
                }
                Thread.Yield();
            }
        }) { IsBackground = true };
        closing.Start();

        var random = new Random(3);
        for (int i = 1; i <= 50_000; i++)
        {
            // Another limit, or none, can take over between any two packets.
            var line = new PacketLine(random.Next(1, 4), Guid.Empty, IsOutbound: false, random.Next(1, 6));
            if (random.Next(4) == 0)
                scheduler.StageBehindItsOwn(line, new byte[60], default);
            else
                scheduler.Stage(line, new byte[60], default, TimeSpan.FromMicroseconds(random.Next(300)));
            if (random.Next(10) == 0)
                scheduler.CommitStaged();
        }
        scheduler.CommitStaged();
        Volatile.Write(ref done, true);
        Assert.True(closing.Join(TimeSpan.FromSeconds(10)));

        SpinWait.SpinUntil(() => scheduler.TotalSent + scheduler.TotalDropped >= scheduler.TotalDelayed, TimeSpan.FromSeconds(10));
        Assert.Equal(scheduler.TotalDelayed, scheduler.TotalSent + scheduler.TotalDropped);
        for (int flow = 1; flow < 6; flow++)
            Assert.True(SpinWait.SpinUntil(() => !scheduler.HasQueued(new PacketLine(1, Guid.Empty, IsOutbound: false, flow)),
                TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void AnExitedProcess_TakesOnlyItsOwnQueueWithIt()
    {
        using var scheduler = new PacketScheduler();
        var own = new PacketLine(App, Guid.Empty, IsOutbound: false, Big);
        var shared = new PacketLine(uint.MaxValue + 7L, Guid.Empty, IsOutbound: false, Small);
        scheduler.Stage(own, new byte[Full], default, PacketScheduler.MaxDelay);
        scheduler.Stage(shared, new byte[Full], default, PacketScheduler.MaxDelay);
        scheduler.CommitStaged();

        scheduler.RemoveProcess(App);

        Assert.Equal(1, scheduler.TotalDropped);
        Assert.False(scheduler.HasQueued(own));
        Assert.True(scheduler.HasQueued(shared));
    }

    [Fact]
    public void PacketsOfOneConnection_NeverPassEachOther_WhateverLimitTakesOver()
    {
        using var scheduler = new PacketScheduler();
        var random = new Random(3);
        var wire = new ConcurrentQueue<(int Flow, long Number)>();
        scheduler.SetSender((_, sent) =>
        {
            foreach (var address in sent)
                wire.Enqueue(((int)address.Network.IfIdx, address.Timestamp));
        });
        const int flows = 5, packets = 20_000;
        var numbers = new long[flows + 1];
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < packets;)
        {
            var direct = new List<(int, long)>();
            for (int batch = random.Next(1, 40); batch > 0 && i < packets; batch--, i++)
            {
                // Another limit, or none, can take over between any two packets.
                int flow = random.Next(1, flows + 1);
                var line = new PacketLine(random.Next(1, 4), Guid.Empty, IsOutbound: false, flow);
                if (scheduler.LongestWait(line) <= TimeSpan.Zero)
                    break;
                var address = new WinDivertAddress { Timestamp = ++numbers[flow] };
                address.Network.IfIdx = (uint)flow;
                bool leaves;
                if (random.Next(8) == 0)
                {
                    leaves = !scheduler.StageBehindItsOwn(line, new byte[60], address);
                }
                else
                {
                    var delay = TimeSpan.FromMicroseconds(random.Next(4) == 0 ? 0 : random.Next(3000));
                    leaves = delay == TimeSpan.Zero && !scheduler.HasQueued(line);
                    if (!leaves)
                        scheduler.Stage(line, new byte[60], address, delay);
                }
                if (leaves)
                    direct.Add((flow, numbers[flow]));
            }
            foreach (var packet in direct)
                wire.Enqueue(packet);
            scheduler.CommitStaged();
            if (random.Next(20) == 0)
                Thread.Sleep(1);
        }

        Assert.True(SpinWait.SpinUntil(() => wire.Count >= packets, TimeSpan.FromSeconds(20)),
            $"{wire.Count} of {packets} packets left in {clock.Elapsed.TotalSeconds:F0} s.");
        foreach (var flow in wire.GroupBy(p => p.Flow))
            Assert.Equal(Enumerable.Range(1, flow.Count()).Select(n => (long)n), flow.Select(p => p.Number));
    }

    private static WinDivertInterceptor NewInterceptor(FlowTracker flows, ProcessRateLimiter limiter, TrafficMonitor monitor) =>
        new(flows, limiter, new RuleEngine(), monitor, new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());

    private static TrafficMonitor NewMonitor() => new(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);

    private static void Open(FlowTracker flows, ushort port, uint processId = App) =>
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, port, Server, 443), processId, "browser", null);

    /// <summary>A packet of a download, as the packet loop sees it. True when it goes on at once.</summary>
    private static bool Receive(WinDivertInterceptor interceptor, ushort port, long number, int payload = 1460) =>
        interceptor.ProcessNetworkPacket(WinDivertInterceptorTests.Ipv4Tcp(Server, 443, Pc, port, payload),
            new WinDivertAddress { Layer = WinDivert.Layer.Network, Timestamp = number });

    [Fact]
    public void ASmallAnswer_ArrivesSoon_WhileALongDownloadFillsTheLimit()
    {
        const int limit = 1024 * 1024, payload = 1460, answerPackets = 7;
        const ushort download = 50_001, request = 50_002;
        using var monitor = NewMonitor();
        var flows = new FlowTracker();
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(App, limit, 0);
        Open(flows, download);
        Open(flows, request);
        using var interceptor = NewInterceptor(flows, limiter, monitor);
        var clock = Stopwatch.StartNew();
        var arrived = new ConcurrentQueue<(long Number, double Ms)>();
        interceptor.Scheduler.SetSender((_, sent) =>
        {
            foreach (var address in sent)
                arrived.Enqueue((address.Timestamp, clock.Elapsed.TotalMilliseconds));
        });

        // Four times the limit keeps coming, and a 10 KB answer every quarter second.
        var asked = new List<double>();
        double offered = 0;
        while (clock.Elapsed.TotalSeconds < 4)
        {
            for (; offered < clock.Elapsed.TotalSeconds * limit * 4; offered += payload)
                if (Receive(interceptor, download, 0))
                    arrived.Enqueue((0, clock.Elapsed.TotalMilliseconds));
            if (clock.Elapsed.TotalMilliseconds > 1000 + asked.Count * 250)
            {
                asked.Add(clock.Elapsed.TotalMilliseconds);
                for (int i = 0; i < answerPackets; i++)
                    if (Receive(interceptor, request, asked.Count))
                        arrived.Enqueue((asked.Count, clock.Elapsed.TotalMilliseconds));
            }
            interceptor.Scheduler.CommitStaged();
            Thread.Sleep(1);
        }

        var all = arrived.ToArray();
        // An answer with a packet missing never arrived.
        var took = asked.Select((at, i) => all.Where(p => p.Number == i + 1).Select(p => p.Ms - at).ToList())
            .Select(times => times.Count == answerPackets ? times.Max() : double.PositiveInfinity).Order().ToList();
        Assert.True(took[took.Count / 2] < 200, $"The answers took {string.Join(", ", took.Select(ms => $"{ms:F0}"))} ms.");
        double perSecond = all.Count(p => p.Ms is >= 1500 and < 3500) * payload / 2.0;
        Assert.InRange(perSecond, limit * 0.85, limit * 1.15);
    }

    [Fact]
    public void TakingALimitOff_DoesntLetNewPacketsPassTheOnesItHeld()
    {
        const ushort port = 50_001;
        using var monitor = NewMonitor();
        var flows = new FlowTracker();
        var limiter = new ProcessRateLimiter(() => 0);
        limiter.SetLimit(App, 30_000, 0);
        Assert.True(limiter.TryReserve(App, TokenBucket.MinBurstBytes, isUpload: false, wholePc: false, PacketScheduler.MaxDelay, out _));
        Open(flows, port);
        using var interceptor = NewInterceptor(flows, limiter, monitor);
        var order = new ConcurrentQueue<long>();
        interceptor.Scheduler.SetSender((_, sent) =>
        {
            foreach (var address in sent)
                order.Enqueue(address.Timestamp);
        });
        for (int i = 1; i <= 5; i++)
            Assert.False(Receive(interceptor, port, i, payload: 1000));
        interceptor.Scheduler.CommitStaged();

        limiter.RemoveLimit(App);

        // An ACK carries nothing that could arrive out of order.
        Assert.True(Receive(interceptor, port, 0, payload: 0));
        Assert.False(Receive(interceptor, port, 6, payload: 1000));
        interceptor.Scheduler.CommitStaged();
        // The one that was 33 ms away and the one 167 ms away all go now.
        Assert.True(SpinWait.SpinUntil(() => order.Count == 6, TimeSpan.FromSeconds(5)));
        Assert.Equal([1, 2, 3, 4, 5, 6], order);
        Assert.True(SpinWait.SpinUntil(() => Receive(interceptor, port, 7, payload: 1000), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ProcessesThatShareALimit_WaitInOneLine()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetApp(1, "browser");
        limiter.SetApp(2, "browser");
        var rule = new BandwidthRule
        {
            ProcessName = "*", Action = RuleAction.Limit, Direction = RuleDirection.Download,
            DownloadBytesPerSecond = 1000, UploadBytesPerSecond = 1000, RemotePortFilter = 443
        };
        PacketLine Line(uint processId, BandwidthRule? matching = null, bool isOutbound = false) =>
            WinDivertInterceptor.LineOf(limiter, processId, matching, isOutbound, Big);

        Assert.Equal(Line(1), Line(2));
        Assert.NotEqual(Line(1), Line(3));

        // A connection rule's limit is one for everything it matches.
        Assert.Equal(Line(1, rule), Line(3, rule));
        Assert.NotEqual(Line(1), Line(1, rule));
        // It sets no upload limit, so nothing is shared that way.
        Assert.NotEqual(Line(1, rule, isOutbound: true), Line(3, rule, isOutbound: true));

        // A wait that isn't the rule's mustn't hold up the other processes in it.
        limiter.SetQuotaThrottle(1, 500);
        Assert.NotEqual(Line(1, rule), Line(3, rule));
        limiter.SetQuotaThrottle(1, 0);
        Assert.Equal(Line(1, rule), Line(3, rule));
        limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = 5000 });
        Assert.NotEqual(Line(1, rule), Line(3, rule));
        Assert.Equal(Line(1, rule), Line(2, rule));
    }
}
