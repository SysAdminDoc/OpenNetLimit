using System.ComponentModel;
using System.Diagnostics;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Finds which processes were started by one whose rule includes the programs it starts. Windows
/// only keeps the ID of the process that started another, and that ID is free for the next one once
/// it exits. So every process in a family is held open, which keeps its ID from being reused, from
/// the look that finds it until the look after it exits. A process that shows up with the ID of a
/// held one as its parent's was started by that one, whether or not it still runs.
/// Nothing runs while no rule asks for it.
/// </summary>
public sealed class ProcessFamilies : IProcessFamilies, IDisposable
{
    /// <summary>
    /// How often it looks while a rule asks for it. A program that starts another and exits
    /// between two looks is never seen, and what it started is on its own.
    /// </summary>
    internal static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(500);

    private readonly IRuleEngine _rules;
    private readonly Func<IReadOnlyList<RunningProcess>> _read;
    private readonly Func<uint, string?> _pathOf;
    private readonly HoldProcess _hold;
    private readonly TimeSpan _lookEvery;
    private readonly Timer _timer;
    private readonly object _lock = new();

    /// <summary>The running processes at the last look. Only used under <see cref="_lock"/>.</summary>
    private Dictionary<uint, Member> _members = [];

    /// <summary>What <see cref="TryGetHead"/> reads. Never changed once it's here.</summary>
    private volatile Dictionary<uint, FamilyHead?> _heads = [];

    /// <summary>A rule asks for it, as of the last look.</summary>
    private volatile bool _watching;
    private int _lookQueued;
    private bool _disposed;

    public event Action? Changed;

    public ProcessFamilies(IRuleEngine rules, IFlowTracker flows)
        : this(rules, RunningProcesses.Read, ProcessImage.PathOf, HeldProcess.Hold)
    {
        flows.FlowRegistered += OnFlow;
    }

    /// <param name="hold">Holds a process open. One that isn't the process asked for doesn't count as held.</param>
    /// <param name="lookEvery">Leaving it out goes by <see cref="LookEvery"/>. An endless wait looks only when asked to.</param>
    internal ProcessFamilies(IRuleEngine rules, Func<IReadOnlyList<RunningProcess>> read, Func<uint, string?> pathOf,
        HoldProcess hold, TimeSpan? lookEvery = null)
    {
        _rules = rules;
        _read = read;
        _pathOf = pathOf;
        _hold = hold;
        _lookEvery = lookEvery ?? LookEvery;
        _timer = new Timer(_ => QueuedLook());
    }

    public bool TryGetHead(uint processId, out FamilyHead? head) => _heads.TryGetValue(processId, out head);

    /// <summary>A process started since the last look opened a connection: look now, off the packet loop's thread.</summary>
    private void OnFlow(uint processId, string processName, string? processPath)
    {
        if (_watching && !_heads.ContainsKey(processId))
            ThreadPool.QueueUserWorkItem(_ => QueuedLook());
    }

    private void QueuedLook()
    {
        if (Interlocked.Exchange(ref _lookQueued, 1) == 1)
            return;
        try
        {
            Refresh();
        }
        catch (Exception ex)
        {
            // Nothing above a pool thread would see it, and the next look comes soon.
            Trace.TraceWarning($"Looking for the programs an app started failed: {ex}");
        }
        finally
        {
            Volatile.Write(ref _lookQueued, 0);
        }
    }

    public void Refresh()
    {
        bool changed;
        var released = new List<IHeldProcess>();
        lock (_lock)
        {
            if (_disposed)
                return;
            changed = Look(released);
        }
        try
        {
            if (changed)
                Changed?.Invoke();
        }
        finally
        {
            // Only once the limits have heard: an ID is free the moment its process is let go.
            foreach (var held in released)
                held.Dispose();
        }
    }

    /// <param name="released">What held the processes that left a family, for the caller to let go of.</param>
    /// <returns>True when a process follows another than before, or none now.</returns>
    private bool Look(List<IHeldProcess> released)
    {
        var profile = _rules.ActiveProfile;
        var including = _rules.GetAllRules()
            .Where(rule => rule.IncludeChildren && rule.Enabled && !rule.IsExpired() && rule.AppliesInProfile(profile))
            .ToList();
        _watching = including.Count > 0;
        var next = _watching ? _lookEvery : Timeout.InfiniteTimeSpan;
        _timer.Change(next, next);

        var members = new Dictionary<uint, Member>();
        if (_watching)
        {
            IReadOnlyList<RunningProcess> running;
            try
            {
                running = _read();
            }
            catch (Win32Exception ex)
            {
                Trace.TraceWarning($"Reading the running processes failed: {ex.Message}");
                return false;
            }
            // Oldest first, so what started a process is here before it.
            foreach (var process in running.OrderBy(process => process.StartedAt))
            {
                members[process.ProcessId] =
                    _members.TryGetValue(process.ProcessId, out var known) && known.Process.StartedAt == process.StartedAt
                        ? known
                        : new Member(process, _pathOf(process.ProcessId), StarterOf(process, members));
            }
        }

        var heads = new Dictionary<uint, FamilyHead?>(members.Count);
        foreach (var (processId, member) in members)
            heads[processId] = FindHead(member, including, released);
        foreach (var (processId, member) in _members)
        {
            if (!ReferenceEquals(members.GetValueOrDefault(processId), member))
                Release(member, released);
        }
        _members = members;

        bool changed = heads.Values.Count(head => head is not null) != _heads.Values.Count(head => head is not null)
            || heads.Any(entry => entry.Value is not null && _heads.GetValueOrDefault(entry.Key) != entry.Value);
        _heads = heads;
        return changed;
    }

    /// <summary>
    /// The process that started a new one, or null when that can't be told for sure. One held since
    /// an earlier look has had its ID all along. Any other has to be running still, and to have
    /// started first: a later one was given the ID after the real one exited.
    /// </summary>
    private Member? StarterOf(RunningProcess process, Dictionary<uint, Member> running)
    {
        if (process.ParentId == process.ProcessId)
            return null;
        if (_members.TryGetValue(process.ParentId, out var held) && held.Held is not null)
            return held;
        return running.TryGetValue(process.ParentId, out var starter) && starter.Process.StartedAt <= process.StartedAt
            ? starter : null;
    }

    /// <summary>Whose rule the process follows. Holds it while it's in a family, and lets go of it when it isn't.</summary>
    private FamilyHead? FindHead(Member member, List<BandwidthRule> including, List<IHeldProcess> released)
    {
        var nearest = member;
        while (nearest is not null && !including.Exists(rule => nearest.Matches(rule, _rules.PublisherResolver)))
        {
            nearest = nearest.StartedBy;
            if (nearest is not null && ShellPrograms.Contains(nearest.Process.Name, nearest.Path))
                nearest = null;
        }
        if (nearest is null)
        {
            Release(member, released);
            return null;
        }
        // One that can't be held could give its ID to another process unseen, which would get the limit.
        if ((member.Held ??= Hold(member.Process)) is null)
            return null;
        return nearest == member || !_rules.HasRuleFor(member.Process.Name, member.Path) ? nearest.Head : null;
    }

    private IHeldProcess? Hold(RunningProcess process)
    {
        var started = DateTime.FromFileTimeUtc(process.StartedAt);
        var held = _hold(process.ProcessId, started, null);
        if (held?.StartedUtc == started)
            return held;
        held?.Dispose();
        return null;
    }

    private static void Release(Member member, List<IHeldProcess> released)
    {
        if (member.Held is not { } held)
            return;
        released.Add(held);
        member.Held = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _watching = false;
            _heads = [];
            foreach (var member in _members.Values)
                member.Held?.Dispose();
            _members.Clear();
        }
        _timer.Dispose();
    }

    /// <summary>A process, with the one that started it, which stays here after it exits.</summary>
    private sealed class Member(RunningProcess process, string? path, Member? startedBy)
    {
        public RunningProcess Process => process;
        public string? Path => path;
        public Member? StartedBy => startedBy;
        public FamilyHead Head { get; } = new(process.ProcessId, process.StartedAt, process.Name, path);

        /// <summary>What keeps its ID from going to another process, while it's in a family.</summary>
        public IHeldProcess? Held { get; set; }

        public bool Matches(BandwidthRule rule, Func<string, string?>? publisherResolver) =>
            rule.MatchesProcess(process.Name, path, services: null, publisherResolver);
    }
}
