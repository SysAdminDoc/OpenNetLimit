using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.RateLimiting;
using Xunit;

namespace OpenNetLimit.Tests;

public class PacketSchedulerTests
{
    [Fact]
    public void NewScheduler_HasZeroCounters()
    {
        using var scheduler = new PacketScheduler();
        Assert.Equal(0, scheduler.TotalDelayed);
        Assert.Equal(0, scheduler.TotalDropped);
        Assert.Equal(0, scheduler.TotalSent);
    }

    [Fact]
    public void MaxQueuePerProcess_IsPositive()
    {
        Assert.True(PacketScheduler.MaxQueuePerProcess > 0);
    }

    [Fact]
    public void MaxDelay_IsReasonable()
    {
        Assert.True(PacketScheduler.MaxDelay > TimeSpan.Zero);
        Assert.True(PacketScheduler.MaxDelay <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var scheduler = new PacketScheduler();
        scheduler.Dispose();
        scheduler.Dispose();
    }

    [Fact]
    public void Detach_BeforeAndAfterDispose_DoesNotThrow()
    {
        // A pause detaches the scheduler from the handle it closes, and the service's own
        // shutdown can run after the scheduler is disposed.
        var scheduler = new PacketScheduler();
        scheduler.Detach();
        scheduler.Dispose();
        scheduler.Detach();
    }

    [Fact]
    public void SetHandle_AfterDispose_Throws()
    {
        var scheduler = new PacketScheduler();
        scheduler.Dispose();

        Assert.Throws<ObjectDisposedException>(() => scheduler.SetHandle(null!));
    }

    [Fact]
    public void Enqueue_ExceedingMaxDelay_IncrementsTotalDropped()
    {
        using var scheduler = new PacketScheduler();
        var packetData = new byte[64];
        var addr = new WinDivertAddress[1];

        // Delay exceeding MaxDelay should be dropped
        scheduler.Enqueue(1, packetData, addr, PacketScheduler.MaxDelay + TimeSpan.FromSeconds(1));

        Assert.Equal(1, scheduler.TotalDropped);
        Assert.Equal(0, scheduler.TotalDelayed);
    }

    [Fact]
    public void Enqueue_WithinMaxDelay_IncrementsTotalDelayed()
    {
        using var scheduler = new PacketScheduler();
        var packetData = new byte[64];
        var addr = new WinDivertAddress[1];

        scheduler.Enqueue(1, packetData, addr, TimeSpan.FromMilliseconds(100));

        Assert.Equal(0, scheduler.TotalDropped);
        Assert.Equal(1, scheduler.TotalDelayed);
    }

    [Fact]
    public void Enqueue_ExceedingQueueCapacity_Drops()
    {
        using var scheduler = new PacketScheduler();
        var packetData = new byte[64];
        var addr = new WinDivertAddress[1];

        // Fill the queue to capacity
        for (int i = 0; i < PacketScheduler.MaxQueuePerProcess; i++)
            scheduler.Enqueue(42, packetData, addr, TimeSpan.FromMilliseconds(500));

        Assert.Equal(PacketScheduler.MaxQueuePerProcess, scheduler.TotalDelayed);
        Assert.Equal(0, scheduler.TotalDropped);

        // Next enqueue should be dropped (queue full)
        scheduler.Enqueue(42, packetData, addr, TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, scheduler.TotalDropped);
    }

    [Fact]
    public void AFullUploadLine_LeavesRoomForTheSameAppsDownloads()
    {
        using var scheduler = new PacketScheduler();
        var packetData = new byte[64];
        var upload = new WinDivertAddress[1];
        upload[0].Outbound = true;
        var download = new WinDivertAddress[1];

        for (int i = 0; i < PacketScheduler.MaxQueuePerProcess; i++)
            scheduler.Enqueue(42, packetData, upload, TimeSpan.FromMilliseconds(500));

        Assert.False(scheduler.HasRoom(42, Guid.Empty, isOutbound: true));
        Assert.True(scheduler.HasRoom(42, Guid.Empty, isOutbound: false));
        scheduler.Enqueue(42, packetData, download, TimeSpan.FromMilliseconds(500));
        Assert.Equal(0, scheduler.TotalDropped);
        scheduler.Enqueue(42, packetData, upload, TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, scheduler.TotalDropped);
    }

    [Fact]
    public void Enqueue_MultipleProcesses_SeparateQueues()
    {
        using var scheduler = new PacketScheduler();
        var packetData = new byte[64];
        var addr = new WinDivertAddress[1];

        // Each process has its own queue
        scheduler.Enqueue(1, packetData, addr, TimeSpan.FromMilliseconds(100));
        scheduler.Enqueue(2, packetData, addr, TimeSpan.FromMilliseconds(100));
        scheduler.Enqueue(3, packetData, addr, TimeSpan.FromMilliseconds(100));

        Assert.Equal(3, scheduler.TotalDelayed);
        Assert.Equal(0, scheduler.TotalDropped);
    }

    [Fact]
    public void RemoveProcess_RemovesQueue()
    {
        using var scheduler = new PacketScheduler();
        var packetData = new byte[64];
        var addr = new WinDivertAddress[1];

        scheduler.Enqueue(99, packetData, addr, TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, scheduler.TotalDelayed);

        scheduler.RemoveProcess(99);

        // After removal, a new enqueue creates a fresh queue
        scheduler.Enqueue(99, packetData, addr, TimeSpan.FromMilliseconds(100));
        Assert.Equal(2, scheduler.TotalDelayed);
    }

    [Fact]
    public void UsesHighResolutionTimer_OnWindows10Plus()
    {
        using var scheduler = new PacketScheduler();
        Assert.True(scheduler.UsesHighResolutionTimer);
    }

    [Fact]
    public void DuePackets_AreSentInABatch()
    {
        using var scheduler = new PacketScheduler();
        int batchCalls = 0;
        int totalPackets = 0;
        var sentPayloads = new List<byte[]>();
        using var done = new ManualResetEventSlim(false);

        // Enqueue 5 packets before attaching sender so all 5 are ready immediately in one drain cycle.
        var addr = new WinDivertAddress[1];
        for (int i = 0; i < 5; i++)
        {
            addr[0].Timestamp = i + 1;
            scheduler.Enqueue((uint)(i + 1), [(byte)(10 + i), (byte)(20 + i), (byte)(30 + i)], addr, TimeSpan.Zero);
        }

        scheduler.SetSender((packets, addrs) =>
        {
            Interlocked.Increment(ref batchCalls);
            Interlocked.Add(ref totalPackets, addrs.Length);
            sentPayloads.Add(packets.ToArray());
            if (Volatile.Read(ref totalPackets) >= 5)
                done.Set();
        });

        Assert.True(done.Wait(TimeSpan.FromSeconds(2)), "Expected queued packets to drain.");
        Assert.Equal(5, totalPackets);
        // The count goes up once the sender returns, after it set the event.
        Assert.True(SpinWait.SpinUntil(() => scheduler.TotalSent == 5, TimeSpan.FromSeconds(1)));
        Assert.Equal(0, scheduler.TotalDropped);
        // All 5 ready packets should have been batched into a single SendEx call.
        Assert.Equal(1, batchCalls);
        Assert.Equal(15, sentPayloads[0].Length);
    }

    [Fact]
    public void EarlierDeadline_PreemptsLongerScheduledPacket()
    {
        using var scheduler = new PacketScheduler();
        var receivedTimestamps = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var fastSent = new ManualResetEventSlim(false);

        scheduler.SetSender((_, addrs) =>
        {
            for (int i = 0; i < addrs.Length; i++)
            {
                receivedTimestamps.Enqueue(addrs[i].Timestamp);
                if (addrs[i].Timestamp == 2)
                    fastSent.Set();
            }
        });

        var slowAddr = new WinDivertAddress[1];
        slowAddr[0].Timestamp = 1;
        scheduler.Enqueue(1, new byte[32], slowAddr, TimeSpan.FromMilliseconds(1500));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var fastAddr = new WinDivertAddress[1];
        fastAddr[0].Timestamp = 2;
        scheduler.Enqueue(2, new byte[32], fastAddr, TimeSpan.FromMilliseconds(8));

        Assert.True(fastSent.Wait(TimeSpan.FromMilliseconds(500)), "Fast packet should preempt the 1500 ms wait.");
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected fast packet well before 500 ms, took {sw.ElapsedMilliseconds} ms.");
        Assert.True(receivedTimestamps.TryDequeue(out long first) && first == 2);
    }

    [Fact]
    public void BatchSendFailure_IsNotRetried_SoNoPacketGoesOutTwice()
    {
        // The driver injects every packet of a batch it can, then fails the call for the one it
        // couldn't. Sending the batch again packet by packet put all the others out twice.
        using var scheduler = new PacketScheduler();
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<long>();
        int calls = 0;

        var addr = new WinDivertAddress[1];
        for (int i = 0; i < 3; i++)
        {
            addr[0].Timestamp = i + 1;
            scheduler.Enqueue((uint)(i + 1), [(byte)(i + 1), 0xAA, 0xBB, 0xCC], addr, TimeSpan.Zero);
        }

        scheduler.SetSender((_, addrs) =>
        {
            Interlocked.Increment(ref calls);
            bool rejected = false;
            foreach (var sent in addrs)
            {
                if (sent.Timestamp == 2)
                    rejected = true;
                else
                    delivered.Enqueue(sent.Timestamp);
            }
            if (rejected)
                throw new InvalidOperationException("Simulated injection failure");
        });

        Assert.True(SpinWait.SpinUntil(() => scheduler.TotalSent + scheduler.TotalDropped >= 3, TimeSpan.FromSeconds(2)));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(new long[] { 1, 3 }, delivered.OrderBy(t => t).ToArray());
        Assert.Equal(2, scheduler.TotalSent);
        Assert.Equal(1, scheduler.TotalDropped);
    }

    [Fact]
    public void StagedPackets_WaitForTheCommit()
    {
        using var scheduler = new PacketScheduler();
        using var sent = new ManualResetEventSlim(false);
        scheduler.SetSender((_, _) => sent.Set());

        scheduler.Stage(1, new byte[40], default(WinDivertAddress), TimeSpan.Zero);

        Assert.False(sent.Wait(TimeSpan.FromMilliseconds(100)), "A staged packet went out before its batch was committed.");
        Assert.True(scheduler.HasQueued(1, isOutbound: false));
        scheduler.CommitStaged();
        Assert.True(sent.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void HasQueued_GoesByDirection()
    {
        using var scheduler = new PacketScheduler();
        var inbound = new WinDivertAddress[1];

        scheduler.Enqueue(1, new byte[40], inbound, TimeSpan.FromSeconds(1));

        Assert.True(scheduler.HasQueued(1, isOutbound: false));
        Assert.False(scheduler.HasQueued(1, isOutbound: true));
        Assert.False(scheduler.HasQueued(2, isOutbound: false));
    }

    [Fact]
    public void ALongWaitOneWay_DoesntHoldUpTheOtherDirection()
    {
        using var scheduler = new PacketScheduler();
        using var inboundSent = new ManualResetEventSlim(false);
        scheduler.SetSender((_, addrs) =>
        {
            foreach (var sent in addrs)
            {
                if (!sent.Outbound)
                    inboundSent.Set();
            }
        });

        var outbound = new WinDivertAddress[1];
        outbound[0].Outbound = true;
        scheduler.Enqueue(1, new byte[40], outbound, TimeSpan.FromMilliseconds(1500));
        scheduler.Enqueue(1, new byte[40], new WinDivertAddress[1], TimeSpan.FromMilliseconds(5));

        Assert.True(inboundSent.Wait(TimeSpan.FromMilliseconds(500)), "The inbound packet waited behind the outbound one.");
    }

    [Fact]
    public void Detach_FlushesQueuedPacketsImmediately()
    {
        using var scheduler = new PacketScheduler();
        int flushedCount = 0;
        scheduler.SetSender((_, addrs) => Interlocked.Add(ref flushedCount, addrs.Length));

        var addr = new WinDivertAddress[1];
        scheduler.Enqueue(10, new byte[40], addr, TimeSpan.FromSeconds(1.5));
        scheduler.Enqueue(11, new byte[40], addr, TimeSpan.FromSeconds(1.5));

        scheduler.Detach();
        Assert.Equal(2, flushedCount);
    }

    [Fact]
    public void TimestampHelpers_ConvertDelaysAccurately()
    {
        Assert.Equal(0, PacketScheduler.ToStopwatchTicks(TimeSpan.Zero));
        Assert.Equal(0, PacketScheduler.ToStopwatchTicks(TimeSpan.FromMilliseconds(-5)));
        long ticks10Ms = PacketScheduler.ToStopwatchTicks(TimeSpan.FromMilliseconds(10));
        long rel100Ns = PacketScheduler.ToRelative100Ns(ticks10Ms);
        // 10 ms = 100,000 units of 100 ns (allow tiny rounding tolerance)
        Assert.InRange(rel100Ns, 99_000, 101_000);
    }
}
