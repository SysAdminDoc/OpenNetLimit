using System.Net;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Engine.Rules;

/// <summary>
/// Ask mode: a program no rule names is held off the network until someone says what to do
/// about it. Its packets are dropped meanwhile, so a connection it opens retries (TCP tries again
/// for about 20 seconds) and goes through once it's allowed. Connections already open when Ask
/// mode comes on, by hand or for a metered network, keep going until they close: cutting them
/// would end a remote desktop session, and the prompt that could bring it back would be on the
/// screen nobody can reach any more. A program's next connection waits as any other does.
/// </summary>
public sealed class AskGate
{
    /// <summary>Prompts kept at most. Past this the one waiting longest without a try goes.</summary>
    internal const int MaxPending = 100;

    /// <summary>A prompt with no try for this long is dropped. The program asks again if it tries again.</summary>
    internal static readonly TimeSpan Expiry = TimeSpan.FromMinutes(30);

    private readonly object _lock = new();
    private readonly Dictionary<string, AskPrompt> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<uint> _allowedOnce = new();
    private readonly Func<DateTime> _utcNow;
    private readonly string? _ownFolder;
    private readonly Func<string, string?>? _publisherResolver;
    private readonly FlowTracker? _flows;
    private volatile bool _enabled;

    /// <summary>
    /// <see cref="FlowTracker.OpenedSoFar"/> when Ask mode last came on: the connections open then
    /// pass until they close. Taken only as it comes on, never while it stays on, or a program that
    /// is waiting would get its connections through.
    /// </summary>
    private long _openWhenOn;

    /// <summary>
    /// What the user set. <see cref="_enabled"/> is also true while a metered connection turns Ask
    /// mode on. This and the next three are under <see cref="_lock"/>.
    /// </summary>
    private bool _setOn;
    private bool _askWhenMetered;
    private bool _metered;

    /// <summary>The user set Ask mode after the connection became metered, and that stands until it stops being metered.</summary>
    private bool _setWhileMetered;

    /// <summary>Counts answers that added a rule, so a check whose rule lookup one overlapped can tell. Under <see cref="_lock"/>.</summary>
    private int _rulesAnswered;

    /// <param name="flows">A process that exits loses what Allow once gave it, before its ID goes to another.</param>
    /// <param name="ownFolder">Programs from this folder (the app's own) are never held.</param>
    /// <param name="publisherResolver">Optional cached Authenticode signer lookup for Ask prompts.</param>
    public AskGate(IFlowTracker? flows = null, Func<DateTime>? utcNow = null, string? ownFolder = null,
        Func<string, string?>? publisherResolver = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _ownFolder = ownFolder is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownFolder));
        _publisherResolver = publisherResolver;
        _flows = flows as FlowTracker;
        if (flows is not null)
            flows.ForgettingProcess += (processId, _, _) => ForgetProcess(processId);
    }

    /// <summary>For the service: its own programs (the window and onl) are never held.</summary>
    public static AskGate ForService(IFlowTracker flows, Func<string, string?>? publisherResolver = null) =>
        new(flows, ownFolder: AppContext.BaseDirectory, publisherResolver: publisherResolver);

    public bool Enabled => _enabled;

    /// <summary>Turning it off lets every held program through and forgets what was waiting.</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            _setOn = enabled;
            _setWhileMetered = _metered;
            Apply();
            if (!enabled)
                _allowedOnce.Clear();
        }
    }

    /// <summary>
    /// Whether Ask mode comes on by itself while the connection is metered. Changing this on a
    /// metered connection takes effect at once.
    /// </summary>
    public void SetAskWhenMetered(bool on)
    {
        lock (_lock)
        {
            if (on != _askWhenMetered)
                _setWhileMetered = false;
            _askWhenMetered = on;
            Apply();
        }
    }

    /// <summary>
    /// Says whether the connection is metered. Once it isn't, Ask mode is what the user last set.
    /// Programs that got Allow once keep it, since a phone hotspot can drop and come back at any time.
    /// </summary>
    public void SetMetered(bool metered)
    {
        lock (_lock)
        {
            _metered = metered;
            if (!metered)
                _setWhileMetered = false;
            Apply();
        }
    }

    private void Apply()
    {
        bool on = _setOn || (_askWhenMetered && _metered && !_setWhileMetered);
        // Before it's on, so a packet that finds it on finds the mark too.
        if (on && !_enabled)
            Interlocked.Exchange(ref _openWhenOn, _flows?.OpenedSoFar ?? 0);
        _enabled = on;
        if (!_enabled)
            _pending.Clear();
    }

    /// <summary>What happens to a packet.</summary>
    public enum Verdict
    {
        /// <summary>It goes on to the limits as usual.</summary>
        Pass,

        /// <summary>Dropped: its program is already waiting for an answer.</summary>
        Hold,

        /// <summary>Dropped, and its program is waiting for an answer from now on.</summary>
        HoldAndAsk
    }

    /// <summary>
    /// Whether a packet waits for an answer. Only packets no rule matched get here, and
    /// <paramref name="hasRule"/> says whether a rule names the program at all (one that covers
    /// only some of its connections still means someone decided about it). It's only called when
    /// everything else would hold the packet. <paramref name="awaitsPublisher"/> says whether one
    /// may name it once its signature is checked. Asking before then would put up a prompt for an
    /// app that has its rule, so its packets wait without one. <paramref name="connection"/> is the
    /// packet's flow, which passes if it was open when Ask mode came on.
    /// </summary>
    public Verdict Check(uint processId, string processName, string? processPath, ProcessProtection protection,
        bool loopback, IPAddress remoteAddress, int remotePort, string protocol, string? remoteHost, Func<bool> hasRule,
        Func<bool>? awaitsPublisher = null, ConnectionInfo? connection = null)
    {
        if (!_enabled || !Askable(processId, processName, processPath, protection, loopback, remoteAddress))
            return Verdict.Pass;
        if (connection is not null && FlowTracker.OpenSince(connection, Interlocked.Read(ref _openWhenOn)))
            return Verdict.Pass;
        int answered;
        lock (_lock)
        {
            if (!_enabled || _allowedOnce.Contains(processId))
                return Verdict.Pass;
            answered = _rulesAnswered;
        }
        // Before hasRule: the check that finishes between the two is then seen by hasRule.
        bool awaiting = awaitsPublisher?.Invoke() == true;
        if (hasRule())
            return Verdict.Pass;
        if (awaiting)
            return Verdict.Hold;

        // Resolve cached/background publisher outside _lock so packet/IPC threads never stall.
        var verifiedPublisher = !string.IsNullOrWhiteSpace(processPath) ? _publisherResolver?.Invoke(processPath) : null;

        lock (_lock)
        {
            if (!_enabled || _allowedOnce.Contains(processId))
                return Verdict.Pass;
            var now = _utcNow();
            string key = KeyOf(processName, processPath);
            if (_pending.TryGetValue(key, out var prompt) && now - prompt.LastAttemptAt < Expiry)
            {
                prompt.LastAttemptAt = now;
                prompt.HeldPackets++;
                if (prompt.VerifiedPublisher is null && verifiedPublisher is not null)
                    SetPublisher(prompt, verifiedPublisher);
                if (!prompt.ProcessIds.Contains(processId))
                    prompt.ProcessIds = [.. prompt.ProcessIds, processId];
                return Verdict.Hold;
            }

            // An answer put a rule in while hasRule looked, and it may name this program. Asking
            // again would show a prompt for an app that has its rule; the next packet finds it.
            if (answered != _rulesAnswered)
                return Verdict.Hold;

            DropExpired(now);
            if (_pending.Count >= MaxPending)
                _pending.Remove(_pending.MinBy(p => p.Value.LastAttemptAt).Key);
            _pending[key] = new AskPrompt
            {
                ProcessName = processName,
                ProcessPath = processPath,
                SuggestedWildcardPath = VersionedPathWildcards.SuggestForAsk(processPath, verifiedPublisher),
                VerifiedPublisher = verifiedPublisher,
                ProcessIds = [processId],
                Protocol = protocol,
                RemoteAddress = remoteAddress.ToString(),
                RemotePort = remotePort,
                RemoteHost = remoteHost,
                FirstAttemptAt = now,
                LastAttemptAt = now,
                HeldPackets = 1
            };
            return Verdict.HoldAndAsk;
        }
    }

    /// <summary>
    /// Programs Ask mode never holds: Windows' own (holding them could take the PC offline, and
    /// nobody knows what to answer for svchost), System, this app, and traffic that stays on the PC.
    /// </summary>
    private bool Askable(uint processId, string processName, string? processPath, ProcessProtection protection,
        bool loopback, IPAddress remoteAddress)
    {
        if (protection != ProcessProtection.None || loopback || IPAddress.IsLoopback(remoteAddress))
            return false;
        if (processId is 0 or SocketOwners.SystemProcessId || BandwidthRule.IsServiceHost(processName, processPath))
            return false;
        return !IsOwn(processPath);
    }

    private bool IsOwn(string? processPath)
    {
        if (_ownFolder is null || string.IsNullOrEmpty(processPath))
            return false;
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(processPath));
            return folder is not null
                && string.Equals(Path.TrimEndingDirectorySeparator(folder), _ownFolder, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>What's waiting for an answer, oldest first.</summary>
    public IReadOnlyList<AskPrompt> Pending()
    {
        List<AskPrompt> copies;
        lock (_lock)
        {
            DropExpired(_utcNow());
            copies = _pending.Values.OrderBy(p => p.FirstAttemptAt).Select(p => p.Copy()).ToList();
        }
        if (_publisherResolver is not null)
        {
            foreach (var p in copies)
            {
                if (p.VerifiedPublisher is null && !string.IsNullOrWhiteSpace(p.ProcessPath))
                    SetPublisher(p, _publisherResolver(p.ProcessPath));
            }
        }
        return copies;
    }

    /// <summary>A temp folder is only suggested once the publisher is known, so the two change together.</summary>
    private static void SetPublisher(AskPrompt prompt, string? publisher)
    {
        prompt.VerifiedPublisher = publisher;
        prompt.SuggestedWildcardPath = VersionedPathWildcards.SuggestForAsk(prompt.ProcessPath, publisher);
    }

    public AskStatus Status()
    {
        var pending = Pending();
        lock (_lock)
        {
            return new()
            {
                Enabled = _enabled,
                AskWhenMetered = _askWhenMetered,
                OnForMetered = _enabled && !_setOn,
                Pending = pending
            };
        }
    }

    /// <summary>The prompt with this ID, if it's still waiting.</summary>
    public AskPrompt? Find(Guid id)
    {
        AskPrompt? copy;
        lock (_lock)
            copy = _pending.Values.FirstOrDefault(p => p.Id == id)?.Copy();
        if (copy is not null && copy.VerifiedPublisher is null && _publisherResolver is not null
            && !string.IsNullOrWhiteSpace(copy.ProcessPath))
        {
            SetPublisher(copy, _publisherResolver(copy.ProcessPath));
        }
        return copy;
    }

    /// <summary>
    /// Takes the prompt off the list once its answer is in place: a rule that names the program,
    /// or (<paramref name="allowOnce"/>) its running copies let through until they exit.
    /// </summary>
    public bool Resolve(Guid id, bool allowOnce)
    {
        lock (_lock)
        {
            var entry = _pending.FirstOrDefault(p => p.Value.Id == id);
            if (entry.Value is null)
                return false;
            _pending.Remove(entry.Key);
            if (allowOnce)
                _allowedOnce.UnionWith(entry.Value.ProcessIds);
            else
                _rulesAnswered++;
            return true;
        }
    }

    /// <summary>
    /// Takes off the list every other program waiting that a rule now names. An answer can cover
    /// more than its own program, like the publisher's temp folder for an updater, and those would
    /// otherwise wait for their own answer or for 30 minutes.
    /// </summary>
    public void ResolveCovered(Func<string, string?, bool> hasRule)
    {
        List<AskPrompt> waiting;
        lock (_lock)
            waiting = [.. _pending.Values];
        // Outside the lock, like the rule lookups in Check.
        var covered = waiting.Where(prompt => hasRule(prompt.ProcessName, prompt.ProcessPath)).Select(prompt => prompt.Id).ToHashSet();
        if (covered.Count == 0)
            return;
        lock (_lock)
        {
            foreach (var (key, prompt) in _pending.ToList())
            {
                if (covered.Contains(prompt.Id))
                    _pending.Remove(key);
            }
        }
    }

    private void ForgetProcess(uint processId)
    {
        lock (_lock)
        {
            _allowedOnce.Remove(processId);
            foreach (var (key, prompt) in _pending.ToList())
            {
                if (!prompt.ProcessIds.Contains(processId))
                    continue;
                prompt.ProcessIds = prompt.ProcessIds.Where(id => id != processId).ToArray();
                // With no copy left running, nobody waits on the answer, and it would sit ahead of
                // prompts for programs still trying. A new copy that tries asks again.
                if (prompt.ProcessIds.Length == 0)
                    _pending.Remove(key);
            }
        }
    }

    private void DropExpired(DateTime now)
    {
        foreach (var (key, prompt) in _pending.ToList())
        {
            if (now - prompt.LastAttemptAt >= Expiry)
                _pending.Remove(key);
        }
    }

    private static string KeyOf(string processName, string? processPath) =>
        string.IsNullOrEmpty(processPath) ? processName : processPath;
}
