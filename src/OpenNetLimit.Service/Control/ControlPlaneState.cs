using System.Text.Json;
using System.Text.Json.Nodes;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Security;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service.Control;

public sealed class ControlPlaneState
{
    public Func<DiagnosticInfo>? DiagnosticProvider { get; set; }
    public Func<IReadOnlyList<object>>? ConnectionLogProvider { get; set; }
    public TrafficStatsDb? StatsProvider { get; set; }

    /// <summary>What's wrong with the traffic history, for <see cref="DiagnosticInfo.HistoryProblem"/>. Null when nothing is.</summary>
    public string? HistoryProblem { get; set; }

    public QuotaTracker? QuotaTracker { get; set; }
    internal AuthenticodeSignerCache? Signers { get; set; }

    /// <summary>
    /// Why changes to rules, alerts and the whole-PC limit are refused, or null when the service
    /// keeps them. A service that couldn't load the rules, or couldn't keep a copy of a file
    /// that didn't load, can't save a change without losing them.
    /// </summary>
    public string? ChangesRefused { get; set; }

    /// <summary>What couldn't be saved, for the replies to changes and for the status.</summary>
    public SaveProblems SaveProblems { get; } = new();

    /// <summary>
    /// Whether a file in the data folder was written by the service or an administrator. Another
    /// account's file can stay there when it's held open while the folder gets locked.
    /// </summary>
    public Func<string, bool> MayLoadStateFile { get; set; } = _ => true;

    /// <summary>Throws for a file that's there and <see cref="MayLoadStateFile"/> doesn't trust.</summary>
    internal void RefuseUntrusted(string path)
    {
        if (File.Exists(path) && !MayLoadStateFile(path))
            throw new UnauthorizedAccessException(
                $"Another account of this PC made or could change {path}, so it isn't used. Delete it, then restart the OpenNetLimit service.");
    }

    /// <summary>Pauses the engine (the flag keeps it paused across restarts) and returns the new status.</summary>
    public Func<bool, CancellationToken, Task<DiagnosticInfo>>? PauseHandler { get; set; }

    /// <summary>Pauses the engine until it resumes by itself after the given time, and returns the new status.</summary>
    public Func<TimeSpan, CancellationToken, Task<DiagnosticInfo>>? TimedPauseHandler { get; set; }

    /// <summary>Starts the engine again and returns the new status.</summary>
    public Func<CancellationToken, Task<DiagnosticInfo>>? ResumeHandler { get; set; }

    /// <summary>The whole-PC limit for every profile without one of its own, as last set, on or off.</summary>
    public Func<WholePcLimit>? PcLimitProvider { get; set; }

    /// <summary>The whole-PC limit in force, the active profile's own when it has one. Null while there's none.</summary>
    public Func<WholePcLimit?>? PcLimitInForceProvider { get; set; }

    /// <summary>Sets the whole-PC limit, keeps it for the next start and returns it.</summary>
    public Func<WholePcLimit, WholePcLimit>? PcLimitHandler { get; set; }

    /// <summary>
    /// Changes part of the whole-PC limit, applied to the limit in effect at that moment, then
    /// keeps it like <see cref="PcLimitHandler"/> and returns the result.
    /// </summary>
    public Func<WholePcLimitChange, WholePcLimit>? PcLimitChangeHandler { get; set; }

    /// <summary>How long history is kept, and when what's older is removed.</summary>
    public Func<HistoryRetentionStatus>? HistoryRetentionProvider { get; set; }

    /// <summary>Changes how long history is kept, keeps that for the next start and returns it with what was set before.</summary>
    public Func<HistoryRetentionChange, HistoryRetentionStatus>? HistoryRetentionHandler { get; set; }

    /// <summary>The open connections of one process, or every process's when it's null.</summary>
    public Func<uint?, IReadOnlyList<OpenConnection>>? OpenConnectionsProvider { get; set; }

    /// <summary>Closes one open TCP connection. False when it isn't open.</summary>
    public Func<OpenConnection, bool>? CloseConnectionHandler { get; set; }

    /// <summary>Whether Ask mode is on, and what's waiting for an answer.</summary>
    public Func<AskStatus>? AskStatusProvider { get; set; }

    /// <summary>Turns Ask mode on or off, keeps that for the next start and returns the new status.</summary>
    public Func<bool, AskStatus>? AskModeHandler { get; set; }

    /// <summary>Sets whether Ask mode also comes on by itself on metered connections, keeps that and returns the new status.</summary>
    public Func<bool, AskStatus>? AskWhenMeteredHandler { get; set; }

    /// <summary>
    /// Puts an answer in place (a rule, or Allow once) and returns the new status. Throws
    /// <see cref="KeyNotFoundException"/> for a prompt that's no longer waiting.
    /// </summary>
    public Func<AskAnswer, AskStatus>? AskAnswerHandler { get; set; }

    /// <summary>Gets or updates the anti-cheat auto-pause process watchlist.</summary>
    public Func<AutoPauseConfig>? AutoPauseProvider { get; set; }
    public Func<AutoPauseConfig, Task<AutoPauseConfig>>? AutoPauseHandler { get; set; }

    /// <summary>Gets or replaces the networks that count as metered because the user said so.</summary>
    public Func<MeteredNetworks>? MeteredNetworksProvider { get; set; }
    public Func<MeteredNetworks, MeteredNetworks>? MeteredNetworksHandler { get; set; }

    /// <summary>The whole setup as a backup holds it. Throws <see cref="InvalidOperationException"/> when part of it can't be read.</summary>
    public Func<JsonNode>? BackupHandler { get; set; }

    /// <summary>
    /// Puts a backup in place of the setup, or with true only checks it. One that can't be used
    /// throws <see cref="ArgumentException"/> or <see cref="JsonException"/> and changes nothing.
    /// </summary>
    public Func<string, bool, Task<RestoreResult>>? RestoreHandler { get; set; }

    /// <summary>Gets, creates, switches, or deletes named rule profiles.</summary>
    public Func<ProfilesSnapshot>? ProfilesProvider { get; set; }
    public Func<string, ProfilesSnapshot>? ProfileCreateHandler { get; set; }
    public Func<string, ProfilesSnapshot>? ProfileSwitchHandler { get; set; }
    public Func<string, ProfilesSnapshot>? ProfileDeleteHandler { get; set; }

    /// <summary>Lets programs and networks switch the profile again after one was picked by hand.</summary>
    public Func<ProfilesSnapshot>? ProfileAutomaticHandler { get; set; }

    /// <summary>
    /// Changes the programs and networks that switch to a profile, from its name and the change as
    /// JSON. Throws <see cref="ArgumentException"/> or <see cref="KeyNotFoundException"/> like the others.
    /// </summary>
    public Func<string, string, ProfilesSnapshot>? ProfileTriggersHandler { get; set; }

    /// <summary>
    /// Gives a profile a whole-PC limit of its own, or takes it away with null. Throws like
    /// <see cref="ProfileTriggersHandler"/>.
    /// </summary>
    public Func<string, WholePcLimit?, ProfilesSnapshot>? ProfilePcLimitHandler { get; set; }

    /// <summary>What chose the active profile, for <see cref="DiagnosticInfo.ProfileChoice"/>.</summary>
    public Func<ProfileChoice>? ProfileChoiceProvider { get; set; }

    /// <summary>Saves or removes the REST API key for <c>onl api-key</c>.</summary>
    public ApiKeySettings? ApiKeys { get; set; }

    /// <summary>Turns the REST API on or off for <c>onl api</c> and Settings.</summary>
    public RestApiSwitch? RestApi { get; set; }

    /// <summary>Saves or removes the VirusTotal key for <c>onl virustotal-key</c>.</summary>
    public VirusTotalKeySettings? VirusTotalKeys { get; set; }

    /// <summary>The times a limit didn't hold, for <see cref="DiagnosticInfo.LimitOverruns"/>.</summary>
    public Func<IReadOnlyList<LimitOverrun>>? LimitOverrunsProvider { get; set; }

    /// <summary>Whether the whole-PC limit follows the line, for <see cref="DiagnosticInfo.FollowingLine"/>.</summary>
    public Func<LineFollowing?>? FollowingLineProvider { get; set; }

    /// <summary>Optional hook that stamps non-secret integration status onto <see cref="DiagnosticInfo"/>.</summary>
    public Action<DiagnosticInfo>? IntegrationStatusStamper { get; set; }

    public WholePcLimit GetPcLimit() => PcLimitProvider?.Invoke() ?? WholePcLimit.Off;

    public HistoryRetentionStatus GetHistoryRetention() => HistoryRetentionProvider?.Invoke() ?? new HistoryRetentionStatus();

    public IReadOnlyList<OpenConnection> GetOpenConnections(uint? processId) =>
        OpenConnectionsProvider?.Invoke(processId) ?? [];

    /// <summary>Closes the connection <paramref name="json"/> describes the way the open ones are listed. Null when it did, or the HTTP status and why not.</summary>
    public (int Status, string Error)? CloseConnection(string json)
    {
        if (CloseConnectionHandler is not { } close)
            return (503, "engine control unavailable");
        OpenConnection? connection;
        try
        {
            connection = JsonSerializer.Deserialize<OpenConnection>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException ex)
        {
            return (400, $"invalid JSON: {ex.Message}");
        }
        if (connection is null || !connection.Protocol.Equals("Tcp", StringComparison.OrdinalIgnoreCase))
            return (400, "only a TCP connection can be closed: send one as connections/open lists it");
        return close(connection) ? null : (404, IpcProtocol.ConnectionNotOpen);
    }

    public AutoPauseConfig GetAutoPauseConfig() => AutoPauseProvider?.Invoke() ?? new AutoPauseConfig();

    public MeteredNetworks GetMeteredNetworks() => MeteredNetworksProvider?.Invoke() ?? new MeteredNetworks();

    /// <summary>The whole setup, or the HTTP status and why there's none.</summary>
    public (JsonNode? Backup, int Status, string Error) GetBackup()
    {
        if (BackupHandler is not { } backUp)
            return (null, 503, "engine control unavailable");
        try
        {
            return (backUp(), 200, string.Empty);
        }
        catch (InvalidOperationException ex)
        {
            return (null, 503, ex.Message);
        }
    }

    /// <summary>Restores the backup in <paramref name="json"/>, or gives the HTTP status and why nothing changed.</summary>
    public async Task<(RestoreResult? Result, int Status, string Error)> RestoreAsync(string json, bool preview)
    {
        if (RestoreHandler is not { } restore)
            return (null, 503, "engine control unavailable");
        try
        {
            return (await restore(json, preview), 200, string.Empty);
        }
        catch (JsonException ex)
        {
            return (null, 400, $"invalid JSON: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return (null, 400, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return (null, 503, ex.Message);
        }
    }

    public ProfilesSnapshot GetProfiles() => ProfilesProvider?.Invoke() ?? new ProfilesSnapshot
    {
        ActiveProfile = ProfilesState.DefaultProfileName,
        Profiles =
        [
            new ProfileSummary
            {
                Name = ProfilesState.DefaultProfileName,
                IsActive = true,
                IsDefault = true
            }
        ]
    };

    public AskStatus GetAskStatus() => AskStatusProvider?.Invoke() ?? new AskStatus();

    /// <summary>Stamps the history's state and non-secret integration status onto <paramref name="diag"/> and returns it.</summary>
    public DiagnosticInfo Stamp(DiagnosticInfo diag)
    {
        diag.HistoryProblem = HistoryProblem;
        diag.ProfileChoice = ProfileChoiceProvider?.Invoke();
        var kept = GetHistoryRetention();
        diag.StatsRetentionDays = kept.DailyDays;
        diag.StatsHourlyRetentionDays = kept.HourlyDays;
        diag.LimitOverruns = LimitOverrunsProvider?.Invoke() ?? [];
        diag.FollowingLine = FollowingLineProvider?.Invoke();
        IntegrationStatusStamper?.Invoke(diag);
        return diag;
    }

    public DiagnosticInfo GetDiagnostics() =>
        Stamp(DiagnosticProvider?.Invoke() ?? new DiagnosticInfo { Running = false });

    public IReadOnlyList<object> GetConnectionLog() =>
        ConnectionLogProvider?.Invoke() ?? [];

    public IReadOnlyList<QuotaState> GetQuotaStates() =>
        QuotaTracker?.GetAllQuotaStates() ?? [];

    /// <summary>The ids of the rules whose data cap is used up.</summary>
    public IReadOnlySet<Guid> UsedUpCaps(IReadOnlyList<BandwidthRule> rules) =>
        QuotaTracker?.UsedUpCaps(rules) ?? new HashSet<Guid>();
}
