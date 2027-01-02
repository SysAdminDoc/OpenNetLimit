using System.Security.Principal;
using System.Text.Json.Nodes;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service;

public class EngineWorker : BackgroundService
{
    internal const string UnloadingReason = EngineLifecycleController.UnloadingReason;
    internal const string LoadingReason = EngineLifecycleController.LoadingReason;

    internal static readonly string DefaultDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OpenNetLimit");

    private readonly IPacketInterceptor _interceptor;
    private readonly IRuleEngine _ruleEngine;
    private readonly IRateLimiter _rateLimiter;
    private readonly LineFollower _lineFollower;
    private readonly IFlowTracker _flowTracker;
    private readonly ITrafficMonitor _trafficMonitor;
    private readonly IServiceHosts? _serviceHosts;
    private readonly IProcessFamilies? _families;
    private readonly AskGate? _askGate;
    private readonly INetworkWatcher? _network;
    private readonly AuthenticodeSignerCache? _signerCache;
    private readonly Func<CancellationToken, Task> _runControlPipe;
    private readonly Func<bool> _isAdmin;
    private readonly BandwidthAlertTracker _alertTracker;
    private readonly PluginManager _pluginManager;
    private readonly ControlPlaneState _controlPlane;
    private readonly ILogger<EngineWorker> _logger;

    private readonly StateFileStore _stateStore;
    private readonly EngineLifecycleController _lifecycle;
    private readonly PeriodicMaintenanceRunner _maintenance;
    private readonly AutoPauseWatcher _autoPauseWatcher;
    // Kept as a direct field referencing _lifecycle.DriverReasonLock for concurrency tests.
    private readonly object _driverReasonLock;

    private RuleReconciler? _reconciler;
    private QuotaTracker? _quotaTracker;
    private bool _stateLoaded;
    private bool _prerequisitesMet;
    private readonly CancellationTokenSource _shutdown = new();
    private volatile WholePcLimit _pcLimit = WholePcLimit.Off;
    private volatile MeteredNetworks _meteredNetworks = new();

    /// <summary>Answers to Ask mode prompts, one at a time.</summary>
    private readonly object _askAnswerLock = new();

    /// <summary>Held from reading the network until Ask mode has it, so an older read never lands last.</summary>
    private readonly object _askMeteredLock = new();

    private readonly object _profilesLock = new();
    private ProfilesState _profiles = new();

    /// <summary>What chose the profile the rules go by, kept in step with it under <see cref="_profilesLock"/>.</summary>
    private volatile ProfileChoice _profileChoice = new(ProfileChooser.Nothing);

    /// <summary>Tests hold the boot start here so a pause or resume can get in first.</summary>
    internal Task? BootStartHold { get; set; }

    /// <summary>Tests run this once as a status read starts rechecking the driver, to race it.</summary>
    internal Action? WhenRecheckingDriver
    {
        get => _lifecycle.WhenRecheckingDriver;
        set => _lifecycle.WhenRecheckingDriver = value;
    }

    /// <summary>How often a status read tries again to remove a stay-paused marker a resume couldn't. Tests shorten it.</summary>
    internal TimeSpan StayPausedRetryEvery
    {
        get => _lifecycle.StayPausedRetryEvery;
        set => _lifecycle.StayPausedRetryEvery = value;
    }

    /// <summary>The clock a timed pause's end is shown by. Tests set their own.</summary>
    internal Func<DateTime> UtcNow
    {
        get => _lifecycle.UtcNow;
        set => _lifecycle.UtcNow = value;
    }

    /// <summary>The tick count a timed pause runs on. Tests set their own.</summary>
    internal Func<long> TickMs
    {
        get => _lifecycle.TickMs;
        set => _lifecycle.TickMs = value;
    }

    /// <summary>Copies a file. Tests make it fail.</summary>
    internal Action<string, string> CopyFile
    {
        get => _stateStore.CopyFile;
        set => _stateStore.CopyFile = value;
    }

    /// <summary>Waits between sharing-violation retries when loading state files. Tests replace with a no-op.</summary>
    internal Action<TimeSpan> RetrySleep
    {
        get => _stateStore.RetrySleep;
        set => _stateStore.RetrySleep = value;
    }

    public EngineWorker(
        IPacketInterceptor interceptor,
        IRuleEngine ruleEngine,
        IRateLimiter rateLimiter,
        IFlowTracker flowTracker,
        ITrafficMonitor trafficMonitor,
        PipeServer pipeServer,
        BandwidthAlertTracker alertTracker,
        PluginManager pluginManager,
        ControlPlaneState controlPlane,
        DriverUnloader driverUnloader,
        IServiceHosts serviceHosts,
        AskGate askGate,
        INetworkWatcher network,
        AuthenticodeSignerCache signerCache,
        IProcessFamilies families,
        ILogger<EngineWorker> logger)
        : this(interceptor, ruleEngine, rateLimiter, flowTracker, trafficMonitor, pipeServer.StartAsync,
            alertTracker, pluginManager, controlPlane, logger, DefaultDataDir, IsRunningAsAdmin, driverUnloader,
            serviceHosts, askGate, network, signerCache: signerCache, families: families)
    {
        // Nothing can ask the service while another program holds its pipe's name, so why goes in
        // last-error.txt too.
        pipeServer.NameTakenChanged = reason =>
        {
            if (reason is null)
                _stateStore.ClearLastError("pipe");
            else
                _stateStore.RecordLastError("pipe", reason);
        };
    }

    internal EngineWorker(
        IPacketInterceptor interceptor,
        IRuleEngine ruleEngine,
        IRateLimiter rateLimiter,
        IFlowTracker flowTracker,
        ITrafficMonitor trafficMonitor,
        Func<CancellationToken, Task> runControlPipe,
        BandwidthAlertTracker alertTracker,
        PluginManager pluginManager,
        ControlPlaneState controlPlane,
        ILogger<EngineWorker> logger,
        string dataDir,
        Func<bool> isAdmin,
        DriverUnloader driverUnloader,
        IServiceHosts? serviceHosts = null,
        AskGate? askGate = null,
        INetworkWatcher? network = null,
        AutoPauseWatcher? autoPauseWatcher = null,
        AuthenticodeSignerCache? signerCache = null,
        DriverBlockWatch? driverBlockWatch = null,
        IProcessFamilies? families = null)
    {
        _interceptor = interceptor;
        _serviceHosts = serviceHosts;
        _families = families;
        _askGate = askGate;
        _network = network;
        _signerCache = signerCache;
        _ruleEngine = ruleEngine;
        _rateLimiter = rateLimiter;
        _lineFollower = new LineFollower(rateLimiter, trafficMonitor, () => interceptor.IsRunning);
        _flowTracker = flowTracker;
        _trafficMonitor = trafficMonitor;
        _runControlPipe = runControlPipe;
        _alertTracker = alertTracker;
        _pluginManager = pluginManager;
        _controlPlane = controlPlane;
        _controlPlane.Signers = signerCache;
        _logger = logger;
        _isAdmin = isAdmin;
        _autoPauseWatcher = autoPauseWatcher ?? new AutoPauseWatcher();

        driverBlockWatch ??= new DriverBlockWatch(logger);
        _stateStore = new StateFileStore(dataDir, controlPlane, logger);
        _maintenance = new PeriodicMaintenanceRunner(
            trafficMonitor, flowTracker, alertTracker, controlPlane, _stateStore.StatsDbPath,
            () => _quotaTracker, () => _reconciler, SaveQuotas, driverBlockWatch, logger, WatchProgramsAsync);
        _lifecycle = new EngineLifecycleController(
            interceptor, ruleEngine, flowTracker, driverUnloader, controlPlane, _stateStore,
            driverBlockWatch, _maintenance.Start, logger);
        _driverReasonLock = _lifecycle.DriverReasonLock;
    }

    // Since .NET 10 the host runs ExecuteAsync on a thread-pool thread and starts the next
    // hosted service (the REST API) right away, so the saved rules load here, before
    // base.StartAsync returns, or the API and pipe could answer with an empty rule set.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("OpenNetLimit engine starting");
        _controlPlane.DiagnosticProvider = GetDiagnosticInfo;

        _prerequisitesMet = ValidatePrerequisites();
        if (_prerequisitesMet)
        {
            _stateStore.ClearLastError();
            _stateStore.EnsureDataDirectory();
            LoadState(_shutdown.Token);
        }
        else
        {
            _logger.LogCritical("Prerequisite validation failed; the packet engine will not start");
            _controlPlane.ChangesRefused =
                "The service isn't running as administrator, so it didn't load your rules and can't save changes to them.";
        }

        _controlPlane.QuotaTracker = _quotaTracker;
        _controlPlane.ConnectionLogProvider = () => _interceptor.GetRecentConnectionLog(200);
        _controlPlane.PauseHandler = PauseAsync;
        _controlPlane.TimedPauseHandler = PauseForAsync;
        _controlPlane.ResumeHandler = ResumeAsync;
        _controlPlane.PcLimitProvider = () => _pcLimit;
        _controlPlane.PcLimitInForceProvider = () => _rateLimiter.PcLimit;
        _controlPlane.PcLimitHandler = SetPcLimit;
        _controlPlane.PcLimitChangeHandler = ChangePcLimit;
        _controlPlane.HistoryRetentionProvider = () => _maintenance.RetentionStatus;
        _controlPlane.HistoryRetentionHandler = ChangeHistoryRetention;
        _controlPlane.LimitOverrunsProvider = _trafficMonitor.GetLimitOverruns;
        _controlPlane.FollowingLineProvider = () => _lineFollower.Status;
        _controlPlane.OpenConnectionsProvider = _interceptor.GetOpenConnections;
        _controlPlane.CloseConnectionHandler = _interceptor.CloseConnection;
        _controlPlane.AskStatusProvider = AskStatus;
        _controlPlane.AskModeHandler = SetAskMode;
        _controlPlane.AskWhenMeteredHandler = SetAskWhenMetered;
        _controlPlane.AskAnswerHandler = AnswerAsk;
        _controlPlane.AutoPauseProvider = () => _autoPauseWatcher.GetConfig();
        _controlPlane.AutoPauseHandler = UpdateAutoPauseConfigAsync;
        _controlPlane.ProfilesProvider = GetProfilesSnapshot;
        _controlPlane.ProfileCreateHandler = CreateProfile;
        _controlPlane.ProfileSwitchHandler = SwitchProfile;
        _controlPlane.ProfileDeleteHandler = DeleteProfile;
        _controlPlane.ProfileAutomaticHandler = UseAutomaticProfile;
        _controlPlane.ProfileTriggersHandler = SetProfileTriggers;
        _controlPlane.ProfilePcLimitHandler = SetProfilePcLimit;
        _controlPlane.ProfileChoiceProvider = () => _profileChoice;
        _controlPlane.MeteredNetworksProvider = () => _meteredNetworks;
        _controlPlane.MeteredNetworksHandler = SetMeteredNetworks;
        _controlPlane.BackupHandler = BackUp;
        _controlPlane.RestoreHandler = RestoreAsync;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _lineFollower.Stop();
        await _shutdown.CancelAsync();
        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        if (_signerCache is not null)
            _signerCache.PublisherVerified -= OnPublisherVerified;
        _lineFollower.Stop();
        if (!_shutdown.IsCancellationRequested)
            _shutdown.Cancel();
        base.Dispose();
        _shutdown.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_prerequisitesMet)
        {
            if (BootStartHold is { } hold)
                await hold;
            await _lifecycle.StartAtBootAsync(stoppingToken, _shutdown.Token, _autoPauseWatcher.FindActiveTrigger());
        }

        // The control pipe stays up even when the engine can't start. Without it the app
        // could only report "Service not running" and never the reason.
        _ = Task.Run(() => RunPipeServer(stoppingToken), stoppingToken);
        _logger.LogInformation("IPC pipe server started");

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("OpenNetLimit engine stopping");
        }

        await ShutdownGracefully();
    }

    internal async Task<DiagnosticInfo> PauseAsync(bool stayPaused, CancellationToken cancellationToken) =>
        _controlPlane.Stamp(await _lifecycle.PauseAsync(_prerequisitesMet, stayPaused, cancellationToken, _shutdown.Token));

    /// <summary>Pauses until the engine resumes by itself after <paramref name="duration"/>.</summary>
    internal async Task<DiagnosticInfo> PauseForAsync(TimeSpan duration, CancellationToken cancellationToken) =>
        _controlPlane.Stamp(await _lifecycle.PauseAsync(_prerequisitesMet, stayPaused: false, cancellationToken, _shutdown.Token, duration));

    internal async Task<DiagnosticInfo> ResumeAsync(CancellationToken cancellationToken) =>
        _controlPlane.Stamp(await _lifecycle.ResumeAsync(_prerequisitesMet, cancellationToken, _shutdown.Token));

    internal DiagnosticInfo GetDiagnosticInfo() => _controlPlane.Stamp(_lifecycle.GetDiagnosticInfo());

    internal async Task<AutoPauseConfig> UpdateAutoPauseConfigAsync(AutoPauseConfig config)
    {
        _stateStore.SaveAutoPauseConfig(config, normalized => _autoPauseWatcher.SetConfig(normalized));
        await EvaluateAutoPauseAsync(_shutdown.Token);
        return _autoPauseWatcher.GetConfig();
    }

    /// <summary>Every 2 seconds: programs that started or closed can switch the profile and pause the engine.</summary>
    private Task WatchProgramsAsync(CancellationToken ct)
    {
        if (_prerequisitesMet && !ct.IsCancellationRequested)
            EvaluateProfile();
        return EvaluateAutoPauseAsync(ct);
    }

    internal async Task EvaluateAutoPauseAsync(CancellationToken ct)
    {
        if (!_prerequisitesMet || ct.IsCancellationRequested)
            return;

        // A packet loop that stopped answering is reported, and the engine started again once it's back.
        await _lifecycle.RecoverStalledEngineAsync(ct, _shutdown.Token);

        // A timed pause that ran out ends here, every 2 seconds like the rest, so it can't fight auto-pause.
        if (_lifecycle.TimedPauseEnded)
            await _lifecycle.EndTimedPauseAsync(_prerequisitesMet, _autoPauseWatcher.FindActiveTrigger(), ct, _shutdown.Token);

        var eval = _autoPauseWatcher.Evaluate(
            isPaused: _lifecycle.IsPaused,
            isAutoPaused: _lifecycle.AutoPausedByProcess is not null,
            isStayPaused: _lifecycle.IsStayPaused,
            currentTrigger: _lifecycle.AutoPausedByProcess);

        switch (eval.Decision)
        {
            case AutoPauseDecision.Pause when eval.TriggerProcess is not null:
                await _lifecycle.PauseForAutoPauseAsync(_prerequisitesMet, eval.TriggerProcess, ct, _shutdown.Token);
                break;
            case AutoPauseDecision.UpdateTrigger when eval.TriggerProcess is not null:
                await _lifecycle.UpdateAutoPauseTriggerAsync(eval.TriggerProcess, ct);
                break;
            case AutoPauseDecision.Resume:
                await _lifecycle.ResumeFromAutoPauseAsync(_prerequisitesMet, ct, _shutdown.Token);
                break;
        }
    }

    internal static string DescribeStartFailure(Exception ex) => EngineLifecycleController.DescribeStartFailure(ex);

    internal static bool IsKeptCopy(string candidate, string name) => StateFileStore.IsKeptCopy(candidate, name);

    internal static TimeSpan UntilNextMinute(DateTime now) => PeriodicMaintenanceRunner.UntilNextMinute(now);

    private void LoadState(CancellationToken stoppingToken)
    {
        _quotaTracker = new QuotaTracker(
            _ruleEngine,
            _trafficMonitor,
            publisherResolver: _signerCache is not null ? _signerCache.GetVerifiedPublisher : null)
        {
            UsedSince = _maintenance.UsedSince
        };
        _reconciler = new RuleReconciler(_ruleEngine, _rateLimiter, _flowTracker, _quotaTracker, _serviceHosts,
            tokenCheck: ProtectedProcesses.CheckToken, families: _families);
        _reconciler.Reconciled += _interceptor.CloseBlocked;
        if (_signerCache is not null)
            _signerCache.PublisherVerified += OnPublisherVerified;
        if (_serviceHosts is not null)
            _serviceHosts.Changed += OnServicesChanged;
        if (_families is not null)
            _families.Changed += OnFamiliesChanged;
        _meteredNetworks = _stateStore.LoadMeteredNetworks();
        if (_network is not null)
        {
            // Subscribed before the first read is handed over, so a change in between isn't missed.
            _network.Changed += OnNetworkChanged;
            _ruleEngine.Network = CurrentNetwork;
        }
        if (_ruleEngine is RuleEngine concreteEngine)
        {
            concreteEngine.OnRulesChanged += () =>
            {
                try { _reconciler.ReconcileAfterRuleChange(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Rule reconciliation failed"); }
                SaveQuotas();
            };
            concreteEngine.OnRulesChanged += SaveRules;
            // After the save, which is what lets Ask mode on again when rules.json hadn't loaded.
            concreteEngine.OnRulesChanged += UpdateAskMetered;
        }
        _alertTracker.OnRulesChanged += SaveAlerts;

        _quotaTracker.OnQuotaWarning += (name, state) =>
        {
            _logger.LogWarning("Quota warning for {Process}: {Percent}% used ({Used}/{Limit} bytes)",
                name, state.PercentUsed, state.UsedBytes, state.LimitBytes);
            DispatchPluginEvent("quota.warning", state, stoppingToken);
        };
        _quotaTracker.OnQuotaExceeded += (name, state) =>
        {
            _logger.LogWarning("Quota exceeded for {Process}: {Used}/{Limit} bytes — action: {Action}",
                name, state.UsedBytes, state.LimitBytes, state.Action);
            DispatchPluginEvent("quota.exceeded", state, stoppingToken);
        };
        _alertTracker.OnAlert += alert =>
        {
            _logger.LogWarning("Bandwidth alert: {Message}", alert.Message);
            DispatchPluginEvent("alert.triggered", alert, stoppingToken);
        };

        // First, so saved quotas are in before anything can run the first quota update.
        _stateStore.LoadQuotas(_quotaTracker);
        _stateStore.LoadRuleMatches(_ruleEngine);
        _stateStore.LoadRules(_ruleEngine);
        _stateStore.LoadAlerts(_alertTracker);
        lock (_profilesLock)
        {
            _pcLimit = _stateStore.LoadPcLimit();
            _profiles = _stateStore.LoadProfiles();
            ApplyProfile();
        }
        _maintenance.SetRetention(_stateStore.LoadHistoryRetention());
        _stateStore.LoadAskMode(_askGate);
        UpdateAskMetered();
        _autoPauseWatcher.SetConfig(_stateStore.LoadAutoPauseConfig());
        LoadPlugins();
        StartQuotaCounts();
        _families?.Refresh();
        _reconciler.Reconcile();
        _stateLoaded = true;
    }

    private bool ValidatePrerequisites()
    {
        if (_isAdmin())
            return true;

        _lifecycle.SetPrerequisiteFailure(WinDivertOpenException.DescribeError(5));
        _logger.LogError("OpenNetLimit requires administrator privileges to load the WinDivert driver");
        _stateStore.RecordLastError("engine", "Service not running as administrator");
        return false;
    }

    private static bool IsRunningAsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void SaveRules() => _stateStore.SaveTracked(_stateStore.RulesFile, _ruleEngine.SaveRules, "rules", atStop: false);

    private void SaveAlerts() => _stateStore.SaveTracked(_stateStore.AlertsFile, _alertTracker.SaveRules, "alert rules", atStop: false);

    /// <summary>Keeps what the data caps used and what the rules matched.</summary>
    private void SaveQuotas(bool onlyWhenDue = false)
    {
        _stateStore.SaveQuotas(_quotaTracker, _stateLoaded, onlyWhenDue);
        _stateStore.SaveRuleMatches(_ruleEngine, _stateLoaded, onlyWhenDue);
    }

    private void OnServicesChanged()
    {
        try
        {
            _reconciler?.ReconcileAfterRuleChange();
            SaveQuotas(onlyWhenDue: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rule reconciliation after a service change failed");
        }
    }

    /// <summary>An app whose rule includes the programs it starts started one, or one of them exited.</summary>
    private void OnFamiliesChanged()
    {
        try
        {
            _reconciler?.Reconcile();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rule reconciliation after an app started another failed");
        }
    }

    /// <summary>The network as Windows reports it, metered as well when the user said it is.</summary>
    private NetworkState? CurrentNetwork => _meteredNetworks.ApplyTo(_network?.Current);

    private MeteredNetworks SetMeteredNetworks(MeteredNetworks networks)
    {
        var saved = _stateStore.SaveMeteredNetworks(networks, normalized => _meteredNetworks = normalized);
        OnNetworkChanged();
        return saved;
    }

    /// <summary>
    /// The PC joined or left a network, the connection's cost changed, or the user changed which
    /// networks count as metered. Rules that follow the network go on or off to match. The log
    /// leaves out the networks' names, which can say where the PC is.
    /// </summary>
    private void OnNetworkChanged()
    {
        try
        {
            NetworkState? network;
            lock (_profilesLock)
            {
                // Read with the lock held, so of two changes at once the later one stays.
                network = CurrentNetwork;
                _ruleEngine.Network = network;
                ApplyProfile();
            }
            _logger.LogInformation("The network changed: {Count} connected, metered {Metered}, set by the user {ByUser}",
                network?.NetworkNames.Length ?? 0, network?.Metered, network?.MeteredByUser is not null);
            UpdateAskMetered();
            _reconciler?.ReconcileAfterRuleChange();
            SaveQuotas(onlyWhenDue: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rule reconciliation after a network change failed");
        }
    }

    private AskStatus AskStatus() => _askGate?.Status() ?? new AskStatus();

    internal ProfilesSnapshot GetProfilesSnapshot()
    {
        ProfilesState copy;
        string active;
        ProfileChoice choice;
        lock (_profilesLock)
        {
            copy = _profiles.Clone();
            active = _ruleEngine.ActiveProfile;
            choice = _profileChoice;
        }

        var rules = _ruleEngine.GetAllRules();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            if (!string.IsNullOrWhiteSpace(rule.ProfileName))
            {
                var key = rule.ProfileName.Trim();
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        return new ProfilesSnapshot
        {
            ActiveProfile = active,
            Automatic = copy.IsAutomatic,
            Choice = choice,
            Profiles = copy.Profiles.Select(name => new ProfileSummary
            {
                Name = name,
                IsActive = name.Equals(active, StringComparison.OrdinalIgnoreCase),
                IsDefault = ProfilesState.IsDefaultName(name),
                RuleCount = counts.GetValueOrDefault(name),
                Programs = copy.TriggersOf(name).Programs,
                Networks = copy.TriggersOf(name).Networks,
                PcLimit = copy.PcLimitOf(name)
            }).ToList()
        };
    }

    internal ProfilesSnapshot CreateProfile(string rawName)
    {
        if (!ProfilesState.TryNormalizeName(rawName, out var name, out var error))
            throw new ArgumentException(error ?? "Invalid profile name.");

        lock (_profilesLock)
        {
            if (_profiles.Profiles.Any(p => p.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Profile \"{name}\" already exists.");
            if (_profiles.Profiles.Count >= ProfilesState.MaxProfiles)
                throw new ArgumentException($"Cannot create more than {ProfilesState.MaxProfiles} profiles.");

            var next = _profiles.Clone();
            next.Profiles.Add(name);
            _stateStore.SaveProfiles(next, saved => _profiles = saved);
        }

        _logger.LogInformation("Created rule profile {Profile}", name);
        return GetProfilesSnapshot();
    }

    /// <summary>
    /// Puts the profile in force that a running program or a connected network switches to, or the
    /// one last picked when none does, and the whole-PC limit that goes with it. Call it with
    /// <see cref="_profilesLock"/> held, then reconcile when it says the profile changed.
    /// </summary>
    private bool ApplyProfile()
    {
        var triggered = _profiles.FindTriggered(_autoPauseWatcher.GetRunningPrograms, _ruleEngine.Network);
        _profileChoice = triggered?.Choice
            ?? new ProfileChoice(_profiles.IsAutomatic ? ProfileChooser.Nothing : ProfileChooser.Hand);
        var profile = triggered?.Profile ?? _profiles.ActiveProfile;
        var pcLimit = _profiles.PcLimitOf(profile) ?? _pcLimit;
        // Against the limit as set: while it follows the line, the one in force is lower.
        if (pcLimit != (_lineFollower.Set ?? WholePcLimit.Off))
            _lineFollower.Follow(pcLimit);
        if (profile.Equals(_ruleEngine.ActiveProfile, StringComparison.OrdinalIgnoreCase))
            return false;
        _ruleEngine.ActiveProfile = profile;
        // The program or network stays out of the log, which can end up in a bug report.
        _logger.LogInformation("The active rule profile is now {Profile}, chosen by {Chooser}", profile, _profileChoice.By);
        return true;
    }

    /// <summary>Switches the profile when a listed program started or closed.</summary>
    internal void EvaluateProfile()
    {
        bool changed;
        lock (_profilesLock)
            changed = ApplyProfile();
        if (changed)
            ReconcileAfterProfileChange();
    }

    /// <summary>Saves the change to the profiles, then puts the profile it leaves in force.</summary>
    private ProfilesSnapshot ChangeProfiles(Action<ProfilesState> change)
    {
        bool changed;
        lock (_profilesLock)
        {
            var next = _profiles.Clone();
            change(next);
            _stateStore.SaveProfiles(next, saved => _profiles = saved);
            changed = ApplyProfile();
        }
        if (changed)
            ReconcileAfterProfileChange();
        return GetProfilesSnapshot();
    }

    internal ProfilesSnapshot UseAutomaticProfile() => ChangeProfiles(next => next.Automatic = true);

    internal ProfilesSnapshot SetProfileTriggers(string rawName, string json)
    {
        if (!ProfilesState.TryNormalizeName(rawName, out var name, out var error))
            throw new ArgumentException(error ?? "Invalid profile name.");
        return ChangeProfiles(next => next.Triggers[FindProfile(next, name)] = ProfileTriggers.Apply(json, next.TriggersOf(name)));
    }

    /// <param name="limit">Null takes the profile's own limit away, so it goes by the one for every profile again.</param>
    internal ProfilesSnapshot SetProfilePcLimit(string rawName, WholePcLimit? limit)
    {
        if (!ProfilesState.TryNormalizeName(rawName, out var name, out var error))
            throw new ArgumentException(error ?? "Invalid profile name.");
        return ChangeProfiles(next =>
        {
            var profile = FindProfile(next, name);
            if (limit is null)
                next.PcLimits.Remove(profile);
            else
                next.PcLimits[profile] = limit;
        });
    }

    /// <summary>The profile's name as it was made.</summary>
    private static string FindProfile(ProfilesState state, string name) =>
        state.Profiles.FirstOrDefault(p => p.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Profile \"{name}\" does not exist.");

    internal ProfilesSnapshot SwitchProfile(string rawName)
    {
        if (!ProfilesState.TryNormalizeName(rawName, out var name, out var error))
            throw new ArgumentException(error ?? "Invalid profile name.");

        // Picked by hand, so it stays until someone picks Automatic.
        return ChangeProfiles(next =>
        {
            next.ActiveProfile = FindProfile(next, name);
            next.Automatic = false;
        });
    }

    internal ProfilesSnapshot DeleteProfile(string rawName)
    {
        if (!ProfilesState.TryNormalizeName(rawName, out var name, out var error))
            throw new ArgumentException(error ?? "Invalid profile name.");
        if (ProfilesState.IsDefaultName(name))
            throw new ArgumentException($"The {ProfilesState.DefaultProfileName} profile cannot be deleted.");

        var snapshot = ChangeProfiles(next =>
        {
            var removed = FindProfile(next, name);
            next.Profiles.Remove(removed);
            next.Triggers.Remove(removed);
            next.PcLimits.Remove(removed);
            if (!next.ActiveProfile.Equals(removed, StringComparison.OrdinalIgnoreCase))
                return;
            next.ActiveProfile = ProfilesState.DefaultProfileName;
            // The pick went with the profile, and nobody picked Default.
            next.Automatic = true;
        });
        _logger.LogInformation("Deleted rule profile {Profile}", name);
        return snapshot;
    }

    private void OnPublisherVerified(string path, string? publisher)
    {
        if (_reconciler is not { } reconciler)
            return;
        if (!_ruleEngine.GetAllRules().Any(r => r.Enabled && !string.IsNullOrWhiteSpace(r.PublisherFilter)))
            return;
        try
        {
            reconciler.Reconcile();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rule reconciliation after Authenticode verification failed for {Path}", path);
        }
    }

    private void ReconcileAfterProfileChange()
    {
        try
        {
            _reconciler?.ReconcileAfterRuleChange();
            SaveQuotas(onlyWhenDue: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rule reconciliation after a profile switch failed");
        }
    }

    private AskStatus SetAskMode(bool enabled)
    {
        var gate = _askGate ?? throw new InvalidOperationException("Ask mode isn't available in this service.");
        // Not only when changes are refused: with rules.json unread, every app would be held.
        if (enabled && _stateStore.AskModeRefusal is { } refused)
            throw new InvalidOperationException(refused);
        return _stateStore.SaveAskMode(gate, enabled);
    }

    private AskStatus SetAskWhenMetered(bool on)
    {
        var gate = _askGate ?? throw new InvalidOperationException("Ask mode isn't available in this service.");
        if (on && _controlPlane.ChangesRefused is { } refused)
            throw new InvalidOperationException(refused);
        return _stateStore.SaveAskWhenMetered(gate, on);
    }

    /// <summary>
    /// Tells Ask mode whether the connection is metered. It hears no while Ask mode is refused, so a
    /// hotspot can't turn it on with no rules loaded. A network that couldn't be read changes nothing.
    /// </summary>
    private void UpdateAskMetered()
    {
        if (_askGate is null)
            return;
        lock (_askMeteredLock)
        {
            if (CurrentNetwork is not { } network)
                return;
            bool before = _askGate.Enabled;
            _askGate.SetMetered(network.Metered && _stateStore.AskModeRefusal is null);
            if (_askGate.Enabled != before)
                _logger.LogInformation("Ask mode turned {State} by itself: the connection is {Metered}",
                    before ? "off" : "on", network.Metered ? "metered" : "not metered");
        }
    }

    private AskStatus AnswerAsk(AskAnswer answer)
    {
        var gate = _askGate ?? throw new InvalidOperationException("Ask mode isn't available in this service.");
        // One answer at a time: two clients answering the same prompt both found it waiting and
        // each added a rule. The second now finds it gone.
        lock (_askAnswerLock)
        {
            var prompt = gate.Find(answer.Id)
                ?? throw new KeyNotFoundException("That program isn't waiting for an answer anymore.");
            if (answer.Choice == AskChoice.AllowOnce)
            {
                gate.Resolve(answer.Id, allowOnce: true);
                _logger.LogInformation("Ask mode: {Process} allowed until it exits", prompt.ProcessName);
                return gate.Status();
            }
            if (_controlPlane.ChangesRefused is { } refused)
                throw new InvalidOperationException(refused);
            var rule = AskRules.RuleFor(prompt, answer);
            // The saved path may be a wildcard. The prompt still has the file it came from.
            if (!string.IsNullOrWhiteSpace(rule.PublisherFilter) && _signerCache?.GetVerifiedSigner(prompt.ProcessPath) is { } signer
                && rule.MatchesPublisher(signer.Name))
                rule.PublisherOrganization = signer.Organization;
            _ruleEngine.AddRule(rule);
            foreach (var ranOut in _ruleEngine.GetAllRules().Where(older => AskRules.Replaces(rule, older)).ToList())
                _ruleEngine.RemoveRule(ranOut.Id);
            gate.Resolve(answer.Id, allowOnce: false);
            gate.ResolveCovered((name, path) => _ruleEngine.HasRuleFor(name, path));
            _logger.LogInformation("Ask mode: {Process} answered {Choice}", prompt.ProcessName, answer.Choice);
            return gate.Status();
        }
    }

    private WholePcLimit SetPcLimit(WholePcLimit limit) => UpdatePcLimit(_ => limit);

    private WholePcLimit ChangePcLimit(WholePcLimitChange change) => UpdatePcLimit(change.ApplyTo);

    /// <summary>Changes the limit for every profile. While the active one has its own, that stays in force.</summary>
    private WholePcLimit UpdatePcLimit(Func<WholePcLimit, WholePcLimit> update)
    {
        lock (_profilesLock)
        {
            return _stateStore.UpdatePcLimit(
                () => _pcLimit,
                update,
                limit =>
                {
                    _pcLimit = limit;
                    if (_profiles.PcLimitOf(_ruleEngine.ActiveProfile) is null)
                        _lineFollower.Follow(limit);
                });
        }
    }

    private SetupBackup CurrentSetup()
    {
        lock (_profilesLock)
        {
            return new SetupBackup
            {
                Rules = JsonNode.Parse(_ruleEngine.ExportRules())!.AsArray(),
                Alerts = [.. _alertTracker.GetRules()],
                Profiles = _profiles.Clone(),
                PcLimit = _pcLimit,
                AutoPause = _autoPauseWatcher.GetConfig(),
                AskMode = _stateStore.SavedAskMode,
                MeteredNetworks = _meteredNetworks
            };
        }
    }

    private JsonNode BackUp()
    {
        // Either way it would look like a good backup with no rules in it.
        if (_controlPlane.ChangesRefused is { } refused)
            throw new InvalidOperationException(refused);
        if (_stateStore.UnreadFile is { } path)
            throw new InvalidOperationException(
                $"{path} didn't load, so a backup would leave out what's in it. Fix the file and restart the OpenNetLimit service first.");
        return CurrentSetup().ToJson();
    }

    private async Task<RestoreResult> RestoreAsync(string json, bool preview)
    {
        var backup = SetupBackup.Parse(json);
        if (backup is { Rules: null, AskMode.Enabled: true } && _stateStore.AskModeRefusal is { } refused)
            throw new InvalidOperationException(refused);
        var before = CurrentSetup();
        var result = new RestoreResult(preview, before.CountsOver(before), backup.CountsOver(before));

        // First, since the engine checks them all before it changes one. Everything else is checked by now.
        if (backup.Rules is { } rules)
            _ruleEngine.ImportRules(rules.ToJsonString(), replace: true, checkOnly: preview);
        if (preview)
            return result;
        if (backup.Alerts is { } alerts)
            _alertTracker.ReplaceRules(alerts);
        if (backup.MeteredNetworks is { } networks)
            SetMeteredNetworks(networks);
        if (backup.PcLimit is { } pcLimit)
            SetPcLimit(pcLimit);
        if (backup.Profiles is { } profiles)
        {
            ChangeProfiles(next =>
            {
                next.ActiveProfile = profiles.ActiveProfile;
                next.Profiles = profiles.Profiles;
                next.Automatic = profiles.Automatic;
                next.Triggers = profiles.Triggers;
                next.PcLimits = profiles.PcLimits;
            });
        }
        if (backup.AskMode is { } askMode && _askGate is { } gate)
        {
            _stateStore.SaveAskMode(gate, askMode.Enabled);
            _stateStore.SaveAskWhenMetered(gate, askMode.AskWhenMetered);
        }
        _logger.LogInformation("Restored a backup: {Rules} rules, {Alerts} alerts and {Profiles} profiles are in force",
            result.After.Rules, result.After.Alerts, result.After.Profiles);
        // Last, since it can pause the engine at once.
        if (backup.AutoPause is { } autoPause)
            await UpdateAutoPauseConfigAsync(autoPause);
        return result;
    }

    private HistoryRetentionStatus ChangeHistoryRetention(HistoryRetentionChange change)
    {
        var before = _stateStore.UpdateHistoryRetention(
            () => _maintenance.RetentionStatus.Retention, change, _maintenance.SetRetention);
        return _maintenance.RetentionStatus with { Previous = before };
    }

    private void LoadPlugins()
    {
        try
        {
            var plugins = _pluginManager.Reload();
            _logger.LogInformation("Loaded {Count} plugins", plugins.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load plugins");
            _stateStore.RecordLastError("plugins", $"Failed to load plugins: {ex.Message}");
        }
    }

    private void StartQuotaCounts()
    {
        try
        {
            _quotaTracker?.Update();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The first quota update failed; quotas count from the next one");
            // Its own key: "quotas" holds a failed load of quotas.json, which this would hide.
            _stateStore.RecordLastError("quota-start", $"Failed to start quota counts: {ex.Message}");
        }
    }

    private void DispatchPluginEvent(string eventType, object payload, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try { await _pluginManager.DispatchAsync(eventType, payload, ct); }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
    }

    private async Task ShutdownGracefully()
    {
        await _lifecycle.ShutdownAsync(_maintenance.StopAsync, () =>
        {
            if (_stateLoaded)
            {
                _stateStore.SaveTracked(_stateStore.RulesFile, _ruleEngine.SaveRules, "rules", atStop: true);
                _stateStore.SaveTracked(_stateStore.AlertsFile, _alertTracker.SaveRules, "alert rules", atStop: true);
                try
                {
                    _quotaTracker?.Update();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "The last quota update before stopping failed");
                }
                SaveQuotas();
            }
            _maintenance.FlushAndDisposeStatsDb();
        }, unloadDriver: !ServiceHostLifetime.WindowsShuttingDown);
        _logger.LogInformation("OpenNetLimit engine stopped");
    }

    private async Task RunPipeServer(CancellationToken ct)
    {
        int consecutiveFailures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _runControlPipe(ct);
                break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                var delay = Math.Min(1000 * (1 << Math.Min(consecutiveFailures - 1, 5)), 30_000);
                _logger.LogError(ex, "IPC pipe server crashed (attempt {Attempt}), restarting in {Delay}ms",
                    consecutiveFailures, delay);
                _stateStore.RecordLastError("pipe", $"IPC pipe server crashed: {ex.Message}");
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
