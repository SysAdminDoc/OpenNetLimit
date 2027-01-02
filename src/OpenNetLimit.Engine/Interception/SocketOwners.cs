using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Engine.Interception;

internal readonly record struct ProcessIdentity(string Name, string? Path);

/// <summary>
/// WinDivert's flow layer only reports flows established after the handle opens. Traffic on
/// connections an app already had open (a download in progress, a browser's kept-alive
/// connections, QUIC sockets) matched no flow, so the app never showed up and its limit never
/// applied. This keeps the owners of open sockets from the OS tables and adopts a flow for the
/// owner the first time a packet on an unknown flow passes through one of its sockets.
/// </summary>
internal sealed class SocketOwners
{
    internal const uint SystemProcessId = 4;

    private readonly record struct SocketKey(TransportProtocol Protocol, IPAddress Address, ushort Port);

    /// <param name="StartedAt">When the process started, to tell it from a later one with its ID.</param>
    /// <param name="IdentifiedAt">
    /// When it counts as named: the read's start, or the process's start if that's later. Never
    /// well past the clock when it was named, so a clock set back can't put it out of a forget's reach.
    /// </param>
    /// <param name="IdentifiedAtMs">The same moment by the tick count, which setting the clock doesn't move.</param>
    private readonly record struct Owner(uint ProcessId, ProcessIdentity Identity, long? StartedAt, DateTime IdentifiedAt,
        long IdentifiedAtMs);

    /// <summary>A moment by the clock and by the tick count, read together.</summary>
    private readonly record struct Stamp(DateTime Utc, long TickMs);

    /// <summary>
    /// How often a process whose start can't be read is named again. Naming one lists every
    /// process on the PC, and a read can be on the flow thread.
    /// </summary>
    private static readonly TimeSpan UnreadableNamedEvery = TimeSpan.FromMinutes(1);

    private readonly IFlowTracker _flowTracker;
    private readonly Func<IReadOnlyList<OpenSocket>> _readSockets;
    private readonly Func<uint, ProcessIdentity> _identify;
    private readonly Func<uint, long?> _startedAt;
    private readonly Func<long> _clock;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _tickMs;
    /// <summary>
    /// How long an adopted flow can go without moving a byte before it's taken for closed. A
    /// socket that takes connections, or a UDP one with many peers, stays open long after any one
    /// of its flows ends. One that was only quiet is adopted again with its next packet.
    /// </summary>
    internal static readonly TimeSpan QuietFlowEndsAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a connection the socket layer reported is kept with no socket in the tables: a read
    /// that started as the app called <c>connect()</c> can come before its socket.
    /// </summary>
    internal static readonly TimeSpan ConnectingSocketGrace = TimeSpan.FromSeconds(2);

    /// <param name="Moved">The bytes the flow had moved when a read last saw it move.</param>
    /// <param name="MovedAtMs">The tick count of that read.</param>
    /// <param name="Connecting">Registered from the socket layer's report, with its handshake still to come.</param>
    private readonly record struct AdoptedFlow(SocketKey Socket, uint ProcessId, long Moved, long MovedAtMs,
        bool Connecting = false);

    private readonly ConcurrentDictionary<FlowKey, AdoptedFlow> _adopted = new();
    private readonly object _refreshLock = new();
    private volatile Dictionary<SocketKey, Owner> _owners = new();
    private long _lastReadStarted = long.MinValue;

    /// <param name="startedAt">When the process with an ID started, or null when that can't be read.</param>
    /// <param name="clock">Timestamps on the clock WinDivert stamps events with (QueryPerformanceCounter).</param>
    /// <param name="utcNow">The clock the flow tracker and the traffic monitor go by.</param>
    /// <param name="tickMs">The tick count in milliseconds (<see cref="Environment.TickCount64"/>), as the flow tracker reads it.</param>
    public SocketOwners(IFlowTracker flowTracker, Func<IReadOnlyList<OpenSocket>> readSockets, Func<uint, ProcessIdentity> identify,
        Func<uint, long?> startedAt, Func<long>? clock = null, Func<DateTime>? utcNow = null, Func<long>? tickMs = null)
    {
        _flowTracker = flowTracker;
        _readSockets = readSockets;
        _identify = identify;
        _startedAt = startedAt;
        _clock = clock ?? Stopwatch.GetTimestamp;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _tickMs = tickMs ?? (() => Environment.TickCount64);
        flowTracker.ForgettingProcess += Forget;
    }

    /// <summary>
    /// The tick count, then the clock. A thread held up between the two reads makes the clock look
    /// ahead, which reads as a name made a little later than it was by the clock only.
    /// </summary>
    private Stamp Now()
    {
        long tickMs = _tickMs();
        return new Stamp(_utcNow(), tickMs);
    }

    public int AdoptedFlowCount => _adopted.Count;

    /// <summary>
    /// Reads the socket tables again and ends adopted flows whose socket closed or changed hands.
    /// The flow layer never reports the end of a flow it didn't see start, so this is how they close.
    /// </summary>
    public void Refresh()
    {
        lock (_refreshLock)
            RefreshLocked();
    }

    private void RefreshIfOlderThan(long timestamp)
    {
        if (Volatile.Read(ref _lastReadStarted) > timestamp)
            return;
        lock (_refreshLock)
        {
            if (_lastReadStarted <= timestamp)
                RefreshLocked();
        }
    }

    private void RefreshLocked()
    {
        Volatile.Write(ref _lastReadStarted, _clock());
        var readAt = Now();
        var known = _owners.Values
            .GroupBy(owner => owner.ProcessId)
            .ToDictionary(group => group.Key, group => group.First());

        var named = new Dictionary<uint, Owner>();
        var owners = new Dictionary<SocketKey, Owner>();
        HashSet<SocketKey>? shared = null;
        foreach (var socket in _readSockets())
        {
            var key = new SocketKey(socket.Protocol, Normalize(socket.LocalAddress), socket.LocalPort);
            if (owners.TryGetValue(key, out var first))
            {
                // Two programs on one address and port: a packet can't say which of them it's for.
                if (first.ProcessId != socket.ProcessId)
                    (shared ??= []).Add(key);
                continue;
            }
            if (!named.TryGetValue(socket.ProcessId, out var owner))
                named[socket.ProcessId] = owner = Name(socket.ProcessId, known, readAt);
            owners[key] = owner;
        }
        foreach (var key in shared ?? [])
            owners.Remove(key);
        _owners = owners;

        foreach (var (flowKey, adopted) in _adopted)
        {
            // The flow layer reported its end after all, or its process is gone.
            if (_flowTracker.LookupConnection(flowKey) is not { IsActive: true } connection)
            {
                _adopted.TryRemove(KeyValuePair.Create(flowKey, adopted));
                continue;
            }
            if (owners.TryGetValue(adopted.Socket, out var owner) && owner.ProcessId == adopted.ProcessId)
            {
                long moved = connection.BytesSent + connection.BytesReceived;
                if (moved != adopted.Moved)
                {
                    _adopted.TryUpdate(flowKey, adopted with { Moved = moved, MovedAtMs = readAt.TickMs }, adopted);
                    continue;
                }
                if (TimeSpan.FromMilliseconds(readAt.TickMs - adopted.MovedAtMs) < QuietFlowEndsAfter)
                    continue;
                if (_flowTracker is FlowTracker tracker)
                {
                    // Only this entry: a packet right after that opens the flow again, under a new one.
                    tracker.EndQuietFlow(flowKey);
                    _adopted.TryRemove(KeyValuePair.Create(flowKey, adopted));
                    continue;
                }
            }
            else if (adopted.Connecting && TimeSpan.FromMilliseconds(readAt.TickMs - adopted.MovedAtMs) < ConnectingSocketGrace)
            {
                continue;
            }
            _flowTracker.UnregisterFlow(flowKey);
            _adopted.TryRemove(KeyValuePair.Create(flowKey, adopted));
        }
    }

    /// <summary>Drops every flow once the engine has stopped, adopted or not.</summary>
    public void EndAll()
    {
        _adopted.Clear();
        _flowTracker.Clear();
    }

    /// <summary>
    /// The name the last read gave the ID, while the process that has it started when that one
    /// did. A process that exits with only a listening socket never sends a packet, so nothing
    /// tells this to forget it, and Windows can give its ID to another program meanwhile. A process
    /// whose start can't be read can't be told from the next one, and naming it lists every process
    /// on the PC, so it's named again about once a minute and keeps the time of the read that named
    /// it meanwhile, which a forget since then still reaches.
    /// </summary>
    private Owner Name(uint processId, Dictionary<uint, Owner> known, Stamp readAt)
    {
        // Read before the name, so a process that takes the ID in between is named again next time.
        long? startedAt = _startedAt(processId);
        var now = Now();
        if (known.TryGetValue(processId, out var last))
        {
            if (startedAt is not null && last.StartedAt == startedAt)
            {
                var stamp = NoLaterThan(readAt, now);
                return last with { IdentifiedAt = stamp.Utc, IdentifiedAtMs = stamp.TickMs };
            }
            if (startedAt is null && last.StartedAt is null
                && TimeSpan.FromMilliseconds(now.TickMs - last.IdentifiedAtMs) < UnreadableNamedEvery)
                return last;
        }
        var named = NamedAt(readAt, startedAt, now);
        return new Owner(processId, _identify(processId), startedAt, named.Utc, named.TickMs);
    }

    /// <summary>
    /// When a new owner counts as named. The read's start, unless the process started after it
    /// (while the tables were being read): a name is never older than its process, or the next
    /// process check would take it for an earlier one that had the ID.
    /// </summary>
    private static Stamp NamedAt(Stamp readAt, long? startedAt, Stamp now)
    {
        var named = readAt;
        if (startedAt is { } started && started > 0)
        {
            var startedUtc = DateTime.FromFileTimeUtc(started) + HeldProcess.StartStampLag;
            if (startedUtc > named.Utc)
            {
                // By the tick count, as far past the read as by the clock, and no later than now.
                long startedMs = readAt.TickMs + (long)(startedUtc - readAt.Utc).TotalMilliseconds;
                named = new Stamp(startedUtc, Math.Min(startedMs, now.TickMs));
            }
        }
        return NoLaterThan(named, now);
    }

    /// <summary>
    /// A start or a read stamped well past the clock happened before the clock was set back. A
    /// name that far ahead would outlast every forget until the clock caught up, so it's named now.
    /// </summary>
    private static Stamp NoLaterThan(Stamp named, Stamp now) =>
        named.Utc - now.Utc > HeldProcess.ClockSlack ? now : named;

    /// <summary>
    /// Drops the sockets of a process that exited. The last read can be 30 seconds old, and a
    /// late packet on one of them would adopt a flow for the process again, under its name, for
    /// whatever process Windows gives the ID to next. The next read names that process afresh
    /// instead of reusing the name it had. Sockets a read found after <paramref name="identifiedBefore"/>
    /// are the next process's, and stay. With <paramref name="identifiedBeforeTickMs"/>, the same
    /// cutoff by the tick count, they're told apart by that, which every owner has, so the clock
    /// set while the process ran can't spare an old owner or drop the next process's.
    /// </summary>
    public void Forget(uint processId, DateTime? identifiedBefore = null, long? identifiedBeforeTickMs = null)
    {
        lock (_refreshLock)
        {
            var owners = _owners;
            if (owners.Values.Any(owner => Stale(owner, processId, identifiedBefore, identifiedBeforeTickMs)))
                _owners = owners.Where(socket => !Stale(socket.Value, processId, identifiedBefore, identifiedBeforeTickMs))
                    .ToDictionary();
        }
    }

    private static bool Stale(Owner owner, uint processId, DateTime? identifiedBefore, long? identifiedBeforeTickMs) =>
        owner.ProcessId == processId && (identifiedBefore is null
            || (identifiedBeforeTickMs is { } cutoffMs ? owner.IdentifiedAtMs < cutoffMs : owner.IdentifiedAt < identifiedBefore));

    /// <summary>
    /// Registers a flow the flow layer reported as established and says who it went to.
    /// The flow layer credits many flows to System (PID 4): every connection that was already
    /// open when the handle opened, and plenty of new ones, apps' HTTPS included, sometimes next
    /// to a second report with the real PID in either order. Those apps then never showed up and
    /// never matched their rules. A System report is checked against the socket tables, read
    /// again when they are older than the event, and one that still points nowhere never replaces
    /// a real owner (the call returns false and registers nothing).
    /// </summary>
    public bool RegisterEstablished(in FlowKey flowKey, uint reportedProcessId, long eventTimestamp,
        out uint processId, out ProcessIdentity identity)
    {
        processId = reportedProcessId;
        if (reportedProcessId == SystemProcessId)
        {
            if (TryFindRealOwner(flowKey, eventTimestamp, out var owner))
            {
                processId = owner.ProcessId;
                identity = owner.Identity;
                _flowTracker.RegisterFlow(flowKey, processId, identity.Name, identity.Path, owner.IdentifiedAt,
                    owner.IdentifiedAtMs);
                return true;
            }
            if (_flowTracker.LookupConnection(flowKey) is { IsActive: true } known && known.FlowKey == flowKey
                && known.ProcessId is not (0 or SystemProcessId))
            {
                identity = default;
                return false;
            }
        }
        // Named as of the event: the flow layer saw the process own the flow then. Named when the
        // event is handled, a process found gone and let go meanwhile would have its flow back,
        // under its name, for whatever process gets the ID next.
        var identifiedAt = EventTime(eventTimestamp);
        identity = _identify(processId);
        _flowTracker.RegisterFlow(flowKey, processId, identity.Name, identity.Path, identifiedAt.Utc, identifiedAt.TickMs);
        return true;
    }

    /// <summary>
    /// Registers a connection the socket layer saw an app start, before its first packet. The flow
    /// layer reports a TCP connection only once its handshake completes, and never one that doesn't
    /// (blocked, refused or timed out), so until <see cref="Established"/> it's kept like an adopted
    /// one, and the first read that finds its socket closed ends it. A UDP flow is reported at its
    /// first packet, dropped or not, and ends with the flow layer's report as before.
    /// </summary>
    public void RegisterConnect(in FlowKey flowKey, uint reportedProcessId, long eventTimestamp)
    {
        if (!RegisterEstablished(flowKey, reportedProcessId, eventTimestamp, out uint processId, out _)
            || flowKey.Protocol != TransportProtocol.Tcp)
            return;
        var socket = new SocketKey(flowKey.Protocol, Normalize(flowKey.LocalAddress), flowKey.LocalPort);
        _adopted[flowKey] = new AdoptedFlow(socket, processId, 0, _tickMs(), Connecting: true);
    }

    /// <summary>The flow layer reported the connection set up, so it reports the end too.</summary>
    public void Established(in FlowKey flowKey)
    {
        if (_adopted.TryGetValue(flowKey, out var adopted) && adopted.Connecting)
            _adopted.TryRemove(KeyValuePair.Create(flowKey, adopted));
    }

    /// <summary>
    /// When an event stamped <paramref name="eventTimestamp"/> on the flow layer's clock happened, by
    /// the clock and the tick count, counted back from now. Now when the stamp isn't in the past.
    /// </summary>
    private Stamp EventTime(long eventTimestamp)
    {
        long clock = _clock();
        var now = Now();
        if (clock <= eventTimestamp)
            return now;
        var waited = Stopwatch.GetElapsedTime(eventTimestamp, clock);
        return new Stamp(now.Utc - waited, now.TickMs - (long)waited.TotalMilliseconds);
    }

    private bool TryFindRealOwner(in FlowKey flowKey, long eventTimestamp, out Owner owner)
    {
        if (!TryFindOwner(flowKey.Protocol, flowKey.LocalAddress, flowKey.LocalPort, out _, out owner))
        {
            RefreshIfOlderThan(eventTimestamp);
            if (!TryFindOwner(flowKey.Protocol, flowKey.LocalAddress, flowKey.LocalPort, out _, out owner))
                return false;
        }
        return owner.ProcessId != SystemProcessId;
    }

    /// <summary>
    /// Registers a flow for a packet the tracker doesn't know when its local socket has a known
    /// owner. Returns false when no open socket matches.
    /// </summary>
    public bool TryAdopt(in FlowKey packetKey, bool isOutbound)
    {
        var ends = WinDivertInterceptor.PacketEndpoints.From(packetKey, isOutbound);
        if (!TryFindOwner(packetKey.Protocol, ends.LocalAddress, (ushort)ends.LocalPort, out var socket, out var owner))
            return false;
        // The read can be 30 seconds old. An owner that has exited since can have left its ID
        // to another program, so it's only taken while it still runs; the next read says who.
        if (owner.StartedAt is { } started && _startedAt(owner.ProcessId) != started)
            return false;

        var flowKey = new FlowKey(packetKey.Protocol, ends.LocalAddress, (ushort)ends.LocalPort,
            ends.RemoteAddress, (ushort)ends.RemotePort);
        // Named as of the read.
        _flowTracker.RegisterFlow(flowKey, owner.ProcessId, owner.Identity.Name, owner.Identity.Path, owner.IdentifiedAt,
            owner.IdentifiedAtMs);
        _adopted[flowKey] = new AdoptedFlow(socket, owner.ProcessId, 0, _tickMs());
        return true;
    }

    /// <summary>
    /// Tries the exact address first, then the wildcard a socket bound to every address
    /// reports, then the IPv6 wildcard of a dual-stack socket that also carries IPv4.
    /// </summary>
    private bool TryFindOwner(TransportProtocol protocol, IPAddress address, ushort port, out SocketKey socket, out Owner owner)
    {
        var owners = _owners;
        socket = new SocketKey(protocol, address, port);
        if (owners.TryGetValue(socket, out owner))
            return true;

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            socket = new SocketKey(protocol, IPAddress.Any, port);
            if (owners.TryGetValue(socket, out owner))
                return true;
        }

        socket = new SocketKey(protocol, IPAddress.IPv6Any, port);
        return owners.TryGetValue(socket, out owner);
    }

    /// <summary>Dual-stack sockets list IPv4 peers as IPv4-mapped IPv6; packets carry plain IPv4.</summary>
    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
