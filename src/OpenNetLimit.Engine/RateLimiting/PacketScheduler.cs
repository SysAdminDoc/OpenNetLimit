using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Engine.RateLimiting;

internal delegate void PacketBatchSender(ReadOnlySpan<byte> packets, ReadOnlySpan<WinDivertAddress> addresses);

public sealed class PacketScheduler : IDisposable
{
    private readonly record struct QueueKey(long Owner, Guid RuleId);

    private readonly record struct Taken(LimitQueue Queue, int Lane, FlowLine Flow);

    private readonly ConcurrentDictionary<QueueKey, LimitQueue> _queues = new();

    // A connection stays in the queue its packets already wait in, even when another limit takes
    // over meanwhile. In a second queue, its newer packets could leave first.
    private readonly ConcurrentDictionary<(int Flow, bool IsOutbound), LimitQueue> _waitingIn = new();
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
    private readonly List<(LimitQueue Queue, bool IsOutbound, FlowLine Flow)> _staged = [];
    private long _earliestStaged = long.MaxValue;

    // Reusable batch buffers owned exclusively under _sendLock.
    private byte[] _batchBytes = new byte[SendBatchBufferBytes];
    private readonly WinDivertAddress[] _batchAddrs = new WinDivertAddress[SendBatchMax];
    private readonly Taken?[] _batchTaken = new Taken?[SendBatchMax];

    private readonly ThrottledTrace _sendFailures = new(TimeSpan.FromMinutes(1));

    /// <summary>
    /// Called with what a packet carries, and whether it's outbound, when it leaves its queue to be
    /// sent. One that's dropped never gets here, so it isn't counted. Runs on the pacer.
    /// </summary>
    internal Action<PacketTraffic, bool>? Leaving { get; set; }

    /// <summary>
    /// Small packets that can wait for one limit in one direction. Bigger ones fill the line sooner,
    /// since it's capped in bytes (<see cref="LimitQueue.MaxBytes"/>). Each direction has its own
    /// cap, so an upload that fills its line doesn't get the same app's downloads dropped.
    /// </summary>
    public const int MaxQueuePerProcess = LimitQueue.MaxBytes / LimitQueue.MinPacketCost;

    /// <summary>
    /// No packet waits longer than this. One that would is dropped when it comes, and one that
    /// others got ahead of is dropped once it has. A connection's queue is kept far shorter than
    /// this by <see cref="DropPace"/>.
    /// </summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>The wait of a packet that takes the place of one dropped from its queue; see <see cref="TakeDropped"/>.</summary>
    internal static readonly TimeSpan InADroppedPlace = Timeout.InfiniteTimeSpan;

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

    /// <summary>Whether a queue can take a packet of a connection that isn't known, in one direction.</summary>
    internal bool HasRoom(long owner, Guid ruleId, bool isOutbound) =>
        LongestWait(new PacketLine(owner, ruleId, isOutbound, Flow: 0)) > TimeSpan.Zero;

    /// <summary>
    /// How long a packet may wait where it would go, or zero when there's no room for it. See
    /// <see cref="LimitQueue.LongestWait"/>.
    /// </summary>
    internal TimeSpan LongestWait(in PacketLine line) =>
        QueueOf(line) is { } queue ? queue.LongestWait(line.IsOutbound, line.Flow, MaxDelay) : MaxDelay;

    /// <summary>
    /// Whether a packet can take the place of one dropped where it would wait, without charging its
    /// limits again. It's then staged with a wait of <see cref="InADroppedPlace"/>.
    /// </summary>
    internal bool TakeDropped(in PacketLine line, int bytes) =>
        QueueOf(line) is { } queue && queue.TakeDropped(line.IsOutbound, bytes);

    /// <summary>
    /// Whether packets of no known connection still wait for a process's limit, or are on their way
    /// out, in one direction.
    /// </summary>
    public bool HasQueued(uint processId, bool isOutbound) =>
        HasQueued(new PacketLine(processId, Guid.Empty, isOutbound, Flow: 0));

    /// <summary>
    /// Whether a packet's connection still has packets waiting, or on their way out. A packet that
    /// may go now has to queue behind them, or it overtakes them and TCP reads that as loss.
    /// </summary>
    internal bool HasQueued(in PacketLine line) =>
        QueueOf(line) is { } queue && queue.HasUnsent(line.IsOutbound, line.Flow);

    private LimitQueue? QueueOf(in PacketLine line) =>
        line.Flow != 0 && _waitingIn.TryGetValue((line.Flow, line.IsOutbound), out var waitsIn) ? waitsIn
        : _queues.TryGetValue(new QueueKey(line.Owner, line.RuleId), out var queue) ? queue
        : null;

    /// <summary>Counts a packet the caller dropped instead of queueing.</summary>
    public void RecordDrop() => Interlocked.Increment(ref _totalDropped);

    /// <summary>Counts packets the caller lost, such as a reinjection the driver failed.</summary>
    public void RecordDrops(int count) => Interlocked.Add(ref _totalDropped, count);

    public void Enqueue(uint processId, ReadOnlySpan<byte> packetData, ReadOnlySpan<WinDivertAddress> addr, TimeSpan delay)
    {
        if (!TryAdd(new PacketLine(processId, Guid.Empty, addr[0].Outbound, Flow: 0), packetData, addr[0], delay,
                epoch: 0, traffic: default, out long sendAt, out _, out _))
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
    /// cleanly. A packet that may wait as long as <see cref="LongestWait"/> says always gets a place.
    /// </summary>
    internal void Stage(uint processId, ReadOnlySpan<byte> packetData, in WinDivertAddress addr, TimeSpan delay) =>
        Stage(new PacketLine(processId, Guid.Empty, addr.Outbound, Flow: 0), packetData, addr, delay);

    internal void Stage(in PacketLine line, ReadOnlySpan<byte> packetData, in WinDivertAddress addr, TimeSpan delay,
        PacketTraffic traffic = default)
    {
        if (TryAdd(line, packetData, addr, delay, Volatile.Read(ref _committedEpoch) + 1, traffic, out long sendAt,
                out var queue, out var flow))
            Staged(queue, line.IsOutbound, flow, sendAt);
    }

    /// <summary>
    /// Stages a packet no limit holds behind the ones its connection still has waiting, and lets
    /// those go too: the limit they waited for is gone, or another rule took its place. False when
    /// none of them wait, so the packet can leave with its batch.
    /// </summary>
    internal bool StageBehindItsOwn(in PacketLine line, ReadOnlySpan<byte> packetData, in WinDivertAddress addr,
        PacketTraffic traffic = default)
    {
        if (line.Flow == 0 || !_waitingIn.TryGetValue((line.Flow, line.IsOutbound), out var queue))
            return false;

        var packet = Copy(packetData, addr, Volatile.Read(ref _committedEpoch) + 1, traffic);
        if (!queue.TryAddReleased(packet, line.IsOutbound, line.Flow, out var flow))
        {
            ArrayPool<byte>.Shared.Return(packet.Data);
            if (!queue.HasUnsent(line.IsOutbound, line.Flow))
                return false;
            // The queue went with its process while the pacer had the connection's last packet on
            // its way out. This one follows it from a new queue.
            Stage(line, packetData, addr, TimeSpan.Zero, traffic);
            return true;
        }
        Interlocked.Increment(ref _totalDelayed);
        Staged(queue, line.IsOutbound, flow!, Stopwatch.GetTimestamp());
        return true;
    }

    private void Staged(LimitQueue queue, bool isOutbound, FlowLine flow, long sendAt)
    {
        _staged.Add((queue, isOutbound, flow));
        if (sendAt < _earliestStaged)
            _earliestStaged = sendAt;
    }

    /// <summary>Lets the pacer send what <see cref="Stage"/> held, waking it if one is due before its next wake.</summary>
    internal void CommitStaged()
    {
        if (_staged.Count == 0)
            return;

        long earliest = _earliestStaged;
        _earliestStaged = long.MaxValue;

        Interlocked.Increment(ref _committedEpoch);
        foreach (var (queue, isOutbound, flow) in _staged)
            queue.GiveTurn(isOutbound, flow);
        _staged.Clear();
        Interlocked.Increment(ref _enqueueSeq);

        if (earliest < Volatile.Read(ref _nextWakeTimestamp))
            SignalWake();
    }

    private static QueuedPacket Copy(ReadOnlySpan<byte> packetData, in WinDivertAddress addr, long epoch, PacketTraffic traffic)
    {
        var rented = ArrayPool<byte>.Shared.Rent(packetData.Length);
        packetData.CopyTo(rented);
        return new QueuedPacket(rented, packetData.Length, addr, epoch, Stopwatch.GetTimestamp(), traffic);
    }

    private bool TryAdd(in PacketLine line, ReadOnlySpan<byte> packetData, in WinDivertAddress addr, TimeSpan delay,
        long epoch, PacketTraffic traffic, out long sendAt, [NotNullWhen(true)] out LimitQueue? queue, [NotNullWhen(true)] out FlowLine? flow)
    {
        sendAt = 0;
        queue = null;
        flow = null;
        if (delay > MaxDelay)
        {
            Interlocked.Increment(ref _totalDropped);
            return false;
        }

        long now = Stopwatch.GetTimestamp();
        long delayTicks = delay > TimeSpan.Zero ? ToStopwatchTicks(delay) : 0;
        sendAt = now + delayTicks;

        var packet = Copy(packetData, addr, epoch, traffic);
        var key = new QueueKey(line.Owner, line.RuleId);
        queue = QueueOf(line);
        while (true)
        {
            queue ??= _queues.GetOrAdd(key, static (_, waitingIn) => new LimitQueue(waitingIn), _waitingIn);
            Volatile.Write(ref queue.LastActivityTimestamp, now);

            switch (queue.TryEnqueue(packet, line.IsOutbound, line.Flow, delay == InADroppedPlace ? null : sendAt, out var joined))
            {
                case EnqueueResult.Added:
                    flow = joined!;
                    Interlocked.Increment(ref _totalDelayed);
                    return true;
                case EnqueueResult.Full:
                    ArrayPool<byte>.Shared.Return(packet.Data);
                    Interlocked.Increment(ref _totalDropped);
                    return false;
                default:
                    // The pacer pruned it between the lookup and the add. Take it out of the map if
                    // the pacer hasn't yet, and the next lookup makes a new one.
                    _queues.TryRemove(new KeyValuePair<QueueKey, LimitQueue>(key, queue));
                    queue = null;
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
        long earliestFuture = long.MaxValue;
        bool checkPrune = now - _lastPruneTimestamp >= PruneCheckIntervalTicks;
        if (checkPrune)
            _lastPruneTimestamp = now;

        int batchCount = 0;
        int batchByteOffset = 0;

        foreach (var (key, queue) in _queues)
        {
            // Each direction waits in its own lane, so a long wait for uploads doesn't hold up downloads.
            for (int lane = 0; lane < LimitQueue.LaneCount; lane++)
            {
                long nextDue;
                while (queue.TryTake(lane, now, in _committedEpoch, out var packet, out var flow, out nextDue))
                {
                    if (flow is not null)
                    {
                        AddToBatch(sender, packet, new Taken(queue, lane, flow), ref batchCount, ref batchByteOffset);
                        continue;
                    }
                    ArrayPool<byte>.Shared.Return(packet.Data);
                    Interlocked.Increment(ref _totalDropped);
                }
                if (nextDue < earliestFuture)
                    earliestFuture = nextDue;
            }

            // Retired under the queue's own lock, so a packet added meanwhile isn't lost with it.
            if (checkPrune && queue.TryRetireIfIdle(now, IdlePruneTicks))
                _queues.TryRemove(new KeyValuePair<QueueKey, LimitQueue>(key, queue));
        }

        if (batchCount > 0)
            SendBatch(sender, batchCount, batchByteOffset);

        return earliestFuture;
    }

    /// <summary>Copies a packet into the batch, sending what's there first when it doesn't fit.</summary>
    private void AddToBatch(PacketBatchSender sender, in QueuedPacket packet, Taken? taken, ref int batchCount,
        ref int batchByteOffset)
    {
        if (batchCount > 0 && (batchCount >= SendBatchMax || batchByteOffset + packet.Length > _batchBytes.Length))
        {
            SendBatch(sender, batchCount, batchByteOffset);
            batchCount = 0;
            batchByteOffset = 0;
        }
        if (packet.Length > _batchBytes.Length)
            _batchBytes = new byte[packet.Length];

        Buffer.BlockCopy(packet.Data, 0, _batchBytes, batchByteOffset, packet.Length);
        ArrayPool<byte>.Shared.Return(packet.Data);
        _batchAddrs[batchCount] = packet.Address;
        _batchTaken[batchCount] = taken;
        batchByteOffset += packet.Length;
        batchCount++;
        Leaving?.Invoke(packet.Traffic, packet.Address.Outbound);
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
                _batchTaken[i]?.Queue.MarkSent(_batchTaken[i]!.Value.Lane, _batchTaken[i]!.Value.Flow);
                _batchTaken[i] = null;
            }
        }
    }

    /// <summary>
    /// Drops the queues only this process uses and the packets in them. What it had waiting for a
    /// limit it shares with others leaves in turn.
    /// </summary>
    public void RemoveProcess(uint processId)
    {
        foreach (var key in _queues.Keys)
        {
            if (key.Owner == processId && _queues.TryRemove(key, out var removed))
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

        foreach (var (key, queue) in _queues)
        {
            // Out of the map and closed before it's emptied. A packet added meanwhile starts a new
            // queue, where it would have stayed behind in this one with nobody to send it.
            _queues.TryRemove(new KeyValuePair<QueueKey, LimitQueue>(key, queue));
            foreach (var packet in queue.Retire())
            {
                if (sender is not null)
                    AddToBatch(sender, packet, taken: null, ref batchCount, ref batchByteOffset);
                else
                    ArrayPool<byte>.Shared.Return(packet.Data);
            }
        }

        if (sender is not null && batchCount > 0)
            SendBatch(sender, batchCount, batchByteOffset);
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
