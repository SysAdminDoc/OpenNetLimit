using System.Collections.Concurrent;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Engine.Interception;

public class FlowTracker : IFlowTracker
{
    private readonly ConcurrentDictionary<FlowKey, ConnectionInfo> _flows = new();
    private readonly Func<DateTime> _utcNow;

    private readonly Func<long> _tickMs;

    /// <summary>
    /// The cutoff each exited process was forgotten with. A name read before it can still be on
    /// its way in (a socket owner looked up just before the forget), and must not bring it back.
    /// </summary>
    private readonly ConcurrentDictionary<uint, ForgetMark> _forgottenBefore = new();

    /// <summary>
    /// A forget's cutoff by the clock, and by the tick count when that's known, and when it was
    /// made by both. <paramref name="VoidByClock"/> is set once the clock is found to have gone
    /// back since: the cutoff turns no name away by the clock from then on.
    /// </summary>
    private readonly record struct ForgetMark(DateTime Before, long? BeforeMs, DateTime MadeAt, long MadeAtMs,
        bool VoidByClock = false);

    /// <summary>A moment by the clock and by the tick count, read together.</summary>
    private readonly record struct Instant(DateTime Utc, long TickMs);

    /// <summary>A flow, with the tick count its name was read at when that's known.</summary>
    private sealed class Tracked : ConnectionInfo
    {
        public long? IdentifiedAtMs { get; init; }

        /// <summary>The names the far end was looked up by when the flow was new; see <see cref="NamesOf"/>.</summary>
        public IReadOnlyList<string>? RemoteNames { get; set; }

        /// <summary>By the tick count, until when a newer lookup can still say what those names are.</summary>
        public long NamesSettleAtMs { get; init; }

        /// <summary>Closed only for having been quiet, so its next packet opens it again as it was.</summary>
        public bool EndedQuiet { get; init; }

        /// <summary>Where a TCP connection has got to, null for UDP. The same one for as long as it's the same connection.</summary>
        public TcpState? Tcp { get; init; }

        /// <summary>The name a UDP flow to port 443 gave in its QUIC hello, null for any other flow. Kept as <see cref="Tcp"/> is.</summary>
        public QuicState? Quic { get; init; }

        /// <summary>The name the connection said itself, over TCP or QUIC.</summary>
        public IReadOnlyList<string>? HelloNames => Tcp?.HelloNames ?? Quic?.HelloNames;

        /// <summary>The rule the connection was last counted for; see <see cref="IsFirstUnder"/>.</summary>
        public BandwidthRule? CountedFor { get; set; }

        /// <summary>Which connection this is in the order they opened; see <see cref="OpenedSoFar"/>.</summary>
        public long Opened { get; init; }
    }

    /// <summary>Whose flow it was and what was known of its names, for the flows open when the engine stopped.</summary>
    private readonly record struct KeptFlow(uint ProcessId, IReadOnlyList<string>? RemoteNames, long NamesSettleAtMs,
        BandwidthRule? CountedFor, long Opened);

    /// <summary>
    /// A pause drops every flow, and one that's still open afterwards comes back looking new. A rule
    /// on the name it was opened with would let the rest of the download go, and one that had no
    /// name would take and keep one from a lookup that isn't its own.
    /// </summary>
    private readonly ConcurrentDictionary<FlowKey, KeptFlow> _kept = new();

    /// <summary>
    /// How long after the first flow that follows a pause the others can still take back what they
    /// had. After that the ports are more likely in use for another connection.
    /// </summary>
    internal static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(15);

    /// <summary>By the tick count, until when <see cref="_kept"/> is good. 0 with nothing in it, the maximum until the first flow.</summary>
    private long _keptUntilMs;

    /// <summary>
    /// How long after a flow starts a lookup can still be the one it was opened for. Windows'
    /// report of a lookup can come in after the first packets.
    /// </summary>
    internal static readonly TimeSpan NamesSettleAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The names a flow's far end was looked up by when the flow was opened. A lookup's answer is
    /// only good for a minute or so, while a download can last for hours, and by then the address
    /// can have been looked up again under another name. So once the flow has names and is past
    /// <see cref="NamesSettleAfter"/>, it keeps them. One still without a name by then goes by
    /// what the address is known as now and keeps none of it, since that lookup wasn't its own.
    /// A connection that said the name itself, in a TLS or QUIC hello (<see cref="TcpState.HelloNames"/>,
    /// <see cref="QuicState.HelloNames"/>), goes by that alone,
    /// even when a lookup gave the address that name among others: many sites can share an address,
    /// and an alias that led to it is one of them. The hello is read when no lookup named the address,
    /// or lookups gave it more than one name (<see cref="DnsDomainCache.IsShared"/>); one lookup of one
    /// name alone decides.
    /// </summary>
    internal IReadOnlyList<string>? NamesOf(ConnectionInfo connection, DnsDomainCache cache, System.Net.IPAddress remote)
    {
        if (connection is not Tracked flow)
            return cache.LookupDomains(remote);
        var said = flow.HelloNames;
        if (_tickMs() >= flow.NamesSettleAtMs)
            return said ?? flow.RemoteNames ?? cache.LookupDomains(remote);
        return flow.RemoteNames = said ?? cache.LookupDomains(remote) ?? flow.RemoteNames;
    }

    /// <summary>Whether the flow is past <see cref="NamesSettleAfter"/>, so one without a name had no lookup anyone saw.</summary>
    internal bool NamesSettled(ConnectionInfo connection) => connection is Tracked flow && _tickMs() >= flow.NamesSettleAtMs;

    /// <summary>Counts connections as they open. A flow named again, or back after a pause, is the connection it was.</summary>
    private long _opened;

    /// <summary>
    /// A mark that tells the connections opened so far from any opened after, for
    /// <see cref="OpenSince"/>. Ask mode takes one when it comes on.
    /// </summary>
    internal long OpenedSoFar => Interlocked.Read(ref _opened);

    /// <summary>Whether the flow is still open and was opened by the time <paramref name="mark"/> was taken.</summary>
    internal static bool OpenSince(ConnectionInfo connection, long mark) =>
        connection is Tracked { IsActive: true } flow && flow.Opened <= mark;

    /// <summary>Whether the flow was closed by <see cref="EndQuietFlow"/>, so a packet on it means it's open after all.</summary>
    internal static bool EndedQuiet(ConnectionInfo connection) => connection is Tracked { EndedQuiet: true };

    /// <summary>Where the flow's TCP connection has got to, null for UDP.</summary>
    internal static TcpState? TcpOf(ConnectionInfo connection) => (connection as Tracked)?.Tcp;

    internal static QuicState? QuicOf(ConnectionInfo connection) => (connection as Tracked)?.Quic;

    /// <summary>The name a connection gave in its own hello, over TCP or QUIC, or null.</summary>
    internal static IReadOnlyList<string>? HelloNamesOf(ConnectionInfo connection) => (connection as Tracked)?.HelloNames;

    /// <summary>
    /// Whether this is the first packet of the connection that falls under the rule, so a rule
    /// counts its connections and not their packets. The rule comes from the same list for every
    /// packet until a rule changes, so nearly always this is one comparison.
    /// </summary>
    internal static bool IsFirstUnder(ConnectionInfo connection, BandwidthRule rule)
    {
        if (connection is not Tracked flow || ReferenceEquals(flow.CountedFor, rule))
            return false;
        // Edited, it's still the same rule.
        bool first = flow.CountedFor?.Id != rule.Id;
        flow.CountedFor = rule;
        return first;
    }

    /// <summary>
    /// <see cref="ConnectionInfo.IdentifiedAt"/> by <see cref="Environment.TickCount64"/>, for a
    /// flow this tracker handed out with one. Null otherwise.
    /// </summary>
    internal static long? IdentifiedAtTickMs(ConnectionInfo connection) => (connection as Tracked)?.IdentifiedAtMs;

    /// <summary>How long a cutoff is kept, by the tick count. Names on their way in are microseconds old.</summary>
    private static readonly TimeSpan ForgottenKeptFor = TimeSpan.FromMinutes(1);

    public FlowTracker()
        : this(() => DateTime.UtcNow, () => Environment.TickCount64)
    {
    }

    internal FlowTracker(Func<DateTime> utcNow, Func<long> tickMs)
    {
        _utcNow = utcNow;
        _tickMs = tickMs;
    }

    /// <summary>
    /// Runs between a name's first check against the forgotten processes and its flow going in.
    /// Tests forget the process there, where the forget's sweep can't see the flow.
    /// </summary>
    internal Action? AfterNameChecked { get; set; }

    /// <summary>
    /// The tick count, then the clock, for a check. A thread held up between the two reads makes
    /// the clock look ahead, which no check minds. The other way round it would look like the clock
    /// set back. A cutoff is made the other way round (<see cref="MarkForgotten"/>).
    /// </summary>
    private Instant Now()
    {
        long tickMs = _tickMs();
        return new Instant(_utcNow(), tickMs);
    }

    public event Action<uint, string, string?>? FlowRegistered;

    public event Action<uint, DateTime?, long?>? ForgettingProcess;

    public void RegisterFlow(FlowKey flowKey, uint processId, string processName, string? processPath,
        DateTime? identifiedAt = null, long? identifiedAtTickMs = null)
    {
        var now = Now();
        var registeredAt = now.Utc;
        var namedAt = identifiedAt ?? registeredAt;
        // Named now, it's named by both. A name from before now has a tick count only if the caller had one.
        long? namedAtMs = identifiedAt is null ? now.TickMs : identifiedAtTickMs;
        if (Forgotten(processId, namedAt, namedAtMs, now))
            return;
        AfterNameChecked?.Invoke();
        var kept = TakeKept(flowKey, processId, now.TickMs);
        long settleAtMs = kept?.NamesSettleAtMs ?? now.TickMs + (long)NamesSettleAfter.TotalMilliseconds;
        var connection = new Tracked
        {
            FlowKey = flowKey,
            ProcessId = processId,
            ProcessName = processName,
            ProcessPath = processPath,
            EstablishedAt = registeredAt,
            IdentifiedAt = namedAt,
            IdentifiedAtMs = namedAtMs,
            RemoteNames = kept?.RemoteNames,
            NamesSettleAtMs = settleAtMs,
            Tcp = flowKey.Protocol == TransportProtocol.Tcp ? new TcpState() : null,
            Quic = flowKey is { Protocol: TransportProtocol.Udp, RemotePort: QuicInitial.Port } ? new QuicState() : null,
            CountedFor = kept?.CountedFor,
            Opened = kept?.Opened ?? Interlocked.Increment(ref _opened)
        };
        var stored = _flows.AddOrUpdate(flowKey, connection, (_, existing) =>
        {
            // Create a new ConnectionInfo to avoid mutating the shared object
            // that NetworkLoop may be concurrently reading.
            // Preserve accumulated byte counters from the existing instance.
            // Not closed, even when the one it replaces was: the flow layer reports a flow
            // established again on the same ports (a UDP flow Windows deleted for being idle, and
            // the app sent on again), and every report it makes, System's included, is followed by
            // a deleted event of its own.
            var earlier = (Tracked)existing;
            bool sameProcess = existing.ProcessId == processId;
            // Still open, or closed only for being quiet, it's the connection it was, whose names
            // had their time to settle. Under System first, it's only been named better.
            bool sameConnection = kept is null && (existing.IsActive || earlier.EndedQuiet)
                && (sameProcess || existing.ProcessId is 0 or 4);
            var updated = new Tracked
            {
                FlowKey = flowKey,
                ProcessId = processId,
                ProcessName = processName,
                ProcessPath = processPath,
                // Named again, it's still the connection it was.
                EstablishedAt = sameProcess ? existing.EstablishedAt : registeredAt,
                IdentifiedAt = namedAt,
                IdentifiedAtMs = namedAtMs,
                // Closed and opened again, it can be for another name.
                RemoteNames = sameConnection ? earlier.RemoteNames : kept?.RemoteNames,
                NamesSettleAtMs = sameConnection ? earlier.NamesSettleAtMs : settleAtMs,
                Tcp = sameConnection ? earlier.Tcp : connection.Tcp,
                Quic = sameConnection ? earlier.Quic : connection.Quic,
                CountedFor = sameConnection ? earlier.CountedFor : kept?.CountedFor,
                Opened = sameConnection ? earlier.Opened : connection.Opened
            };
            updated.CarryOnFrom(existing);
            return updated;
        });
        // Forgotten while this went in, and missed by the forget's sweep of the flows. The clock
        // is read again, since a forget made while this thread was held up is newer than the first read.
        if (Forgotten(processId, namedAt, namedAtMs, Now()))
        {
            _flows.TryRemove(KeyValuePair.Create(flowKey, stored));
            return;
        }
        FlowRegistered?.Invoke(processId, processName, processPath);
    }

    /// <summary>What the flow had before a pause, when it's still the same process's and that wasn't too long ago.</summary>
    private KeptFlow? TakeKept(FlowKey flowKey, uint processId, long tickMs)
    {
        long until = Volatile.Read(ref _keptUntilMs);
        if (until == 0)
            return null;
        if (until == long.MaxValue)
        {
            until = tickMs + (long)KeptFor.TotalMilliseconds;
            Interlocked.CompareExchange(ref _keptUntilMs, until, long.MaxValue);
        }
        if (tickMs >= until)
        {
            _kept.Clear();
            Volatile.Write(ref _keptUntilMs, 0);
            return null;
        }
        return _kept.TryGetValue(flowKey, out var kept) && kept.ProcessId == processId && _kept.TryRemove(flowKey, out _)
            ? kept
            : null;
    }

    /// <summary>
    /// Whether a flow named at <paramref name="namedAt"/> was named for a process that's been
    /// forgotten since. When the name and the cutoff both have a tick count, that decides: setting
    /// the clock doesn't move it. Otherwise the clock does. A name stamped well past
    /// <paramref name="now"/> was made before the clock was set back, and the clock hasn't gone
    /// back since the forget, so it's older than that too. A cutoff found void by the clock stays
    /// void, so putting the clock right again can't bring it back to turn away the names it let in
    /// meanwhile.
    /// </summary>
    private bool Forgotten(uint processId, DateTime namedAt, long? namedAtMs, Instant now)
    {
        if (!_forgottenBefore.TryGetValue(processId, out var mark))
            return false;
        if (Expired(mark, now))
        {
            _forgottenBefore.TryRemove(KeyValuePair.Create(processId, mark));
            return false;
        }
        if (namedAtMs is { } namedMs && mark.BeforeMs is { } beforeMs)
            return namedMs < beforeMs;
        if (mark.VoidByClock || !ClockHeld(mark, now))
        {
            // One with a tick count still turns away the names that have one.
            if (mark.BeforeMs is null)
                _forgottenBefore.TryRemove(KeyValuePair.Create(processId, mark));
            else if (!mark.VoidByClock)
                _forgottenBefore.TryUpdate(processId, mark with { VoidByClock = true }, mark);
            return false;
        }
        return namedAt < mark.Before || namedAt - now.Utc > HeldProcess.ClockSlack;
    }

    /// <summary>A cutoff is kept for a minute by the tick count.</summary>
    private static bool Expired(ForgetMark mark, Instant now) =>
        TimeSpan.FromMilliseconds(now.TickMs - mark.MadeAtMs) >= ForgottenKeptFor;

    /// <summary>
    /// Whether the clock hasn't fallen back more than <see cref="HeldProcess.ClockSlack"/> against
    /// the tick count since the cutoff was made. One made before the clock went back would turn
    /// away every process that got the ID until the clock caught up.
    /// </summary>
    private static bool ClockHeld(ForgetMark mark, Instant now)
    {
        var age = TimeSpan.FromMilliseconds(now.TickMs - mark.MadeAtMs);
        return now.Utc - mark.MadeAt >= age - HeldProcess.ClockSlack;
    }

    public void UnregisterFlow(FlowKey flowKey) => Close(flowKey, quiet: false);

    /// <summary>Closes a flow nothing has moved on for a while. It may still be open.</summary>
    internal void EndQuietFlow(FlowKey flowKey) => Close(flowKey, quiet: true);

    private void Close(FlowKey flowKey, bool quiet)
    {
        // Replace with a new ConnectionInfo that has ClosedAt set,
        // avoiding torn DateTime? reads by PurgeStale on the timer thread.
        // A flow that isn't here (never registered, or its process exited) stays gone: adding
        // it with no process would credit its last packets to process 0.
        while (_flows.TryGetValue(flowKey, out var existing))
        {
            var closed = new Tracked
            {
                FlowKey = existing.FlowKey,
                ProcessId = existing.ProcessId,
                ProcessName = existing.ProcessName,
                ProcessPath = existing.ProcessPath,
                EstablishedAt = existing.EstablishedAt,
                IdentifiedAt = existing.IdentifiedAt,
                IdentifiedAtMs = (existing as Tracked)?.IdentifiedAtMs,
                RemoteNames = (existing as Tracked)?.RemoteNames,
                NamesSettleAtMs = (existing as Tracked)?.NamesSettleAtMs ?? 0,
                Tcp = TcpOf(existing),
                Quic = QuicOf(existing),
                CountedFor = (existing as Tracked)?.CountedFor,
                Opened = (existing as Tracked)?.Opened ?? 0,
                EndedQuiet = quiet,
                ClosedAt = _utcNow()
            };
            // What it moved stays with it: the connection list shows a closed flow's totals, and
            // a flow established again on the same ports carries on from them.
            closed.CarryOnFrom(existing);
            if (_flows.TryUpdate(flowKey, closed, existing))
                return;
        }
    }

    /// <summary>
    /// Drops the process's flows named before <paramref name="identifiedBefore"/>, or all of them
    /// when it's null, and turns away names from before it that come in late. With
    /// <paramref name="identifiedBeforeTickMs"/>, names that have a tick count go by that instead.
    /// The sweep and <see cref="ForgettingProcess"/> get the cutoff as given, even one well past
    /// the clock: they act once, on what's there, which was all named before now. Held to the
    /// clock, they'd only spare the old process's names from before the clock went back.
    /// </summary>
    public void ForgetProcess(uint processId, DateTime? identifiedBefore = null, long? identifiedBeforeTickMs = null)
    {
        if (identifiedBefore is { } cutoff)
            MarkForgotten(processId, cutoff, identifiedBeforeTickMs);
        ForgettingProcess?.Invoke(processId, identifiedBefore, identifiedBeforeTickMs);
        Sweep(processId, identifiedBefore, identifiedBeforeTickMs);
    }

    public void ForgetHeldProcess(uint processId)
    {
        MarkForgotten(processId, null, null);
        ForgettingProcess?.Invoke(processId, null, null);
        Sweep(processId, null, null);
    }

    /// <summary>
    /// Turns away names for <paramref name="processId"/> from before <paramref name="before"/>, or
    /// from before now when it's null, for the next minute.
    /// </summary>
    private void MarkForgotten(uint processId, DateTime? before, long? beforeMs)
    {
        // The clock, then the tick count. A thread held up between the two reads makes the clock
        // look ahead of the mark from then on. The other way round, the mark would look made after
        // the clock was set back, and the first check once the hold passed the slack would void it.
        var madeAt = _utcNow();
        long madeAtMs = _tickMs();
        var cutoff = before ?? madeAt;
        long? cutoffMs = before is null ? madeAtMs : beforeMs;
        // A cutoff well past the clock was taken before the clock went back. Held to it, whatever
        // gets the ID next would be turned away for the minute. Names from before the clock went
        // back read as ahead of it and are turned away all the same.
        if (cutoff - madeAt > HeldProcess.ClockSlack)
            cutoff = madeAt;
        var mark = new ForgetMark(cutoff, cutoffMs, madeAt, madeAtMs);
        var now = Now();
        foreach (var (otherId, other) in _forgottenBefore)
            if (Expired(other, now) || (other.BeforeMs is null && !ClockHeld(other, now)))
                _forgottenBefore.TryRemove(KeyValuePair.Create(otherId, other));
        // Forgotten again, the later cutoff stays, kept for a minute from this forget.
        _forgottenBefore.AddOrUpdate(processId, mark, (_, earlier) => Merged(earlier, mark, now));
    }

    private static ForgetMark Merged(ForgetMark earlier, ForgetMark mark, Instant now)
    {
        if (Expired(earlier, now))
            return mark;
        if (!earlier.VoidByClock && ClockHeld(earlier, now) && earlier.Before > mark.Before)
            mark = mark with { Before = earlier.Before };
        if (earlier.BeforeMs is { } earlierMs && (mark.BeforeMs is not { } markMs || earlierMs > markMs))
            mark = mark with { BeforeMs = earlierMs };
        return mark;
    }

    private void Sweep(uint processId, DateTime? identifiedBefore, long? identifiedBeforeMs)
    {
        foreach (var (flowKey, connection) in _flows)
        {
            // Only the exact entry seen: a flow registered again meanwhile is someone else's.
            if (connection.ProcessId == processId
                && (identifiedBefore is not { } before || NamedBefore(connection, before, identifiedBeforeMs)))
                _flows.TryRemove(KeyValuePair.Create(flowKey, connection));
        }
    }

    /// <summary>By the tick count when the flow's name and the cutoff both have one, else by the clock.</summary>
    private static bool NamedBefore(ConnectionInfo connection, DateTime before, long? beforeMs) =>
        connection is Tracked { IdentifiedAtMs: { } namedMs } && beforeMs is { } cutoffMs
            ? namedMs < cutoffMs
            : connection.IdentifiedAt < before;

    public uint? LookupProcessId(FlowKey flowKey)
    {
        if (_flows.TryGetValue(flowKey, out var connection))
            return connection.ProcessId;

        var reversed = new FlowKey(
            flowKey.Protocol,
            flowKey.RemoteAddress,
            flowKey.RemotePort,
            flowKey.LocalAddress,
            flowKey.LocalPort);

        if (_flows.TryGetValue(reversed, out connection))
            return connection.ProcessId;

        return null;
    }

    public ConnectionInfo? LookupConnection(FlowKey flowKey)
    {
        if (_flows.TryGetValue(flowKey, out var connection))
            return connection;

        var reversed = new FlowKey(
            flowKey.Protocol,
            flowKey.RemoteAddress,
            flowKey.RemotePort,
            flowKey.LocalAddress,
            flowKey.LocalPort);

        _flows.TryGetValue(reversed, out connection);
        return connection;
    }

    public IReadOnlyList<ConnectionInfo> GetActiveConnections()
    {
        return _flows.Values.Where(c => c.IsActive).ToList();
    }

    public IReadOnlyList<ConnectionInfo> GetConnectionsByProcess(uint processId)
    {
        return _flows.Values.Where(c => c.ProcessId == processId).ToList();
    }

    public void PurgeStale(TimeSpan maxAge)
    {
        var cutoff = _utcNow() - maxAge;
        var staleKeys = _flows
            .Where(kvp => kvp.Value.ClosedAt.HasValue && kvp.Value.ClosedAt.Value < cutoff)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in staleKeys)
            _flows.TryRemove(key, out _);
    }

    public void Clear()
    {
        _kept.Clear();
        foreach (var (flowKey, connection) in _flows)
            if (connection is Tracked flow && (flow.IsActive || flow.EndedQuiet))
                _kept[flowKey] = new KeptFlow(flow.ProcessId, flow.HelloNames ?? flow.RemoteNames, flow.NamesSettleAtMs,
                    flow.CountedFor, flow.Opened);
        Volatile.Write(ref _keptUntilMs, _kept.IsEmpty ? 0 : long.MaxValue);
        _flows.Clear();
    }
}
