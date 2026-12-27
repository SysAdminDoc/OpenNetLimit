using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Engine.Monitoring;

public class TrafficMonitor : ITrafficMonitor, IDisposable
{
    private readonly ConcurrentDictionary<uint, ProcessTrafficInfo> _processes = new();
    private readonly ConcurrentDictionary<uint, TrafficCounter> _counters = new();
    private readonly Timer _snapshotTimer;
    private readonly IRateLimiter? _rateLimiter;
    private readonly IRuleEngine? _ruleEngine;
    private readonly IServiceHosts? _serviceHosts;
    private readonly IProcessFamilies? _families;
    private readonly double _intervalSeconds;
    private readonly object _usageLock = new();
    private readonly Dictionary<ProcessTrafficInfo, (long Received, long Sent, long LocalReceived, long LocalSent,
        long RepeatedReceived, long RepeatedSent)> _usageMarks = new(ReferenceEqualityComparer.Instance);

    private readonly HoldProcess? _holdProcess;
    private readonly IFlowTracker? _flows;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _tickMs;
    private readonly Func<uint, TokenCheck>? _tokenCheck;
    private readonly object _sampleLock = new();
    private readonly Func<IPAddress, string?> _adapterOf;

    /// <summary>Only used under <see cref="_sampleLock"/>.</summary>
    private readonly LimitWatch _limitWatch = new();

    private const int OverrunsKept = 20;

    /// <summary>The last times a limit didn't hold, oldest first. Its own lock.</summary>
    private readonly Queue<LimitOverrun> _overruns = new();

    /// <summary>When <see cref="SampleRates"/> last ran, on <see cref="_tickMs"/>. Only used under <see cref="_sampleLock"/>.</summary>
    private long _lastSampleTickMs;

    /// <summary>A shorter interval can hold one burst, which is faster than the line ever carries.</summary>
    private const long ShortestLineSpeedMs = 5000;

    // What the internet line moved since the start.
    private long _internetReceived;
    private long _internetSent;
    private long _internetDataReceived;
    private long _internetDataSent;
    // When TakeUsage last ran, and what the line had moved by then. Only used under _usageLock.
    private long _usageTakenTickMs;
    private (long Received, long Sent) _internetAtUsage;

    /// <summary>The process behind each entry, held until it exits. Only used under <see cref="_sampleLock"/>.</summary>
    private readonly Dictionary<uint, Held> _held = new();

    /// <summary>
    /// Set by <see cref="Dispose"/> under <see cref="_sampleLock"/>. A new entry reads it first
    /// without the lock, so a packet after the stop holds nothing.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Guards <see cref="_exited"/> and <see cref="_retired"/>, and an entry's move from
    /// <see cref="_processes"/> to <see cref="_exited"/>, so quotas never count it twice or not at all.
    /// </summary>
    private readonly object _exitedLock = new();

    /// <summary>Processes that exited lately. The usage history still takes their last bytes.</summary>
    private readonly List<(ProcessTrafficInfo Info, DateTime ExitedAt)> _exited = [];

    /// <summary>What exited processes moved, per program, path and services, so quotas keep counting it.</summary>
    private readonly Dictionary<string, ProcessTrafficInfo> _retired = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long an exited process is kept on its own before its bytes join its program's total.
    /// The usage history takes what's new every 10 seconds, so this is well past its last take.
    /// </summary>
    internal TimeSpan ExitedKeptFor { get; init; } = TimeSpan.FromMinutes(10);

    public event Action<TrafficSnapshot>? OnSnapshot;

    /// <param name="rateLimiter">Where the limit each process is held to is read from.</param>
    /// <param name="serviceHosts">Where the services in each process are read from.</param>
    public TrafficMonitor(TimeSpan? snapshotInterval = null, IRateLimiter? rateLimiter = null,
        IServiceHosts? serviceHosts = null)
        : this(snapshotInterval ?? TimeSpan.FromSeconds(1), rateLimiter, sampleOnTimer: true, serviceHosts)
    {
    }

    /// <summary>
    /// The service's monitor. It holds each process it counts, so Windows can't give the ID to
    /// another process unseen: one that exits leaves the list, and the next process with its ID
    /// starts its own entry instead of adding to the old one.
    /// </summary>
    public static TrafficMonitor ForService(IRateLimiter rateLimiter, IServiceHosts serviceHosts, IFlowTracker flows,
        IRuleEngine? ruleEngine = null, IProcessFamilies? families = null) =>
        new(TimeSpan.FromSeconds(1), rateLimiter, sampleOnTimer: true, serviceHosts, HeldProcess.Hold, flows: flows,
            ruleEngine: ruleEngine, tokenCheck: ProcessToken.CheckCached, families: families);

    /// <summary>
    /// With <paramref name="sampleOnTimer"/> off, rates are only sampled by calling
    /// <see cref="SampleRates"/>, so a test can't lose its bytes to a timer tick mid-test.
    /// Without <paramref name="holdProcess"/> no process is held and none leaves the list.
    /// A process that leaves it takes its flows in <paramref name="flows"/> with it.
    /// <paramref name="ruleEngine"/> tells which apps a Block rule drops: those never reach the rate limiter.
    /// <paramref name="tickMs"/> stands in for <see cref="Environment.TickCount64"/>, and
    /// <paramref name="adapterOf"/> for reading which network adapter has an address.
    /// <paramref name="families"/> tells which processes follow the rule of the one that started them.
    /// </summary>
    internal TrafficMonitor(TimeSpan snapshotInterval, IRateLimiter? rateLimiter, bool sampleOnTimer,
        IServiceHosts? serviceHosts = null, HoldProcess? holdProcess = null, Func<DateTime>? utcNow = null,
        IFlowTracker? flows = null, IRuleEngine? ruleEngine = null, Func<uint, TokenCheck>? tokenCheck = null,
        Func<long>? tickMs = null, Func<IPAddress, string?>? adapterOf = null, IProcessFamilies? families = null)
    {
        _intervalSeconds = snapshotInterval.TotalSeconds;
        _rateLimiter = rateLimiter;
        _ruleEngine = ruleEngine;
        _serviceHosts = serviceHosts;
        _families = families;
        _holdProcess = holdProcess;
        _flows = flows;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _tickMs = tickMs ?? (() => Environment.TickCount64);
        _lastSampleTickMs = _usageTakenTickMs = _tickMs();
        _tokenCheck = tokenCheck;
        _adapterOf = adapterOf ?? AdapterWith;
        _snapshotTimer = sampleOnTimer
            ? new Timer(OnSnapshotTick, null, snapshotInterval, snapshotInterval)
            : new Timer(OnSnapshotTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void RecordBytes(uint processId, string processName, int byteCount, bool isUpload, string? processPath = null,
        DateTime? namedAt = null, long? namedAtTickMs = null, TrafficScope scope = TrafficScope.Internet,
        bool repeated = false)
    {
        var counter = _counters.GetOrAdd(processId, _ => new TrafficCounter());
        if (isUpload)
            Interlocked.Add(ref counter.UploadBytes, byteCount);
        else
            Interlocked.Add(ref counter.DownloadBytes, byteCount);
        if (repeated)
            Interlocked.Add(ref isUpload ? ref counter.RepeatedUploadBytes : ref counter.RepeatedDownloadBytes, byteCount);
        else if (scope == TrafficScope.Internet)
            Interlocked.Add(ref isUpload ? ref counter.InternetUploadBytes : ref counter.InternetDownloadBytes, byteCount);
        // The speed is all that shows what one program on the PC sends another.
        if (scope == TrafficScope.All)
            byteCount = 0;

        if (!_processes.TryGetValue(processId, out var info))
        {
            var seen = new ProcessTrafficInfo
            {
                ProcessId = processId,
                ProcessName = processName,
                ProcessPath = processPath,
                FirstSeenAtTickMs = _tickMs(),
                FirstSeenAt = _utcNow(),
                LastActivityAt = DateTime.UtcNow
            };
            // Before the entry is out: the process is held against it.
            if (namedAt is { } at)
                seen.NamedBy(at, namedAtTickMs);
            EnrichProcessInfo(seen);
            info = _processes.GetOrAdd(processId, seen);
            if (ReferenceEquals(info, seen))
                HoldFromFirstSight(processId, seen);
        }
        if (namedAt is { } named)
            info.NamedBy(named, namedAtTickMs);

        // Always use atomic AddBytes to prevent first-packet race —
        // two threads can both make a new entry, the loser's is
        // discarded but AddBytes still runs correctly on the winning
        // instance.
        int local = scope == TrafficScope.Local ? byteCount : 0;
        if (isUpload)
            info.AddBytesSent(byteCount, local, repeated);
        else
            info.AddBytesReceived(byteCount, local, repeated);

        if (!string.IsNullOrWhiteSpace(processPath))
            info.ProcessPath = processPath;
        info.LastActivityAt = DateTime.UtcNow;
    }

    public void RecordInternetBytes(int byteCount, int dataBytes, bool isUpload)
    {
        Interlocked.Add(ref isUpload ? ref _internetSent : ref _internetReceived, byteCount);
        if (dataBytes > 0)
            Interlocked.Add(ref isUpload ? ref _internetDataSent : ref _internetDataReceived, dataBytes);
    }

    public (long Received, long Sent) InternetBytesMoved =>
        (Interlocked.Read(ref _internetReceived), Interlocked.Read(ref _internetSent));

    public (long Received, long Sent) InternetDataMoved =>
        (Interlocked.Read(ref _internetDataReceived), Interlocked.Read(ref _internetDataSent));

    /// <summary>How fast the internet line ran since the last call. A direction the whole-PC limit holds says nothing about the line.</summary>
    private (long Down, long Up) TakeLineSpeed()
    {
        long now = _tickMs();
        long ms = now - _usageTakenTickMs;
        _usageTakenTickMs = now;
        var total = InternetBytesMoved;
        long received = total.Received - _internetAtUsage.Received;
        long sent = total.Sent - _internetAtUsage.Sent;
        _internetAtUsage = total;
        if (ms < ShortestLineSpeedMs)
            return (0, 0);
        var limit = _rateLimiter?.PcLimit;
        return (limit?.DownloadBytesPerSecond > 0 ? 0 : received * 1000 / ms,
            limit?.UploadBytesPerSecond > 0 ? 0 : sent * 1000 / ms);
    }

    /// <summary>
    /// Holds the process behind a new entry from its first packet. Held only from the next
    /// sample, an ID freed in that second could go to another program, whose bytes joined this
    /// entry. Opening the process costs about what <see cref="EnrichProcessInfo"/> already does
    /// for a new one.
    /// </summary>
    private void HoldFromFirstSight(uint processId, ProcessTrafficInfo info)
    {
        if (_holdProcess is null || Volatile.Read(ref _disposed))
            return;
        var since = HeldSince(info);
        var process = _holdProcess(processId, since.Utc, since.TickMs);
        // Gone already: the next sample finds that out for itself.
        if (process is null)
            return;
        lock (_sampleLock)
        {
            // Unless a sample got to it first, or took it off the list.
            bool listed = !_disposed && _processes.TryGetValue(processId, out var current) && ReferenceEquals(current, info);
            if (listed && !(_held.TryGetValue(processId, out var held) && ReferenceEquals(held.Info, info)))
            {
                held?.Process.Dispose();
                _held[processId] = new Held(info, process, since, _utcNow());
                return;
            }
        }
        process.Dispose();
    }

    /// <summary>
    /// From when the process behind an entry must have had its ID. Bytes named before the first
    /// packet (a socket read's name, say) can be from a process that exited unseen, and the one
    /// that has the ID must have started before them.
    /// </summary>
    private static Moment HeldSince(ProcessTrafficInfo info)
    {
        var firstSeen = new Moment(info.FirstSeenAt, info.FirstSeenAtTickMs);
        if (info.NamedSince is not { } named)
            return firstSeen;
        var oldestName = new Moment(named.Utc, named.TickMs);
        return oldestName.Before(firstSeen) ? oldestName : firstSeen;
    }

    /// <summary>A moment by the clock, and by <see cref="Environment.TickCount64"/> when that's known.</summary>
    private readonly record struct Moment(DateTime Utc, long? TickMs)
    {
        /// <summary>
        /// Whether this came first: by the tick count when both have one, since setting the clock
        /// doesn't move it, and by the clock otherwise.
        /// </summary>
        public bool Before(Moment other) =>
            TickMs is { } ms && other.TickMs is { } otherMs ? ms < otherMs : Utc < other.Utc;
    }

    private void EnrichProcessInfo(ProcessTrafficInfo info)
    {
        ReadServices(info);
        ReadHead(info);
        try
        {
            info.AppxPackage = ProcessIdentifier.GetAppxPackageName(info.ProcessId);
        }
        catch
        {
            // Best-effort enrichment
        }
    }

    /// <summary>
    /// The services in the process and whether that keeps it out of rules, from the last read of
    /// the service list. A svchost started since that read shows as Windows' own until the next.
    /// </summary>
    private void ReadServices(ProcessTrafficInfo info)
    {
        var services = _serviceHosts?.ServicesIn(info.ProcessId);
        // Gone from the list means it exited. What it sent and received still belongs to the
        // services it ran, so their quotas don't drop when a svchost stops for being idle.
        if (services is null && info.Services is not null)
            return;
        var tokenCheck = ProtectedProcesses.MayBeProtected(info.ProcessName) && _tokenCheck is { } check
            ? check(info.ProcessId)
            : TokenCheck.NotChecked;
        var protection = ProtectedProcesses.Of(info.ProcessName, services, info.ProcessPath, tokenCheck);
        bool isProtected = protection != ProcessProtection.None;
        if (ReferenceEquals(services, info.Services) && isProtected == info.IsProtected)
            return;
        var names = services as string[] ?? services?.ToArray();
        info.Services = names;
        info.ServiceName = names?.FirstOrDefault();
        info.NetworkingServices = ProtectedProcesses.NetworkingIn(names);
        info.IsProtected = isProtected;
    }

    /// <summary>
    /// Whose rule the process follows, and what it had moved before it did, which isn't that
    /// rule's to count. A process gone from the last look keeps what it had: it's on its way out,
    /// and what it moved still counts.
    /// </summary>
    private void ReadHead(ProcessTrafficInfo info)
    {
        if (_families is null || !_families.TryGetHead(info.ProcessId, out var head))
            return;
        if (head?.ProcessId == info.ProcessId)
            head = null;
        if (head == info.Head)
            return;
        // All of a new process's counts: its first packets can come before the look that finds who started it.
        bool isNew = _tickMs() - info.FirstSeenAtTickMs < 2 * (long)TimeSpan.FromSeconds(_intervalSeconds).TotalMilliseconds;
        bool countsAll = head is null || (info.Head is null && isNew);
        info.BytesBeforeHead = countsAll ? 0 : info.TotalBytesReceived + info.TotalBytesSent;
        info.LocalBytesBeforeHead = countsAll ? 0 : info.LocalBytesReceived + info.LocalBytesSent + info.RepeatedLocalBytes;
        info.Head = head;
        info.StartedBy = head?.Name;
    }

    public ProcessTrafficInfo? GetProcessInfo(uint processId)
    {
        _processes.TryGetValue(processId, out var info);
        return info;
    }

    public IReadOnlyList<ProcessTrafficInfo> GetAllProcesses()
    {
        return _processes.Values.ToList();
    }

    public IReadOnlyList<ProcessTrafficInfo> GetUsageTotals()
    {
        lock (_exitedLock)
        {
            var all = new List<ProcessTrafficInfo>(_processes.Count + _exited.Count + _retired.Count);
            all.AddRange(_processes.Values);
            foreach (var (info, _) in _exited)
                all.Add(info);
            all.AddRange(_retired.Values);
            return all;
        }
    }

    /// <summary>
    /// Closes the current window: each process's speed becomes what it moved during it, and its
    /// limit is read from the rate limiter. The monitor's timer calls this once per interval.
    /// Snapshots used to do this themselves, so the timer, the stats recorder, the app and the
    /// API each zeroed the counters for the others and every one of them read short speeds.
    /// A process that exited leaves the list here.
    /// </summary>
    public void SampleRates()
    {
        List<(uint ProcessId, IHeldProcess? Process)>? retired = null;
        var watched = new List<LimitWatch.Limited>();
        IReadOnlyList<(LimitOverrun Overrun, uint ProcessId)> overruns;
        lock (_sampleLock)
        {
            // A tick already on its way when the monitor was disposed would hold processes again.
            if (_disposed)
                return;
            // Once per sample, not per process: a copy of the rules is a list's worth of allocations.
            var rules = _ruleEngine?.GetAllRules();
            var network = _ruleEngine?.Network;
            // The bytes since the last sample, over the time that really passed. On a busy PC a
            // tick can run a second or more late, and dividing two seconds of bytes by the one-second
            // interval showed apps at twice their speed (and past their own limit). Never less than
            // the interval, so samples taken back to back still read as one interval's worth.
            long nowMs = _tickMs();
            double seconds = Math.Max(_intervalSeconds, (nowMs - _lastSampleTickMs) / 1000.0);
            _lastSampleTickMs = nowMs;
            foreach (var (pid, info) in _processes)
            {
                long down = 0, up = 0;
                if (_counters.TryGetValue(pid, out var counter))
                {
                    down = (long)Math.Round(Interlocked.Exchange(ref counter.DownloadBytes, 0) / seconds);
                    up = (long)Math.Round(Interlocked.Exchange(ref counter.UploadBytes, 0) / seconds);
                    counter.InternetDownloadRate =
                        (long)Math.Round(Interlocked.Exchange(ref counter.InternetDownloadBytes, 0) / seconds);
                    counter.InternetUploadRate =
                        (long)Math.Round(Interlocked.Exchange(ref counter.InternetUploadBytes, 0) / seconds);
                    counter.RepeatedDownloadRate =
                        (long)Math.Round(Interlocked.Exchange(ref counter.RepeatedDownloadBytes, 0) / seconds);
                    counter.RepeatedUploadRate =
                        (long)Math.Round(Interlocked.Exchange(ref counter.RepeatedUploadBytes, 0) / seconds);
                }
                ReadHead(info);
                if (HasExited(pid, info))
                {
                    (retired ??= []).Add((pid, Retire(pid, info)));
                    continue;
                }
                info.CurrentDownloadBytesPerSecond = down;
                info.CurrentUploadBytesPerSecond = up;
                ReadServices(info);

                if (_rateLimiter is not null)
                {
                    bool limited = _rateLimiter.TryGetLimit(pid, out var downLimit, out var upLimit);
                    info.DownloadLimitBytesPerSecond = limited && downLimit > 0 ? downLimit : null;
                    info.UploadLimitBytesPerSecond = limited && upLimit > 0 ? upLimit : null;
                    // One that each process of its program has can still be shared with what it started.
                    info.HasOwnLimit = _rateLimiter.HasOwnLimit(pid)
                        || (limited && _families?.HeadOf(pid) is not null && _rateLimiter.ShareOf(pid) == pid);
                    info.TrafficPriority = _rateLimiter.PriorityOf(pid);
                    info.SkipsPcLimit = _rateLimiter.SkipsPcLimit(pid);
                }
                info.IsBlocked = !info.IsProtected
                    && (_rateLimiter?.IsBlocked(pid) == true || BlockedByRule(rules, info, network));
                if (LimitOn(rules, info, network) is { } limit)
                    watched.Add(limit);
                else
                    info.DownloadOverLimitBytesPerSecond = info.UploadOverLimitBytesPerSecond = null;
            }
            overruns = _limitWatch.Sample(watched, seconds, _utcNow());
            FoldExited();
        }
        foreach (var (overrun, processId) in overruns)
            Record(overrun, processId);
        // Out of the lock: the socket owners may be mid-read of the socket tables, and the next
        // tick shouldn't wait for that.
        if (retired is not null)
            foreach (var (pid, process) in retired)
                LetGo(pid, process);
    }

    /// <summary>
    /// The rule the packets of every connection of the app fall under is a Block rule. Rules match
    /// in order, and one that only covers some connections (a port, an address, a domain) isn't the
    /// one for all of them, so it's passed over, as is one for another network than <paramref name="network"/>.
    /// </summary>
    internal static bool BlockedByRule(IReadOnlyList<BandwidthRule>? rules, ProcessTrafficInfo info, NetworkState? network)
    {
        if (rules is null)
            return false;
        foreach (var rule in rules)
        {
            if (rule.HasConnectionFilters || !rule.IsActiveNow(network)
                || !Covers(rule, info))
                continue;
            return rule.Action == RuleAction.Block;
        }
        return false;
    }

    private static bool Covers(BandwidthRule rule, ProcessTrafficInfo info) =>
        rule.Covers(info.ProcessName, info.ProcessPath, info.Services, info.Head, BandwidthRule.DefaultPublisherResolver);

    /// <summary>
    /// The limit that should hold everything the process moves, or null when none does. One the
    /// rule sets and the rate limiter doesn't have counts too: that's a limit that isn't holding.
    /// A process some of whose connections go by another rule's limit, or are let through, may
    /// move more than its own, so it isn't watched.
    /// </summary>
    private LimitWatch.Limited? LimitOn(IReadOnlyList<BandwidthRule>? rules, ProcessTrafficInfo info, NetworkState? network)
    {
        if (_rateLimiter is null || info.IsProtected || info.IsBlocked)
            return null;
        BandwidthRule? rule = null;
        foreach (var candidate in rules ?? [])
        {
            if (!candidate.IsActiveNow(network)
                || !Covers(candidate, info))
                continue;
            if (!candidate.HasConnectionFilters)
            {
                rule = candidate;
                break;
            }
            // What a Block rule drops doesn't count as traffic.
            if (candidate.Action != RuleAction.Block)
                return null;
        }

        bool sets = rule?.Action == RuleAction.Limit;
        long download = info.DownloadLimitBytesPerSecond
            ?? (sets && rule!.Direction is RuleDirection.Both or RuleDirection.Download ? rule!.DownloadBytesPerSecond : 0);
        long upload = info.UploadLimitBytesPerSecond
            ?? (sets && rule!.Direction is RuleDirection.Both or RuleDirection.Upload ? rule!.UploadBytesPerSecond : 0);
        if (download <= 0 && upload <= 0)
            return null;

        // A used-up data cap's slowdown can be each process's own while the rule's limit is
        // shared, so those are watched one by one, as is a process the rate limiter doesn't have.
        bool slowed = _rateLimiter.HasQuotaThrottle(info.ProcessId);
        bool shared = !slowed && !info.HasOwnLimit && _rateLimiter.HasRateLimit(info.ProcessId);
        if (slowed)
            rule = rules?.FirstOrDefault(r => r.Quota is { OnExceeded: QuotaAction.Throttle } && r.IsActiveNow(network)
                && Covers(r, info)) ?? rule;
        return new LimitWatch.Limited(info, shared ? _rateLimiter.ShareOf(info.ProcessId) : info.ProcessId, download, upload, rule);
    }

    /// <summary>Keeps a limit that didn't hold, with the adapter the process's busiest connection is on.</summary>
    private void Record(LimitOverrun overrun, uint processId)
    {
        var busiest = _flows?.GetConnectionsByProcess(processId)
            .MaxBy(c => overrun.Direction == RuleDirection.Upload ? c.BytesSent : c.BytesReceived);
        overrun = overrun with { Adapter = busiest is null ? null : _adapterOf(busiest.FlowKey.LocalAddress) };
        lock (_overruns)
        {
            _overruns.Enqueue(overrun);
            if (_overruns.Count > OverrunsKept)
                _overruns.Dequeue();
        }
    }

    /// <summary>What Windows calls the adapter with this address, null when none has it or they can't be read.</summary>
    private static string? AdapterWith(IPAddress address)
    {
        try
        {
            return TunnelAdapters.ReadAdapters()
                .FirstOrDefault(adapter => adapter.Addresses?.Contains(address) == true).Description;
        }
        catch (Exception ex)
        {
            // This runs on the sample timer, where anything thrown would end the service.
            Trace.TraceWarning($"Couldn't read the network adapters: {ex.Message}");
            return null;
        }
    }

    public IReadOnlyList<LimitOverrun> GetLimitOverruns()
    {
        lock (_overruns)
            return _overruns.Reverse().ToList();
    }

    /// <summary>
    /// Whether the process behind the entry is gone. It's held from its first packet on, or from
    /// the first sample when that hold failed.
    /// </summary>
    private bool HasExited(uint processId, ProcessTrafficInfo info)
    {
        if (_holdProcess is null)
            return false;
        var now = _utcNow();
        var since = HeldSince(info);
        if (_held.TryGetValue(processId, out var held) && ReferenceEquals(held.Info, info))
        {
            // A name older than the hold came in since (a late read of the socket tables). The
            // process held must have had the ID then too, or the name was for one before it,
            // which has exited.
            if (since.Before(held.Since))
            {
                if (held.Process.StartedUtc is { } started
                    && HeldProcess.StartedSince(started, held.Process.StartedTickMs, since.Utc, since.TickMs, now))
                {
                    _held[processId] = held with { Process = HeldProcess.StartedAfterAName(held.Process, started) };
                    return true;
                }
                _held[processId] = held = held with { Since = since };
            }
            if (!DueAnotherTry(processId, held, now))
                return held.Process.HasExited;
        }
        held?.Process.Dispose();
        _held.Remove(processId);
        var process = _holdProcess(processId, since.Utc, since.TickMs);
        if (process is null)
            return true;
        _held[processId] = held = new Held(info, process, since, now);
        return held.Process.HasExited;
    }

    /// <summary>
    /// A process that couldn't be held (opening it failed for a moment, say) is taken to be
    /// running, and is tried again about every minute, so one that exited meanwhile still leaves
    /// the list. Sooner when the clock was set back since. The idle process and the kernel never exit.
    /// </summary>
    private static bool DueAnotherTry(uint processId, Held held, DateTime now) =>
        ReferenceEquals(held.Process, HeldProcess.Unheld) && processId is not (0 or 4)
        && (now - held.HeldAt >= UnheldTriedAgainAfter || now < held.HeldAt);

    /// <summary>How long a process that couldn't be held goes before it's tried again.</summary>
    internal static readonly TimeSpan UnheldTriedAgainAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Takes an exited process off the list, and hands back what holds it, for <see cref="LetGo"/>.
    /// Its ID can't go to another process before that, so the next one with it starts its own entry.
    /// </summary>
    private IHeldProcess? Retire(uint processId, ProcessTrafficInfo info)
    {
        info.CurrentDownloadBytesPerSecond = 0;
        info.CurrentUploadBytesPerSecond = 0;
        info.DownloadLimitBytesPerSecond = null;
        info.UploadLimitBytesPerSecond = null;
        info.HasOwnLimit = false;
        info.DownloadOverLimitBytesPerSecond = null;
        info.UploadOverLimitBytesPerSecond = null;
        info.IsBlocked = false;
        info.TrafficPriority = TrafficPriority.Normal;
        info.SkipsPcLimit = false;
        lock (_exitedLock)
        {
            _processes.TryRemove(KeyValuePair.Create(processId, info));
            _exited.Add((info, _utcNow()));
        }
        _counters.TryRemove(processId, out _);
        _held.Remove(processId, out var held);
        return held?.Process;
    }

    /// <summary>Drops an exited process's flows, then lets go of it.</summary>
    private void LetGo(uint processId, IHeldProcess? process)
    {
        // While it's held the ID can't be reused, so every flow named for it was named for the
        // process that exited, and so is a name read before now that comes in late. When it
        // wasn't held all along, flows named since the ID was free may be the next process's, and
        // stay. With no hold at all, nothing is known about who has the ID now: its flows go, and
        // nothing stays behind to turn a later one away.
        if (process is null)
            _flows?.ForgetProcess(processId);
        else if (process.IdFreeSince is { } freeSince)
            _flows?.ForgetProcess(processId, freeSince, process.IdFreeSinceTickMs);
        else
            _flows?.ForgetHeldProcess(processId);
        process?.Dispose();
        // Its id is free now: the next process to get it has its own token, read afresh.
        ProcessToken.Forget(processId);
    }

    /// <summary>Adds processes that exited a while ago to their program's total, so memory doesn't grow.</summary>
    private void FoldExited()
    {
        var cutoff = _utcNow() - ExitedKeptFor;
        lock (_exitedLock)
        {
            _exited.RemoveAll(exited =>
            {
                if (exited.ExitedAt > cutoff)
                    return false;
                var info = exited.Info;
                var key = string.Join('\n', info.ProcessName, info.ProcessPath,
                    string.Join(',', info.Services ?? []), info.Head?.Name, info.Head?.Path);
                if (!_retired.TryGetValue(key, out var total))
                {
                    _retired[key] = total = new ProcessTrafficInfo
                    {
                        ProcessName = info.ProcessName,
                        ProcessPath = info.ProcessPath,
                        Services = info.Services,
                        ServiceName = info.ServiceName,
                        IsProtected = info.IsProtected,
                        NetworkingServices = info.NetworkingServices,
                        StartedBy = info.StartedBy,
                        Head = info.Head,
                        FirstSeenAt = info.FirstSeenAt
                    };
                }
                total.AddBytesReceived(info.TotalBytesReceived, info.LocalBytesReceived);
                total.AddBytesSent(info.TotalBytesSent, info.LocalBytesSent);
                total.BytesBeforeHead += info.BytesBeforeHead;
                total.LocalBytesBeforeHead += info.LocalBytesBeforeHead;
                total.RepeatedLocalBytes += info.RepeatedLocalBytes;
                total.LastActivityAt = info.LastActivityAt;
                return true;
            });
        }
    }

    /// <param name="Since">
    /// From when the process held must have had the ID, as of the last check, by the clock and by
    /// the tick count when that's known.
    /// </param>
    /// <param name="HeldAt">When it was held, or last tried when it couldn't be.</param>
    private sealed record Held(ProcessTrafficInfo Info, IHeldProcess Process, Moment Since, DateTime HeldAt);

    /// <summary>The speeds from the last closed window. Reading it changes nothing.</summary>
    public TrafficSnapshot TakeSnapshot()
    {
        long totalDown = 0, totalUp = 0, internetDown = 0, internetUp = 0;
        var processes = new List<ProcessTrafficInfo>();

        foreach (var (pid, info) in _processes)
        {
            long down = info.CurrentDownloadBytesPerSecond;
            long up = info.CurrentUploadBytesPerSecond;
            processes.Add(Copy(info, down, up));
            if (_counters.TryGetValue(pid, out var counter))
            {
                // Never past the whole: a packet can be counted, or a window closed, between two reads.
                down -= Math.Min(down, Volatile.Read(ref counter.RepeatedDownloadRate));
                up -= Math.Min(up, Volatile.Read(ref counter.RepeatedUploadRate));
                internetDown += Math.Min(down, Volatile.Read(ref counter.InternetDownloadRate));
                internetUp += Math.Min(up, Volatile.Read(ref counter.InternetUploadRate));
            }
            totalDown += down;
            totalUp += up;
        }

        return new TrafficSnapshot
        {
            Processes = processes,
            TotalDownloadBytesPerSecond = totalDown,
            TotalUploadBytesPerSecond = totalUp,
            InternetDownloadBytesPerSecond = internetDown,
            InternetUploadBytesPerSecond = internetUp
        };
    }

    /// <summary>
    /// The raw byte deltas each process moved since the previous call, for the usage history.
    /// Only the history recorder calls this.
    /// </summary>
    public TrafficUsageDelta TakeUsage()
    {
        lock (_usageLock)
        {
            long totalDown = 0, totalUp = 0;
            var processes = new List<ProcessUsageDelta>();
            var seen = new HashSet<ProcessTrafficInfo>(ReferenceEqualityComparer.Instance);

            // Processes that exited lately too: what they moved before exiting is still new here.
            List<ProcessTrafficInfo> counted;
            lock (_exitedLock)
            {
                counted = [.. _processes.Values];
                foreach (var (info, _) in _exited)
                    counted.Add(info);
            }

            foreach (var info in counted)
            {
                seen.Add(info);
                long received = info.TotalBytesReceived;
                long sent = info.TotalBytesSent;
                var mark = _usageMarks.GetValueOrDefault(info);
                long down = received >= mark.Received ? received - mark.Received : received;
                long up = sent >= mark.Sent ? sent - mark.Sent : sent;
                // Read after the totals, so a packet counted in between waits for the next take.
                long localDown = Math.Min(down, info.LocalBytesReceived - mark.LocalReceived);
                long localUp = Math.Min(up, info.LocalBytesSent - mark.LocalSent);
                long repeatedDown = Math.Min(down - localDown, info.RepeatedBytesReceived - mark.RepeatedReceived);
                long repeatedUp = Math.Min(up - localUp, info.RepeatedBytesSent - mark.RepeatedSent);
                _usageMarks[info] = (received, sent, mark.LocalReceived + localDown, mark.LocalSent + localUp,
                    mark.RepeatedReceived + repeatedDown, mark.RepeatedSent + repeatedUp);
                totalDown += down - repeatedDown;
                totalUp += up - repeatedUp;
                processes.Add(new ProcessUsageDelta(info.ProcessId, info.ProcessName, down, up, localDown, localUp,
                    repeatedDown, repeatedUp));
            }

            foreach (var info in _usageMarks.Keys.Where(info => !seen.Contains(info)).ToList())
                _usageMarks.Remove(info);

            var line = TakeLineSpeed();
            return new TrafficUsageDelta
            {
                Processes = processes,
                TotalBytesReceived = totalDown,
                TotalBytesSent = totalUp,
                LineDownloadBytesPerSecond = line.Down,
                LineUploadBytesPerSecond = line.Up
            };
        }
    }

    /// <summary>
    /// A copy, so consumers never see concurrent changes to LastActivityAt, ProcessPath and the rest.
    /// </summary>
    private static ProcessTrafficInfo Copy(ProcessTrafficInfo info, long down, long up) => new()
    {
        ProcessId = info.ProcessId,
        ProcessName = info.ProcessName,
        ProcessPath = info.ProcessPath,
        ServiceName = info.ServiceName,
        Services = info.Services,
        IsProtected = info.IsProtected,
        NetworkingServices = info.NetworkingServices,
        AppxPackage = info.AppxPackage,
        StartedBy = info.StartedBy,
        CurrentDownloadBytesPerSecond = down,
        CurrentUploadBytesPerSecond = up,
        TotalBytesReceived = info.TotalBytesReceived,
        TotalBytesSent = info.TotalBytesSent,
        LocalBytesReceived = info.LocalBytesReceived,
        LocalBytesSent = info.LocalBytesSent,
        DownloadLimitBytesPerSecond = info.DownloadLimitBytesPerSecond,
        UploadLimitBytesPerSecond = info.UploadLimitBytesPerSecond,
        HasOwnLimit = info.HasOwnLimit,
        DownloadOverLimitBytesPerSecond = info.DownloadOverLimitBytesPerSecond,
        UploadOverLimitBytesPerSecond = info.UploadOverLimitBytesPerSecond,
        IsBlocked = info.IsBlocked,
        TrafficPriority = info.TrafficPriority,
        SkipsPcLimit = info.SkipsPcLimit,
        ActiveConnectionCount = info.ActiveConnectionCount,
        FirstSeenAt = info.FirstSeenAt,
        LastActivityAt = info.LastActivityAt
    };

    private void OnSnapshotTick(object? state)
    {
        SampleRates();
        OnSnapshot?.Invoke(TakeSnapshot());
    }

    public void Dispose()
    {
        _snapshotTimer.Dispose();
        lock (_sampleLock)
        {
            _disposed = true;
            foreach (var held in _held.Values)
                held.Process.Dispose();
            _held.Clear();
        }
        GC.SuppressFinalize(this);
    }

    private class TrafficCounter
    {
        public long DownloadBytes;
        public long UploadBytes;

        /// <summary>The internet's part of the two above, and its speed in the last closed window.</summary>
        public long InternetDownloadBytes;
        public long InternetUploadBytes;
        public long InternetDownloadRate;
        public long InternetUploadRate;

        /// <summary>The part that counts for the PC elsewhere, on a VPN's other side. It's not in the internet's.</summary>
        public long RepeatedDownloadBytes;
        public long RepeatedUploadBytes;
        public long RepeatedDownloadRate;
        public long RepeatedUploadRate;
    }
}
