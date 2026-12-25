using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Rules;

public class BandwidthAlertTracker
{
    private readonly ITrafficMonitor _trafficMonitor;
    private readonly List<BandwidthAlertRule> _rules = [];
    private readonly ConcurrentQueue<BandwidthAlertEvent> _events = new();
    private readonly Dictionary<string, DateTime> _lastTriggered = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly object _trimLock = new();

    public const int MaxEvents = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new EnumNameOrNumberConverter() }
    };

    public event Action<BandwidthAlertEvent>? OnAlert;

    /// <summary>Raised after an alert rule is added, changed or removed. Loading a file doesn't raise it.</summary>
    public event Action? OnRulesChanged;

    public BandwidthAlertTracker(ITrafficMonitor trafficMonitor)
    {
        _trafficMonitor = trafficMonitor;
    }

    public IReadOnlyList<BandwidthAlertRule> GetRules()
    {
        lock (_lock)
            return _rules.Select(CopyRule).ToList();
    }

    public BandwidthAlertRule? GetRule(Guid id)
    {
        lock (_lock)
            return _rules.FirstOrDefault(r => r.Id == id) is { } rule ? CopyRule(rule) : null;
    }

    /// <exception cref="ArgumentException">The alert could never go off. Nothing is changed.</exception>
    public void AddRule(BandwidthAlertRule rule)
    {
        lock (_lock)
        {
            Validate(rule, _rules.FirstOrDefault(r => r.Id == rule.Id));
            if (rule.Id == Guid.Empty)
                rule.Id = Guid.NewGuid();
            _rules.RemoveAll(r => r.Id == rule.Id);
            _rules.Add(CopyRule(rule));
        }
        OnRulesChanged?.Invoke();
    }

    /// <summary>
    /// Changes an alert that's still there. False when it was deleted since the caller read it: it
    /// stays deleted, as a limit does.
    /// </summary>
    /// <exception cref="ArgumentException">The alert could never go off. Nothing is changed.</exception>
    public bool TryUpdateRule(BandwidthAlertRule rule)
    {
        lock (_lock)
        {
            var index = _rules.FindIndex(r => r.Id == rule.Id);
            if (index < 0)
                return false;
            Validate(rule, _rules[index]);
            _rules[index] = CopyRule(rule);
        }
        OnRulesChanged?.Invoke();
        return true;
    }

    /// <summary>Puts <paramref name="rules"/> in place of every alert there is.</summary>
    /// <exception cref="ArgumentException">One of them could never go off. Nothing is changed.</exception>
    public void ReplaceRules(IReadOnlyList<BandwidthAlertRule> rules)
    {
        lock (_lock)
        {
            foreach (var rule in rules)
                Validate(rule, _rules.FirstOrDefault(r => r.Id == rule.Id));
            _rules.Clear();
            foreach (var rule in rules)
            {
                var copy = CopyRule(rule);
                if (copy.Id == Guid.Empty || _rules.Exists(r => r.Id == copy.Id))
                    copy.Id = Guid.NewGuid();
                _rules.Add(copy);
            }
        }
        OnRulesChanged?.Invoke();
    }

    /// <param name="existing">The saved alert this one replaces. A value it already had isn't refused.</param>
    /// <exception cref="ArgumentException">The alert could never go off.</exception>
    public static void Validate(BandwidthAlertRule rule, BandwidthAlertRule? existing)
    {
        if (!Enum.IsDefined(rule.Direction) && rule.Direction != existing?.Direction)
            throw new ArgumentException(
                $"{rule.Direction} isn't a direction. Use one of: {string.Join(", ", Enum.GetNames<RuleDirection>())}.");
        if (rule.ThresholdBytesPerSecond <= 0 && rule.ThresholdBytesPerSecond != existing?.ThresholdBytesPerSecond)
            throw new ArgumentException("An alert needs a thresholdBytesPerSecond above 0.");
        if (rule.CooldownSeconds < 0 && rule.CooldownSeconds != existing?.CooldownSeconds)
            throw new ArgumentException("cooldownSeconds can't be negative.");
    }

    public void RemoveRule(Guid id)
    {
        bool removed;
        lock (_lock)
            removed = _rules.RemoveAll(r => r.Id == id) > 0;
        if (removed)
            OnRulesChanged?.Invoke();
    }

    public IReadOnlyList<BandwidthAlertEvent> GetRecentEvents(int maxCount = 100)
    {
        var snapshot = _events.ToArray();
        var start = Math.Max(0, snapshot.Length - maxCount);
        return snapshot[start..].Select(CopyEvent).ToList();
    }

    public void Update()
    {
        // Prune stale _lastTriggered entries to prevent unbounded growth.
        // Use the maximum cooldown across all rules (with a floor of 300s)
        // so entries aren't pruned before their cooldown expires.
        lock (_lock)
        {
            var maxCooldown = _rules.Count > 0
                ? Math.Max(300, _rules.Max(r => r.CooldownSeconds))
                : 300;
            var cutoff = DateTime.UtcNow.AddSeconds(-maxCooldown);
            var staleKeys = _lastTriggered
                .Where(kvp => kvp.Value < cutoff)
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var key in staleKeys)
                _lastTriggered.Remove(key);
        }

        var processes = _trafficMonitor.GetAllProcesses();
        List<BandwidthAlertRule> rules;
        lock (_lock)
            rules = _rules.Select(CopyRule).ToList();

        foreach (var rule in rules)
        {
            foreach (var process in processes)
            {
                if (!rule.Matches(process))
                    continue;

                var observed = rule.GetObservedBytesPerSecond(process);
                if (observed < rule.ThresholdBytesPerSecond)
                    continue;

                var key = $"{rule.Id}:{process.ProcessId}";
                var now = DateTime.UtcNow;
                lock (_lock)
                {
                    if (_lastTriggered.TryGetValue(key, out var last) &&
                        now - last < TimeSpan.FromSeconds(Math.Max(1, rule.CooldownSeconds)))
                    {
                        continue;
                    }

                    _lastTriggered[key] = now;
                }

                var alert = new BandwidthAlertEvent
                {
                    RuleId = rule.Id,
                    RuleName = string.IsNullOrWhiteSpace(rule.Name) ? "Bandwidth alert" : rule.Name,
                    ProcessId = process.ProcessId,
                    ProcessName = process.ProcessName,
                    ProcessPath = process.ProcessPath,
                    Direction = rule.Direction,
                    ObservedBytesPerSecond = observed,
                    ThresholdBytesPerSecond = rule.ThresholdBytesPerSecond,
                    Message = BuildMessage(rule, process, observed)
                };

                _events.Enqueue(alert);
                lock (_trimLock)
                {
                    while (_events.Count > MaxEvents && _events.TryDequeue(out _)) { }
                }
                NotifyAlert(alert);
            }
        }
    }

    private void NotifyAlert(BandwidthAlertEvent alert)
    {
        var handler = OnAlert;
        if (handler is null)
            return;
        foreach (var subscriber in handler.GetInvocationList().Cast<Action<BandwidthAlertEvent>>())
        {
            try
            {
                subscriber(alert);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"A bandwidth alert handler failed: {ex}");
            }
        }
    }

    public void LoadRules(string filePath)
    {
        if (!File.Exists(filePath))
            return;

        var json = File.ReadAllText(filePath);
        var rules = JsonSerializer.Deserialize<List<BandwidthAlertRule?>>(json, JsonOptions) ?? [];
        lock (_lock)
        {
            _rules.Clear();
            _rules.AddRange(rules.OfType<BandwidthAlertRule>().Select(CopyRule));
        }
    }

    public void SaveRules(string filePath)
    {
        List<BandwidthAlertRule> snapshot;
        lock (_lock)
            snapshot = _rules.Select(CopyRule).ToList();

        var dir = Path.GetDirectoryName(filePath);
        if (dir is not null)
            Directory.CreateDirectory(dir);

        var tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(snapshot, JsonOptions));
        if (File.Exists(filePath))
            File.Replace(tempPath, filePath, null);
        else
            File.Move(tempPath, filePath);
    }

    private static string BuildMessage(BandwidthAlertRule rule, ProcessTrafficInfo process, long observed)
    {
        var name = string.IsNullOrWhiteSpace(rule.Name) ? "Bandwidth alert" : rule.Name;
        return $"{name}: {process.ProcessName} reached {ByteFormatting.FormatRate(observed)} (threshold {ByteFormatting.FormatRate(rule.ThresholdBytesPerSecond)})";
    }

    private static BandwidthAlertRule CopyRule(BandwidthAlertRule rule) =>
        new()
        {
            Id = rule.Id,
            Name = rule.Name,
            Enabled = rule.Enabled,
            ProcessName = rule.ProcessName,
            ProcessPath = rule.ProcessPath,
            Direction = rule.Direction,
            ThresholdBytesPerSecond = rule.ThresholdBytesPerSecond,
            CooldownSeconds = rule.CooldownSeconds
        };

    private static BandwidthAlertEvent CopyEvent(BandwidthAlertEvent alert) =>
        new()
        {
            Id = alert.Id,
            RuleId = alert.RuleId,
            RuleName = alert.RuleName,
            ProcessId = alert.ProcessId,
            ProcessName = alert.ProcessName,
            ProcessPath = alert.ProcessPath,
            Direction = alert.Direction,
            ObservedBytesPerSecond = alert.ObservedBytesPerSecond,
            ThresholdBytesPerSecond = alert.ThresholdBytesPerSecond,
            TriggeredAt = alert.TriggeredAt,
            Message = alert.Message
        };
}
