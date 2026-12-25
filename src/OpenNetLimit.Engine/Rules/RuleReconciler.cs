using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Engine.Rules;

public class RuleReconciler
{
    private readonly IRuleEngine _ruleEngine;
    private readonly IRateLimiter _rateLimiter;
    private readonly IFlowTracker _flowTracker;
    private readonly QuotaTracker? _quotaTracker;
    private readonly IServiceHosts? _serviceHosts;
    private readonly IProcessFamilies? _families;
    private readonly Func<uint, TokenCheck>? _tokenCheck;
    private readonly object _lock = new();

    /// <summary>
    /// An active rule names a service, as of the last reconcile. A demand-start service (BITS,
    /// DoSvc) can start inside a svchost already read, and a networking service can leave one, and
    /// on the 30-second background read the rule waited that long to apply. A blocked service's
    /// svchost is dropped per packet and never limited here, so it needs the refresh too.
    /// </summary>
    private bool _serviceRuled;

    /// <summary>
    /// The process each limit set here was meant for. A limit outlives the process's open
    /// connections, so without this a removed or changed rule never reached an idle app, and an
    /// app that got a reused process id inherited whatever limit the old process had.
    /// </summary>
    private readonly Dictionary<uint, (string Name, string? Path)> _applied = new();

    /// <summary>Active rules whose quota is used up and blocks or throttles, as of the last reconcile.</summary>
    private IReadOnlyList<BandwidthRule> _usedUpQuotas = [];

    /// <summary>The active rules at the last reconcile, and whether each one's quota was used up.</summary>
    private HashSet<(Guid RuleId, bool QuotaUsedUp)> _inputs = [];

    /// <param name="serviceHosts">
    /// The services in each process, which service rules match on. Without it every svchost is
    /// treated as Windows' own and left alone.
    /// </param>
    /// <param name="isSystemToken">The older true/false/unknown token check. <paramref name="tokenCheck"/> wins when both are given.</param>
    /// <param name="tokenCheck">
    /// What the token of a process with a Windows name says, which tells a locked token apart
    /// from one that wasn't checked.
    /// </param>
    /// <param name="families">Which processes follow the rule of the one that started them. Without it, none does.</param>
    public RuleReconciler(IRuleEngine ruleEngine, IRateLimiter rateLimiter, IFlowTracker flowTracker,
        QuotaTracker? quotaTracker = null, IServiceHosts? serviceHosts = null, Func<uint, bool?>? isSystemToken = null,
        Func<uint, TokenCheck>? tokenCheck = null, IProcessFamilies? families = null)
    {
        _ruleEngine = ruleEngine;
        _rateLimiter = rateLimiter;
        _flowTracker = flowTracker;
        _quotaTracker = quotaTracker;
        _serviceHosts = serviceHosts;
        _families = families;
        _tokenCheck = tokenCheck
            ?? (isSystemToken is { } isSystem ? (uint processId) => ProcessToken.FromBool(isSystem(processId)) : null);
        _flowTracker.FlowRegistered += EnsureLimit;
        _flowTracker.ForgettingProcess += OnForgettingProcess;
    }

    private void OnForgettingProcess(uint processId, DateTime? identifiedBefore, long? identifiedBeforeTickMs)
    {
        // Unconditional forgets (held process exit or explicit ForgetProcess) evict exited-PID
        // tracking and buckets so long-running services do not leak state per dead process.
        if (identifiedBefore is not null)
            return;

        lock (_lock)
        {
            _rateLimiter.SetApp(processId, null);
            bool removed = _applied.Remove(processId);
            if (_rateLimiter.HasLimit(processId))
            {
                _rateLimiter.RemoveLimit(processId);
                removed = true;
            }
            if (removed)
                UpdateFastRefreshLocked();
        }
    }

    /// <summary>Raised after every pass, when which rules are in force can have changed.</summary>
    public event Action? Reconciled;

    public void Reconcile()
    {
        ReconcileLimits();
        Reconciled?.Invoke();
    }

    private void ReconcileLimits()
    {
        lock (_lock)
        {
            var rules = _ruleEngine.GetAllRules();
            var network = _ruleEngine.Network;
            var activeProfile = _ruleEngine.ActiveProfile;
            _usedUpQuotas = UsedUpQuotas(rules, network, activeProfile);
            _inputs = Inputs(rules, _usedUpQuotas, network, activeProfile);
            _serviceRuled = rules.Any(r => r.ServiceName is not null && r.IsActiveNow(network, activeProfile));
            SyncConnectionFilteredRuleLimits(rules, network, activeProfile);

            var connections = _flowTracker.GetActiveConnections();
            var connected = new HashSet<uint>();
            var processesWithLimits = new HashSet<uint>();

            foreach (var conn in connections)
            {
                connected.Add(conn.ProcessId);
                var found = PolicyFor(conn.ProcessId, conn.ProcessName, conn.ProcessPath);
                SetApp(conn.ProcessId, conn.ProcessName, conn.ProcessPath, found);
                if (found is { } policy)
                {
                    Apply(conn.ProcessId, conn.ProcessName, conn.ProcessPath, policy);
                    processesWithLimits.Add(conn.ProcessId);
                }
            }

            foreach (var processId in connected)
            {
                if (!processesWithLimits.Contains(processId) && _rateLimiter.HasLimit(processId))
                {
                    _rateLimiter.RemoveLimit(processId);
                    _applied.Remove(processId);
                }
            }

            foreach (var (processId, process) in _applied.ToList())
            {
                if (connected.Contains(processId))
                    continue;
                var found = PolicyFor(processId, process.Name, process.Path);
                // Now, since EnsureLimit leaves a process that has a limit alone when it connects again.
                SetApp(processId, process.Name, process.Path, found);
                if (found is { } policy)
                {
                    Enforce(processId, policy);
                }
                else
                {
                    _rateLimiter.RemoveLimit(processId);
                    _applied.Remove(processId);
                }
            }

            UpdateFastRefreshLocked();
        }
    }

    /// <summary>
    /// Runs after a rule is added, edited or removed. Quota state is brought up to date first,
    /// so a used-up quota that was pointed at another app or given a higher limit stops
    /// blocking with the edit instead of at the next quota update.
    /// </summary>
    public void ReconcileAfterRuleChange()
    {
        try
        {
            // Before the limits: the change can have given a program a rule of its own, or turned
            // on including the programs it starts.
            _families?.Refresh();
            _quotaTracker?.Update();
        }
        finally
        {
            Reconcile();
        }
    }

    /// <summary>
    /// Reconciles when a rule's schedule, active dates or network switched it on or off, or a
    /// quota ran out or was reset, since the last pass. Editing a rule reconciles on its own; these
    /// change with the clock, the traffic and the network, so the engine calls this on a timer.
    /// </summary>
    /// <returns>True when it reconciled.</returns>
    public bool ReconcileIfChanged()
    {
        lock (_lock)
        {
            var rules = _ruleEngine.GetAllRules();
            var network = _ruleEngine.Network;
            var activeProfile = _ruleEngine.ActiveProfile;
            if (Inputs(rules, UsedUpQuotas(rules, network, activeProfile), network, activeProfile).SetEquals(_inputs))
                return false;
            ReconcileLimits();
        }
        Reconciled?.Invoke();
        return true;
    }

    /// <summary>
    /// Applies the matching rule's limit when a process that has none opens a flow.
    /// <see cref="Reconcile"/> only runs when the rules change, so an app started (or restarted,
    /// or reconnecting after a reboot) after the last change was never limited. A limit already
    /// in place is left alone: it is either this rule's or a quota throttle, unless it was set
    /// for a different process that used to have this id.
    /// </summary>
    public void EnsureLimit(uint processId, string processName, string? processPath)
    {
        lock (_lock)
        {
            if (_rateLimiter.HasLimit(processId))
            {
                if (!_applied.TryGetValue(processId, out var holder) || IsSameProcess(holder, processName, processPath))
                    return;
                _rateLimiter.RemoveLimit(processId);
                _applied.Remove(processId);
            }
            var found = PolicyFor(processId, processName, processPath);
            SetApp(processId, processName, processPath, found);
            if (found is { } policy)
                Apply(processId, processName, processPath, policy);

            UpdateFastRefreshLocked();
        }
    }

    private void UpdateFastRefreshLocked()
    {
        if (_serviceHosts is null)
            return;
        // Windows' own svchost only: someone's program named svchost.exe elsewhere runs no services.
        bool fastRefresh = _serviceRuled;
        foreach (var (_, process) in _applied)
        {
            if (fastRefresh)
                break;
            fastRefresh = BandwidthRule.IsServiceHost(process.Name, process.Path);
        }
        _serviceHosts.SetFastRefresh(fastRefresh);
    }

    /// <summary>
    /// Says whose share of the whole-PC limit the process uses: its program's, or its own under a
    /// rule that limits each process. Each svchost has its own, since they run unrelated services,
    /// and so has each process of a program that runs other apps.
    /// </summary>
    private void SetApp(uint processId, string processName, string? processPath, Policy? policy) =>
        _rateLimiter.SetApp(processId, policy is { EachProcess: true } || BandwidthRule.IsServiceHost(processName, processPath)
            || HostPrograms.Contains(processName, processPath)
            ? null : ProgramOf(processName, processPath));

    /// <summary>What the processes of one program have in common, whatever the case it's written in.</summary>
    private static string ProgramOf(string processName, string? processPath) =>
        (processPath ?? processName).ToUpperInvariant();

    /// <summary>
    /// Whether each process gets what the rule sets to itself: the rule says so, or the program
    /// runs other apps, which have nothing to share it for.
    /// </summary>
    private static bool ForEachProcess(BandwidthRule rule, string processName, string? processPath) =>
        rule.LimitEachProcess || HostPrograms.Contains(processName, processPath);

    private void Apply(uint processId, string processName, string? processPath, Policy policy)
    {
        Enforce(processId, policy);
        _applied[processId] = (processName, processPath);
    }

    private void Enforce(uint processId, Policy policy)
    {
        if (policy.Drop)
        {
            _rateLimiter.Block(processId);
        }
        else
        {
            _rateLimiter.SetLimit(processId, policy.Download, policy.Upload, policy.SharedBy);
            _rateLimiter.SetPriority(processId, policy.Priority);
            _rateLimiter.SetSkipsPcLimit(processId, policy.SkipsPcLimit);
            _rateLimiter.SetQuotaThrottle(processId, policy.QuotaThrottle, policy.QuotaSharedBy);
        }
    }

    private static bool IsSameProcess((string Name, string? Path) holder, string processName, string? processPath) =>
        string.Equals(holder.Name, processName, StringComparison.OrdinalIgnoreCase)
        && (holder.Path is null || processPath is null || string.Equals(holder.Path, processPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What the process gets: a used-up quota that blocks wins, then the tighter of its limit
    /// rule and any used-up quota that throttles. Quotas stay in force until their period resets.
    /// Windows' own processes get nothing, a svchost with DNS, DHCP or the like in it included.
    /// </summary>
    private Policy? PolicyFor(uint processId, string processName, string? processPath)
    {
        var services = _serviceHosts?.Resolve(processId, processName);
        var tokenCheck = ProtectedProcesses.MayBeProtected(processName) && _tokenCheck is { } check
            ? check(processId)
            : TokenCheck.NotChecked;
        if (ProtectedProcesses.Of(processName, services, processPath, tokenCheck) != ProcessProtection.None)
            return null;
        var head = _families?.HeadOf(processId);
        var policy = RuleLimitFor(processName, processPath, services, head);
        var publisherResolver = _ruleEngine.PublisherResolver;
        foreach (var rule in _usedUpQuotas)
        {
            if (!rule.Covers(processName, processPath, services, head, publisherResolver))
                continue;
            if (rule.Quota!.OnExceeded == QuotaAction.Block)
                return Policy.Blocked;
            policy = Throttle(policy, rule, processName, processPath, head);
        }
        return policy;
    }

    private void SyncConnectionFilteredRuleLimits(IReadOnlyList<BandwidthRule> rules, NetworkState? network, string? activeProfile)
    {
        var active = new Dictionary<Guid, (long Download, long Upload)>();
        foreach (var rule in rules)
        {
            if (!rule.HasConnectionFilters || rule.Action != RuleAction.Limit || !rule.IsActiveNow(network, activeProfile))
                continue;
            long download = rule.Direction is RuleDirection.Both or RuleDirection.Download
                ? rule.DownloadBytesPerSecond : 0;
            long upload = rule.Direction is RuleDirection.Both or RuleDirection.Upload
                ? rule.UploadBytesPerSecond : 0;
            if (download > 0 || upload > 0)
                active[rule.Id] = (download, upload);
        }
        _rateLimiter.SyncRuleLimits(active);
    }

    private Policy? RuleLimitFor(string processName, string? processPath, IReadOnlyList<string>? services, FamilyHead? head)
    {
        var network = _ruleEngine.Network;
        var activeProfile = _ruleEngine.ActiveProfile;
        var rule = _ruleEngine is RuleEngine concrete
            ? concrete.FindProcessWideRule(processName, processPath, services, head)
            : _ruleEngine.GetAllRules().FirstOrDefault(r =>
                !r.HasConnectionFilters && r.IsActiveNow(network, activeProfile)
                && r.Covers(processName, processPath, services, head, _ruleEngine.PublisherResolver));
        if (rule is null || rule.Action == RuleAction.Block || !rule.IsActiveNow(network, activeProfile))
            return null;

        // An Allow rule sets no rates, only how the app shares the whole-PC limit, or that it's left out of it.
        bool limits = rule.Action == RuleAction.Limit;
        long download = limits && rule.Direction is RuleDirection.Both or RuleDirection.Download
            ? rule.DownloadBytesPerSecond : 0;
        long upload = limits && rule.Direction is RuleDirection.Both or RuleDirection.Upload
            ? rule.UploadBytesPerSecond : 0;
        var (eachProcess, sharedBy) = SharingOf(rule, processName, processPath, head);
        return download > 0 || upload > 0 || rule.TrafficPriority != TrafficPriority.Normal || rule.LimitEachProcess || rule.SkipPcLimit
            ? new Policy(download, upload, Drop: false, rule.TrafficPriority, EachProcess: eachProcess,
                SharedBy: sharedBy,
                SkipsPcLimit: rule.SkipPcLimit)
            : null;
    }

    /// <summary>
    /// The processes of one program share a rule's rates. Each program a wider rule takes in (one on
    /// a folder, say) gets the rates once.
    /// </summary>
    private static string BudgetKey(BandwidthRule rule, string program) => $"{rule.Id:N}|{program}";

    /// <summary>
    /// Whether each process gets what the rule sets to itself, and what the ones that share it have
    /// in common. A process that follows the rule of one that started it shares what that one has:
    /// its program's, or its own when each process of the program has the whole limit.
    /// </summary>
    private static (bool EachProcess, string? SharedBy) SharingOf(BandwidthRule rule, string processName, string? processPath, FamilyHead? head)
    {
        var family = rule.IncludeChildren ? head : null;
        var (name, path) = family is null ? (processName, processPath) : (family.Name, family.Path);
        var program = BudgetKey(rule, ProgramOf(name, path));
        // A rule with a connection filter has one limit for everything it matches.
        if (rule.HasConnectionFilters || !ForEachProcess(rule, name, path))
            return (false, program);
        return (true, family is null ? null : $"{program}|{family.ProcessId}@{family.StartedAt}");
    }

    /// <summary>
    /// A quota throttle caps both directions, unless the rule's own limit is lower. The quota's rule
    /// says whether the program's processes share it, and it's part of what they share the limit by:
    /// one it doesn't cover keeps the rule's own rates.
    /// </summary>
    private static Policy? Throttle(Policy? policy, BandwidthRule quotaRule, string processName, string? processPath, FamilyHead? head)
    {
        long bytesPerSecond = quotaRule.Quota!.ThrottleBytesPerSecond;
        if (bytesPerSecond <= 0)
            return policy;
        var (eachProcess, sharedBy) = SharingOf(quotaRule, processName, processPath, head);
        if (policy is not { } current)
            return new Policy(bytesPerSecond, bytesPerSecond, Drop: false, QuotaThrottle: bytesPerSecond,
                EachProcess: eachProcess, SharedBy: sharedBy, QuotaSharedBy: sharedBy);
        bool tightest = current.QuotaThrottle <= 0 || bytesPerSecond < current.QuotaThrottle;
        // A slowdown each process gets to itself can't go into rates they share.
        bool apart = eachProcess && !current.EachProcess && current.SharedBy is not null;
        return current with
        {
            Download = apart ? current.Download : Tighter(current.Download, bytesPerSecond),
            Upload = apart ? current.Upload : Tighter(current.Upload, bytesPerSecond),
            QuotaThrottle = Tighter(current.QuotaThrottle, bytesPerSecond),
            SharedBy = current.SharedBy is { } key && !apart ? $"{key}|{quotaRule.Id:N}" : current.SharedBy,
            // Of two used-up caps, one shared and one for each process, the tighter slowdown is
            // shared. Given to each process it could add up to more than the shared one allows.
            QuotaSharedBy = tightest ? sharedBy ?? current.QuotaSharedBy : current.QuotaSharedBy ?? sharedBy
        };
    }

    private static long Tighter(long limit, long throttle) => limit > 0 ? Math.Min(limit, throttle) : throttle;

    private IReadOnlyList<BandwidthRule> UsedUpQuotas(IReadOnlyList<BandwidthRule> rules, NetworkState? network, string? activeProfile)
    {
        if (_quotaTracker is null)
            return [];
        var usedUp = _quotaTracker.UsedUpCaps(rules);
        return rules
            .Where(r => usedUp.Contains(r.Id)
                && r.Quota is { OnExceeded: QuotaAction.Block or QuotaAction.Throttle }
                && r.IsActiveNow(network, activeProfile))
            .ToList();
    }

    private static HashSet<(Guid, bool)> Inputs(IReadOnlyList<BandwidthRule> rules, IReadOnlyList<BandwidthRule> usedUpQuotas,
        NetworkState? network, string? activeProfile)
    {
        var usedUp = usedUpQuotas.Select(r => r.Id).ToHashSet();
        return rules.Where(r => r.IsActiveNow(network, activeProfile)).Select(r => (r.Id, usedUp.Contains(r.Id))).ToHashSet();
    }

    private readonly record struct Policy(long Download, long Upload, bool Drop,
        TrafficPriority Priority = TrafficPriority.Normal, long QuotaThrottle = 0,
        bool EachProcess = false, string? SharedBy = null, string? QuotaSharedBy = null, bool SkipsPcLimit = false)
    {
        public static Policy Blocked => new(0, 0, Drop: true);
    }
}
