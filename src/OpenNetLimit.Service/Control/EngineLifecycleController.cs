using System.Security.Cryptography.X509Certificates;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service.Control;

/// <summary>
/// Owns packet-engine startup, pause/resume, WinDivert driver unload/recheck synchronization,
/// signature verification, and diagnostic snapshot assembly.
/// </summary>
internal sealed class EngineLifecycleController
{
    public const string UnloadingReason = "The WinDivert driver is unloading.";
    public const string LoadingReason = "OpenNetLimit is loading the WinDivert driver to resume.";
    private const string StoppedAfterErrors =
        "The packet engine stopped after repeated errors. Restart the OpenNetLimit service.";

    private readonly IPacketInterceptor _interceptor;
    private readonly IRuleEngine _ruleEngine;
    private readonly IFlowTracker _flowTracker;
    private readonly DriverUnloader _driverUnloader;
    private readonly ControlPlaneState _controlPlane;
    private readonly StateFileStore _stateStore;
    private readonly DriverBlockWatch _driverBlockWatch;
    private readonly Action _startBackgroundWork;
    private readonly ILogger _logger;
    private readonly DateTime _startedAt = DateTime.UtcNow;

    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private readonly object _driverReasonLock = new();
    private int _driverReasonVersion;
    private volatile bool _paused;
    private volatile bool _stayPaused;
    private volatile string? _autoPausedByProcess;
    private volatile string? _driverLoadedReason;
    private volatile bool _changingDriver;
    private volatile string? _resumeRefusal;

    /// <summary>The programs a refused resume named, by process ID and start time. Under <see cref="_driverReasonLock"/>.</summary>
    private IReadOnlyList<DriverHolder> _refusalHolders = [];
    private int _engineChangeVersion;
    private volatile string? _engineError;
    private volatile bool _engineStarted;
    private volatile bool _stopping;
    private bool _backgroundStarted;

    /// <summary>The engine was started again once after a packet loop stopped answering; see <see cref="RecoverStalledEngineAsync"/>.</summary>
    private volatile bool _restartedAfterStall;

    /// <summary>The stalled loop already reported, so the 2-second check reports it once.</summary>
    private volatile string? _stalledLoopSeen;

    /// <summary>When a status read last tried to remove the stay-paused marker, by the tick count; -1 before the first try.</summary>
    private long _lastStayPausedRetryMs = -1;

    /// <summary>
    /// When a timed pause ends, by <see cref="TickMs"/>, so setting the clock doesn't stretch or
    /// cut it; <see cref="NoTimedPause"/> for none. Never saved, so a restart ends it like any pause.
    /// </summary>
    private long _pausedUntilMs = NoTimedPause;
    private const long NoTimedPause = long.MinValue;

    /// <summary>The longest timed pause, a day. Longer than that is what a pause until resumed is for.</summary>
    public const int MaxPauseMinutes = 24 * 60;

    /// <summary>The clock a timed pause's end is shown by. Tests set their own.</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// The clock a timed pause runs on: the tick count, which keeps counting through sleep, so a
    /// 15-minute pause still ends 15 minutes on. Tests set their own.
    /// </summary>
    public Func<long> TickMs { get; set; } = () => Environment.TickCount64;

    /// <summary>Shared lock instance exposed for concurrency tests that probe status reads mid-retry.</summary>
    internal object DriverReasonLock => _driverReasonLock;

    /// <summary>How often a status read tries again to remove a stay-paused marker a resume couldn't.</summary>
    public TimeSpan StayPausedRetryEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Tests run this once as a status read starts rechecking the driver, to race it.</summary>
    public Action? WhenRecheckingDriver { get; set; }

    public EngineLifecycleController(
        IPacketInterceptor interceptor,
        IRuleEngine ruleEngine,
        IFlowTracker flowTracker,
        DriverUnloader driverUnloader,
        ControlPlaneState controlPlane,
        StateFileStore stateStore,
        DriverBlockWatch driverBlockWatch,
        Action startBackgroundWork,
        ILogger logger)
    {
        _interceptor = interceptor;
        _ruleEngine = ruleEngine;
        _flowTracker = flowTracker;
        _driverUnloader = driverUnloader;
        _controlPlane = controlPlane;
        _stateStore = stateStore;
        _driverBlockWatch = driverBlockWatch;
        _startBackgroundWork = startBackgroundWork;
        _logger = logger;
    }

    public bool IsPaused => _paused;
    public bool IsStayPaused => _stayPaused;
    public string? AutoPausedByProcess => _autoPausedByProcess;

    /// <summary>When the timed pause in force ends, or null for none.</summary>
    public DateTime? PausedUntil =>
        Volatile.Read(ref _pausedUntilMs) is var due and not NoTimedPause
            ? UtcNow() + TimeSpan.FromMilliseconds(Math.Max(0, due - TickMs()))
            : null;

    /// <summary>Whether a timed pause has run out and the engine is still paused.</summary>
    public bool TimedPauseEnded => _paused && Volatile.Read(ref _pausedUntilMs) is var due and not NoTimedPause
        && TickMs() >= due;

    private void SetPausedFor(TimeSpan? duration) =>
        Volatile.Write(ref _pausedUntilMs, duration is { } wait ? TickMs() + (long)wait.TotalMilliseconds : NoTimedPause);

    /// <summary>Why a pause of <paramref name="minutes"/> can't be had, or null when it can.</summary>
    internal static string? TimedPauseProblem(int minutes, bool stayPaused) =>
        minutes is < 1 or > MaxPauseMinutes ? $"forMinutes must be a whole number from 1 to {MaxPauseMinutes}"
        : stayPaused ? "a timed pause ends by itself, so it can't also stay paused after a restart"
        : null;

    public void SetPrerequisiteFailure(string error) => _engineError = error;

    public async Task StartAtBootAsync(CancellationToken stoppingToken, CancellationToken shutdownToken,
        string? initialAutoPauseTrigger = null)
    {
        await _engineGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_backgroundStarted)
                return;
            if (_stateStore.StayPausedMarkerExists())
            {
                MarkDriverChanging();
                _paused = _stayPaused = true;
                _logger.LogInformation("The packet engine stays paused, as asked before the restart");
                UnloadDriver(shutdownToken);
            }
            else if (!_paused && !string.IsNullOrWhiteSpace(initialAutoPauseTrigger))
            {
                MarkDriverChanging();
                _paused = true;
                _autoPausedByProcess = initialAutoPauseTrigger;
                _logger.LogInformation("The packet engine starts auto-paused because {Process} is already running",
                    initialAutoPauseTrigger);
                UnloadDriver(shutdownToken);
            }
            if (_paused || await TryStartInterceptorAsync(stoppingToken))
                EnsureBackgroundStarted();
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <param name="duration">How long until it resumes by itself, or null for until resumed. Never with
    /// <paramref name="stayPaused"/>, which the callers refuse (<see cref="TimedPauseProblem"/>).</param>
    public async Task<DiagnosticInfo> PauseAsync(bool prerequisitesMet, bool stayPaused,
        CancellationToken cancellationToken, CancellationToken shutdownToken, TimeSpan? duration = null)
    {
        if (!prerequisitesMet)
            return GetDiagnosticInfo();
        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (_stopping)
                return GetDiagnosticInfo();

            MarkDriverChanging();
            Interlocked.Increment(ref _engineChangeVersion);
            try
            {
                _paused = true;
                _autoPausedByProcess = null;
                // A pause asked for replaces the one in force, timed or not.
                SetPausedFor(duration);
                _engineError = null;
                try
                {
                    await _interceptor.StopAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error stopping the packet interceptor for a pause");
                }
                _stayPaused = _stateStore.SetStayPausedMarker(stayPaused);
                if (PausedUntil is { } until)
                    _logger.LogInformation("Packet engine paused until {Until:u}", until);
                else
                    _logger.LogInformation("Packet engine paused");
                UnloadDriver(shutdownToken);
            }
            finally
            {
                Interlocked.Increment(ref _engineChangeVersion);
                _changingDriver = false;
            }
        }
        finally
        {
            _engineGate.Release();
        }
        return GetDiagnosticInfo();
    }

    public Task<DiagnosticInfo> ResumeAsync(bool prerequisitesMet,
        CancellationToken cancellationToken, CancellationToken shutdownToken) =>
        ResumeAsync(prerequisitesMet, onlyAnEndedPause: false, cancellationToken, shutdownToken);

    /// <summary>
    /// Ends a timed pause whose time is up. While a program on the auto-pause list runs, the pause
    /// goes over to auto-pause, which resumes once the program closes: resuming here would load the
    /// driver under it for the two seconds before auto-pause paused again. Nothing happens when no
    /// timed pause has run out.
    /// </summary>
    /// <param name="watchedProgram">The auto-pause program running now, or null for none.</param>
    public async Task EndTimedPauseAsync(bool prerequisitesMet, string? watchedProgram,
        CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        if (!prerequisitesMet || !TimedPauseEnded)
            return;
        if (watchedProgram is null)
        {
            await ResumeAsync(prerequisitesMet, onlyAnEndedPause: true, cancellationToken, shutdownToken);
            return;
        }
        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (_stopping || !TimedPauseEnded)
                return;
            SetPausedFor(null);
            _autoPausedByProcess = watchedProgram;
            _logger.LogInformation("The timed pause ended while {Process} runs, so the engine stays paused until it closes", watchedProgram);
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <param name="onlyAnEndedPause">Resume only a timed pause that has run out, checked under the
    /// gate so a pause asked for since isn't ended with it.</param>
    private async Task<DiagnosticInfo> ResumeAsync(bool prerequisitesMet, bool onlyAnEndedPause,
        CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        if (!prerequisitesMet)
            return GetDiagnosticInfo();
        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (_stopping || (!_paused && _interceptor.IsRunning) || (onlyAnEndedPause && !TimedPauseEnded))
                return GetDiagnosticInfo();

            bool wasPaused = _paused;
            if (wasPaused && _driverUnloader.IsStopPending() &&
                _driverUnloader.WhyLoaded(out bool stopPending, out var holders) is { } held && stopPending)
            {
                // A pause that ran out tries again on the next look, as auto-pause does.
                if (onlyAnEndedPause)
                    return GetDiagnosticInfo();
                var refusal = $"It can't resume until the driver finishes unloading. {held}";
                lock (_driverReasonLock)
                {
                    _resumeRefusal = refusal;
                    _refusalHolders = holders;
                    _engineError = refusal;
                    _driverLoadedReason = held;
                    _driverReasonVersion++;
                }
                _logger.LogWarning("Resume refused while the WinDivert driver is still unloading: {Reason}", held);
                return GetDiagnosticInfo();
            }

            bool driverWasUnloaded = wasPaused && _driverUnloader.IsUnloaded();
            // Tried once, the timer is done: a resume that fails leaves a pause until resumed, with why.
            SetPausedFor(null);
            lock (_driverReasonLock)
            {
                if (wasPaused)
                    _engineError = null;
                else if (_engineError is null && _engineStarted)
                    _engineError = StoppedAfterErrors;
                _resumeRefusal = null;
                _refusalHolders = [];
            }
            Interlocked.Increment(ref _engineChangeVersion);
            MarkDriverChanging(LoadingReason, nothingHoldsIt: driverWasUnloaded);
            try
            {
                try
                {
                    await _interceptor.StopAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error closing the packet interceptor before a resume");
                }

                if (await TryStartInterceptorAsync(shutdownToken))
                {
                    _engineError = null;
                    _paused = false;
                    _autoPausedByProcess = null;
                    SetDriverReason(null);
                    _stayPaused = _stateStore.SetStayPausedMarker(false);
                    if (_stayPaused)
                        _logger.LogError("The engine resumed, but {Path} couldn't be removed, so it comes up paused after a restart", _stateStore.StayPausedPath);
                    _stateStore.ClearLastError("engine");
                    EnsureBackgroundStarted();
                    if (onlyAnEndedPause)
                        _logger.LogInformation("Packet engine resumed: the timed pause ended");
                    else
                        _logger.LogInformation("Packet engine resumed");
                }
                else
                {
                    _paused = wasPaused;
                    if (driverWasUnloaded && !shutdownToken.IsCancellationRequested)
                        UnloadDriver(shutdownToken);
                    else
                        SetDriverReason(wasPaused ? _driverUnloader.WhyLoaded(out _) : null);
                }
            }
            finally
            {
                Interlocked.Increment(ref _engineChangeVersion);
                _changingDriver = false;
            }
        }
        finally
        {
            _engineGate.Release();
        }
        return GetDiagnosticInfo();
    }

    /// <summary>
    /// A packet loop that spent too long on one batch had its traffic let go past it, unfiltered
    /// (see <see cref="IPacketInterceptor.StalledLoop"/>). Once that loop is back, the engine starts
    /// again, once. One that stalls again after that leaves it off, saying why.
    /// </summary>
    public async Task RecoverStalledEngineAsync(CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        if (_interceptor.StalledLoop is not { } loop)
            return;
        bool again = _restartedAfterStall;
        if (_stalledLoopSeen != loop)
        {
            _stalledLoopSeen = loop;
            var problem = again
                ? $"The packet engine's {loop} stopped answering again, so traffic goes by unfiltered. Restart the OpenNetLimit service."
                : $"The packet engine's {loop} stopped answering, so traffic goes by unfiltered. It starts again once that loop is back.";
            _engineError = problem;
            _stateStore.RecordLastError("engine", problem);
            _logger.LogError("{Problem}", problem);
        }
        if (!_interceptor.StalledLoopReturned)
            return;

        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (_stopping || _paused || _interceptor.StalledLoop is null)
                return;
            Interlocked.Increment(ref _engineChangeVersion);
            try
            {
                await _interceptor.StopAsync();
                _stalledLoopSeen = null;
                if (again)
                    return;
                _restartedAfterStall = true;
                if (await TryStartInterceptorAsync(shutdownToken))
                {
                    _engineError = null;
                    _stateStore.ClearLastError("engine");
                    _logger.LogInformation("Packet engine started again after {Loop} stopped answering", loop);
                }
            }
            finally
            {
                Interlocked.Increment(ref _engineChangeVersion);
            }
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <summary>
    /// Automatically pauses WinDivert interception when a watchlisted anti-cheat process starts,
    /// without altering the user's Stay-paused marker or overriding an explicit manual pause.
    /// </summary>
    public async Task<DiagnosticInfo> PauseForAutoPauseAsync(bool prerequisitesMet, string processName,
        CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        if (!prerequisitesMet)
            return GetDiagnosticInfo();
        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (_stopping || _paused)
                return GetDiagnosticInfo();

            MarkDriverChanging();
            Interlocked.Increment(ref _engineChangeVersion);
            try
            {
                _paused = true;
                _autoPausedByProcess = processName;
                _engineError = null;
                try
                {
                    await _interceptor.StopAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error stopping the packet interceptor for auto-pause ({Process})", processName);
                }
                _logger.LogInformation("Packet engine auto-paused because {Process} started", processName);
                UnloadDriver(shutdownToken);
            }
            finally
            {
                Interlocked.Increment(ref _engineChangeVersion);
                _changingDriver = false;
            }
        }
        finally
        {
            _engineGate.Release();
        }
        return GetDiagnosticInfo();
    }

    public async Task UpdateAutoPauseTriggerAsync(string processName, CancellationToken cancellationToken)
    {
        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (!_stopping && _paused && _autoPausedByProcess is not null)
                _autoPausedByProcess = processName;
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <summary>
    /// Resumes WinDivert interception after all watchlisted processes exit, unless the user
    /// manually paused or selected Stay-paused.
    /// </summary>
    public async Task<DiagnosticInfo> ResumeFromAutoPauseAsync(bool prerequisitesMet,
        CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        if (!prerequisitesMet || !_paused || _autoPausedByProcess is null || _stayPaused)
            return GetDiagnosticInfo();

        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            if (_stopping || !_paused || _autoPausedByProcess is null || _stayPaused)
                return GetDiagnosticInfo();

            if (_driverUnloader.IsStopPending() &&
                _driverUnloader.WhyLoaded(out bool stopPending, out _) is not null && stopPending)
            {
                return GetDiagnosticInfo();
            }

            bool driverWasUnloaded = _driverUnloader.IsUnloaded();
            lock (_driverReasonLock)
            {
                _engineError = null;
                _resumeRefusal = null;
                _refusalHolders = [];
            }
            Interlocked.Increment(ref _engineChangeVersion);
            MarkDriverChanging(LoadingReason, nothingHoldsIt: driverWasUnloaded);
            try
            {
                try
                {
                    await _interceptor.StopAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error closing the packet interceptor before auto-resume");
                }

                if (await TryStartInterceptorAsync(shutdownToken))
                {
                    var previousTrigger = _autoPausedByProcess;
                    _engineError = null;
                    _paused = false;
                    _autoPausedByProcess = null;
                    SetDriverReason(null);
                    _stateStore.ClearLastError("engine");
                    EnsureBackgroundStarted();
                    _logger.LogInformation("Packet engine automatically resumed after {Process} exited", previousTrigger);
                }
                else
                {
                    // Clear the trigger because the watched process has already exited; leaving it set
                    // would cause the 2s loop to retry indefinitely and display a false "while X is running" label.
                    _autoPausedByProcess = null;
                    if (driverWasUnloaded && !shutdownToken.IsCancellationRequested)
                        UnloadDriver(shutdownToken);
                    else
                        SetDriverReason(_driverUnloader.WhyLoaded(out _));
                }
            }
            finally
            {
                Interlocked.Increment(ref _engineChangeVersion);
                _changingDriver = false;
            }
        }
        finally
        {
            _engineGate.Release();
        }
        return GetDiagnosticInfo();
    }

    /// <summary>This service's version, as the status gives it, such as 1.4.1.</summary>
    private static readonly string? ServiceVersion = typeof(EngineLifecycleController).Assembly.GetName().Version?.ToString(3);

    /// <param name="unloadDriver">
    /// Whether the driver goes with the engine, as a pause takes it. People stop the service before a
    /// game that won't run beside it. Not when Windows is shutting down, which unloads it anyway, so
    /// the 2 second wait would only hold up the restart.
    /// </param>
    public async Task ShutdownAsync(Func<Task> stopBackgroundWork, Action saveState, bool unloadDriver)
    {
        _stopping = true;
        await _engineGate.WaitAsync(CancellationToken.None);
        try
        {
            await stopBackgroundWork();

            // Only a driver this engine had open, a loop that gave up included. Paused, it's already
            // gone or another program's.
            bool hadDriver = _interceptor.HasDriverOpen;
            try
            {
                await _interceptor.StopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error stopping packet interceptor during shutdown");
            }

            saveState();
            // After the save, so a slow stop can't cost it.
            if (unloadDriver && hadDriver)
                UnloadUnlessHeld();
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <summary>
    /// The service stop's unload. While another program holds the driver, a stop would stay pending
    /// and refuse every new open, this service's next start too (an upgrade's), until that program
    /// closes it, so the driver stays loaded then, as the installer leaves it. A pause unloads it
    /// anyway: the player asked for it gone, and is told who holds it.
    /// </summary>
    private void UnloadUnlessHeld()
    {
        var holders = _driverUnloader.OtherHolders();
        if (holders.Count > 0)
        {
            _logger.LogInformation("The WinDivert driver stays loaded while other programs have it open: {Programs}",
                string.Join(", ", holders.Select(holder => holder.Name).Distinct(StringComparer.OrdinalIgnoreCase)));
            return;
        }
        // The stop's own token is cancelled by now.
        UnloadDriver(CancellationToken.None);
    }

    public DiagnosticInfo GetDiagnosticInfo()
    {
        int changeVersion = Volatile.Read(ref _engineChangeVersion);
        bool changingDriver = _changingDriver;
        bool paused = _paused;
        string? driverLoadedReason = paused && !changingDriver ? RecheckDriver() : _driverLoadedReason;

        var running = _interceptor.IsRunning;
        if (!paused && !running && _paused)
        {
            paused = true;
            driverLoadedReason = _driverLoadedReason;
        }
        var engineError = _engineError;
        bool settled = (changeVersion & 1) == 0 && changeVersion == Volatile.Read(ref _engineChangeVersion);
        if (!settled && running == paused)
        {
            running = _interceptor.IsRunning;
            paused = _paused;
            if (paused)
                driverLoadedReason = _driverLoadedReason;
            engineError = _engineError;
            if (!running && !paused && engineError is null)
                running = _interceptor.IsRunning;
        }
        if (engineError is null && settled && _engineStarted && !running && !_stopping && !paused)
            engineError = StoppedAfterErrors;

        if (_stayPaused && !paused && running && !_stopping)
            RetryClearingStayPaused();

        var network = _ruleEngine.Network;
        var activeProfile = _ruleEngine.ActiveProfile;
        return new DiagnosticInfo
        {
            ServiceVersion = ServiceVersion,
            Running = running,
            EngineError = engineError,
            Paused = paused,
            StayPaused = _stayPaused,
            PausedUntil = paused ? PausedUntil : null,
            AutoPausedByProcess = paused ? _autoPausedByProcess : null,
            DriverLoadedReason = paused ? driverLoadedReason : null,
            ChangesRefused = _controlPlane.ChangesRefused,
            Problem = _controlPlane.SaveProblems.Newest ?? RoutedTrafficProblem(running),
            DriverBlockWarnedAt = _driverBlockWatch.WarnedAt,
            ActiveFlows = running ? _flowTracker.GetActiveConnections().Count : 0,
            ActiveRules = _ruleEngine.GetAllRules().Count(rule => rule.IsActiveNow(network, activeProfile)),
            ActiveProfile = activeProfile,
            Network = network,
            StartedAt = _startedAt,
            PacketsDelayed = _interceptor.TotalDelayed,
            PacketsDropped = _interceptor.TotalDropped,
            PacketsSent = _interceptor.TotalSent,
            PacketsBlocked = _interceptor.TotalBlocked
        };
    }

    /// <summary>
    /// Only the whole-PC limit counts traffic the PC routes for others, so without one there's
    /// nothing wrong to report.
    /// </summary>
    private ServiceProblem? RoutedTrafficProblem(bool running) =>
        running && _interceptor.ForwardLayerError is { } reason && _controlPlane.PcLimitInForceProvider?.Invoke() is not null
            ? ServiceProblem.Of(ServiceProblemKinds.RoutedTraffic, file: null, reason)
            : null;

    public static string DescribeStartFailure(Exception ex) => ex switch
    {
        WinDivertOpenException open => $"{open.Reason} (Windows error {open.NativeErrorCode})",
        DllNotFoundException => "WinDivert.dll is missing next to the service. Reinstall OpenNetLimit.",
        _ => ex.Message
    };

    /// <summary>
    /// Removes a stay-paused marker a resume couldn't. Under the engine gate, so a pause asking to
    /// stay paused can't write the marker between the check and the delete, and never more often
    /// than <see cref="StayPausedRetryEvery"/>, so a marker that never goes doesn't log a warning
    /// on every status read. A pause or resume holding the gate (this read can be its own) skips it.
    /// </summary>
    private void RetryClearingStayPaused()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastStayPausedRetryMs);
        if (last >= 0 && now - last < (long)StayPausedRetryEvery.TotalMilliseconds)
            return;
        if (!_engineGate.Wait(0))
            return;
        try
        {
            if (_stayPaused && !_paused && !_stopping)
            {
                Interlocked.Exchange(ref _lastStayPausedRetryMs, now);
                _stayPaused = _stateStore.SetStayPausedMarker(false);
            }
        }
        finally
        {
            _engineGate.Release();
        }
    }

    private void EnsureBackgroundStarted()
    {
        if (_backgroundStarted)
            return;
        _backgroundStarted = true;
        _startBackgroundWork();
    }

    private async Task<bool> TryStartInterceptorAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _interceptor.StartAsync(stoppingToken);
            _engineStarted = true;
            // New loops, so a stall from here on is a new one, reported even after a pause ended the last.
            _stalledLoopSeen = null;
            _logger.LogInformation("Packet interceptor started");
            if (_interceptor is WinDivertInterceptor winDivert)
            {
                if (winDivert.EtwDns.IsRunning)
                    _logger.LogInformation("ETW DNS attribution active (Microsoft-Windows-DNS-Client Events 3006/3008)");
                else if (winDivert.EtwDns.DegradedReason is { } etwReason)
                    _logger.LogWarning("ETW DNS attribution degraded: {Reason}", etwReason);
                // Its failure to open is logged where it happens.
                if (winDivert.SocketLayerOpen)
                    _logger.LogInformation("Socket-layer connect reports active, so new connections are named before their first packet");
            }
            CheckWinDivertDriverSignature();
            _driverBlockWatch.EngineStarted();
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("The service stopped before the packet engine finished starting");
            return false;
        }
        catch (Exception ex)
        {
            _engineError = DescribeStartFailure(ex);
            var hint = $"Failed to start packet interceptor: {_engineError}\n" +
                       "Other things to check:\n" +
                       "  - WinDivert driver not found or inaccessible\n" +
                       "  - HVCI (Memory Integrity) is enabled and blocking the driver\n" +
                       $"  - Antivirus/EDR is blocking {WinDivertDriverFile.Name}\n" +
                       "  - The Windows Driver Policy is blocking the driver (Windows 11 24H2+)\n" +
                       "  - Service is not running with administrator privileges\n" +
                       "See: https://github.com/SysAdminDoc/OpenNetLimit/blob/main/docs/enterprise-driver-deployment.md\n" +
                       $"Error: {ex.Message}";
            _stateStore.RecordLastError("engine", hint);
            _logger.LogCritical(ex, "Failed to start packet interceptor; check {ErrorFile} for troubleshooting steps", _stateStore.LastErrorPath);
            return false;
        }
    }

    private void MarkDriverChanging(string placeholder = UnloadingReason, bool nothingHoldsIt = false)
    {
        lock (_driverReasonLock)
        {
            if (nothingHoldsIt || _driverLoadedReason is null or UnloadingReason or LoadingReason)
                _driverLoadedReason = placeholder;
            _driverReasonVersion++;
            _changingDriver = true;
        }
    }

    private void SetDriverReason(string? reason)
    {
        lock (_driverReasonLock)
        {
            _driverLoadedReason = reason;
            _driverReasonVersion++;
        }
    }

    private void UnloadDriver(CancellationToken shutdownToken)
    {
        MarkDriverChanging();
        try
        {
            var reason = _driverUnloader.Unload(shutdownToken);
            SetDriverReason(reason);
            if (reason is null)
                _logger.LogInformation("The WinDivert driver is unloaded");
            else
                _logger.LogWarning("The WinDivert driver is still loaded: {Reason}", reason);
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            _logger.LogInformation("The service stopped before the WinDivert driver finished unloading");
        }
        finally
        {
            _changingDriver = false;
        }
    }

    private string? RecheckDriver()
    {
        if (WhenRecheckingDriver is { } hook)
        {
            WhenRecheckingDriver = null;
            hook();
        }

        string? known;
        int version;
        IReadOnlyList<DriverHolder> refusalHolders;
        lock (_driverReasonLock)
        {
            if (_changingDriver || !_paused)
                return _driverLoadedReason;
            known = _driverLoadedReason;
            version = _driverReasonVersion;
            refusalHolders = _resumeRefusal is null ? [] : _refusalHolders;
        }

        string? now;
        bool holdersClosed = false;
        if (known is not null)
        {
            if (!_driverUnloader.IsUnloaded())
            {
                // A refusal names the programs that held the driver when Resume was clicked. Once
                // every one of them has closed (told by process ID and start time, so one that
                // closed and started again counts as closed), what it says is out of date even
                // though the driver is still loaded: something else may hold it now. It's read again.
                if (refusalHolders.Count == 0 || refusalHolders.Any(_driverUnloader.IsRunning))
                    return known;
                now = _driverUnloader.WhyLoaded(out _);
                holdersClosed = true;
            }
            else
            {
                now = null;
            }
        }
        else
        {
            if (_driverUnloader.IsUnloaded())
                return null;
            now = _driverUnloader.WhyLoaded(out _);
            if (now is null)
                return null;
        }

        lock (_driverReasonLock)
        {
            if (version != _driverReasonVersion)
                return _driverLoadedReason;
            _driverLoadedReason = now;
            _driverReasonVersion++;
            if ((now is null || holdersClosed) && _resumeRefusal is { } refusal)
            {
                if (ReferenceEquals(_engineError, refusal))
                    _engineError = null;
                _resumeRefusal = null;
                _refusalHolders = [];
            }
        }
        return now;
    }

    private void CheckWinDivertDriverSignature()
    {
        try
        {
            var driverDir = WinDivertInterceptor.DriverFolder();
            var driverPath = Path.Combine(driverDir, WinDivertDriverFile.Name);
            if (!File.Exists(driverPath))
                driverPath = Path.Combine(driverDir, "WinDivert.sys");
            if (!File.Exists(driverPath))
            {
                var assemblyDir = Path.GetDirectoryName(typeof(WinDivert).Assembly.Location);
                if (assemblyDir is not null)
                {
                    driverPath = Path.Combine(assemblyDir, WinDivertDriverFile.Name);
                    if (!File.Exists(driverPath))
                        driverPath = Path.Combine(assemblyDir, "WinDivert.sys");
                }
            }
            if (!File.Exists(driverPath))
            {
                _logger.LogWarning("WinDivert driver binary not found for signature check");
                return;
            }

            try
            {
#pragma warning disable SYSLIB0057
                using var baseCert = X509Certificate.CreateFromSignedFile(driverPath);
#pragma warning restore SYSLIB0057
                using var cert = new X509Certificate2(baseCert);
                // Its end date says nothing here: the signature is timestamped, so it stays valid.
                _logger.LogInformation("WinDivert driver signed by {Signer}",
                    cert.GetNameInfo(X509NameType.SimpleName, forIssuer: true));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't read a signature on the WinDivert driver. Windows won't load it without one, " +
                    "so the file may be damaged or replaced");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WinDivert signature check skipped");
        }
    }
}
