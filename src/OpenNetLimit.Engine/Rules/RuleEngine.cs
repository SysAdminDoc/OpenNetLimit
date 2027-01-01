using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Engine.Rules;

public class RuleEngine : IRuleEngine
{
    private readonly object _lock = new();
    private readonly List<BandwidthRule> _rules = [];
    private volatile BandwidthRule[] _snapshot = [];
    private volatile bool _hasCountryRules;

    /// <summary>True when at least one enabled rule carries a CountryFilter; lets the packet loop skip GeoIP otherwise.</summary>
    internal bool HasCountryRules => _hasCountryRules;

    /// <summary>
    /// Each rule's place among rules of equal priority, lowest first: the order they were added
    /// or loaded in. The first rule that matches wins, so this decides which one applies.
    /// </summary>
    private readonly Dictionary<Guid, long> _order = [];

    /// <summary>
    /// The places of rules removed lately, and when each went. Adding one back with its id (the
    /// Rules tab's undo, or importing an export) puts it where it was among the rules of equal
    /// priority, however those moved or changed priority since. Once it's full only the oldest
    /// removal is forgotten, with every rule that went in it: rules removed together share one
    /// <c>RemovedAt</c>. Clearing it all lost the deletes made just before. The rule as it
    /// was is kept too, so an undo of a rule saved before a check existed passes that check.
    /// <c>RemovedUtc</c> is when it went by the clock, which <see cref="SaveRules"/> keeps beside
    /// the rules so a restart doesn't lose them (<see cref="RemovedKeptAcrossRestart"/>).
    /// </summary>
    private readonly Dictionary<Guid, (long Place, long RemovedAt, BandwidthRule Rule, DateTime RemovedUtc)> _removedOrder = [];
    private const int MaxRemembered = 64;

    /// <summary>
    /// How long a rule removed before the service stopped can still be put back with its id after
    /// it starts again. Older ones are checked like new rules, as they were before this was kept.
    /// </summary>
    internal static readonly TimeSpan RemovedKeptAcrossRestart = TimeSpan.FromMinutes(10);

    /// <summary>The clock removals are stamped with. Tests set it.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>Optional cached Authenticode signer lookup used when a rule specifies <see cref="BandwidthRule.PublisherFilter"/>.</summary>
    public Func<string, string?>? PublisherResolver { get; set; }

    /// <summary>Whether a program's signature is still to be checked, so its publisher isn't known either way.</summary>
    public Func<string, bool>? PublisherUnchecked { get; set; }

    private long _nextOrder;
    private long _removals;

    /// <summary>
    /// How many times a change left each rule's quota not counting. Removing a rule keeps its
    /// count, so one put back carries on with the use it had unless it came back off.
    /// </summary>
    private readonly Dictionary<Guid, long> _quotaStops = [];
    private const int MaxQuotaStops = 4096;

    /// <summary>What each rule matched, by its id. A removed rule keeps its count, so the Rules tab's undo gets it back.</summary>
    private readonly ConcurrentDictionary<Guid, RuleMatches> _matches = [];

    /// <summary>See <see cref="UnnamedOf"/>.</summary>
    private readonly ConcurrentDictionary<Guid, long> _unnamed = [];

    public event Action? OnRulesChanged;

    private volatile NetworkState? _network;
    private volatile string _activeProfile = ProfilesState.DefaultProfileName;

    /// <summary>
    /// Read once per lookup, so the packet loop sees one network for the whole of it. Setting it
    /// changes no rule, so it saves nothing and raises nothing: the service reconciles after.
    /// </summary>
    public NetworkState? Network
    {
        get => _network;
        set => _network = value;
    }

    /// <summary>
    /// Name of the active rule profile. Read once per lookup on the hot packet path.
    /// </summary>
    public string ActiveProfile
    {
        get => _activeProfile;
        set => _activeProfile = string.IsNullOrWhiteSpace(value)
            ? ProfilesState.DefaultProfileName
            : value.Trim();
    }

    // The converter lets an imported or hand-edited file name its enums ("action": "Block")
    // like the pipe and REST requests can. It still writes numbers, so the file format is unchanged.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    public void AddRule(BandwidthRule rule)
    {
        if (rule is null)
            throw new ArgumentException("A rule in the list is empty.");
        lock (_lock)
        {
            // Edits, removal and quotas find a rule by id. A rule copied from an export keeps
            // its id, so a new rule whose id is taken gets its own.
            bool taken = rule.Id == Guid.Empty || _rules.Any(r => r.Id == rule.Id);
            // The Rules tab's undo adds a removed rule back with its id: checked against what it
            // was, so a rule saved before a check existed comes back as it went.
            var existing = taken ? null : RemovedLately(rule.Id);
            ValidateRule(rule, existing);
            RefuseNewServiceHostRule(rule, existing);
            if (taken)
                rule.Id = Guid.NewGuid();
            Insert(rule);
            SortByPriority();
        }
        OnRulesChanged?.Invoke();
    }

    public void RemoveRule(Guid ruleId) => RemoveRules([ruleId]);

    public void RemoveRules(IReadOnlyCollection<Guid> ruleIds)
    {
        var ids = ruleIds.ToHashSet();
        lock (_lock)
        {
            var going = _rules.Where(r => ids.Contains(r.Id)).ToList();
            // Rules that weren't there (a second window deleting them again) change nothing to save.
            if (going.Count == 0)
                return;
            ForgetOldestRemovalWhenFull();
            long removal = _removals++;
            var now = UtcNow();
            foreach (var rule in going)
            {
                if (_order.Remove(rule.Id, out var place))
                    _removedOrder[rule.Id] = (place, removal, rule.Clone(), now);
            }
            _rules.RemoveAll(r => ids.Contains(r.Id));
            RebuildSnapshotLocked();
        }
        OnRulesChanged?.Invoke();
    }

    /// <summary>Makes room for one more removal. Caller holds the lock.</summary>
    private void ForgetOldestRemovalWhenFull()
    {
        var removals = _removedOrder.Values.Select(r => r.RemovedAt).ToHashSet();
        if (removals.Count < MaxRemembered)
            return;
        long oldest = removals.Min();
        foreach (var id in _removedOrder.Where(r => r.Value.RemovedAt == oldest).Select(r => r.Key).ToList())
            _removedOrder.Remove(id);
    }

    /// <summary>
    /// Adds a rule that isn't in the list: back in its old place when it was removed lately,
    /// or else after every rule of its priority. Caller holds the lock and sorts after.
    /// </summary>
    private void Insert(BandwidthRule rule)
    {
        _order[rule.Id] = _removedOrder.Remove(rule.Id, out var removed) ? removed.Place : _nextOrder++;
        _rules.Add(rule);
        CountQuotaStop(rule);
    }

    /// <summary>
    /// Notes a rule just written whose quota doesn't count. When the list is full, rules no
    /// longer here are forgotten first. Caller holds the lock.
    /// </summary>
    private void CountQuotaStop(BandwidthRule rule)
    {
        if (QuotaTracker.Counts(rule))
            return;
        if (_quotaStops.Count >= MaxQuotaStops && !_quotaStops.ContainsKey(rule.Id))
        {
            var present = _rules.Select(r => r.Id).ToHashSet();
            foreach (var id in _quotaStops.Keys.Where(id => !present.Contains(id)).ToList())
                _quotaStops.Remove(id);
        }
        _quotaStops[rule.Id] = _quotaStops.GetValueOrDefault(rule.Id) + 1;
    }

    /// <summary>
    /// Highest priority first, and rules of equal priority in their own order, since the first
    /// one that matches wins. List.Sort is unstable and could swap them on any change.
    /// A rule with no place sorts last rather than throwing with the lock held.
    /// Caller holds the lock.
    /// </summary>
    private void SortByPriority()
    {
        var sorted = _rules.OrderByDescending(r => r.Priority)
            .ThenBy(r => _order.GetValueOrDefault(r.Id, long.MaxValue)).ToList();
        _rules.Clear();
        _rules.AddRange(sorted);
        RebuildSnapshotLocked();
    }

    /// <summary>Publishes a copy-on-write snapshot array for lock-free packet-path lookups. Caller holds the lock.</summary>
    private void RebuildSnapshotLocked()
    {
        var snap = _rules.ToArray();
        bool hasCountry = false;
        for (int i = 0; i < snap.Length; i++)
        {
            if (snap[i].Enabled && snap[i].CountryFilter is { Length: > 0 })
            {
                hasCountry = true;
                break;
            }
        }
        _hasCountryRules = hasCountry;
        _snapshot = snap;
    }

    public void UpdateRule(BandwidthRule rule)
    {
        if (rule is null)
            throw new ArgumentException("A rule in the list is empty.");
        lock (_lock)
        {
            var index = _rules.FindIndex(r => r.Id == rule.Id);
            // Checked against the rule it replaces, so one saved before a check existed can
            // still be turned off or renamed without first fixing what that check would refuse.
            var existing = index >= 0 ? _rules[index] : RemovedLately(rule.Id);
            ValidateRule(rule, existing);
            RefuseNewServiceHostRule(rule, existing);
            if (index >= 0)
            {
                _rules[index] = rule;
                CountQuotaStop(rule);
            }
            else
            {
                Insert(rule);
            }
            SortByPriority();
        }
        OnRulesChanged?.Invoke();
    }

    public bool TryUpdateRule(BandwidthRule rule)
    {
        if (rule is null)
            throw new ArgumentException("A rule in the list is empty.");
        lock (_lock)
        {
            var index = _rules.FindIndex(r => r.Id == rule.Id);
            if (index < 0)
                return false;
            var existing = _rules[index];
            ValidateRule(rule, existing);
            RefuseNewServiceHostRule(rule, existing);
            _rules[index] = rule;
            CountQuotaStop(rule);
            SortByPriority();
        }
        OnRulesChanged?.Invoke();
        return true;
    }

    /// <summary>The rule as it was when removed lately, or null. Caller holds the lock.</summary>
    private BandwidthRule? RemovedLately(Guid ruleId) =>
        _removedOrder.TryGetValue(ruleId, out var removed) ? removed.Rule : null;

    /// <summary>
    /// Turns away a rule on svchost itself, which would never match, unless it replaces one
    /// that already was: a rule saved like that before service rules existed can still be
    /// edited and turned off.
    /// </summary>
    private static void RefuseNewServiceHostRule(BandwidthRule rule, BandwidthRule? existing)
    {
        if (rule.TargetsServiceHost() && existing?.TargetsServiceHost() != true)
            throw new ArgumentException(
                "svchost runs Windows services, often several in one process. Limit one of them by its service name instead.");
    }

    public BandwidthRule? GetRule(Guid ruleId)
    {
        lock (_lock)
        {
            return _rules.FirstOrDefault(r => r.Id == ruleId)?.Clone();
        }
    }

    public IReadOnlyList<BandwidthRule> GetAllRules()
    {
        lock (_lock)
        {
            return _rules.Select(r => r.Clone()).ToList();
        }
    }

    public IReadOnlyList<BandwidthRule> GetAllRules(out IReadOnlyDictionary<Guid, long> quotaStops)
    {
        lock (_lock)
        {
            quotaStops = new Dictionary<Guid, long>(_quotaStops);
            return _rules.Select(r => r.Clone()).ToList();
        }
    }

    /// <summary>Counts a connection for the rule that decides it. Once a connection, never once a packet.</summary>
    internal void CountMatch(Guid ruleId)
    {
        var now = UtcNow();
        _matches.AddOrUpdate(ruleId, id => new RuleMatches(id, 1, now),
            (_, matches) => matches with { Connections = matches.Connections + 1, LastUtc = now });
    }

    /// <summary>What the rule matched so far, or null when no connection has fallen under it yet.</summary>
    public RuleMatches? MatchesOf(Guid ruleId) => _matches.GetValueOrDefault(ruleId);

    /// <summary>
    /// Counts a connection nobody saw a name for, under every domain rule in force that it fits
    /// apart from the name. An app that looks names up itself over HTTPS leaves nothing to match.
    /// </summary>
    internal void CountUnnamed(string processName, string? processPath, IPAddress remoteAddress, int remotePort,
        string protocol, string? countryCode, IReadOnlyList<string>? services, bool pastALink)
    {
        foreach (var rule in _snapshot)
        {
            if (!string.IsNullOrEmpty(rule.DnsDomainFilter) && rule.IsActiveNow(_network, _activeProfile)
                && rule.MatchesProcess(processName, processPath, services, PublisherResolver)
                && rule.MatchesConnection(remoteAddress, remotePort, protocol, pastALink: pastALink)
                && rule.MatchesCountry(countryCode))
                _unnamed.AddOrUpdate(rule.Id, 1, (_, count) => count + 1);
        }
    }

    /// <summary>How many connections a domain rule couldn't go by since the engine started, for want of a name.</summary>
    public long UnnamedOf(Guid ruleId) => _unnamed.GetValueOrDefault(ruleId);

    /// <summary>What the rules in the list matched, to be kept across a restart.</summary>
    public IReadOnlyList<RuleMatches> SaveMatches() => [.. _snapshot.Select(rule => MatchesOf(rule.Id)).OfType<RuleMatches>()];

    /// <summary>Puts back what <see cref="SaveMatches"/> gave before a restart.</summary>
    public void RestoreMatches(IEnumerable<RuleMatches?> saved)
    {
        foreach (var matches in saved)
        {
            if (matches is { Connections: > 0 })
                _matches[matches.RuleId] = matches;
        }
    }

    public BandwidthRule? FindMatchingRule(string processName, string? processPath, IReadOnlyList<string>? services = null)
    {
        var rules = _snapshot;
        var network = _network;
        var activeProfile = _activeProfile;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (r.IsActiveNow(network, activeProfile) && r.MatchesProcess(processName, processPath, services, PublisherResolver))
                return r.Clone();
        }
        return null;
    }

    /// <summary>
    /// First active rule covering all of the process's connections (skipping rules scoped to a
    /// port, address, protocol, domain or country), for process-wide rate-limit reconciliation.
    /// </summary>
    /// <param name="head">The process it follows the rule of, null when none.</param>
    public BandwidthRule? FindProcessWideRule(string processName, string? processPath, IReadOnlyList<string>? services = null,
        FamilyHead? head = null)
    {
        var rules = _snapshot;
        var network = _network;
        var activeProfile = _activeProfile;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (!r.HasConnectionFilters && r.IsActiveNow(network, activeProfile) && r.Covers(processName, processPath, services, head, PublisherResolver))
                return r.Clone();
        }
        return null;
    }

    /// <summary>
    /// Whether a rule names the program but asks for a publisher, and the program's signature
    /// hasn't been checked yet. The first packet after a start, or after the app updated itself,
    /// comes before that check is done, and no rule matches it until then.
    /// </summary>
    internal bool AwaitsPublisherOf(string processName, string? processPath, IReadOnlyList<string>? services = null)
    {
        if (string.IsNullOrWhiteSpace(processPath) || PublisherUnchecked?.Invoke(processPath) != true)
            return false;
        var activeProfile = _activeProfile;
        var now = DateTime.UtcNow;
        foreach (var rule in _snapshot)
        {
            if (rule.Enabled && !string.IsNullOrWhiteSpace(rule.PublisherFilter) && !rule.IsExpired(now)
                && rule.AppliesInProfile(activeProfile)
                && rule.MatchesProcessIgnoringPublisher(processName, processPath, services))
                return true;
        }
        return false;
    }

    public bool HasRuleFor(string processName, string? processPath, IReadOnlyList<string>? services = null)
    {
        var rules = _snapshot;
        var activeProfile = _activeProfile;
        var now = DateTime.UtcNow;
        for (int i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            if (rule.Enabled && !rule.IsExpired(now) && rule.AppliesInProfile(activeProfile)
                && rule.MatchesProcess(processName, processPath, services, PublisherResolver))
                return true;
        }
        return false;
    }

    public BandwidthRule? FindMatchingRule(string processName, string? processPath,
        IPAddress? remoteAddress, int? remotePort, string? protocol, string? countryCode = null, string? resolvedDomain = null,
        IReadOnlyList<string>? services = null)
    {
        return FindMatchingRuleReadOnly(processName, processPath, remoteAddress, remotePort, protocol, countryCode, resolvedDomain, services)?.Clone();
    }

    /// <summary>
    /// Lock-free, clone-free lookup over the immutable rule snapshot for the hot packet loop.
    /// Callers must treat the returned rule as read-only.
    /// </summary>
    /// <param name="resolvedDomains">
    /// Every name the address was looked up by (its aliases as well as
    /// <paramref name="resolvedDomain"/>), so a domain rule matches whichever one it names.
    /// </param>
    internal BandwidthRule? FindMatchingRuleReadOnly(string processName, string? processPath,
        IPAddress? remoteAddress, int? remotePort, string? protocol, string? countryCode = null, string? resolvedDomain = null,
        IReadOnlyList<string>? services = null, IReadOnlyList<string>? resolvedDomains = null,
        bool loopback = false, bool pastALink = false, FamilyHead? head = null)
    {
        var rules = _snapshot;
        var network = _network;
        var activeProfile = _activeProfile;
        for (int i = 0; i < rules.Length; i++)
        {
            var r = rules[i];
            if (r.IsActiveNow(network, activeProfile) &&
                r.Covers(processName, processPath, services, head, PublisherResolver) &&
                r.MatchesConnection(remoteAddress, remotePort, protocol, loopback, pastALink) &&
                r.MatchesCountry(countryCode) &&
                r.MatchesDomain(resolvedDomain, resolvedDomains))
                return r;
        }
        return null;
    }

    public IReadOnlyList<BandwidthRule> GetRulesByGroup(string groupName)
    {
        lock (_lock)
        {
            return _rules
                .Where(r => r.GroupName is not null &&
                            r.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Clone())
                .ToList();
        }
    }

    public IReadOnlyList<string> GetGroupNames()
    {
        lock (_lock)
        {
            return _rules
                .Where(r => r.GroupName is not null)
                .Select(r => r.GroupName!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g)
                .ToList();
        }
    }

    public void LoadRules(string filePath)
    {
        if (!File.Exists(filePath)) return;

        var json = File.ReadAllText(filePath);

        List<BandwidthRule>? rules;
        try
        {
            var envelope = JsonSerializer.Deserialize<RuleFileEnvelope>(json, JsonOptions);
            if (envelope?.Rules is not null)
            {
                rules = envelope.Rules;
            }
            else
            {
                rules = JsonSerializer.Deserialize<List<BandwidthRule>>(json, JsonOptions);
            }
        }
        catch (JsonException)
        {
            rules = JsonSerializer.Deserialize<List<BandwidthRule>>(json, JsonOptions);
        }

        if (rules is null) return;
        // A hand-edited file can hold a null entry. It has nothing to keep, and the rest still loads.
        rules.RemoveAll(r => r is null);
        GiveEachItsOwnId(rules);
        var removedLately = LoadRemoved(RemovedRulesPath(filePath));

        lock (_lock)
        {
            _rules.Clear();
            _order.Clear();
            _removedOrder.Clear();
            foreach (var rule in rules)
                Insert(rule);
            RememberRemoved(removedLately);
            SortByPriority();
        }
    }

    /// <summary>Where <see cref="SaveRules"/> keeps the rules removed lately: beside the rules, named after them.</summary>
    internal static string RemovedRulesPath(string rulesPath) => Path.ChangeExtension(rulesPath, ".removed.json");

    /// <summary>
    /// Puts back the rules removed in the last few minutes before the service stopped, so an
    /// undo still finds what each was. Places don't carry over a restart, so one put back goes
    /// after the rules of its priority. Caller holds the lock.
    /// </summary>
    private void RememberRemoved(List<RemovedRule> removedLately)
    {
        var now = UtcNow();
        // Rules that went together have the same time.
        foreach (var removal in removedLately.GroupBy(r => r.RemovedAt).TakeLast(MaxRemembered))
        {
            long number = _removals++;
            foreach (var removed in removal)
            {
                // A clock set back since counts the same as one gone forward.
                if (removed.Rule is not { } rule || rule.Id == Guid.Empty || _order.ContainsKey(rule.Id)
                    || (now - removed.RemovedAt).Duration() > RemovedKeptAcrossRestart)
                    continue;
                _removedOrder[rule.Id] = (_nextOrder++, number, rule, removed.RemovedAt);
            }
        }
    }

    /// <summary>
    /// The rules removed lately as <see cref="SaveRules"/> left them, oldest first. A file that's
    /// missing or can't be read only costs those rules their undo, so it reads as none.
    /// </summary>
    private static List<RemovedRule> LoadRemoved(string path)
    {
        try
        {
            if (!File.Exists(path))
                return [];
            var file = JsonSerializer.Deserialize<RemovedRuleFile>(File.ReadAllText(path), JsonOptions);
            return file?.Removed?.OfType<RemovedRule>().OrderBy(r => r.RemovedAt).ToList() ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Couldn't read the rules removed lately from {path}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Keeps the rules removed lately beside the rules, written the same way, or deletes the file
    /// when there are none. Failing only costs those rules their undo across a restart, so it
    /// doesn't fail the save of the rules.
    /// </summary>
    private static void SaveRemoved(string path, List<RemovedRule> removed)
    {
        try
        {
            if (removed.Count == 0)
            {
                File.Delete(path);
                return;
            }
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(new RemovedRuleFile { Removed = [.. removed] }, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Couldn't keep the rules removed lately in {path}: {ex.Message}");
        }
    }

    public void SaveRules(string filePath)
    {
        List<BandwidthRule> snapshot;
        List<RemovedRule> removed;
        lock (_lock)
        {
            snapshot = _rules.ToList();
            removed = _removedOrder.Values.OrderBy(r => r.RemovedAt)
                .Select(r => new RemovedRule { RemovedAt = r.RemovedUtc, Rule = r.Rule }).ToList();
        }

        var directory = Path.GetDirectoryName(filePath);
        if (directory is not null)
            Directory.CreateDirectory(directory);

        var envelope = new RuleFileEnvelope
        {
            Version = 1,
            Rules = snapshot
        };

        var json = JsonSerializer.Serialize(envelope, JsonOptions);

        var tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, filePath, overwrite: true);
        SaveRemoved(RemovedRulesPath(filePath), removed);
    }

    public string ExportRules()
    {
        List<BandwidthRule> snapshot;
        lock (_lock)
        {
            snapshot = _rules.ToList();
        }
        return JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    public void ImportRules(string json, bool replace = false, bool checkOnly = false)
    {
        var rules = JsonSerializer.Deserialize<List<BandwidthRule>>(json, JsonOptions);
        if (rules is null) return;

        // A null entry is refused before ids are given out, which reads every rule.
        foreach (var rule in rules)
        {
            if (rule is null)
                throw new ArgumentException("A rule in the list is empty.");
        }
        GiveEachItsOwnId(rules);

        bool changed;
        lock (_lock)
        {
            // Checked against the rules before any of them change, so a file can carry an old
            // rule back over itself (an export imported again, values a newer check refuses
            // included) but can't bring in a new one like it.
            for (int i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                var existing = _rules.Find(r => r.Id == rule.Id) ?? RemovedLately(rule.Id);
                try
                {
                    ValidateRule(rule, existing);
                    RefuseNewServiceHostRule(rule, existing);
                }
                catch (ArgumentException ex)
                {
                    // One rule stops the whole file, so the reason says which one.
                    throw new ArgumentException(
                        $"Rule {i + 1} in the list{LabelOf(rule)} was turned away, so nothing was imported. {ex.Message}", ex);
                }
            }
            if (checkOnly)
                return;
            // Only a signature the service checked names a publisher's organization, so a file's own
            // would confirm a rename nobody verified. The rule it carries back over keeps the one it had.
            foreach (var rule in rules)
            {
                var existing = _rules.Find(r => r.Id == rule.Id) ?? RemovedLately(rule.Id);
                rule.PublisherOrganization = existing is not null && !string.IsNullOrWhiteSpace(rule.PublisherFilter)
                    && rule.MatchesPublisher(existing.PublisherFilter) ? existing.PublisherOrganization : null;
            }
            changed = rules.Count > 0 || (replace && _rules.Count > 0);
            // A replacing import sets the whole order, so nothing removed earlier takes its old
            // place among the new rules.
            if (replace)
            {
                _rules.Clear();
                _order.Clear();
                _removedOrder.Clear();
            }
            // An imported rule that is already here replaces it, so importing the same file
            // twice doesn't leave two copies sharing one id. One removed lately goes back where it was.
            foreach (var rule in rules)
            {
                var index = _rules.FindIndex(r => r.Id == rule.Id);
                if (index >= 0)
                {
                    _rules[index] = rule;
                    CountQuotaStop(rule);
                }
                else
                {
                    Insert(rule);
                }
            }
            SortByPriority();
        }
        // An empty file that replaced nothing changed nothing to save.
        if (changed)
            OnRulesChanged?.Invoke();
    }

    /// <summary>A rule as a reason names it: its name when it has one, and what it's on.</summary>
    private static string LabelOf(BandwidthRule rule)
    {
        var name = string.IsNullOrWhiteSpace(rule.Name) ? null : $"\"{rule.Name}\"";
        var target = !string.IsNullOrWhiteSpace(rule.ServiceName) ? $"service {rule.ServiceName}"
            : !string.IsNullOrWhiteSpace(rule.ProcessPath) ? rule.ProcessPath
            : string.IsNullOrWhiteSpace(rule.ProcessName) ? null : rule.ProcessName;
        return (name, target) switch
        {
            ({ } n, { } t) => $" ({n} on {t})",
            ({ } n, null) => $" ({n})",
            (null, { } t) => $" ({t})",
            _ => string.Empty
        };
    }

    /// <param name="existing">
    /// The rule this one replaces or brings back, or null for a new rule. A port, address or
    /// service it already had isn't checked again: rules.json is loaded without these checks,
    /// so a rule saved before one existed couldn't otherwise be turned off, edited, undone or
    /// imported back from its own export. A new value is still checked. The same goes for its
    /// network names.
    /// </param>
    private static void ValidateRule(BandwidthRule? rule, BandwidthRule? existing)
    {
        // An import list with a null in it threw a NullReferenceException, which dropped the
        // client's connection instead of telling it what was wrong.
        if (rule is null)
            throw new ArgumentException("A rule in the list is empty.");
        if (rule.DownloadBytesPerSecond < 0 || rule.UploadBytesPerSecond < 0)
            throw new ArgumentException("Download and upload rates cannot be negative.");
        // The API takes these as numbers too, and one that stands for nothing would save a rule that does nothing.
        Known(rule.Action, existing?.Action, "action");
        Known(rule.Direction, existing?.Direction, "direction");
        Known(rule.TrafficPriority, existing?.TrafficPriority, "trafficPriority");
        Known(rule.TrafficScope, existing?.TrafficScope, "trafficScope");
        if (rule.Quota is { } quota)
        {
            Known(quota.Period, existing?.Quota?.Period, "quota period");
            Known(quota.OnExceeded, existing?.Quota?.OnExceeded, "quota onExceeded");
        }
        foreach (var day in rule.Schedule?.ActiveDays ?? [])
            Known(day, existing?.Schedule?.ActiveDays?.Contains(day) == true ? day : (DayOfWeek?)null, "day");
        // Without both times the hours would never hold, or hold all day.
        if (rule.Schedule?.HasWrongMoreHours() == true && existing?.Schedule?.HasWrongMoreHours() != true)
            throw new ArgumentException(
                "Each of the moreHours in a schedule needs a startTime and an endTime, and so does the schedule they're in.");
        if (rule.RemotePortFilter is { Error: { } wrongPorts } ports && !ports.Equals(existing?.RemotePortFilter))
            throw new ArgumentException($"{wrongPorts} Leave the filter out for any port.");
        // A filter that can't match anything, a blank one included, would leave a rule that never
        // applies, and nothing would say why.
        if (rule.RemoteAddressFilter is { } address
            && !BandwidthRule.IsValidRemoteAddressFilter(address)
            && !string.Equals(address, existing?.RemoteAddressFilter, StringComparison.Ordinal))
            throw new ArgumentException($"\"{address}\" is not a valid IP address or CIDR. Leave the filter out for any address.");
        if (rule.ProtocolFilter is { } protocol
            && !BandwidthRule.IsValidProtocolFilter(protocol)
            && !string.Equals(protocol, existing?.ProtocolFilter, StringComparison.Ordinal))
            throw new ArgumentException($"\"{protocol}\" isn't a protocol a rule can filter by. Use Tcp or Udp, or leave the filter out for both.");
        if (rule.DnsDomainFilter is { } domain
            && !BandwidthRule.IsValidDomainFilter(domain)
            && !string.Equals(domain, existing?.DnsDomainFilter, StringComparison.Ordinal))
            throw new ArgumentException(
                $"\"{domain}\" isn't a domain name. Use one like example.com, or *.example.com for everything under it, or leave the filter out.");
        if (rule.Quota is { LimitBytes: < 0 })
            throw new ArgumentException("Quota limit cannot be negative.");
        if (rule.Quota is { ResetDay: < 1 or > 31 } onNoDay && onNoDay.ResetDay != existing?.Quota?.ResetDay)
            throw new ArgumentException($"Quota resetDay {onNoDay.ResetDay} must be a day of the month, from 1 to 31.");
        if (rule.Quota is { OnExceeded: QuotaAction.Throttle, ThrottleBytesPerSecond: <= 0 } throttled
            && !(existing?.Quota is { OnExceeded: QuotaAction.Throttle } before
                && before.ThrottleBytesPerSecond == throttled.ThrottleBytesPerSecond))
            throw new ArgumentException("A quota that slows the app down once it's used up needs a throttle speed above 0.");
        // A blank name matches no network, so the rule would never apply and nothing would say why.
        if (rule.NetworkNames is { } networks && networks.Any(string.IsNullOrWhiteSpace)
            && existing?.NetworkNames?.SequenceEqual(networks, StringComparer.Ordinal) != true)
            throw new ArgumentException(
                "A network name can't be empty. Use the network's name as Windows shows it in Settings, or leave it out.");
        if (rule.CountryFilter is { } countries && countries.Any(string.IsNullOrWhiteSpace)
            && existing?.CountryFilter?.SequenceEqual(countries, StringComparer.Ordinal) != true)
            throw new ArgumentException("A country code in CountryFilter can't be empty.");
        if (rule.CountryFilter?.FirstOrDefault(code => code is not { Length: 2 } || !code.All(char.IsAsciiLetter)) is { } notACode
            && existing?.CountryFilter?.SequenceEqual(rule.CountryFilter, StringComparer.Ordinal) != true)
            throw new ArgumentException($"\"{notACode}\" isn't a country code. Use the two-letter ones, like US or DE.");
        if (rule.Note is { Length: > BandwidthRule.MaxNoteLength } note && note != existing?.Note)
            throw new ArgumentException($"A note can have at most {BandwidthRule.MaxNoteLength} characters. This one has {note.Length}.");
        if (rule.IncludeChildren && !rule.CanIncludeChildren && existing?.IncludeChildren != true)
            throw new ArgumentException(rule.ServiceName is null
                ? "Windows starts most programs from this one, so a rule on it can't include the programs it starts."
                : "A rule on a service can't include the programs it starts.");
        if (rule.ServiceName is { } service)
        {
            // A service rule covers whatever process the service runs in, so a name or path
            // beside it would only make the rule match less than it says.
            if (!string.IsNullOrWhiteSpace(rule.ProcessName) || !string.IsNullOrWhiteSpace(rule.ProcessPath))
                throw new ArgumentException("A rule on a service can't also name a process or a path.");
            if (service.Length > 256 || service.IndexOfAny(['/', '\\']) >= 0)
                throw new ArgumentException($"\"{service}\" isn't a Windows service name.");
            if (ProtectedProcesses.NetworkingServices.Contains(service)
                && !string.Equals(service, existing?.ServiceName, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{service} is part of Windows networking, so no rule can block or slow it.");
            return;
        }
        if (string.IsNullOrWhiteSpace(rule.ProcessName) && string.IsNullOrWhiteSpace(rule.ProcessPath))
            throw new ArgumentException("Rule must specify at least ProcessName or ProcessPath, or a ServiceName.");
    }

    private static void Known<T>(T value, T? before, string what) where T : struct, Enum
    {
        if (!Enum.IsDefined(value) && !value.Equals(before))
            throw new ArgumentException($"{value} isn't a {what}. Use one of: {string.Join(", ", Enum.GetNames<T>())}.");
    }

    /// <summary>
    /// Gives a rule a new id when it has none or an earlier rule in <paramref name="rules"/> has
    /// it. Two rules sharing an id can't be edited or removed apart, and their quotas collide.
    /// Both rules are kept, since a hand-edited file may reuse one id for different rules.
    /// The new id comes from the old one and how many times it was seen, so loading or importing
    /// the same file again gives the same ids, and an import replaces those rules instead of
    /// adding them again. It never takes an id another rule in the file already has. An empty id
    /// gets a random one, as in <see cref="AddRule"/>: one derived from the empty id would be the
    /// same in every file, so importing a second file would overwrite the first one's rule.
    /// </summary>
    private static void GiveEachItsOwnId(List<BandwidthRule> rules)
    {
        var taken = rules.Where(r => r.Id != Guid.Empty).Select(r => r.Id).ToHashSet();
        var kept = new HashSet<Guid>();
        var timesSeen = new Dictionary<Guid, int>();
        foreach (var rule in rules)
        {
            if (rule.Id != Guid.Empty && kept.Add(rule.Id))
                continue;
            var original = rule.Id;
            int count = timesSeen.GetValueOrDefault(original);
            Guid id;
            do
            {
                id = original == Guid.Empty ? Guid.NewGuid() : DerivedId(original, ++count);
            } while (!taken.Add(id));
            timesSeen[original] = count;
            rule.Id = id;
        }
    }

    private static Guid DerivedId(Guid original, int occurrence)
    {
        Span<byte> input = stackalloc byte[20];
        original.TryWriteBytes(input);
        BitConverter.TryWriteBytes(input[16..], occurrence);
        return new Guid(SHA256.HashData(input)[..16]);
    }

    private sealed class RemovedRuleFile
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("removed")]
        public List<RemovedRule?>? Removed { get; set; }
    }

    private sealed class RemovedRule
    {
        [JsonPropertyName("removedAt")]
        public DateTime RemovedAt { get; set; }

        [JsonPropertyName("rule")]
        public BandwidthRule? Rule { get; set; }
    }

    private sealed class RuleFileEnvelope
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("rules")]
        public List<BandwidthRule>? Rules { get; set; }
    }
}
