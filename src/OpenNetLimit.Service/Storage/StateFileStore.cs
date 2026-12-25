using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;

namespace OpenNetLimit.Service.Storage;

/// <summary>
/// Manages persistent state files under the service data directory (rules, alerts, whole-PC
/// limit, how long history is kept, Ask mode, quota usage, what rules matched, stay-paused marker, and multi-source last-error.txt) with
/// sharing-violation retries, unreadable-file preservation, and atomic saves.
/// </summary>
internal sealed class StateFileStore
{
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private static readonly TimeSpan QuotaSaveEvery = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions PcLimitJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions QuotaJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class QuotaFile
    {
        public int Version { get; set; } = 1;
        public List<SavedQuota?>? Quotas { get; set; }
    }

    /// <param name="Enabled">What the user set, not that a metered connection has it on just now.</param>
    internal sealed record AskModeFile(bool Enabled, bool AskWhenMetered = false);

    internal sealed class TrackedFile(string path, string errorKey)
    {
        public string Path { get; } = path;
        public string ErrorKey { get; } = errorKey;
        public bool LoadFailed { get; set; }
        public bool CopyKept { get; set; }
        public bool Changed { get; set; }
    }

    private readonly ILogger _logger;
    private readonly ControlPlaneState _controlPlane;
    private readonly object _saveLock = new();
    private AskModeFile _askMode = new(false);

    /// <summary>Setting files that didn't load and haven't been saved over since, so a default stands in for what's in them.</summary>
    private readonly HashSet<string> _unreadFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _quotaSaveLock = new();
    private readonly object _lastErrorLock = new();
    private readonly Dictionary<string, string> _lastErrors = new(StringComparer.OrdinalIgnoreCase);

    private long? _lastQuotaSaveMs;
    private string? _lastQuotaJson;
    private string? _lastSavedUsedUp;
    private long? _lastMatchSaveMs;
    private string? _lastMatchJson;

    public string DataDir { get; }
    public string RulesPath { get; }
    public string AlertsPath { get; }
    public string StatsDbPath { get; }
    public string LastErrorPath { get; }
    public string StayPausedPath { get; }
    public string PcLimitPath { get; }
    public string HistoryPath { get; }
    public string AskModePath { get; }
    public string QuotasPath { get; }
    public string RuleMatchesPath { get; }
    public string AutoPausePath { get; }
    public string ProfilesPath { get; }
    public string MeteredNetworksPath { get; }

    public TrackedFile RulesFile { get; }
    public TrackedFile AlertsFile { get; }

    /// <summary>Copies a file. Tests replace to simulate copy failures.</summary>
    public Action<string, string> CopyFile { get; set; } = File.Copy;

    /// <summary>Waits between sharing-violation retries. Tests replace with a no-op.</summary>
    public Action<TimeSpan> RetrySleep { get; set; } = Thread.Sleep;

    public StateFileStore(string dataDir, ControlPlaneState controlPlane, ILogger logger)
    {
        DataDir = dataDir;
        _controlPlane = controlPlane;
        _logger = logger;
        RulesPath = Path.Combine(dataDir, "rules.json");
        AlertsPath = Path.Combine(dataDir, "alerts.json");
        RulesFile = new TrackedFile(RulesPath, "rules");
        AlertsFile = new TrackedFile(AlertsPath, "alerts");
        StatsDbPath = Path.Combine(dataDir, "traffic.db");
        LastErrorPath = Path.Combine(dataDir, "last-error.txt");
        StayPausedPath = Path.Combine(dataDir, "paused");
        PcLimitPath = Path.Combine(dataDir, "pc-limit.json");
        HistoryPath = Path.Combine(dataDir, "history.json");
        AskModePath = Path.Combine(dataDir, "ask-mode.json");
        QuotasPath = Path.Combine(dataDir, "quotas.json");
        RuleMatchesPath = Path.Combine(dataDir, "rule-matches.json");
        AutoPausePath = Path.Combine(dataDir, "auto-pause.json");
        ProfilesPath = Path.Combine(dataDir, "profiles.json");
        MeteredNetworksPath = Path.Combine(dataDir, "metered-networks.json");
    }

    public void EnsureDataDirectory()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create data directory {DataDir}", DataDir);
        }
    }

    public void LoadRules(IRuleEngine ruleEngine)
    {
        try
        {
            _controlPlane.RefuseUntrusted(RulesPath);
            RunWithSharingRetry(() => ruleEngine.LoadRules(RulesPath));
            _logger.LogInformation("Loaded {Count} rules from {Path}",
                ruleEngine.GetAllRules().Count, RulesPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load rules from {Path}; starting with empty rule set", RulesPath);
            RecordLastError("rules", $"Failed to load rules: {ex.Message}");
            MarkLoadFailed(RulesFile);
        }
    }

    public void LoadAlerts(BandwidthAlertTracker alertTracker)
    {
        try
        {
            _controlPlane.RefuseUntrusted(AlertsPath);
            RunWithSharingRetry(() => alertTracker.LoadRules(AlertsPath));
            _logger.LogInformation("Loaded {Count} alert rules from {Path}",
                alertTracker.GetRules().Count, AlertsPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load alert rules from {Path}; starting with empty alert set", AlertsPath);
            RecordLastError("alerts", $"Failed to load alert rules: {ex.Message}");
            MarkLoadFailed(AlertsFile);
        }
    }

    public void SaveTracked(TrackedFile file, Action<string> save, string what, bool atStop)
    {
        lock (_saveLock)
        {
            if (!atStop)
                file.Changed = true;
            if (file.LoadFailed)
            {
                if (!file.Changed)
                    return;
                if (!file.CopyKept && !(file.CopyKept = KeepUnreadable(file.Path)))
                {
                    _logger.LogError("The {What} weren't saved: {Path} didn't load and no copy of it could be kept", what, file.Path);
                    SaveFailed(file.ErrorKey, file.Path,
                        $"Changes to the {what} are in effect but weren't saved, so a restart will lose them",
                        $"{file.Path} didn't load and no copy of it could be kept.");
                    return;
                }
            }
            try
            {
                save(file.Path);
                file.LoadFailed = false;
                SaveWorked(file.ErrorKey);
                _logger.LogInformation("Saved {What} to {Path}", what, file.Path);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save {What} to {Path}", what, file.Path);
                SaveFailed(file.ErrorKey, file.Path,
                    $"Changes to the {what} are in effect but weren't saved, so a restart will lose them", ex.Message);
            }
        }
    }

    /// <summary>
    /// A change is in force but its file couldn't be written. That goes in last-error.txt, in the
    /// status, and in the reply to the change when a client is waiting for one.
    /// </summary>
    private void SaveFailed(string source, string path, string what, string reason)
    {
        RecordLastError(source, $"{what}: {reason}");
        _controlPlane.SaveProblems.Failed(source, ServiceProblem.Of(ServiceProblemKinds.Change, path, reason));
    }

    private void SaveWorked(string source)
    {
        ClearLastError(source);
        _controlPlane.SaveProblems.Saved(source);
    }

    public WholePcLimit LoadPcLimit()
    {
        if (!File.Exists(PcLimitPath))
            return WholePcLimit.Off;
        try
        {
            var limit = WholePcLimit.Parse(ReadAllTextWithSharingRetry(PcLimitPath), out var problem)
                ?? throw new InvalidDataException(problem);
            _logger.LogInformation("Whole-PC limit: {Download} B/s down, {Upload} B/s up, LAN {Lan}",
                limit.DownloadBytesPerSecond, limit.UploadBytesPerSecond, limit.IncludeLan ? "included" : "left out");
            return limit;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogError(ex, "Failed to load the whole-PC limit from {Path}; starting without one", PcLimitPath);
            RecordLastError("pc-limit", $"Failed to load the whole-PC limit, so it's off until it's set again: {ex.Message}");
            MarkUnread(PcLimitPath);
            return WholePcLimit.Off;
        }
    }

    public WholePcLimit UpdatePcLimit(Func<WholePcLimit> getCurrent, Func<WholePcLimit, WholePcLimit> update, Action<WholePcLimit> apply)
    {
        lock (_saveLock)
        {
            var limit = update(getCurrent());
            if (limit.Problem() is { } problem)
                throw new ArgumentException(problem, nameof(update));
            apply(limit);
            var temp = PcLimitPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(limit, PcLimitJson));
                File.Move(temp, PcLimitPath, overwrite: true);
                _unreadFiles.Remove(PcLimitPath);
                SaveWorked("pc-limit");
                _logger.LogInformation("Saved the whole-PC limit to {Path}", PcLimitPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to save the whole-PC limit to {Path}", PcLimitPath);
                SaveFailed("pc-limit", PcLimitPath, "The whole-PC limit is in effect but wasn't saved, so a restart will lose it", ex.Message);
            }
            return limit;
        }
    }

    /// <summary>
    /// How long history is kept. With no file it's what every version before this did. One that
    /// can't be read keeps everything instead: what the owner chose isn't known, and a shorter
    /// guess would remove history for good.
    /// </summary>
    public HistoryRetention LoadHistoryRetention()
    {
        if (!File.Exists(HistoryPath))
            return HistoryRetention.Default;
        try
        {
            var saved = HistoryRetentionChange.Parse(ReadAllTextWithSharingRetry(HistoryPath), out var problem)
                ?? throw new InvalidDataException(problem);
            if (saved is not { HourlyDays: not null, DailyDays: not null })
                throw new InvalidDataException("the file doesn't hold both hourlyDays and dailyDays");
            var kept = saved.ApplyTo(HistoryRetention.Default);
            _logger.LogInformation("Keeping hourly history for {Hourly} days and daily totals for {Daily} (0 is for good)",
                kept.HourlyDays, kept.DailyDays);
            return kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogError(ex, "Failed to load how long to keep history from {Path}; keeping it as long as possible", HistoryPath);
            RecordLastError("history", $"Failed to load how long to keep history, so it's kept as long as possible until it's set again: {ex.Message}");
            return HistoryRetention.Longest;
        }
    }

    /// <summary>Applies a change to what's set at that moment, keeps it for the next start and returns what was set before.</summary>
    public HistoryRetention UpdateHistoryRetention(
        Func<HistoryRetention> getCurrent, HistoryRetentionChange change, Action<HistoryRetention> apply)
    {
        lock (_saveLock)
        {
            var before = getCurrent();
            var kept = change.ApplyTo(before);
            if (kept.Problem() is { } problem)
                throw new ArgumentException(problem, nameof(change));
            apply(kept);
            var temp = HistoryPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(kept, PcLimitJson));
                File.Move(temp, HistoryPath, overwrite: true);
                ClearLastError("history");
                _logger.LogInformation("Now keeping hourly history for {Hourly} days and daily totals for {Daily} (0 is for good)",
                    kept.HourlyDays, kept.DailyDays);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to save how long to keep history to {Path}", HistoryPath);
                RecordLastError("history", $"How long history is kept is in effect but wasn't saved, so a restart will lose it: {ex.Message}");
            }
            return before;
        }
    }

    /// <summary>
    /// Why Ask mode can't be turned on, or null when it can. Changes are refused, or the rules
    /// didn't load, so no rule names any app and every one would be held. That lifts once a
    /// change saves the rules again.
    /// </summary>
    public string? AskModeRefusal
    {
        get
        {
            if (_controlPlane.ChangesRefused is { } refused)
                return refused;
            lock (_saveLock)
            {
                return RulesFile.LoadFailed
                    ? $"{RulesPath} didn't load, so no rule names any app and Ask mode would hold every one. Fix the file and restart the OpenNetLimit service, or add a rule first."
                    : null;
            }
        }
    }

    /// <summary>What Ask mode is set to, whether or not a metered connection has it on just now.</summary>
    public AskModeFile SavedAskMode
    {
        get
        {
            lock (_saveLock)
                return _askMode;
        }
    }

    /// <summary>
    /// A file of settings a backup holds that didn't load, so what's in it isn't in force and
    /// isn't saved over yet. Null when every one did.
    /// </summary>
    public string? UnreadFile
    {
        get
        {
            lock (_saveLock)
                return RulesFile.LoadFailed ? RulesPath : AlertsFile.LoadFailed ? AlertsPath : _unreadFiles.Order().FirstOrDefault();
        }
    }

    private void MarkUnread(string path)
    {
        lock (_saveLock)
            _unreadFiles.Add(path);
    }

    public void LoadAskMode(AskGate? askGate)
    {
        if (askGate is null || !File.Exists(AskModePath))
            return;
        try
        {
            var saved = JsonSerializer.Deserialize<AskModeFile>(ReadAllTextWithSharingRetry(AskModePath), PcLimitJson)
                ?? throw new InvalidDataException("the file holds no setting");
            _askMode = saved;
            askGate.SetAskWhenMetered(saved.AskWhenMetered);
            if (!saved.Enabled)
                return;
            if (AskModeRefusal is { } refused)
            {
                _logger.LogWarning("Ask mode stays off this time: {Reason}", refused);
                return;
            }
            askGate.SetEnabled(true);
            _logger.LogInformation("Ask mode is on");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _logger.LogError(ex, "Failed to read Ask mode from {Path}; it's off", AskModePath);
            RecordLastError("ask-mode", $"Failed to read whether Ask mode was on, so it's off until it's turned on again: {ex.Message}");
            MarkUnread(AskModePath);
        }
    }

    public AskStatus SaveAskMode(AskGate gate, bool enabled)
    {
        lock (_saveLock)
        {
            gate.SetEnabled(enabled);
            SaveAskMode(_askMode with { Enabled = enabled }, $"Ask mode is {(enabled ? "on" : "off")}");
        }
        return gate.Status();
    }

    public AskStatus SaveAskWhenMetered(AskGate gate, bool on)
    {
        lock (_saveLock)
        {
            gate.SetAskWhenMetered(on);
            SaveAskMode(_askMode with { AskWhenMetered = on },
                on ? "Ask mode comes on by itself on metered connections" : "Ask mode no longer comes on by itself");
        }
        return gate.Status();
    }

    private void SaveAskMode(AskModeFile file, string inForce)
    {
        _askMode = file;
        var temp = AskModePath + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(file, PcLimitJson));
            File.Move(temp, AskModePath, overwrite: true);
            _unreadFiles.Remove(AskModePath);
            SaveWorked("ask-mode");
            _logger.LogInformation("{State}", inForce);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to save Ask mode to {Path}", AskModePath);
            SaveFailed("ask-mode", AskModePath, $"{inForce} but that wasn't saved, so a restart will lose it", ex.Message);
        }
    }

    public AutoPauseConfig LoadAutoPauseConfig()
    {
        if (!File.Exists(AutoPausePath))
            return new AutoPauseConfig();
        try
        {
            var raw = ReadAllTextWithSharingRetry(AutoPausePath);
            if (!AutoPauseConfig.TryParseJson(raw, out var parsed, out var error) || parsed is null)
                throw new InvalidDataException(error ?? "invalid auto-pause file");
            _logger.LogInformation("Loaded auto-pause watchlist ({Count} processes, enabled={Enabled})",
                parsed.Processes.Count, parsed.Enabled);
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogError(ex, "Failed to load auto-pause watchlist from {Path}; using empty list", AutoPausePath);
            RecordLastError("auto-pause", $"Failed to load the auto-pause watchlist: {ex.Message}");
            MarkUnread(AutoPausePath);
            return new AutoPauseConfig();
        }
    }

    public AutoPauseConfig SaveAutoPauseConfig(AutoPauseConfig config, Action<AutoPauseConfig>? applyInMemory = null)
    {
        var normalized = config.Normalized();
        lock (_saveLock)
        {
            applyInMemory?.Invoke(normalized);
            var temp = AutoPausePath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(normalized, PcLimitJson));
                File.Move(temp, AutoPausePath, overwrite: true);
                _unreadFiles.Remove(AutoPausePath);
                SaveWorked("auto-pause");
                _logger.LogInformation("Saved auto-pause watchlist ({Count} processes, enabled={Enabled}) to {Path}",
                    normalized.Processes.Count, normalized.Enabled, AutoPausePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to save auto-pause watchlist to {Path}", AutoPausePath);
                SaveFailed("auto-pause", AutoPausePath, "Auto-pause watchlist is active but wasn't saved, so a restart will lose it", ex.Message);
            }
        }
        return normalized;
    }

    public ProfilesState LoadProfiles()
    {
        if (!File.Exists(ProfilesPath))
            return new ProfilesState();
        try
        {
            var raw = ReadAllTextWithSharingRetry(ProfilesPath);
            if (!ProfilesState.TryParseJson(raw, out var parsed, out var error) || parsed is null)
                throw new InvalidDataException(error ?? "invalid profiles file");
            _logger.LogInformation("Loaded {Count} profiles (active: {Active})",
                parsed.Profiles.Count, parsed.ActiveProfile);
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogError(ex, "Failed to load profiles from {Path}; using Default profile", ProfilesPath);
            RecordLastError("profiles", $"Failed to load profiles: {ex.Message}");
            MarkUnread(ProfilesPath);
            return new ProfilesState();
        }
    }

    public ProfilesState SaveProfiles(ProfilesState state, Action<ProfilesState>? applyInMemory = null)
    {
        var normalized = state.Normalized();
        lock (_saveLock)
        {
            applyInMemory?.Invoke(normalized);
            var temp = ProfilesPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(normalized, PcLimitJson));
                File.Move(temp, ProfilesPath, overwrite: true);
                _unreadFiles.Remove(ProfilesPath);
                SaveWorked("profiles");
                _logger.LogInformation("Saved {Count} profiles (active: {Active}) to {Path}",
                    normalized.Profiles.Count, normalized.ActiveProfile, ProfilesPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to save profiles to {Path}", ProfilesPath);
                SaveFailed("profiles", ProfilesPath, "Profile changes are active but weren't saved, so a restart will lose them", ex.Message);
            }
        }
        return normalized;
    }

    /// <summary>The networks that count as metered because the user said so. The log leaves out their names, which can say where the PC is.</summary>
    public MeteredNetworks LoadMeteredNetworks()
    {
        if (!File.Exists(MeteredNetworksPath))
            return new MeteredNetworks();
        try
        {
            var networks = MeteredNetworks.Parse(ReadAllTextWithSharingRetry(MeteredNetworksPath));
            _logger.LogInformation("{Count} networks count as metered because the user said so", networks.Names.Count);
            return networks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogError(ex, "Failed to load the networks that count as metered from {Path}; going by Windows alone", MeteredNetworksPath);
            RecordLastError("metered-networks", $"Failed to load the networks you set as metered, so only what Windows says counts until they're set again: {ex.Message}");
            MarkUnread(MeteredNetworksPath);
            return new MeteredNetworks();
        }
    }

    public MeteredNetworks SaveMeteredNetworks(MeteredNetworks networks, Action<MeteredNetworks> applyInMemory)
    {
        var normalized = networks.Normalized();
        lock (_saveLock)
        {
            applyInMemory(normalized);
            var temp = MeteredNetworksPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(normalized, PcLimitJson));
                File.Move(temp, MeteredNetworksPath, overwrite: true);
                _unreadFiles.Remove(MeteredNetworksPath);
                SaveWorked("metered-networks");
                _logger.LogInformation("Saved {Count} networks that count as metered to {Path}", normalized.Names.Count, MeteredNetworksPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to save the networks that count as metered to {Path}", MeteredNetworksPath);
                SaveFailed("metered-networks", MeteredNetworksPath, "The networks that count as metered changed but weren't saved, so a restart will lose that", ex.Message);
            }
        }
        return normalized;
    }

    public void LoadQuotas(QuotaTracker? quotaTracker)
    {
        if (quotaTracker is null || !File.Exists(QuotasPath))
            return;
        try
        {
            // Retried too: a file that didn't load is written over at the next save, and the
            // quotas would get back what they had used.
            var file = JsonSerializer.Deserialize<QuotaFile>(ReadAllTextWithSharingRetry(QuotasPath), QuotaJson);
            var quotas = file?.Quotas ?? [];
            quotaTracker.Restore(quotas);
            _logger.LogInformation("Loaded what {Count} quotas had used from {Path}", quotas.Count, QuotasPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _logger.LogError(ex, "Failed to load quota use from {Path}; quotas count from now", QuotasPath);
            RecordLastError("quotas", $"Failed to load what quotas had used before the restart, so they count from now: {ex.Message}");
        }
    }

    public void SaveQuotas(QuotaTracker? quotaTracker, bool stateLoaded, bool onlyWhenDue = false)
    {
        if (quotaTracker is not { } tracker || !stateLoaded)
            return;
        lock (_quotaSaveLock)
        {
            try
            {
                var quotas = tracker.SaveStates();
                var usedUp = string.Join(',', quotas.Where(q => q.IsExceeded).Select(q => q.RuleId));
                long now = Environment.TickCount64;
                if (onlyWhenDue && usedUp == _lastSavedUsedUp
                    && _lastQuotaSaveMs is { } last && now - last < (long)QuotaSaveEvery.TotalMilliseconds)
                    return;

                var json = JsonSerializer.Serialize(new QuotaFile { Quotas = [.. quotas] }, QuotaJson);
                if (json != _lastQuotaJson && (quotas.Count > 0 || File.Exists(QuotasPath)))
                {
                    var temp = QuotasPath + ".tmp";
                    File.WriteAllText(temp, json);
                    File.Move(temp, QuotasPath, overwrite: true);
                    _lastQuotaJson = json;
                }
                _lastQuotaSaveMs = now;
                _lastSavedUsedUp = usedUp;
                _controlPlane.SaveProblems.Saved("quotas");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to save quota use to {Path}", QuotasPath);
                _controlPlane.SaveProblems.Failed("quotas", ServiceProblem.Of(ServiceProblemKinds.QuotaUse, QuotasPath, ex.Message));
            }
        }
    }

    public void LoadRuleMatches(IRuleEngine ruleEngine)
    {
        if (ruleEngine is not RuleEngine engine || !File.Exists(RuleMatchesPath))
            return;
        try
        {
            engine.RestoreMatches(JsonSerializer.Deserialize<List<RuleMatches?>>(
                ReadAllTextWithSharingRetry(RuleMatchesPath), PcLimitJson) ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(ex, "Failed to load what the rules matched from {Path}; they count from now", RuleMatchesPath);
            RecordLastError("rule-matches", $"Failed to load how many connections each rule had matched, so they count from now: {ex.Message}");
        }
    }

    /// <summary>
    /// Keeps what the rules matched, once a minute at most with <paramref name="onlyWhenDue"/>. A save
    /// that fails is only logged: no rule goes by the count, and the next one has it all.
    /// </summary>
    public void SaveRuleMatches(IRuleEngine ruleEngine, bool stateLoaded, bool onlyWhenDue = false)
    {
        if (ruleEngine is not RuleEngine engine || !stateLoaded)
            return;
        lock (_quotaSaveLock)
        {
            long now = Environment.TickCount64;
            if (onlyWhenDue && _lastMatchSaveMs is { } last && now - last < (long)QuotaSaveEvery.TotalMilliseconds)
                return;
            _lastMatchSaveMs = now;
            var matches = engine.SaveMatches();
            var json = JsonSerializer.Serialize(matches, PcLimitJson);
            if (json == _lastMatchJson || (matches.Count == 0 && !File.Exists(RuleMatchesPath)))
                return;
            try
            {
                var temp = RuleMatchesPath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, RuleMatchesPath, overwrite: true);
                _lastMatchJson = json;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to save what the rules matched to {Path}", RuleMatchesPath);
            }
        }
    }

    public bool StayPausedMarkerExists() => File.Exists(StayPausedPath) && _controlPlane.MayLoadStateFile(StayPausedPath);

    /// <summary>
    /// Writes or removes the stay-paused marker. Returns whether the marker is there afterwards,
    /// so the status shows what the next start will do even when the change failed.
    /// </summary>
    public bool SetStayPausedMarker(bool stayPaused)
    {
        try
        {
            if (stayPaused)
            {
                EnsureDataDirectory();
                File.WriteAllText(StayPausedPath, DateTime.UtcNow.ToString("O"));
            }
            else if (File.Exists(StayPausedPath))
            {
                File.SetAttributes(StayPausedPath, FileAttributes.Normal);
                File.Delete(StayPausedPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not change whether the engine stays paused at {Path}", StayPausedPath);
        }
        return StayPausedMarkerExists();
    }

    public void RecordLastError(string source, string message)
    {
        lock (_lastErrorLock)
        {
            _lastErrors[source] = $"{DateTime.UtcNow:O} [{source}] {message}";
            WriteLastErrorsLocked();
        }
    }

    public void ClearLastError(string? source = null)
    {
        lock (_lastErrorLock)
        {
            if (source is null)
                _lastErrors.Clear();
            else if (!_lastErrors.Remove(source))
                return;
            WriteLastErrorsLocked();
        }
    }

    private void WriteLastErrorsLocked()
    {
        try
        {
            if (_lastErrors.Count == 0)
            {
                if (File.Exists(LastErrorPath))
                    File.Delete(LastErrorPath);
                return;
            }
            EnsureDataDirectory();
            var temp = LastErrorPath + ".tmp";
            File.WriteAllText(temp, string.Join(Environment.NewLine, _lastErrors.Values));
            File.Move(temp, LastErrorPath, overwrite: true);
        }
        catch
        {
            // Best-effort; don't fail the service over error recording
        }
    }

    private string ReadAllTextWithSharingRetry(string path)
    {
        _controlPlane.RefuseUntrusted(path);
        string text = string.Empty;
        RunWithSharingRetry(() => text = File.ReadAllText(path));
        return text;
    }

    private void RunWithSharingRetry(Action load)
    {
        ReadOnlySpan<int> delaysMs = [200, 500, 1000, 2000];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                load();
                return;
            }
            catch (IOException ex) when (ex.HResult == SharingViolationHResult && attempt < delaysMs.Length)
            {
                RetrySleep(TimeSpan.FromMilliseconds(delaysMs[attempt]));
            }
        }
    }

    private void MarkLoadFailed(TrackedFile file)
    {
        lock (_saveLock)
        {
            file.LoadFailed = true;
            file.CopyKept = KeepUnreadable(file.Path);
            if (!file.CopyKept)
                RefuseChanges($"{file.Path} didn't load and no copy of it could be kept, so saving a change would lose what's in it. Fix or move the file, then restart the OpenNetLimit service.");
        }
    }

    private void RefuseChanges(string reason) =>
        _controlPlane.ChangesRefused = _controlPlane.ChangesRefused is { } earlier ? $"{earlier} {reason}" : reason;

    private bool KeepUnreadable(string path)
    {
        try
        {
            if (!File.Exists(path))
                return true;
            var content = File.ReadAllBytes(path);
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var name = Path.GetFileName(path);
            foreach (var kept in Directory.EnumerateFiles(directory, name + ".unreadable*"))
            {
                if (IsKeptCopy(Path.GetFileName(kept), name) && HoldsSameBytes(kept, content))
                    return true;
            }
            var copy = path + ".unreadable";
            for (var n = 2; File.Exists(copy); n++)
                copy = $"{path}.unreadable-{n}";
            CopyFile(path, copy);
            _logger.LogWarning("Kept a copy of {Path} as {Copy}", path, copy);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not keep a copy of {Path}", path);
            return false;
        }
    }

    internal static bool IsKeptCopy(string candidate, string name)
    {
        var prefix = name + ".unreadable";
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = candidate.AsSpan(prefix.Length);
        return rest.IsEmpty
            || (rest.Length > 1 && rest[0] == '-' && rest[1] != '0'
                && int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 2);
    }

    private static bool HoldsSameBytes(string kept, byte[] content)
    {
        try
        {
            return new FileInfo(kept).Length == content.Length
                && File.ReadAllBytes(kept).AsSpan().SequenceEqual(content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
