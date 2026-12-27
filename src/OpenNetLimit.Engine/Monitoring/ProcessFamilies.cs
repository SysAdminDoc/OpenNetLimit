using System.Collections.Concurrent;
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
/// held one as its parent's was started by that one, whether or not it still runs. One that starts
/// another and exits between two looks is known from Windows' own event for it instead.
/// Nothing runs while no rule asks for it.
/// </summary>
public sealed class ProcessFamilies : IProcessFamilies, IDisposable
{
    /// <summary>How often it looks while a rule asks for it.</summary>
    internal static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long a process that has come and gone can still be found to have started another. The
    /// event for it comes up to a second late, and so does the one for what it started.
    /// </summary>
    private static readonly TimeSpan RecentFor = TimeSpan.FromSeconds(10);

    private readonly IRuleEngine _rules;
    private readonly Func<IReadOnlyList<RunningProcess>> _read;
    private readonly Func<uint, string?> _pathOf;
    private readonly HoldProcess _hold;
    private readonly TimeSpan _lookEvery;
    private readonly Timer _timer;
    private readonly object _lock = new();

    /// <summary>Tells of each process as it starts, into <see cref="_started"/>. Only started and stopped under <see cref="_lock"/>.</summary>
    private readonly EtwProcessWatcher? _watcher;

    /// <summary>What started since the last look. Its own queue, since the lock can be held while the session waits for its thread.</summary>
    private readonly ConcurrentQueue<Member> _started = [];

    /// <summary>
    /// What started or left a family in the last <see cref="RecentFor"/>, with the tick count it
    /// was put here at. Only used under <see cref="_lock"/>.
    /// </summary>
    private readonly Queue<(Member Member, long AtMs)> _recent = [];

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
        : this(rules, RunningProcesses.Read, ProcessImage.PathOf, HeldProcess.Hold,
            startSession: () => new WindowsEtwSession(EtwProcessWatcher.KernelProcess))
    {
        flows.FlowRegistered += OnFlow;
    }

    /// <param name="hold">Holds a process open. One that isn't the process asked for doesn't count as held.</param>
    /// <param name="lookEvery">Leaving it out goes by <see cref="LookEvery"/>. An endless wait looks only when asked to.</param>
    /// <param name="startSession">Makes the session that tells of processes as they start. Without it only the looks find them.</param>
    internal ProcessFamilies(IRuleEngine rules, Func<IReadOnlyList<RunningProcess>> read, Func<uint, string?> pathOf,
        HoldProcess hold, TimeSpan? lookEvery = null, Func<IEtwSession>? startSession = null)
    {
        if (startSession is not null)
            _watcher = new EtwProcessWatcher(startSession, (process, path) => _started.Enqueue(new Member(process, path)));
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
        bool was = _watching;
        _watching = including.Count > 0;
        var next = _watching ? _lookEvery : Timeout.InfiniteTimeSpan;
        _timer.Change(next, next);
        if (_watching && !was)
        {
            _watcher?.Start();
        }
        else if (was && !_watching)
        {
            _watcher?.Stop();
            _started.Clear();
        }

        var members = new Dictionary<uint, Member>();
        long newest = 0;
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
            foreach (var process in running)
            {
                members[process.ProcessId] =
                    _members.TryGetValue(process.ProcessId, out var known) && known.IsAt(process)
                        ? known
                        : new Member(process, _pathOf(process.ProcessId)) { StartedBy = HeldStarterOf(process) };
                newest = Math.Max(newest, process.StartedAt);
            }
            FindStarters(members);
        }

        var heads = new Dictionary<uint, FamilyHead?>(members.Count);
        foreach (var (processId, member) in members)
            heads[processId] = FindHead(member, including, released);
        foreach (var (processId, member) in _members)
        {
            if (ReferenceEquals(members.GetValueOrDefault(processId), member))
                continue;
            if (member.Held is not null)
            {
                // It's held until this look is over, so nothing in the list got its ID.
                member.LastStarted = newest;
                _recent.Enqueue((member, Environment.TickCount64));
            }
            Release(member, released);
        }
        _members = members;
        if (!_watching)
            _recent.Clear();

        bool changed = heads.Values.Count(head => head is not null) != _heads.Values.Count(head => head is not null)
            || heads.Any(entry => entry.Value is not null && _heads.GetValueOrDefault(entry.Key) != entry.Value);
        _heads = heads;
        return changed;
    }

    /// <summary>The held process that started one that's new since the last look. It has had its ID all along.</summary>
    private Member? HeldStarterOf(RunningProcess process) =>
        _members.TryGetValue(process.ParentId, out var starter) && starter.Held is not null ? starter : null;

    /// <summary>
    /// Links each process to the one that had its parent's ID when it started, running or not. That
    /// one stays unknown when it exited before it was seen and no event told of it. The event can
    /// come after a look has found what it started, so one still on its own is tried at every look.
    /// One known only from its event was never held, so nothing marked when it ended. Once a look
    /// finds its ID with another process, it ended before that one started: whatever starts later
    /// with the ID as its parent's was started by the other, even when that one is gone by then and
    /// its own event is late or lost.
    /// </summary>
    private void FindStarters(Dictionary<uint, Member> running)
    {
        long nowMs = Environment.TickCount64;
        while (_started.TryDequeue(out var started))
            _recent.Enqueue((started, nowMs));
        while (_recent.TryPeek(out var oldest) && nowMs - oldest.AtMs > RecentFor.TotalMilliseconds)
            _recent.Dequeue();

        var gone = _recent.Select(recent => recent.Member)
            .Where(member => !running.TryGetValue(member.Process.ProcessId, out var same) || !same.IsAt(member.Process));
        // Oldest first, so what an ID leads to is the last one that got it before the process at hand started.
        var latest = new Dictionary<uint, Member>();
        foreach (var member in gone.Concat(running.Values).OrderBy(member => member.Process.StartedAt))
        {
            var process = member.Process;
            if (member.LastStarted == long.MaxValue && running.TryGetValue(process.ProcessId, out var next) && !next.IsAt(process))
                member.LastStarted = next.Process.StartedAt - 1;
            if (member.StartedBy is null && process.ParentId != process.ProcessId
                && latest.TryGetValue(process.ParentId, out var starter) && process.StartedAt <= starter.LastStarted)
                member.StartedBy = starter;
            latest[process.ProcessId] = member;
        }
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
            _watcher?.Stop();
            _heads = [];
            foreach (var member in _members.Values)
                member.Held?.Dispose();
            _members.Clear();
        }
        _timer.Dispose();
    }

    /// <summary>A process, with the one that started it, which stays here after it exits.</summary>
    private sealed class Member(RunningProcess process, string? path)
    {
        public RunningProcess Process => process;
        public string? Path => path;
        public Member? StartedBy { get; set; }
        public FamilyHead Head { get; } = new(process.ProcessId, process.StartedAt, process.Name, path);

        /// <summary>
        /// The latest start it can be behind. Once it has been let go of, a later one belongs to
        /// whatever got its ID next.
        /// </summary>
        public long LastStarted { get; set; } = long.MaxValue;

        /// <summary>Whether it's this very process, not another that had its ID before or after.</summary>
        public bool IsAt(RunningProcess other) => process.ProcessId == other.ProcessId && process.StartedAt == other.StartedAt;

        /// <summary>What keeps its ID from going to another process, while it's in a family.</summary>
        public IHeldProcess? Held { get; set; }

        public bool Matches(BandwidthRule rule, Func<string, string?>? publisherResolver) =>
            rule.MatchesProcess(process.Name, path, services: null, publisherResolver);
    }
}
