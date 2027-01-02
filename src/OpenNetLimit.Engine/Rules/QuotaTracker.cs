using System.Collections.Concurrent;
using System.Diagnostics;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Rules;

public class QuotaTracker
{
    /// <summary>
    /// One state per rule. Keyed by process name, two rules on the same app shared a state and
    /// overwrote each other's limit, and a rule edited to another app carried its used-up state over.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, QuotaState> _quotas = new();

    /// <summary>
    /// States of rules removed lately, so a rule put back (the Rules tab's undo, or an export
    /// imported again) carries on with what it had used instead of starting over at zero.
    /// Only read and written under <see cref="_updateLock"/>.
    /// </summary>
    private readonly Dictionary<Guid, QuotaState> _removed = [];
    private const int MaxRemoved = 256;

    private readonly IRuleEngine _ruleEngine;
    private readonly ITrafficMonitor _trafficMonitor;
    private readonly Func<string, string?>? _publisherResolver;

    /// <summary>
    /// Who last signed each program a cap on a publisher counts. An app that updates into a new
    /// folder deletes the old one, whose file can't be checked anymore, and what it had used
    /// would drop out of the cap. Only read and written under <see cref="_updateLock"/>.
    /// </summary>
    private readonly Dictionary<string, string> _lastPublisher = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Serializes <see cref="Update"/> and <see cref="ResetEndedPeriods"/>. A rule edit updates quotas
    /// while the quota timer may be doing the same; without this the timer could finish last with
    /// the rules it read before the edit and put the old app's used-up state back.
    /// </summary>
    private readonly object _updateLock = new();

    /// <summary>
    /// Whether an update has run. Rules present at the first update count the traffic since the
    /// service started; a rule added or pointed at another app later counts from that update on.
    /// </summary>
    private bool _started;

    /// <summary>
    /// What the programs a rule covers used since midnight on a day in the rule's own hours, from
    /// the saved traffic history, or null when the history can't say. It may count more than the
    /// rule does.
    /// </summary>
    public Func<BandwidthRule, DateOnly, long?>? UsedSince { get; set; }

    private readonly Func<long> _nowMs;

    /// <summary>The local time, which says when a quota's day, week or month started.</summary>
    private readonly Func<DateTime> _localNow;

    /// <summary>
    /// The tick count that tells a clock someone set from time that passed, or null to trust the
    /// clock. A clock set a month ahead ended the period and started one dated in the future,
    /// which then lasted until the real date caught up with it.
    /// </summary>
    private readonly Func<long>? _clockCheckMs;

    /// <summary>How far the clock may move from the tick count between two period checks.</summary>
    internal static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(10);

    /// <summary>The clock (UTC) and the tick count at the last period check. Only under <see cref="_updateLock"/>.</summary>
    private (DateTime Utc, long TickMs)? _lastPeriodCheck;

    /// <summary>Whether the last period check found the clock set. Only under <see cref="_updateLock"/>.</summary>
    private bool _clockWasSet;

    /// <summary>
    /// Quota states saved before the service restarted, waiting for the first update.
    /// Only read and written under <see cref="_updateLock"/>.
    /// </summary>
    private readonly Dictionary<Guid, SavedQuota> _saved = [];

    /// <summary>
    /// Saved quotas whose rule wasn't there at all at the first update, as when rules.json didn't
    /// load. They're saved again until their period ends or their rule turns up, so fixing the
    /// rules and restarting gets them back. Only read and written under <see cref="_updateLock"/>.
    /// </summary>
    private readonly Dictionary<Guid, SavedQuota> _unclaimed = [];

    /// <summary>
    /// When the last update ran, by the tick count, or null when the next check is due at once.
    /// Only read and written under <see cref="_updateLock"/>.
    /// </summary>
    private long? _lastUpdateMs;

    /// <summary>
    /// Whether a Block or Throttle quota still had traffic left at the last update, or a quota's
    /// rule has hours. One can run out between two checks, and everything it lets through until
    /// the next is past its cap. What moves between a rule's hours beginning or ending and the
    /// next check counts on the wrong side of them.
    /// Only read and written under <see cref="_updateLock"/>.
    /// </summary>
    private bool _checkOften;

    /// <summary>How often <see cref="UpdateIfDue"/> checks while a Block or Throttle quota has traffic left, or a rule has hours.</summary>
    internal static readonly TimeSpan CheckEveryNearACap = TimeSpan.FromSeconds(1);

    /// <summary>How often it checks otherwise, for warnings and usage on the Rules tab.</summary>
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    public event Action<string, QuotaState>? OnQuotaWarning;
    public event Action<string, QuotaState>? OnQuotaExceeded;

    public QuotaTracker(IRuleEngine ruleEngine, ITrafficMonitor trafficMonitor, Func<string, string?>? publisherResolver = null)
        : this(ruleEngine, trafficMonitor, () => Environment.TickCount64, () => DateTime.Now, publisherResolver,
            clockCheckMs: () => Environment.TickCount64)
    {
    }

    internal QuotaTracker(IRuleEngine ruleEngine, ITrafficMonitor trafficMonitor, Func<long> nowMs)
        : this(ruleEngine, trafficMonitor, nowMs, () => DateTime.Now, null)
    {
    }

    /// <param name="clockCheckMs">The tick count that tells a clock someone set from time that passed; null trusts the clock.</param>
    internal QuotaTracker(IRuleEngine ruleEngine, ITrafficMonitor trafficMonitor, Func<long> nowMs, Func<DateTime> localNow,
        Func<string, string?>? publisherResolver = null, Func<long>? clockCheckMs = null)
    {
        _ruleEngine = ruleEngine;
        _trafficMonitor = trafficMonitor;
        _nowMs = nowMs;
        _localNow = localNow;
        _publisherResolver = publisherResolver;
        _clockCheckMs = clockCheckMs;
    }

    /// <summary>
    /// Takes the quota states saved before the service restarted. The first update carries each
    /// one on for its rule, when the rule still counts the same apps over the same period and that
    /// period hasn't ended. Any other quota counts from the restart, and one whose rule is missing
    /// altogether is saved again until its period ends. Ignored once an update has run.
    /// </summary>
    public void Restore(IEnumerable<SavedQuota?> saved)
    {
        lock (_updateLock)
        {
            if (_started)
                return;
            foreach (var quota in saved)
            {
                if (quota is not null)
                    _saved[quota.RuleId] = quota;
            }
        }
    }

    /// <summary>What each quota has used in its period, for <see cref="Restore"/> after a restart.</summary>
    public IReadOnlyList<SavedQuota> SaveStates()
    {
        var result = new List<SavedQuota>();
        lock (_updateLock)
        {
            var today = Today();
            foreach (var ended in _unclaimed.Values.Where(q => HasEnded(q.Period, q.ResetDay, q.PeriodStart, today)).ToList())
                _unclaimed.Remove(ended.RuleId);
            result.AddRange(_unclaimed.Values);
        }
        foreach (var state in _quotas.Values)
        {
            lock (state)
            {
                result.Add(new SavedQuota
                {
                    RuleId = state.RuleId,
                    ProcessName = state.ProcessName,
                    ProcessPath = state.ProcessPath,
                    ServiceName = state.ServiceName,
                    PublisherFilter = state.PublisherFilter,
                    Period = state.Period,
                    PeriodStart = state.PeriodStart,
                    ResetDay = state.ResetDay,
                    CountingSince = state.CountingSince,
                    UsedBytes = state.UsedBytes,
                    IsExceeded = state.IsExceeded,
                    UsedUpAtLimitBytes = state.UsedUpAtLimitBytes,
                    WarningNotified = state.WarningNotified,
                    ExceededNotified = state.ExceededNotified
                });
            }
        }
        result.Sort((a, b) => a.RuleId.CompareTo(b.RuleId));
        return result;
    }

    private DateOnly Today() => DateOnly.FromDateTime(_localNow());

    /// <summary>
    /// Whether the period that began on <paramref name="start"/> is over: a later one has begun.
    /// Never when the clock went back.
    /// </summary>
    private static bool HasEnded(QuotaPeriod period, int resetDay, DateOnly start, DateOnly today) =>
        QuotaConfig.PeriodStartOn(period, resetDay, today) > start;

    /// <summary>
    /// Runs <see cref="Update"/> when it's due: every second while a Block or Throttle quota has
    /// traffic left, so a fast download can't run far past it, or a quota's rule has hours, and
    /// every 30 seconds otherwise.
    /// Returns whether it ran.
    /// </summary>
    public bool UpdateIfDue()
    {
        lock (_updateLock)
        {
            var every = _checkOften ? CheckEveryNearACap : CheckEvery;
            if (_lastUpdateMs is { } last && _nowMs() - last < (long)every.TotalMilliseconds)
                return false;
        }
        Update();
        return true;
    }

    public void Update()
    {
        var notifications = new List<(Action<string, QuotaState>? Event, string Name, QuotaState State)>();
        lock (_updateLock)
        {
            UpdateLocked(notifications);
        }
        foreach (var (handler, name, state) in notifications)
            Notify(handler, name, state);
    }

    /// <summary>
    /// Calls each subscriber on its own. One that throws would otherwise silence the rest, and
    /// the alert can't fire again: it's already marked as sent.
    /// </summary>
    private static void Notify(Action<string, QuotaState>? handler, string name, QuotaState state)
    {
        if (handler is null)
            return;
        foreach (var subscriber in handler.GetInvocationList().Cast<Action<string, QuotaState>>())
        {
            try
            {
                subscriber(name, state);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"A quota alert handler for {name} failed: {ex}");
            }
        }
    }

    private void UpdateLocked(List<(Action<string, QuotaState>? Event, string Name, QuotaState State)> notifications)
    {
        var allRules = _ruleEngine.GetAllRules(out var quotaStops);
        var network = _ruleEngine.Network;
        var activeProfile = _ruleEngine.ActiveProfile;
        var rules = QuotaRules(allRules);
        var processes = _trafficMonitor.GetUsageTotals();
        var today = Today();
        var now = _localNow().ToUniversalTime();
        bool firstUpdate = !_started;
        _started = true;

        _lastUpdateMs = _nowMs();
        _checkOften = false;

        var live = rules.Select(r => r.Id).ToHashSet();
        var existing = allRules.Select(r => r.Id).ToHashSet();
        foreach (var ruleId in _quotas.Keys)
        {
            // Only a deleted rule's use is kept for it coming back. Turning a cap, or its rule,
            // off and on again starts it over, which is how a used-up cap gets reset by hand.
            if (!live.Contains(ruleId) && _quotas.TryRemove(ruleId, out var gone) && !existing.Contains(ruleId))
            {
                if (_removed.Count >= MaxRemoved)
                    _removed.Clear();
                _removed[ruleId] = gone;
            }
        }
        // A deleted rule back in the list with its cap not counting (off, or no cap) was in effect
        // turned off, so turning it on later starts its cap over too.
        foreach (var id in _removed.Keys.Where(id => existing.Contains(id) && !live.Contains(id)).ToList())
            _removed.Remove(id);

        foreach (var rule in rules)
        {
            long stops = quotaStops.GetValueOrDefault(rule.Id);

            if (!_quotas.ContainsKey(rule.Id) && _removed.Remove(rule.Id, out var kept) && kept.IsFor(rule) && kept.Stops == stops)
                _quotas[rule.Id] = kept;

            // A rule added later, pointed at a different app, or turned off and on again since
            // the last update (two clients can do both before one runs) counts from now. The
            // app's earlier traffic can't be split by quota period, so it isn't charged.
            // At the first update, a quota saved before the restart carries on from what it had used.
            var state = _quotas.AddOrUpdate(rule.Id,
                _ => (firstUpdate ? Restored(rule, stops, today) : null) ?? NewState(rule, stops, today),
                (_, current) => current.IsFor(rule) && current.Stops == stops ? current : NewState(rule, stops, today));

            lock (state)
            {
                long totalBytes = UsageOf(rule, processes, rule.TrafficScope, state);
                if (!firstUpdate && state.TotalAtLastUpdate is null)
                    state.BaselineBytes = totalBytes;

                bool raisedPastUsedUp = rule.Quota!.LimitBytes > state.UsedUpAtLimitBytes;
                bool levelsChanged = rule.Quota.LimitBytes != state.LimitBytes
                    || rule.Quota.WarningPercent != state.WarningPercent;
                state.LimitBytes = rule.Quota.LimitBytes;
                // Moved to another side of the network, it keeps its use and counts the new side from here.
                if (state.Scope != rule.TrafficScope)
                {
                    long moved = totalBytes - UsageOf(rule, processes, state.Scope);
                    state.BaselineBytes += moved;
                    state.TotalAtLastUpdate += moved;
                    state.Scope = rule.TrafficScope;
                }
                totalBytes += state.CarriedBytes;
                // A cap counts only what the apps used while its rule applied: in its hours, on
                // its network, in its profile. The service updates quotas each time the network
                // changes and every second for a rule with hours, so the traffic since the last
                // update was used with the rule as it was then. While it didn't apply, that
                // traffic raises the baseline instead of counting.
                if (state.TotalAtLastUpdate is { } last && !state.AppliedAtLastUpdate && totalBytes > last)
                    state.BaselineBytes += totalBytes - last;
                state.TotalAtLastUpdate = totalBytes;
                state.AppliedAtLastUpdate = rule.StateAt(now, network, activeProfile) == RuleState.Applies;
                state.UsedBytes = totalBytes - state.BaselineBytes;
                // A quota moved to another period keeps its use, now as the new period's.
                bool startsLater = false;
                if (state.Period != rule.Quota.Period)
                    state.PeriodStart = rule.Quota.PeriodStartOn(today);
                else if (state.Period == QuotaPeriod.Monthly && state.ResetDay != rule.Quota.ResetDay)
                    startsLater = MoveToNewResetDay(state, rule, today);
                state.Period = rule.Quota.Period;
                state.ResetDay = rule.Quota.ResetDay;
                state.WarningPercent = rule.Quota.WarningPercent;
                state.Action = rule.Quota.OnExceeded;

                // Only a limit above the one the quota ran out at gives a used-up app its traffic
                // back. Usage can drop (an app's bytes stop counting when its path changes), so
                // being under a lower limit proves nothing, even one raised again since. A new
                // limit or warning level that leaves usage under the warning level warns again on
                // the way up. A new reset day that leaves out some of the use does the same: what
                // it ran out on was before the period began.
                if (state.IsExceeded)
                {
                    if ((raisedPastUsedUp || startsLater) && state.UsedBytes < state.LimitBytes)
                    {
                        state.IsExceeded = false;
                        state.ExceededNotified = false;
                        state.WarningNotified = false;
                    }
                }
                else if ((levelsChanged || startsLater) && state.PercentUsed < state.WarningPercent)
                {
                    state.WarningNotified = false;
                }

                // Each alert carries a copy taken here: the live state can change, or be reset,
                // before a handler (or a plugin on another thread) reads it.
                if (state.LimitBytes > 0 && state.UsedBytes >= state.LimitBytes && !state.ExceededNotified)
                {
                    state.IsExceeded = true;
                    state.UsedUpAtLimitBytes = state.LimitBytes;
                    state.ExceededNotified = true;
                    // A warning that it's nearly used up would only come after this one.
                    state.WarningNotified = true;
                    notifications.Add((OnQuotaExceeded, DisplayName(rule), CopyState(state)));
                }
                else if (state.PercentUsed >= rule.Quota.WarningPercent && !state.WarningNotified)
                {
                    state.WarningNotified = true;
                    notifications.Add((OnQuotaWarning, DisplayName(rule), CopyState(state)));
                }

                if ((!state.IsExceeded && state.Action != QuotaAction.WarnOnly) || rule.Schedule is not null)
                    _checkOften = true;
            }
        }

        // Programs the monitor let go of have no traffic left to count.
        if (_lastPublisher.Count > 0)
        {
            var listed = processes.Select(p => p.ProcessPath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in _lastPublisher.Keys.Where(path => !listed.Contains(path)).ToList())
                _lastPublisher.Remove(path);
        }

        // A quota whose rule doesn't count at the first update, like one turned off, starts over.
        // One whose rule isn't there at all is kept for the rule coming back at a restart. Added
        // back while the service runs, the rule counts from then, like any rule added later.
        if (firstUpdate)
        {
            foreach (var saved in _saved.Values)
                _unclaimed[saved.RuleId] = saved;
            _saved.Clear();
        }
        foreach (var id in _unclaimed.Keys.Where(existing.Contains).ToList())
            _unclaimed.Remove(id);
    }

    /// <summary>
    /// Moves a monthly quota to the period its rule's new reset day puts <paramref name="today"/>
    /// in. It keeps its use. When the new period began later than the old one, what was used
    /// before it isn't part of it, and the traffic history says how much came after. Without the
    /// history it all stays. Returns whether some of the use was left out.
    /// </summary>
    private bool MoveToNewResetDay(QuotaState state, BandwidthRule rule, DateOnly today)
    {
        var start = rule.Quota!.PeriodStartOn(today);
        bool later = start > state.PeriodStart;
        state.PeriodStart = start;
        // The history doesn't say who started what, so with the programs it starts included it can't tell.
        if (!later || rule.IncludeChildren || UsedSince?.Invoke(rule, start) is not { } sinceStart || sinceStart >= state.UsedBytes)
            return false;
        state.BaselineBytes += state.UsedBytes - sinceStart;
        state.UsedBytes = sinceStart;
        return true;
    }

    /// <summary>
    /// The state <paramref name="rule"/>'s quota had before the service restarted, or null when
    /// none was saved, the rule now counts other apps or another period, or that period has ended.
    /// </summary>
    private QuotaState? Restored(BandwidthRule rule, long stops, DateOnly today)
    {
        if (!_saved.TryGetValue(rule.Id, out var saved) || saved.ProcessName is null || saved.UsedBytes < 0
            || saved.Period != rule.Quota!.Period)
            return null;
        var periodNow = QuotaConfig.PeriodStartOn(saved.Period, saved.ResetDay, today);
        if (saved.PeriodStart != periodNow && _clockCheckMs is null)
            return null;
        if (saved.PeriodStart < periodNow)
        {
            // Ended while the service was off, by a clock that may only be ahead, which no check
            // can tell yet. The new period starts as on any restart and keeps the old one's use
            // in case the clock goes back to it (see ResetEndedPeriods).
            var fresh = NewState(rule, stops, today);
            fresh.BeganOnASetClock = true;
            fresh.EndedAtRestart = saved;
            return fresh.IsFor(rule) ? fresh : null;
        }
        // Dated after today, the period is one a clock now behind was in: Linux keeps the hardware
        // clock in UTC, which Windows east of Greenwich reads as hours earlier until it syncs. A
        // running service ends no period on a clock set back, so the restart carries on with it too.

        // Its use so far goes below zero in the baseline, so it adds to what's counted from the restart.
        var state = new QuotaState
        {
            RuleId = rule.Id,
            ProcessName = saved.ProcessName,
            ProcessPath = saved.ProcessPath,
            ServiceName = saved.ServiceName,
            PublisherFilter = saved.PublisherFilter,
            BaselineBytes = -saved.UsedBytes,
            Scope = rule.TrafficScope,
            Period = saved.Period,
            PeriodStart = saved.PeriodStart,
            ResetDay = saved.ResetDay,
            CountingSince = saved.CountingSince,
            IsExceeded = saved.IsExceeded,
            UsedUpAtLimitBytes = saved.UsedUpAtLimitBytes,
            WarningNotified = saved.WarningNotified,
            ExceededNotified = saved.ExceededNotified,
            Stops = stops
        };
        return state.IsFor(rule) ? state : null;
    }

    /// <summary>The state of the first quota on <paramref name="processName"/>.</summary>
    public QuotaState? GetQuotaState(string processName)
    {
        var state = _quotas.Values.FirstOrDefault(s =>
            s.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
        if (state is null)
            return null;
        lock (state)
            return CopyState(state);
    }

    public QuotaState? GetQuotaState(Guid ruleId)
    {
        if (!_quotas.TryGetValue(ruleId, out var state))
            return null;
        lock (state)
            return CopyState(state);
    }

    /// <summary>
    /// Rules that are on, with a quota and something to match: a service, a process name, a
    /// path, or a name and a path. A rule that's off doesn't count, or it came back on already used up.
    /// </summary>
    private static List<BandwidthRule> QuotaRules(IReadOnlyList<BandwidthRule> rules) =>
        rules.Where(Counts).ToList();

    /// <summary>Whether the rule's quota counts: it's on, with a quota and something to match.</summary>
    internal static bool Counts(BandwidthRule rule) =>
        rule.Enabled && rule.Quota is not null
        && (rule.ServiceName is not null || rule.ProcessName is not null || rule.ProcessPath is not null);

    /// <summary>
    /// What the processes the rule covers sent and received on the side of the network
    /// <paramref name="scope"/> says. The rule's other connection filters (a port, an address, a
    /// domain) don't narrow it: traffic isn't counted by those. A service shares its svchost's
    /// traffic with whatever else runs in it, so a quota on one counts all of it. A program that
    /// follows the rule of the one that started it counts from when it did.
    /// </summary>
    private long UsageOf(BandwidthRule rule, IReadOnlyList<ProcessTrafficInfo> processes, TrafficScope scope,
        QuotaState? state = null)
    {
        Dictionary<(uint, DateTime), long>? helpers = null;
        long total = 0, carried = 0;
        foreach (var p in processes)
        {
            var head = p.Head;
            if (!rule.Covers(p.ProcessName, p.ProcessPath, p.Services, head, PublisherOf))
            {
                // Only carry a helper we can still see. The monitor folds exited helpers into totals we already count.
                if (state?.Helpers is { } previous && previous.TryGetValue((p.ProcessId, p.FirstSeenAt), out var used))
                    carried += used;
                continue;
            }
            long bytes = scope switch
            {
                TrafficScope.Local => LocalOf(p),
                TrafficScope.Internet => AllOf(p) - LocalOf(p),
                _ => AllOf(p)
            };
            total = checked(total + bytes);
            if (state is not null && head is not null && rule.IncludeChildren
                && !rule.MatchesProcess(p.ProcessName, p.ProcessPath, p.Services, PublisherOf))
                (helpers ??= [])[(p.ProcessId, p.FirstSeenAt)] = bytes;
        }
        if (state is not null)
        {
            state.CarriedBytes += carried;
            state.Helpers = helpers;
        }
        return total;

        static long AllOf(ProcessTrafficInfo p) => p.TotalBytesReceived + p.TotalBytesSent - p.BytesBeforeHead;
        static long LocalOf(ProcessTrafficInfo p) =>
            p.LocalBytesReceived + p.LocalBytesSent + p.RepeatedLocalBytes - p.LocalBytesBeforeHead;
    }

    /// <summary>Who signed the program, or who last had when its file can't be checked now.</summary>
    private string? PublisherOf(string path)
    {
        if ((_publisherResolver ?? _ruleEngine.PublisherResolver)?.Invoke(path) is { } publisher)
            return _lastPublisher[path] = publisher;
        return _lastPublisher.GetValueOrDefault(path);
    }

    private static string DisplayName(BandwidthRule rule) =>
        rule.ServiceName ?? rule.ProcessName ?? rule.ProcessPath ?? string.Empty;

    private QuotaState NewState(BandwidthRule rule, long stops, DateOnly today) => new()
    {
        RuleId = rule.Id,
        ProcessName = DisplayName(rule),
        ProcessPath = rule.ProcessPath,
        ServiceName = rule.ServiceName,
        PublisherFilter = rule.PublisherFilter,
        Scope = rule.TrafficScope,
        Period = rule.Quota!.Period,
        PeriodStart = rule.Quota.PeriodStartOn(today),
        ResetDay = rule.Quota.ResetDay,
        CountingSince = _localNow(),
        Stops = stops
    };

    public IReadOnlyList<QuotaState> GetAllQuotaStates()
    {
        var result = new List<QuotaState>();
        foreach (var state in _quotas.Values)
        {
            lock (state)
                result.Add(CopyState(state));
        }
        return result;
    }

    /// <summary>
    /// The ids of the rules whose quota is used up. A state only counts for the apps it was measured
    /// on. A rule just pointed at another app keeps the old app's used-up state until the next update
    /// replaces it, and going by it in between (a schedule tick, or an update that failed) would
    /// block the new app.
    /// </summary>
    public IReadOnlySet<Guid> UsedUpCaps(IReadOnlyList<BandwidthRule> rules)
    {
        var usedUp = new HashSet<Guid>();
        foreach (var rule in rules)
        {
            if (!_quotas.TryGetValue(rule.Id, out var state))
                continue;
            lock (state)
            {
                if (state.IsExceeded && state.IsFor(rule))
                    usedUp.Add(rule.Id);
            }
        }
        return usedUp;
    }

    /// <summary>
    /// Whether the cap lasts its period at the pace so far, and when it runs out if not. Both null
    /// until it has counted for a fifth of the period, since a busy first day says little about a
    /// month, and once it's used up.
    /// </summary>
    private (bool? WillLast, DateTime? RunsOutAt) Forecast(QuotaState s)
    {
        var start = s.PeriodStart.ToDateTime(TimeOnly.MinValue);
        var end = QuotaConfig.NextPeriodStart(s.Period, s.ResetDay, s.PeriodStart).ToDateTime(TimeOnly.MinValue);
        // A rule added halfway through counts from then, so its use covers only the time since.
        var since = s.CountingSince > start ? s.CountingSince : start;
        var counted = _localNow() - since;
        if (s.IsExceeded || s.LimitBytes <= 0 || counted < (end - start) / 5)
            return (null, null);
        if (s.UsedBytes * ((end - since) / counted) <= s.LimitBytes)
            return (true, null);
        return (false, (since + counted * ((double)s.LimitBytes / s.UsedBytes)).ToUniversalTime());
    }

    private QuotaState CopyState(QuotaState s)
    {
        var (willLast, runsOutAt) = Forecast(s);
        return new()
        {
            RuleId = s.RuleId,
            ProcessName = s.ProcessName,
            ProcessPath = s.ProcessPath,
            ServiceName = s.ServiceName,
            PublisherFilter = s.PublisherFilter,
            LimitBytes = s.LimitBytes,
            UsedBytes = s.UsedBytes,
            BaselineBytes = s.BaselineBytes,
            Period = s.Period,
            Action = s.Action,
            WarningPercent = s.WarningPercent,
            IsExceeded = s.IsExceeded,
            WarningNotified = s.WarningNotified,
            ExceededNotified = s.ExceededNotified,
            WillLast = willLast,
            RunsOutAt = runsOutAt
        };
    }

    /// <summary>
    /// Starts over every quota whose own period has ended, however late the check comes (the PC
    /// slept through the day it started over on). Returns how many did. A clock set back ends none.
    /// A clock set since the last check, by more than the tick count says passed, ends none until
    /// the check after agrees, so a moment's wrong clock costs nobody their use. A period started
    /// once a set clock was agreed on, and dated after what the clock says now, goes back to the
    /// period the clock is in, keeping its use: it began under a clock that was ahead.
    /// </summary>
    public int ResetEndedPeriods()
    {
        lock (_updateLock)
        {
            var today = Today();
            if (_clockCheckMs is { } tickMs)
            {
                var check = (Utc: _localNow().ToUniversalTime(), TickMs: tickMs());
                var last = _lastPeriodCheck;
                _lastPeriodCheck = check;
                if (last is { } previous && Math.Abs((check.Utc - previous.Utc).TotalMilliseconds
                        - (check.TickMs - previous.TickMs)) > ClockSlack.TotalMilliseconds)
                {
                    _clockWasSet = true;
                    return 0;
                }
                foreach (var state in _quotas.Values)
                {
                    lock (state)
                    {
                        var current = QuotaConfig.PeriodStartOn(state.Period, state.ResetDay, today);
                        if (state.BeganOnASetClock && state.PeriodStart > current)
                        {
                            // A period a restart ended gets its use back.
                            if (state.EndedAtRestart is { } before && before.PeriodStart == current)
                            {
                                state.BaselineBytes -= before.UsedBytes;
                                state.UsedBytes += before.UsedBytes;
                                state.CountingSince = before.CountingSince;
                                if (before.IsExceeded && !state.IsExceeded)
                                {
                                    state.IsExceeded = true;
                                    state.UsedUpAtLimitBytes = before.UsedUpAtLimitBytes;
                                }
                                state.WarningNotified |= before.WarningNotified;
                                state.ExceededNotified |= before.ExceededNotified;
                            }
                            state.PeriodStart = current;
                            state.BeganOnASetClock = false;
                            state.EndedAtRestart = null;
                        }
                    }
                }
            }
            bool onASetClock = _clockWasSet;
            _clockWasSet = false;
            bool Ended(QuotaState state) => HasEnded(state.Period, state.ResetDay, state.PeriodStart, today);

            // A removed rule's use belongs to the period that just ended. Put back later, it
            // counts from then, like any new rule.
            foreach (var id in _removed.Where(p => Ended(p.Value)).Select(p => p.Key).ToList())
                _removed.Remove(id);

            var ended = _quotas.Values.Where(Ended).ToList();
            if (ended.Count == 0)
                return 0;

            // Quotas that ran out have their traffic back, so the next check is due at once.
            _lastUpdateMs = null;
            var processes = _trafficMonitor.GetUsageTotals();
            var rules = _ruleEngine.GetAllRules();
            foreach (var state in ended)
            {
                var rule = rules.FirstOrDefault(r => r.Id == state.RuleId);
                if (rule is null)
                {
                    // Its rule went after the last update. A baseline of 0 would charge the
                    // apps' whole history if the rule came back, so drop it instead.
                    _quotas.TryRemove(state.RuleId, out _);
                    continue;
                }
                lock (state)
                {
                    state.CarriedBytes = 0;
                    state.Helpers = null;
                    long currentTotal = UsageOf(rule, processes, rule.TrafficScope, state);
                    state.Scope = rule.TrafficScope;
                    state.BaselineBytes = currentTotal;
                    state.TotalAtLastUpdate = currentTotal;
                    state.PeriodStart = QuotaConfig.PeriodStartOn(state.Period, state.ResetDay, today);
                    state.BeganOnASetClock = onASetClock;
                    state.EndedAtRestart = null;
                    state.UsedBytes = 0;
                    state.IsExceeded = false;
                    state.WarningNotified = false;
                    state.ExceededNotified = false;
                }
            }
            return ended.Count;
        }
    }
}

public class QuotaState
{
    public Guid RuleId { get; set; }

    /// <summary>The rule's service, else its process name, else its path.</summary>
    public string ProcessName { get; set; } = string.Empty;
    public string? ProcessPath { get; set; }

    /// <summary>The service the rule is on, when it's on one.</summary>
    public string? ServiceName { get; set; }
    public string? PublisherFilter { get; set; }
    public long LimitBytes { get; set; }
    public long UsedBytes { get; set; }
    public long BaselineBytes { get; set; }
    public QuotaPeriod Period { get; set; }
    public QuotaAction Action { get; set; }
    public int WarningPercent { get; set; }
    public bool IsExceeded { get; set; }
    public bool WarningNotified { get; set; }
    public bool ExceededNotified { get; set; }

    /// <summary>Whether the cap lasts the period at the pace so far. Null while it's too early to say, or once it's used up.</summary>
    public bool? WillLast { get; set; }

    /// <summary>When it runs out at the pace so far, in UTC, if it won't last.</summary>
    public DateTime? RunsOutAt { get; set; }

    /// <summary>When this count began, in local time. A new period goes on from its own start.</summary>
    internal DateTime CountingSince { get; set; }

    /// <summary>The limit in force when the quota was used up. Only a higher limit lifts it.</summary>
    internal long UsedUpAtLimitBytes { get; set; }

    /// <summary>How many times the rule had been turned off when this count started.</summary>
    internal long Stops { get; set; }

    /// <summary>The first day of the period this use belongs to.</summary>
    internal DateOnly PeriodStart { get; set; }

    /// <summary>The day of the month <see cref="PeriodStart"/> was worked out from, for a monthly quota.</summary>
    internal int ResetDay { get; set; } = 1;

    /// <summary>What the apps had sent and received at the last update, or null before the first.</summary>
    internal long? TotalAtLastUpdate { get; set; }

    /// <summary>Whether this period began at the first check that agreed with a clock someone had set.</summary>
    internal bool BeganOnASetClock { get; set; }

    /// <summary>The saved period a restart found ended, kept until the clock is checked.</summary>
    internal SavedQuota? EndedAtRestart { get; set; }

    /// <summary>What helpers used before they stopped following this rule.</summary>
    internal long CarriedBytes { get; set; }

    /// <summary>What each process counted only through its starter had used at the last update.</summary>
    internal Dictionary<(uint ProcessId, DateTime FirstSeenAt), long>? Helpers { get; set; }

    /// <summary>The side of the network the use was counted on, as of the last update.</summary>
    internal TrafficScope Scope { get; set; }

    /// <summary>
    /// Whether the rule applied at the last update, so the traffic from then to the next update
    /// counts. Always true for a rule with no hours, network or profile of its own.
    /// </summary>
    internal bool AppliedAtLastUpdate { get; set; }
    public int PercentUsed
    {
        get
        {
            if (LimitBytes <= 0 || UsedBytes <= 0)
                return 0;
            Int128 pct = ((Int128)UsedBytes * 100) / LimitBytes;
            return pct >= int.MaxValue ? int.MaxValue : (int)pct;
        }
    }

    /// <summary>Whether this state still counts the apps <paramref name="rule"/> matches.</summary>
    internal bool IsFor(BandwidthRule rule) =>
        ProcessName.Equals(rule.ServiceName ?? rule.ProcessName ?? rule.ProcessPath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ProcessPath, rule.ProcessPath, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ServiceName, rule.ServiceName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(PublisherFilter, rule.PublisherFilter, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A quota's use in its period, kept in <c>quotas.json</c> across a restart of the service.</summary>
public sealed record SavedQuota
{
    public Guid RuleId { get; init; }

    /// <summary>The rule's service, else its process name, else its path, as in <see cref="QuotaState"/>.</summary>
    public string? ProcessName { get; init; }
    public string? ProcessPath { get; init; }
    public string? ServiceName { get; init; }
    public string? PublisherFilter { get; init; }
    public QuotaPeriod Period { get; init; }

    /// <summary>The first day of the period <see cref="UsedBytes"/> was used in.</summary>
    public DateOnly PeriodStart { get; init; }

    /// <summary>The rule's reset day then. A file from before there was one has none, which is the 1st.</summary>
    public int ResetDay { get; init; } = 1;

    /// <summary>When the count began, in local time. A file from before this was saved has none, which reads as the period's start.</summary>
    public DateTime CountingSince { get; init; }
    public long UsedBytes { get; init; }
    public bool IsExceeded { get; init; }

    /// <summary>The limit in force when the quota was used up. Only a higher limit lifts it.</summary>
    public long UsedUpAtLimitBytes { get; init; }
    public bool WarningNotified { get; init; }
    public bool ExceededNotified { get; init; }
}
