using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Engine.RateLimiting;

/// <summary>
/// Where a delayed packet waits: whose limit it waits for (<paramref name="Owner"/>, an app's share
/// number or a process ID), the connection-filtered rule it falls under if any, its direction, and
/// the connection it belongs to. A rule's own limit has no owner (0), since every process it
/// matches shares it. <paramref name="Flow"/> is 0 when the connection isn't known.
/// </summary>
internal readonly record struct PacketLine(long Owner, Guid RuleId, bool IsOutbound, int Flow);

/// <summary>
/// The payload bytes of a packet, which is what its app's limits are charged and what it adds to
/// its app's traffic once it's out. A packet no process owns has no connection and counts for no app.
/// <paramref name="Scope"/> is the side of the network it's on (<see cref="PcLimitScope.ScopeOf"/>),
/// <paramref name="IsInternet"/> says the whole-PC limit would count it as internet traffic,
/// <paramref name="Repeated"/> that its bytes count for the PC on the other side of a VPN, and
/// <paramref name="WireBytes"/> is what that limit counts, headers and all.
/// </summary>
internal readonly record struct PacketTraffic(int Bytes, ConnectionInfo? Connection = null,
    TrafficScope Scope = TrafficScope.All, bool IsInternet = false, bool Repeated = false, int WireBytes = 0);

internal readonly struct QueuedPacket(byte[] data, int length, WinDivertAddress address, long epoch, long queuedAt = 0,
    PacketTraffic traffic = default)
{
    public readonly byte[] Data = data;
    public readonly int Length = length;
    public readonly WinDivertAddress Address = address;

    /// <summary>The staging epoch it was added in; 0 when it was queued directly.</summary>
    public readonly long Epoch = epoch;

    /// <summary>When it was queued, on the clock its limit's moments go by.</summary>
    public readonly long QueuedAt = queuedAt;

    public readonly PacketTraffic Traffic = traffic;
}

internal enum EnqueueResult { Added, Full, Retired }

/// <summary>
/// When to drop from one connection's queue: CoDel (RFC 8289). Once its packets have waited past
/// the target for 100 ms, it drops one, and the next ones sooner and sooner until the wait is back
/// under. One loss at a time makes a sender ease off, where a queue that fills up and then drops
/// everything makes it stall.
/// </summary>
internal struct DropPace
{
    /// <summary>The wait a queue may keep up for good: 5 ms.</summary>
    public static readonly long Target = PacketScheduler.ToStopwatchTicks(TimeSpan.FromMilliseconds(5));
    private static readonly long Interval = PacketScheduler.ToStopwatchTicks(TimeSpan.FromMilliseconds(100));

    private long? _aboveSince;
    private bool _dropping;
    private long _nextDrop;
    private int _drops;
    private int _dropsAtStart;

    /// <summary>
    /// Whether the packet about to leave is dropped. <paramref name="above"/> says its wait is past
    /// the target. Called for every packet, in the order they leave.
    /// </summary>
    public bool IsDue(bool above, long now)
    {
        if (!above)
        {
            _aboveSince = null;
            _dropping = false;
            return false;
        }
        _aboveSince ??= now;
        if (now - _aboveSince < Interval)
            return false;
        if (_dropping)
        {
            if (now < _nextDrop)
                return false;
            _drops++;
            _nextDrop += Pause;
            return true;
        }
        // Back over the target soon after the last time, it goes on at about the pace it had reached.
        _dropping = true;
        int lately = _drops - _dropsAtStart;
        _drops = lately > 1 && now - _nextDrop < 16 * Interval ? lately : 1;
        _dropsAtStart = _drops;
        _nextDrop = now + Pause;
        return true;
    }

    private readonly long Pause => (long)(Interval / Math.Sqrt(_drops));
}

/// <summary>One connection's packets in a <see cref="LimitQueue"/>, first in, first out. Guarded by the queue's lock.</summary>
internal sealed class FlowLine
{
    public int Id;
    public readonly Queue<QueuedPacket> Packets = new();

    /// <summary>What its packets take of the queue's room.</summary>
    public long Cost;

    /// <summary>Packets the pacer has taken but not sent yet. They still count as waiting.</summary>
    public int InFlight;

    /// <summary>Bytes it may still send before the turn passes on.</summary>
    public long Allowance;

    /// <summary>It's in one of the two turn lists, maybe with nothing left to send.</summary>
    public bool InTurn;

    /// <summary>No limit holds it any more, so its packets leave at once, still in order.</summary>
    public bool Released;

    public DropPace Drops;

    public bool HasUnsent => Packets.Count > 0 || InFlight > 0;
}

/// <summary>
/// The delayed packets that wait for one limit, in a lane per direction. Every packet brings the
/// moment the limit has room for its bytes, and those moments set the pace. Which packet leaves
/// then is up to whose turn it is: connections take turns by bytes, and one that just started
/// goes first (the scheduler of FQ-CoDel, RFC 8290), so a small answer doesn't wait behind a big
/// download. One connection on its own leaves exactly on its packets' moments. A connection that
/// keeps a queue loses packets from its head, so its sender slows down before the wait gets long.
/// The next packet to come takes the dropped one's moment, so the limit stays fully used.
///
/// A packet the pacer has taken but not yet sent still counts as waiting, so nothing behind it on
/// its connection can overtake it in that window.
/// </summary>
/// <param name="waitingIn">
/// Which queue each connection with unsent packets waits in, shared by all of a scheduler's queues.
/// </param>
internal sealed class LimitQueue(ConcurrentDictionary<(int Flow, bool IsOutbound), LimitQueue> waitingIn)
{
    internal const int LaneCount = 2;

    /// <summary>
    /// A lane that holds this much is full. The packet that fills it can go over by its own length.
    /// One connection gets half of it; see <see cref="LongestWait"/>.
    /// </summary>
    internal const int MaxBytes = 4 * 1024 * 1024;

    /// <summary>A packet takes at least this much room, so small ones can't pile up by the hundred thousand.</summary>
    internal const int MinPacketCost = 256;

    /// <summary>What a connection sends per turn: one full Ethernet frame.</summary>
    private const int TurnBytes = 1514;

    private const int MaxSpareFlows = 16;

    private static readonly long MaxWait = PacketScheduler.ToStopwatchTicks(PacketScheduler.MaxDelay);

    private readonly record struct Slot(long SendAt, int Bytes, long Epoch);

    private sealed class Lane(bool isOutbound)
    {
        public readonly bool IsOutbound = isOutbound;
        public readonly Dictionary<int, FlowLine> Flows = [];

        /// <summary>When the limit has room for how much, in the order the packets came.</summary>
        public readonly Queue<Slot> Slots = new();

        /// <summary>What the slots hold, and when the last one added comes due.</summary>
        public long SlotBytes;
        public long LastSendAt;

        /// <summary>Bytes whose moment has come and that no packet has used yet.</summary>
        public long Credit;

        /// <summary>
        /// The latest moment used. Waits are measured up to it: a pacer that runs late on a busy PC
        /// isn't a queue the sender could do anything about.
        /// </summary>
        public long Moment;

        /// <summary>
        /// What the limits were charged for dropped packets, whose slots are still here for packets
        /// to come. In payload bytes: the headers the whole-PC limit was charged besides go with them.
        /// </summary>
        public long Unspent;

        public readonly Queue<FlowLine> NewTurns = new();
        public readonly Queue<FlowLine> Turns = new();
        public readonly Queue<FlowLine> Released = new();
        public readonly Stack<FlowLine> Spare = new();
        public long Cost;
        public int Count;
        public int InFlight;
    }

    private readonly object _lock = new();
    private readonly Lane[] _lanes = [new Lane(isOutbound: false), new Lane(isOutbound: true)];
    private bool _retired;
    public long LastActivityTimestamp = Stopwatch.GetTimestamp();

    /// <summary>Inbound packets wait in lane 0, outbound ones in lane 1.</summary>
    public static int LaneOf(bool isOutbound) => isOutbound ? 1 : 0;

    private static int CostOf(int length) => Math.Max(length, MinPacketCost);

    /// <summary>
    /// How long a connection's next packet may wait, or zero when there's no room for it. The more
    /// of the lane is its own, the less it gets: on its own it can fill half the lane, in bytes and
    /// in time, and the rest stays free for connections that come later. Without that reserve, one
    /// big download kept the queue at its limit and everything else was dropped at the door.
    /// This is the one place a packet is turned away for want of room, before its limits are charged.
    /// </summary>
    public TimeSpan LongestWait(bool isOutbound, int flowId, TimeSpan max)
    {
        lock (_lock)
        {
            var lane = _lanes[LaneOf(isOutbound)];
            if (lane.Cost == 0)
                return max;
            long own = lane.Flows.TryGetValue(flowId, out var flow) ? flow.Cost : 0;
            return lane.Cost + own >= MaxBytes ? TimeSpan.Zero : max * ((double)lane.Cost / (lane.Cost + own));
        }
    }

    /// <summary>
    /// Whether a packet can take the place of ones dropped here. Their limits are charged already
    /// and their slots still stand, so it needs neither. Charged again, every drop would push the
    /// packets to come further back, and the limit would sit unused meanwhile.
    /// </summary>
    public bool TakeDropped(bool isOutbound, int bytes)
    {
        lock (_lock)
        {
            var lane = _lanes[LaneOf(isOutbound)];
            if (lane.Unspent == 0 || lane.Unspent < bytes)
                return false;
            lane.Unspent -= bytes;
            return true;
        }
    }

    /// <summary>
    /// Adds a packet whose bytes the limit has room for at <paramref name="sendAt"/>, or null when
    /// it takes a dropped one's place (<see cref="TakeDropped"/>). A staged one
    /// gets its turn from <see cref="GiveTurn"/>, once its batch is out. It's never too much for
    /// the queue: its limits were charged once <see cref="LongestWait"/> let it in, and dropped now
    /// it would have used them up for nothing.
    /// </summary>
    public EnqueueResult TryEnqueue(in QueuedPacket packet, bool isOutbound, int flowId, long? sendAt, out FlowLine? flow)
    {
        lock (_lock)
        {
            flow = null;
            if (_retired)
                return EnqueueResult.Retired;
            var lane = _lanes[LaneOf(isOutbound)];
            if (packet.Epoch == 0 && lane.Cost > 0 && lane.Cost + CostOf(packet.Length) > MaxBytes)
                return EnqueueResult.Full;
            if (!lane.Flows.TryGetValue(flowId, out flow))
            {
                flow = lane.Spare.TryPop(out var spare) ? spare : new FlowLine();
                flow.Id = flowId;
                flow.Drops = default;
                lane.Flows.Add(flowId, flow);
            }
            if (!flow.Released && sendAt is { } moment)
            {
                lane.Slots.Enqueue(new Slot(moment, packet.Length, packet.Epoch));
                lane.SlotBytes += packet.Length;
                lane.LastSendAt = moment;
            }
            Append(lane, flow, packet);
            if (packet.Epoch == 0)
                GiveTurn(lane, flow);
            return EnqueueResult.Added;
        }
    }

    /// <summary>
    /// Adds a packet no limit holds behind the ones its connection still has here, and lets them
    /// all go. False when nothing of that connection waits, so the packet can leave directly, or
    /// when the queue takes no more packets.
    /// </summary>
    public bool TryAddReleased(in QueuedPacket packet, bool isOutbound, int flowId, out FlowLine? flow)
    {
        lock (_lock)
        {
            var lane = _lanes[LaneOf(isOutbound)];
            if (!lane.Flows.TryGetValue(flowId, out flow) || !flow.HasUnsent || _retired)
                return false;
            if (!flow.Released)
            {
                flow.Released = true;
                lane.Released.Enqueue(flow);
            }
            Append(lane, flow, packet);
            return true;
        }
    }

    private void Append(Lane lane, FlowLine flow, in QueuedPacket packet)
    {
        if (!flow.HasUnsent && flow.Id != 0)
            waitingIn[(flow.Id, lane.IsOutbound)] = this;
        int cost = CostOf(packet.Length);
        flow.Packets.Enqueue(packet);
        flow.Cost += cost;
        lane.Cost += cost;
        lane.Count++;
    }

    /// <summary>Puts a connection in line for a turn once the batch that staged its packets is out.</summary>
    public void GiveTurn(bool isOutbound, FlowLine flow)
    {
        lock (_lock)
            GiveTurn(_lanes[LaneOf(isOutbound)], flow);
    }

    private static void GiveTurn(Lane lane, FlowLine flow)
    {
        if (flow.InTurn || flow.Released || flow.Packets.Count == 0)
            return;
        flow.InTurn = true;
        flow.Allowance = TurnBytes;
        lane.NewTurns.Enqueue(flow);
    }

    /// <summary>Whether a connection has packets here that aren't out yet.</summary>
    public bool HasUnsent(bool isOutbound, int flowId)
    {
        lock (_lock)
            return _lanes[LaneOf(isOutbound)].Flows.TryGetValue(flowId, out var flow) && flow.HasUnsent;
    }

    /// <summary>
    /// Takes the next packet to send; it counts as waiting until <see cref="MarkSent"/>. When
    /// there's none, <paramref name="nextDue"/> says when the limit next has room, or
    /// long.MaxValue when nothing waits for that. Packets staged after
    /// <paramref name="committedEpoch"/> stay: the batch they came with isn't out yet. A packet
    /// without a <paramref name="flow"/> isn't to be sent: it waited too long and is out of the queue.
    /// </summary>
    public bool TryTake(int laneIndex, long now, ref readonly long committedEpoch, out QueuedPacket packet,
        out FlowLine? flow, out long nextDue)
    {
        lock (_lock)
        {
            packet = default;
            flow = null;
            nextDue = long.MaxValue;
            var lane = _lanes[laneIndex];
            if (lane.Count == 0)
            {
                Rest(lane);
                return false;
            }

            // Read under the lock. CommitStaged moves it on before it hands out turns, so a turn
            // seen here is never for packets that look uncommitted, which would lose the turn.
            long committed = Volatile.Read(in committedEpoch);
            while (lane.Released.TryPeek(out var released))
            {
                if (released.Packets.TryPeek(out var first))
                {
                    if (first.Epoch > committed)
                        break;
                    flow = released;
                    packet = Take(lane, released);
                    return true;
                }
                lane.Released.Dequeue();
                released.Released = false;
                ForgetIfIdle(lane, released);
            }

            while (true)
            {
                var list = lane.NewTurns.Count > 0 ? lane.NewTurns : lane.Turns;
                if (!list.TryPeek(out var next))
                    return false;

                if (next.Released || !next.Packets.TryPeek(out var head) || head.Epoch > committed)
                {
                    list.Dequeue();
                    if (list == lane.NewTurns && !next.Released)
                    {
                        // Once through the other list first, or a connection that sends a packet at
                        // a time would always count as new and never let the others go.
                        lane.Turns.Enqueue(next);
                        continue;
                    }
                    next.InTurn = false;
                    ForgetIfIdle(lane, next);
                    continue;
                }

                if (next.Allowance <= 0)
                {
                    next.Allowance += TurnBytes;
                    list.Dequeue();
                    lane.Turns.Enqueue(next);
                    continue;
                }

                while (head.Length > lane.Credit && lane.Slots.TryPeek(out var slot))
                {
                    if (slot.Epoch > committed)
                        return false;
                    if (slot.SendAt > now)
                    {
                        nextDue = slot.SendAt;
                        return false;
                    }
                    lane.Slots.Dequeue();
                    lane.SlotBytes -= slot.Bytes;
                    lane.Credit += slot.Bytes;
                    lane.Moment = Math.Max(lane.Moment, slot.SendAt);
                }

                if (WaitedTooLong(lane, next, head))
                {
                    packet = Remove(lane, next);
                    lane.Unspent += packet.Traffic.Bytes;
                    return true;
                }

                lane.Credit = Math.Max(0, lane.Credit - head.Length);
                next.Allowance -= head.Length;
                flow = next;
                packet = Take(lane, next);
                return true;
            }
        }
    }

    /// <summary>
    /// Whether the packet whose turn it is gets dropped instead: it waited longer than any may, or
    /// its connection has kept up a queue for a while (<see cref="DropPace"/>). At a slow limit the
    /// target is what one and a half full packets take, since they can't leave any faster. Uploads
    /// come in segments of up to 64 KB, and then that's a full packet. With no more than one of
    /// those behind it there's no queue to speak of, and losing one of the last few packets costs
    /// the sender a timeout.
    /// </summary>
    private static bool WaitedTooLong(Lane lane, FlowLine flow, in QueuedPacket head)
    {
        long waited = lane.Moment - head.QueuedAt;
        if (waited > MaxWait)
            return true;
        long full = Math.Max(TurnBytes, head.Length);
        bool queued = flow.Cost - CostOf(head.Length) > full && lane.SlotBytes > 0;
        return flow.Drops.IsDue(queued && waited > DropPace.Target
            && waited > 1.5 * full * (lane.LastSendAt - lane.Moment) / lane.SlotBytes, lane.Moment);
    }

    private static QueuedPacket Take(Lane lane, FlowLine flow)
    {
        flow.InFlight++;
        lane.InFlight++;
        return Remove(lane, flow);
    }

    private static QueuedPacket Remove(Lane lane, FlowLine flow)
    {
        var packet = flow.Packets.Dequeue();
        int cost = CostOf(packet.Length);
        flow.Cost -= cost;
        lane.Cost -= cost;
        lane.Count--;
        return packet;
    }

    /// <summary>Nothing waits, so no turn, credit or moment carries over to what comes next.</summary>
    private void Rest(Lane lane)
    {
        lane.Slots.Clear();
        lane.SlotBytes = lane.Credit = lane.Unspent = 0;
        foreach (var list in (ReadOnlySpan<Queue<FlowLine>>)[lane.NewTurns, lane.Turns, lane.Released])
        {
            while (list.TryDequeue(out var flow))
            {
                flow.InTurn = flow.Released = false;
                ForgetIfIdle(lane, flow);
            }
        }
    }

    public void MarkSent(int laneIndex, FlowLine flow)
    {
        lock (_lock)
        {
            var lane = _lanes[laneIndex];
            lane.InFlight--;
            flow.InFlight--;
            ForgetIfIdle(lane, flow);
        }
    }

    /// <summary>Lets go of a connection with nothing left to send, once it's out of the turn lists too.</summary>
    private void ForgetIfIdle(Lane lane, FlowLine flow)
    {
        if (flow.HasUnsent)
            return;
        if (flow.Id != 0)
            waitingIn.TryRemove(new KeyValuePair<(int, bool), LimitQueue>((flow.Id, lane.IsOutbound), this));
        // It can be on two lists when the lane empties, and is put away once.
        if (flow.InTurn || flow.Released || !lane.Flows.Remove(flow.Id))
            return;
        if (lane.Spare.Count < MaxSpareFlows)
            lane.Spare.Push(flow);
    }

    /// <summary>Stops taking packets if it's empty and has been idle for <paramref name="idleTicks"/>.</summary>
    public bool TryRetireIfIdle(long now, long idleTicks)
    {
        lock (_lock)
        {
            foreach (var lane in _lanes)
                if (lane.Count > 0 || lane.InFlight > 0)
                    return false;
            if (now - Volatile.Read(ref LastActivityTimestamp) <= idleTicks)
                return false;
            _retired = true;
            return true;
        }
    }

    /// <summary>
    /// Stops taking packets and gives up every one it holds, each connection's in order, whether its
    /// moment has come or not.
    /// </summary>
    public List<QueuedPacket> Retire()
    {
        lock (_lock)
        {
            _retired = true;
            var packets = new List<QueuedPacket>();
            foreach (var lane in _lanes)
            {
                foreach (var flow in lane.Flows.Values)
                {
                    packets.AddRange(flow.Packets);
                    flow.Packets.Clear();
                    flow.Cost = 0;
                }
                lane.Cost = 0;
                lane.Count = 0;
                Rest(lane);
                foreach (var flow in lane.Flows.Values.ToList())
                    ForgetIfIdle(lane, flow);
            }
            return packets;
        }
    }

    /// <summary>Stops taking packets and returns the ones it held to the pool. Returns how many.</summary>
    public int ReleaseAll()
    {
        var packets = Retire();
        foreach (var packet in packets)
            ArrayPool<byte>.Shared.Return(packet.Data);
        return packets.Count;
    }
}
