using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Engine.RateLimiting;

internal delegate void PacketBatchSender(ReadOnlySpan<byte> packets, ReadOnlySpan<WinDivertAddress> addresses);

public sealed class PacketScheduler : IDisposable
{
    private readonly record struct QueueKey(uint ProcessId, Guid RuleId);

    private readonly ConcurrentDictionary<QueueKey, ProcessPacketQueue> _queues = new();
    private readonly object _sendLock = new();
    private readonly object _wakeLock = new();
    private readonly SafeWaitHandle _wakeEvent;
    private readonly SafeWaitHandle _timerHandle;
    private bool _handlesClosed;

    private Thread? _pacerThread;
    private PacketBatchSender? _sender;
    private int _disposed;

    // Race-free wakeup protocol between Enqueue() and the pacer thread:
    // Enqueue increments _enqueueSeq AFTER inserting into a queue, then compares its sendAt
    // against _nextWakeTimestamp. The pacer captures _enqueueSeq before scanning queues,
    // publishes _nextWakeTimestamp + MemoryBarrier, and re-scans if _enqueueSeq changed.
    // CommitStaged follows the same order: it publishes the epoch, then increments _enqueueSeq.
    private long _enqueueSeq;
    private long _nextWakeTimestamp = long.MaxValue;
    private long _lastPruneTimestamp = Stopwatch.GetTimestamp();

    // Packets staged while the packet loop works through a batch carry the epoch after this one,
    // and the pacer leaves them alone until CommitStaged makes it current.
    private long _committedEpoch;

    // Owned by the one thread that stages (the packet loop).
    private int _stagedCount;
    private long _earliestStaged = long.MaxValue;

    // Reusable batch buffers owned exclusively under _sendLock.
    private byte[] _batchBytes = new byte[SendBatchBufferBytes];
    private readonly WinDivertAddress[] _batchAddrs = new WinDivertAddress[SendBatchMax];
    private readonly ProcessPacketQueue?[] _batchQueues = new ProcessPacketQueue?[SendBatchMax];
    private readonly int[] _batchLanes = new int[SendBatchMax];

    private readonly ThrottledTrace _sendFailures = new(TimeSpan.FromMinutes(1));

    /// <summary>
    /// Packets a process can have waiting in one direction. Each direction has its own cap, so an
    /// upload that fills its line doesn't get the same app's downloads dropped.
    /// </summary>
    public const int MaxQueuePerProcess = 512;
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(2);

    /// <summary>Maximum number of delayed packets sent in a single batched WinDivert SendEx call.</summary>
    internal const int SendBatchMax = 64;

    /// <summary>Initial batch buffer size (512 KB fits 64 full-MTU Ethernet packets or 7+ 64 KB loopback packets).</summary>
    internal const int SendBatchBufferBytes = 512 * 1024;

    private static readonly long IdlePruneTicks = 300L * Stopwatch.Frequency;
    private static readonly long PruneCheckIntervalTicks = 30L * Stopwatch.Frequency;
    private const uint IdlePruneWaitMs = 60_000;

    private long _totalDelayed;
    private long _totalDropped;
    private long _totalSent;

    public long TotalDelayed => Volatile.Read(ref _totalDelayed);
    public long TotalDropped => Volatile.Read(ref _totalDropped);
    public long TotalSent => Volatile.Read(ref _totalSent);

    /// <summary>Whether the OS granted a high-resolution waitable timer (Windows 10 1803+).</summary>
    internal bool UsesHighResolutionTimer { get; }

    public PacketScheduler()
    {
        _wakeEvent = CreateEventW(IntPtr.Zero, bManualReset: false, bInitialState: false, lpName: null);
        if (_wakeEvent.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            _wakeEvent.Dispose();
            throw new System.ComponentModel.Win32Exception(err, "CreateEventW failed.");
        }

        _timerHandle = CreateWaitableTimerExW(
            IntPtr.Zero,
            lpTimerName: null,
            CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_ALL_ACCESS);

        if (!_timerHandle.IsInvalid)
        {
            UsesHighResolutionTimer = true;
        }
        else
        {
            _timerHandle.Dispose();
            _timerHandle = CreateWaitableTimerExW(IntPtr.Zero, lpTimerName: null, 0, TIMER_ALL_ACCESS);
            if (_timerHandle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                _timerHandle.Dispose();
                _wakeEvent.Dispose();
                throw new System.ComponentModel.Win32Exception(err, "CreateWaitableTimerExW failed.");
            }
        }
    }

    public void SetHandle(WinDivert handle)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(handle);
        SetSender((packets, addrs) => handle.SendEx(packets, addrs));
    }

    internal void SetSender(PacketBatchSender sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        lock (_sendLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _sender = sender;
            if (_pacerThread is null)
            {
                _pacerThread = new Thread(PacerLoop)
                {
                    Name = "OpenNetLimit.PacketPacer",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _pacerThread.Start();
            }
        }
        SignalWake();
    }

    /// <summary>
    /// Sends every queued packet right away and lets go of the handle, so it can be closed.
    /// <see cref="SetHandle"/> attaches the next one.
    /// </summary>
    public void Detach()
    {
        lock (_sendLock)
        {
            FlushQueuesLocked();
            _sender = null;
        }
        SignalWake();
    }

    /// <summary>
    /// Whether a process's queue (or a specific connection-filtered rule's) can take another packet
    /// in one direction.
    /// </summary>
    internal bool HasRoom(uint processId, Guid ruleId, bool isOutbound) =>
        !_queues.TryGetValue(new QueueKey(processId, ruleId), out var queue)
        || queue.CountIn(ProcessPacketQueue.LaneOf(isOutbound)) < MaxQueuePerProcess;

    /// <summary>
    /// Whether a process still has packets waiting, or on their way out, in one direction. A packet
    /// that may go now has to queue behind them, or it overtakes them and TCP reads that as loss.
    /// </summary>
    public bool HasQueued(uint processId, bool isOutbound) => HasQueued(processId, Guid.Empty, isOutbound);

    internal bool HasQueued(uint processId, Guid ruleId, bool isOutbound) =>
        _queues.TryGetValue(new QueueKey(processId, ruleId), out var queue)
        && queue.HasUnsent(ProcessPacketQueue.LaneOf(isOutbound));

    /// <summary>Counts a packet the caller dropped instead of queueing.</summary>
    public void RecordDrop() => Interlocked.Increment(ref _totalDropped);

    /// <summary>Counts packets the caller lost, such as a reinjection the driver failed.</summary>
    public void RecordDrops(int count) => Interlocked.Add(ref _totalDropped, count);

    public void Enqueue(uint processId, ReadOnlySpan<byte> packetData, ReadOnlySpan<WinDivertAddress> addr, TimeSpan delay)
    {
        if (!TryAdd(new QueueKey(processId, Guid.Empty), packetData, addr[0], delay, epoch: 0, out long sendAt))
            return;

        Interlocked.Increment(ref _enqueueSeq);

        if (sendAt < Volatile.Read(ref _nextWakeTimestamp))
            SignalWake();
    }

    /// <summary>
    /// Queues a packet like <see cref="Enqueue"/>, but the pacer holds it until
    /// <see cref="CommitStaged"/>. The packet loop stages what it delays while it works through a
    /// batch and commits once the packets that batch sends now are out, so a packet delayed by a
    /// few microseconds can't leave ahead of one that came before it. Only the packet loop stages,
    /// and it must commit in a finally. Packets must be whole IP packets, so a batch of them splits
    /// cleanly.
    /// </summary>
    internal void Stage(uint processId, ReadOnlySpan<byte> packetData, in WinDivertAddress addr, TimeSpan delay) =>
        Stage(processId, Guid.Empty, packetData, addr, delay);

    internal void Stage(uint processId, Guid ruleId, ReadOnlySpan<byte> packetData, in WinDivertAddress addr, TimeSpan delay)
    {
        if (!TryAdd(new QueueKey(processId, ruleId), packetData, addr, delay, Volatile.Read(ref _committedEpoch) + 1, out long sendAt))
            return;

        _stagedCount++;
        if (sendAt < _earliestStaged)
            _earliestStaged = sendAt;
    }

    /// <summary>Lets the pacer send what <see cref="Stage"/> held, waking it if one is due before its next wake.</summary>
    internal void CommitStaged()
    {
        if (_stagedCount == 0)
            return;

        long earliest = _earliestStaged;
        _stagedCount = 0;
        _earliestStaged = long.MaxValue;

        Interlocked.Increment(ref _committedEpoch);
        Interlocked.Increment(ref _enqueueSeq);

        if (earliest < Volatile.Read(ref _nextWakeTimestamp))
            SignalWake();
    }

    private bool TryAdd(QueueKey key, ReadOnlySpan<byte> packetData, in WinDivertAddress addr, TimeSpan delay,
        long epoch, out long sendAt)
    {
        sendAt = 0;
        if (delay > MaxDelay)
        {
            Interlocked.Increment(ref _totalDropped);
            return false;
        }

        long now = Stopwatch.GetTimestamp();
        long delayTicks = delay > TimeSpan.Zero ? ToStopwatchTicks(delay) : 0;
        sendAt = now + delayTicks;

        var rented = ArrayPool<byte>.Shared.Rent(packetData.Length);
        packetData.CopyTo(rented);
        var packet = new QueuedPacket(rented, packetData.Length, addr, sendAt, epoch);

        while (true)
        {
            var queue = _queues.GetOrAdd(key, static _ => new ProcessPacketQueue(MaxQueuePerProcess));
            Volatile.Write(ref queue.LastActivityTimestamp, now);

            switch (queue.TryEnqueue(packet))
            {
                case EnqueueResult.Added:
                    Interlocked.Increment(ref _totalDelayed);
                    return true;
                case EnqueueResult.Full:
                    ArrayPool<byte>.Shared.Return(rented);
                    Interlocked.Increment(ref _totalDropped);
                    return false;
                default:
                    // The pacer pruned it between the lookup and the add. Take it out of the map if
                    // the pacer hasn't yet, and the next lookup makes a new one.
                    _queues.TryRemove(new KeyValuePair<QueueKey, ProcessPacketQueue>(key, queue));
                    break;
            }
        }
    }

    private void PacerLoop()
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            long seqBefore = Volatile.Read(ref _enqueueSeq);
            long nextDue;
            bool hasSender;

            lock (_sendLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    break;

                hasSender = _sender is not null;
                nextDue = hasSender ? DrainReadyLocked(_sender!) : long.MaxValue;
            }

            Volatile.Write(ref _nextWakeTimestamp, nextDue);
            Interlocked.MemoryBarrier();

            if (Volatile.Read(ref _disposed) != 0)
                break;

            if (hasSender && Volatile.Read(ref _enqueueSeq) != seqBefore)
                continue;

            WaitForNextCycle(hasSender, nextDue);
        }
    }

    private void WaitForNextCycle(bool hasSender, long nextDue)
    {
        if (!hasSender || nextDue == long.MaxValue)
        {
            CancelWaitableTimer(_timerHandle);
            uint timeoutMs = hasSender && !_queues.IsEmpty ? IdlePruneWaitMs : INFINITE;
            WaitForSingleObject(_wakeEvent, timeoutMs);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long remaining = nextDue - now;
        if (remaining <= 0)
            return;

        long wait100ns = ToRelative100Ns(remaining);
        long dueTime = -wait100ns;
        if (!SetWaitableTimer(_timerHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, fResume: false))
        {
            // Should not fail on a valid handle, but fall back cleanly rather than busy-spinning.
            uint fallbackMs = (uint)Math.Clamp(wait100ns / 10_000, 1, 1000);
            WaitForSingleObject(_wakeEvent, fallbackMs);
            return;
        }

        WaitForWakeOrTimer();
    }

    /// <summary>
    /// Drains all packets whose send timestamp has arrived in batched SendEx calls.
    /// Returns the earliest future SendAtTimestamp across all queues, or long.MaxValue if none.
    /// Called under <see cref="_sendLock"/>.
    /// </summary>
    private long DrainReadyLocked(PacketBatchSender sender)
    {
        long now = Stopwatch.GetTimestamp();
        long committed = Volatile.Read(ref _committedEpoch);
        long earliestFuture = long.MaxValue;
        bool checkPrune = now - _lastPruneTimestamp >= PruneCheckIntervalTicks;
        if (checkPrune)
            _lastPruneTimestamp = now;

        int batchCount = 0;
        int batchByteOffset = 0;

        foreach (var (pid, queue) in _queues)
        {
            // Each direction waits in its own line, so a long wait for uploads doesn't hold up downloads.
            for (int lane = 0; lane < ProcessPacketQueue.LaneCount; lane++)
            {
                while (queue.TryPeek(lane, out var head))
                {
                    // Staged by a batch whose own packets aren't out yet. Its commit wakes the pacer.
                    if (head.Epoch > committed)
                        break;

                    if (head.SendAtTimestamp > now)
                    {
                        if (head.SendAtTimestamp < earliestFuture)
                            earliestFuture = head.SendAtTimestamp;
                        break;
                    }

                    if (batchCount > 0 && (batchCount >= SendBatchMax || batchByteOffset + head.Length > _batchBytes.Length))
                    {
                        SendBatch(sender, batchCount, batchByteOffset);
                        batchCount = 0;
                        batchByteOffset = 0;
                    }

                    if (head.Length > _batchBytes.Length)
                        _batchBytes = new byte[head.Length];

                    if (!queue.TryDequeueForSend(lane, out var pkt))
                        break;

                    try
                    {
                        Buffer.BlockCopy(pkt.Data, 0, _batchBytes, batchByteOffset, pkt.Length);
                        _batchAddrs[batchCount] = pkt.Address;
                        _batchQueues[batchCount] = queue;
                        _batchLanes[batchCount] = lane;
                        batchByteOffset += pkt.Length;
                        batchCount++;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(pkt.Data);
                    }
                }
            }

            // Retired under the queue's own lock, so a packet added meanwhile isn't lost with it.
            if (checkPrune && queue.TryRetireIfIdle(now, IdlePruneTicks))
                _queues.TryRemove(new KeyValuePair<QueueKey, ProcessPacketQueue>(pid, queue));
        }

        if (batchCount > 0)
            SendBatch(sender, batchCount, batchByteOffset);

        return earliestFuture;
    }

    /// <summary>
    /// Sends the batch buffers once. A failed batch is never sent again: the driver injects every
    /// packet in a batch it can and fails the call for the ones it couldn't, so a retry put the
    /// others on the wire twice. At least one was lost; the driver doesn't say how many.
    /// </summary>
    private void SendBatch(PacketBatchSender sender, int count, int totalBytes)
    {
        try
        {
            sender(_batchBytes.AsSpan(0, totalBytes), _batchAddrs.AsSpan(0, count));
            Interlocked.Add(ref _totalSent, count);
        }
        catch (Exception ex)
        {
            // A throw here would end the pacer thread and the service with it.
            Interlocked.Add(ref _totalSent, count - 1);
            Interlocked.Increment(ref _totalDropped);
            _sendFailures.Warn($"Sending {count} delayed packet(s) failed, so at least one was lost: {ex.Message}");
        }
        finally
        {
            for (int i = 0; i < count; i++)
            {
                _batchQueues[i]?.MarkSent(_batchLanes[i]);
                _batchQueues[i] = null;
            }
        }
    }

    /// <summary>Drops a process's queues (process-wide and per-rule) and the packets in them.</summary>
    public void RemoveProcess(uint processId)
    {
        foreach (var key in _queues.Keys)
        {
            if (key.ProcessId == processId && _queues.TryRemove(key, out var removed))
            {
                int released = removed.ReleaseAll();
                if (released > 0)
                    Interlocked.Add(ref _totalDropped, released);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Thread? thread;
        lock (_sendLock)
        {
            FlushQueuesLocked();
            _sender = null;
            thread = _pacerThread;
            _pacerThread = null;
        }

        SignalWake(force: true);

        // The pacer waits on the handles, so they're closed only once it's gone. If it doesn't stop
        // in time, their SafeHandles close them after it does.
        bool pacerGone = thread is null || (thread != Thread.CurrentThread && thread.Join(TimeSpan.FromSeconds(2)));
        if (!pacerGone)
            return;

        lock (_wakeLock)
        {
            if (!_handlesClosed)
            {
                _handlesClosed = true;
                _timerHandle.Dispose();
                _wakeEvent.Dispose();
            }
        }
    }

    /// <summary>Sends every queued packet through the sender now in batches. Called under the send lock.</summary>
    private void FlushQueuesLocked()
    {
        var sender = _sender;
        int batchCount = 0;
        int batchByteOffset = 0;

        foreach (var (_, queue) in _queues)
        {
            for (int lane = 0; lane < ProcessPacketQueue.LaneCount; lane++)
            {
                while (queue.TryDequeue(lane, out var pkt))
                {
                    try
                    {
                        if (sender is null)
                            continue;

                        if (batchCount > 0 && (batchCount >= SendBatchMax || batchByteOffset + pkt.Length > _batchBytes.Length))
                        {
                            SendBatch(sender, batchCount, batchByteOffset);
                            batchCount = 0;
                            batchByteOffset = 0;
                        }

                        if (pkt.Length > _batchBytes.Length)
                            _batchBytes = new byte[pkt.Length];

                        Buffer.BlockCopy(pkt.Data, 0, _batchBytes, batchByteOffset, pkt.Length);
                        _batchAddrs[batchCount] = pkt.Address;
                        _batchQueues[batchCount] = null;
                        batchByteOffset += pkt.Length;
                        batchCount++;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(pkt.Data);
                    }
                }
            }
        }

        if (sender is not null && batchCount > 0)
            SendBatch(sender, batchCount, batchByteOffset);

        _queues.Clear();
    }

    private void SignalWake(bool force = false)
    {
        if (!force && Volatile.Read(ref _disposed) != 0)
            return;

        lock (_wakeLock)
        {
            if (!_handlesClosed)
                SetEvent(_wakeEvent);
        }
    }

    internal static long ToStopwatchTicks(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
            return 0;
        return Math.Max(1L, (long)Math.Round(delay.TotalSeconds * Stopwatch.Frequency));
    }

    internal static long ToRelative100Ns(long stopwatchTicks)
    {
        if (stopwatchTicks <= 0)
            return 1;
        double ticks100ns = (double)stopwatchTicks * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        return Math.Clamp((long)Math.Ceiling(ticks100ns), 1L, 600_000_000L);
    }

    private unsafe void WaitForWakeOrTimer()
    {
        bool wakeRef = false;
        bool timerRef = false;
        try
        {
            _wakeEvent.DangerousAddRef(ref wakeRef);
            _timerHandle.DangerousAddRef(ref timerRef);
            IntPtr* handles = stackalloc IntPtr[2];
            handles[0] = _wakeEvent.DangerousGetHandle();
            handles[1] = _timerHandle.DangerousGetHandle();
            WaitForMultipleObjects(2, handles, bWaitAll: false, INFINITE);
        }
        finally
        {
            if (timerRef)
                _timerHandle.DangerousRelease();
            if (wakeRef)
                _wakeEvent.DangerousRelease();
        }
    }

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;
    private const uint INFINITE = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        SafeWaitHandle hTimer,
        ref long lpDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelWaitableTimer(SafeWaitHandle hTimer);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateEventW(
        IntPtr lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(SafeWaitHandle hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe uint WaitForMultipleObjects(
        uint nCount,
        IntPtr* lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);
}

internal readonly struct QueuedPacket
{
    public readonly byte[] Data;
    public readonly int Length;
    public readonly WinDivertAddress Address;
    public readonly long SendAtTimestamp;

    /// <summary>The staging epoch it was added in; 0 when it was queued directly.</summary>
    public readonly long Epoch;

    /// <summary>Which of its process's lines it waits in, by direction.</summary>
    public readonly int Lane;

    public QueuedPacket(byte[] data, int length, WinDivertAddress address, long sendAtTimestamp, long epoch)
    {
        Data = data;
        Length = length;
        Address = address;
        SendAtTimestamp = sendAtTimestamp;
        Epoch = epoch;
        Lane = ProcessPacketQueue.LaneOf(address.Outbound);
    }
}

internal enum EnqueueResult { Added, Full, Retired }

/// <summary>
/// One process's delayed packets: a first-in, first-out line per direction, each with its own cap. A
/// packet the pacer has taken but not yet sent still counts as waiting, so nothing behind it can
/// overtake it in that window.
/// </summary>
internal sealed class ProcessPacketQueue
{
    internal const int LaneCount = 2;

    private readonly object _lock = new();
    private readonly Queue<QueuedPacket>[] _lanes = [new Queue<QueuedPacket>(), new Queue<QueuedPacket>()];
    private readonly int[] _inFlight = new int[LaneCount];
    private readonly int _maxSize;
    private bool _retired;
    public long LastActivityTimestamp = Stopwatch.GetTimestamp();

    public ProcessPacketQueue(int maxSize)
    {
        _maxSize = maxSize;
    }

    /// <summary>Inbound packets wait in lane 0, outbound ones in lane 1.</summary>
    public static int LaneOf(bool isOutbound) => isOutbound ? 1 : 0;

    public EnqueueResult TryEnqueue(in QueuedPacket packet)
    {
        lock (_lock)
        {
            if (_retired)
                return EnqueueResult.Retired;
            if (_lanes[packet.Lane].Count >= _maxSize)
                return EnqueueResult.Full;
            _lanes[packet.Lane].Enqueue(packet);
            return EnqueueResult.Added;
        }
    }

    /// <summary>Packets waiting in one direction.</summary>
    public int CountIn(int lane)
    {
        lock (_lock)
            return _lanes[lane].Count;
    }

    public bool TryPeek(int lane, out QueuedPacket packet)
    {
        lock (_lock)
        {
            return _lanes[lane].TryPeek(out packet);
        }
    }

    /// <summary>Takes the next packet to send; it counts as waiting until <see cref="MarkSent"/>.</summary>
    public bool TryDequeueForSend(int lane, out QueuedPacket packet)
    {
        lock (_lock)
        {
            if (!_lanes[lane].TryDequeue(out packet))
                return false;
            _inFlight[lane]++;
            return true;
        }
    }

    public bool TryDequeue(int lane, out QueuedPacket packet)
    {
        lock (_lock)
        {
            return _lanes[lane].TryDequeue(out packet);
        }
    }

    public void MarkSent(int lane)
    {
        lock (_lock)
            _inFlight[lane]--;
    }

    public bool HasUnsent(int lane)
    {
        lock (_lock)
            return _lanes[lane].Count > 0 || _inFlight[lane] > 0;
    }

    /// <summary>Stops taking packets if it's empty and has been idle for <paramref name="idleTicks"/>.</summary>
    public bool TryRetireIfIdle(long now, long idleTicks)
    {
        lock (_lock)
        {
            if (_lanes[0].Count > 0 || _lanes[1].Count > 0 || _inFlight[0] > 0 || _inFlight[1] > 0
                || now - Volatile.Read(ref LastActivityTimestamp) <= idleTicks)
                return false;
            _retired = true;
            return true;
        }
    }

    /// <summary>Stops taking packets and returns the ones it held to the pool. Returns how many.</summary>
    public int ReleaseAll()
    {
        lock (_lock)
        {
            _retired = true;
            int released = 0;
            foreach (var lane in _lanes)
            {
                while (lane.TryDequeue(out var pkt))
                {
                    ArrayPool<byte>.Shared.Return(pkt.Data);
                    released++;
                }
            }
            return released;
        }
    }
}

/// <summary>
/// A warning that can come up for every packet, written at most once per interval with how many
/// were left out, so a failing driver or a bad run of packets can't flood the log.
/// </summary>
internal sealed class ThrottledTrace(TimeSpan interval)
{
    private readonly long _intervalTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
    private long _nextTimestamp;
    private long _skipped;

    public void Warn(string message)
    {
        if (TryTake(out long skipped))
            Trace.TraceWarning(Describe(message, skipped));
    }

    public void Error(string message)
    {
        if (TryTake(out long skipped))
            Trace.TraceError(Describe(message, skipped));
    }

    private bool TryTake(out long skipped)
    {
        skipped = 0;
        long now = Stopwatch.GetTimestamp();
        long next = Volatile.Read(ref _nextTimestamp);
        if (now < next || Interlocked.CompareExchange(ref _nextTimestamp, now + _intervalTicks, next) != next)
        {
            Interlocked.Increment(ref _skipped);
            return false;
        }
        skipped = Interlocked.Exchange(ref _skipped, 0);
        return true;
    }

    private static string Describe(string message, long skipped) =>
        skipped > 0 ? $"{message} ({skipped} more like it since the last report)" : message;
}
