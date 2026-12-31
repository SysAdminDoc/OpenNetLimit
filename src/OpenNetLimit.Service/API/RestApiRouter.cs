using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;

namespace OpenNetLimit.Service.API;

public sealed class RestApiRouter
{
    private readonly ITrafficMonitor _trafficMonitor;
    private readonly IRuleEngine _ruleEngine;
    private readonly BandwidthAlertTracker _alertTracker;
    private readonly ControlPlaneState _controlPlane;
    private readonly RestApiOptions _options;
    private readonly IProcessVerifier _processVerifier;
    private readonly IGeoIpResolver _geoIpResolver;
    private readonly PluginManager _pluginManager;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new EnumNameOrNumberConverter() }
    };

    public RestApiRouter(
        ITrafficMonitor trafficMonitor,
        IRuleEngine ruleEngine,
        BandwidthAlertTracker alertTracker,
        ControlPlaneState controlPlane,
        RestApiOptions options,
        IProcessVerifier processVerifier,
        IGeoIpResolver geoIpResolver,
        PluginManager pluginManager)
    {
        _trafficMonitor = trafficMonitor;
        _ruleEngine = ruleEngine;
        _alertTracker = alertTracker;
        _controlPlane = controlPlane;
        _options = options;
        _processVerifier = processVerifier;
        _geoIpResolver = geoIpResolver;
        _pluginManager = pluginManager;
    }

    public async Task<RestApiResponse> HandleAsync(RestApiRequest request, CancellationToken ct = default)
    {
        var method = request.Method.ToUpperInvariant();
        var path = NormalizePath(request.Path);
        var authFailure = Authorize(request, method, path);
        if (authFailure is not null)
            return authFailure;

        if (path == "/health" && method == "GET")
            return RestApiResponse.Json(200, new { ok = true }, JsonOptions);

        if (!path.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase))
            return RestApiResponse.Error(404, "not found", JsonOptions);

        var query = ParseQuery(request.QueryString);

        // A service that didn't load its saved state would keep a change only until it stops.
        if (method != "GET" && _controlPlane.ChangesRefused is { } refused &&
            (path.StartsWith("/api/v1/rules", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/api/v1/alerts/rules", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/v1/pc-limit", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/v1/history", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/v1/auto-pause", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/v1/metered-networks", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/v1/restore", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/api/v1/profiles", StringComparison.OrdinalIgnoreCase)))
            return RestApiResponse.Error(503, refused, JsonOptions);

        var saves = _controlPlane.SaveProblems.Track();
        var response = await RouteAsync(request, method, path, query, ct);
        return response with { Body = saves.AddTo(response.Body, JsonOptions) };
    }

    private async Task<RestApiResponse> RouteAsync(RestApiRequest request, string method, string path,
        IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        return path switch
        {
            "/api/v1/status" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetDiagnostics(), JsonOptions),
            "/api/v1/snapshot" when method == "GET" =>
                RestApiResponse.Json(200, _trafficMonitor.TakeSnapshot(), JsonOptions),
            "/api/v1/processes" when method == "GET" =>
                RestApiResponse.Json(200, _trafficMonitor.GetAllProcesses(), JsonOptions),
            "/api/v1/rules" when method == "GET" =>
                RestApiResponse.Json(200, RuleList.Of(_ruleEngine, JsonOptions, _trafficMonitor, _controlPlane), JsonOptions),
            "/api/v1/rules" when method == "POST" =>
                AddRule(request.Body),
            "/api/v1/rules/explain" when method == "GET" =>
                !query.TryGetValue("process", out var program) || string.IsNullOrWhiteSpace(program)
                    ? RestApiResponse.Error(400, "process is required", JsonOptions)
                    : ProgramRules.IsTooLong(program) ? RestApiResponse.Error(400, ProgramRules.NameTooLong, JsonOptions)
                    : RestApiResponse.Json(200, ProgramRules.Explain(_ruleEngine, _trafficMonitor, _controlPlane, program), JsonOptions),
            "/api/v1/rules/import" when method == "POST" =>
                ImportRules(request.Body, GetBool(query, "replace")),
            "/api/v1/stats/hourly" when method == "GET" =>
                HistoryRead(() => GetHourlyStats(query)),
            "/api/v1/stats/daily" when method == "GET" =>
                HistoryRead(() => GetDailyStats(query)),
            "/api/v1/stats/top" when method == "GET" =>
                HistoryRead(() => GetTopProcesses(query)),
            "/api/v1/quotas" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetQuotaStates(), JsonOptions),
            "/api/v1/connections" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetConnectionLog(), JsonOptions),
            "/api/v1/connections/open" when method == "GET" =>
                GetOpenConnections(query),
            "/api/v1/connections/close" when method == "POST" =>
                _controlPlane.CloseConnection(request.Body) is { } notClosed
                    ? RestApiResponse.Error(notClosed.Status, notClosed.Error, JsonOptions)
                    : RestApiResponse.Json(200, new { ok = true }, JsonOptions),
            "/api/v1/ask" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetAskStatus(), JsonOptions),
            "/api/v1/ask" when method == "PUT" =>
                SetAskMode(request.Body),
            "/api/v1/ask/answer" when method == "POST" =>
                AnswerAsk(request.Body),
            "/api/v1/auto-pause" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetAutoPauseConfig(), JsonOptions),
            "/api/v1/auto-pause" when method == "PUT" =>
                await SetAutoPauseAsync(request.Body),
            "/api/v1/metered-networks" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetMeteredNetworks(), JsonOptions),
            "/api/v1/metered-networks" when method == "PUT" =>
                SetMeteredNetworks(request.Body),
            "/api/v1/backup" when method == "GET" =>
                GetBackup(),
            "/api/v1/restore" when method == "POST" =>
                await RestoreAsync(request.Body, GetBool(query, "preview")),
            "/api/v1/profiles" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetProfiles(), JsonOptions),
            "/api/v1/profiles" when method == "POST" =>
                CreateProfile(request.Body),
            "/api/v1/profiles/active" when method == "PUT" =>
                SwitchProfile(request.Body),
            "/api/v1/verification" when method == "GET" =>
                await VerifyProcessAsync(query, ct),
            "/api/v1/verification/cache" when method == "GET" =>
                RestApiResponse.Json(200, _processVerifier.GetCachedResults(), JsonOptions),
            "/api/v1/geoip" when method == "GET" =>
                await ResolveGeoIpAsync(query, ct),
            "/api/v1/geoip/cache" when method == "GET" =>
                RestApiResponse.Json(200, _geoIpResolver.GetCachedResults(), JsonOptions),
            "/api/v1/alerts/rules" when method == "GET" =>
                RestApiResponse.Json(200, _alertTracker.GetRules(), JsonOptions),
            "/api/v1/alerts/rules" when method == "POST" =>
                AddAlertRule(request.Body),
            "/api/v1/alerts/events" when method == "GET" =>
                RestApiResponse.Json(200, _alertTracker.GetRecentEvents(GetInt(query, "limit", 100, 1, 500)), JsonOptions),
            "/api/v1/groups" when method == "GET" =>
                RestApiResponse.Json(200, _ruleEngine.GetGroupNames(), JsonOptions),
            "/api/v1/plugins" when method == "GET" =>
                RestApiResponse.Json(200, _pluginManager.GetPlugins(), JsonOptions),
            "/api/v1/plugins/reload" when method == "POST" =>
                RestApiResponse.Json(200, _pluginManager.Reload(), JsonOptions),
            "/api/v1/engine/pause" when method == "POST" =>
                await PauseAsync(query, ct),
            "/api/v1/pc-limit" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetPcLimit(), JsonOptions),
            "/api/v1/pc-limit/suggestion" when method == "GET" =>
                _controlPlane.StatsProvider is { } speeds
                    ? HistoryRead(() => RestApiResponse.Json(200, speeds.SuggestPcLimit(), JsonOptions))
                    : RestApiResponse.Error(503, "stats unavailable", JsonOptions),
            "/api/v1/pc-limit" when method == "PUT" =>
                SetPcLimit(request.Body),
            "/api/v1/pc-limit" when method == "PATCH" =>
                WholePcLimitChange.Parse(request.Body, out var problem) is { } change
                    ? ChangePcLimit(change)
                    : RestApiResponse.Error(400, problem!, JsonOptions),
            // Off, keeping whether it counts the local network and follows the line for the next
            // time it's set. As a change, so one to those that lands at the same moment isn't undone.
            "/api/v1/pc-limit" when method == "DELETE" =>
                ChangePcLimit(new WholePcLimitChange { DownloadBytesPerSecond = 0, UploadBytesPerSecond = 0 }),
            "/api/v1/history" when method == "GET" =>
                RestApiResponse.Json(200, _controlPlane.GetHistoryRetention(), JsonOptions),
            "/api/v1/history" when method == "PUT" =>
                SetHistoryRetention(request.Body),
            "/api/v1/engine/resume" when method == "POST" =>
                _controlPlane.ResumeHandler is { } resume
                    ? RestApiResponse.Json(200, await resume(ct), JsonOptions)
                    : RestApiResponse.Error(503, "engine control unavailable", JsonOptions),
            _ => path.StartsWith("/api/v1/groups/", StringComparison.OrdinalIgnoreCase) && method == "GET"
                ? HandleGroupByName(path)
                // /api/v1/profiles/pc-limit is the profile named pc-limit, not a limit without a profile.
                : path.StartsWith("/api/v1/profiles/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith("/pc-limit", StringComparison.OrdinalIgnoreCase)
                    && path.Length >= "/api/v1/profiles/".Length + "/pc-limit".Length && method is "PUT" or "DELETE"
                    ? SetProfilePcLimit(path, method == "PUT" ? request.Body : null)
                : path.StartsWith("/api/v1/profiles/", StringComparison.OrdinalIgnoreCase) && method == "DELETE"
                    ? DeleteProfile(path)
                // /api/v1/profiles/triggers has no profile name before "/triggers", so it's no route.
                : path.StartsWith("/api/v1/profiles/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith("/triggers", StringComparison.OrdinalIgnoreCase)
                    && path.Length >= "/api/v1/profiles/".Length + "/triggers".Length && method == "PUT"
                    ? SetProfileTriggers(path, request.Body)
                    : path.StartsWith("/api/v1/alerts/rules/", StringComparison.OrdinalIgnoreCase)
                        ? HandleAlertRuleById(method, path, request.Body)
                        : HandleRuleById(method, path, request.Body)
        };
    }

    /// <summary>
    /// The refusal the request gets for its key, or null when it may go on. It needs only the
    /// method, path and key, so it can be decided before the body is read.
    /// </summary>
    internal RestApiResponse? Authorize(RestApiRequest request) =>
        Authorize(request, request.Method.ToUpperInvariant(), NormalizePath(request.Path));

    /// <summary>Whether a request with this method can carry a body the API reads: only a change does.</summary>
    internal static bool CarriesBody(string method) => IsMutation(method.ToUpperInvariant());

    private RestApiResponse? Authorize(RestApiRequest request, string method, string path)
    {
        if (request.IsLoopback && !RequiresApiKey(method, path))
            return null;

        if (!_options.HasApiKey)
            return RestApiResponse.Error(403, "api key not configured", JsonOptions);

        if (!HasValidApiKey(request.ApiKey))
            return RestApiResponse.Error(401, "api key required", JsonOptions);

        return null;
    }

    private bool HasValidApiKey(string? supplied)
    {
        // Read once: onl api-key can change or clear it between two reads.
        var key = _options.ApiKey;
        if (string.IsNullOrEmpty(supplied) || string.IsNullOrWhiteSpace(key))
            return false;

        var expected = Encoding.UTF8.GetBytes(key);
        var actual = Encoding.UTF8.GetBytes(supplied.Trim());
        return expected.Length == actual.Length
            && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static bool IsMutation(string method) =>
        method is "POST" or "PUT" or "PATCH" or "DELETE";

    private static bool RequiresApiKey(string method, string path) =>
        IsMutation(method)
        || path.Equals("/api/v1/verification", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/v1/verification/cache", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/v1/geoip", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/v1/geoip/cache", StringComparison.OrdinalIgnoreCase);

    private RestApiResponse AddRule(string body)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthRule>(body, JsonOptions);
            if (rule is null)
                return RestApiResponse.Error(400, "invalid rule", JsonOptions);

            ProgramRules.RememberPublisher(rule, null, _trafficMonitor, _controlPlane.Signers);
            _ruleEngine.AddRule(rule);
            return RestApiResponse.Json(201, new { ok = true, id = rule.Id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (ArgumentException ex)
        {
            // A rule with no program is the caller's mistake, not a server error.
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    /// <summary>A pause until resumed, or with <c>forMinutes</c> one that resumes by itself.</summary>
    private async Task<RestApiResponse> PauseAsync(IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        bool stay = GetBool(query, "stay");
        if (!query.TryGetValue("forMinutes", out var raw))
        {
            return _controlPlane.PauseHandler is { } pause
                ? RestApiResponse.Json(200, await pause(stay, ct), JsonOptions)
                : RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        }
        if (EngineLifecycleController.TimedPauseProblem(int.TryParse(raw, out var minutes) ? minutes : 0, stay) is { } problem)
            return RestApiResponse.Error(400, problem, JsonOptions);
        return _controlPlane.TimedPauseHandler is { } timed
            ? RestApiResponse.Json(200, await timed(TimeSpan.FromMinutes(minutes), ct), JsonOptions)
            : RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
    }

    private async Task<RestApiResponse> SetAutoPauseAsync(string body)
    {
        if (_controlPlane.AutoPauseHandler is not { } set)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        if (!AutoPauseConfig.TryApplyJson(body, _controlPlane.GetAutoPauseConfig(), out var config, out var error) || config is null)
            return RestApiResponse.Error(400, error ?? "invalid auto-pause configuration", JsonOptions);
        var saved = await set(config);
        return RestApiResponse.Json(200, saved, JsonOptions);
    }

    private RestApiResponse SetMeteredNetworks(string body)
    {
        if (_controlPlane.MeteredNetworksHandler is not { } set)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        try
        {
            return RestApiResponse.Json(200, set(MeteredNetworks.Parse(body)), JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse GetBackup()
    {
        var (backup, status, error) = _controlPlane.GetBackup();
        return backup is null ? RestApiResponse.Error(status, error, JsonOptions) : RestApiResponse.Json(status, backup, JsonOptions);
    }

    private async Task<RestApiResponse> RestoreAsync(string body, bool preview)
    {
        var (result, status, error) = await _controlPlane.RestoreAsync(body, preview);
        return result is null ? RestApiResponse.Error(status, error, JsonOptions) : RestApiResponse.Json(status, result, JsonOptions);
    }

    private sealed record ProfileNameBody(string? Name, bool? Automatic = null);

    private RestApiResponse CreateProfile(string body)
    {
        if (_controlPlane.ProfileCreateHandler is not { } create)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        try
        {
            var parsed = JsonSerializer.Deserialize<ProfileNameBody>(body, AnyCase);
            if (string.IsNullOrWhiteSpace(parsed?.Name))
                return RestApiResponse.Error(400, "profile name is required: {\"name\": \"Gaming\"}", JsonOptions);
            return RestApiResponse.Json(201, create(parsed.Name), JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse SwitchProfile(string body)
    {
        if (_controlPlane.ProfileSwitchHandler is not { } use)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        try
        {
            var parsed = JsonSerializer.Deserialize<ProfileNameBody>(body, AnyCase);
            if (string.IsNullOrWhiteSpace(parsed?.Name))
            {
                return parsed?.Automatic == true && _controlPlane.ProfileAutomaticHandler is { } automatic
                    ? RestApiResponse.Json(200, automatic(), JsonOptions)
                    : RestApiResponse.Error(400, "send a profile's name or automatic: {\"name\": \"Gaming\"} or {\"automatic\": true}", JsonOptions);
            }
            return RestApiResponse.Json(200, use(parsed.Name), JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (KeyNotFoundException ex)
        {
            return RestApiResponse.Error(404, ex.Message, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse SetProfileTriggers(string path, string body)
    {
        if (_controlPlane.ProfileTriggersHandler is not { } set)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        var name = Uri.UnescapeDataString(path["/api/v1/profiles/".Length..^"/triggers".Length]);
        try
        {
            return RestApiResponse.Json(200, set(name, body), JsonOptions);
        }
        catch (KeyNotFoundException ex)
        {
            return RestApiResponse.Error(404, ex.Message, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    /// <param name="body">The profile's own whole-PC limit, or null to take it away.</param>
    private RestApiResponse SetProfilePcLimit(string path, string? body)
    {
        if (_controlPlane.ProfilePcLimitHandler is not { } set)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        string? problem = null;
        var limit = body is null ? null : WholePcLimit.Parse(body, out problem);
        if (problem is not null)
            return RestApiResponse.Error(400, problem, JsonOptions);
        var name = Uri.UnescapeDataString(path["/api/v1/profiles/".Length..^"/pc-limit".Length]);
        try
        {
            return RestApiResponse.Json(200, set(name, limit), JsonOptions);
        }
        catch (KeyNotFoundException ex)
        {
            return RestApiResponse.Error(404, ex.Message, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse DeleteProfile(string path)
    {
        if (_controlPlane.ProfileDeleteHandler is not { } delete)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);

        var encoded = path["/api/v1/profiles/".Length..];
        var name = Uri.UnescapeDataString(encoded);
        if (string.IsNullOrWhiteSpace(name))
            return RestApiResponse.Error(400, "profile name is required", JsonOptions);

        try
        {
            return RestApiResponse.Json(200, delete(name), JsonOptions);
        }
        catch (KeyNotFoundException ex)
        {
            return RestApiResponse.Error(404, ex.Message, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse GetOpenConnections(IReadOnlyDictionary<string, string> query)
    {
        uint? processId = null;
        if (query.TryGetValue("pid", out var raw))
        {
            if (!uint.TryParse(raw, out var id))
                return RestApiResponse.Error(400, "pid must be a process ID", JsonOptions);
            processId = id;
        }
        return RestApiResponse.Json(200, _controlPlane.GetOpenConnections(processId), JsonOptions);
    }

    private sealed record AskModeRequest(bool? Enabled, bool? AskWhenMetered);

    /// <summary>Field names in any case, like the whole-PC limit takes them.</summary>
    private static readonly JsonSerializerOptions AnyCase = new(JsonOptions) { PropertyNameCaseInsensitive = true };

    private RestApiResponse SetAskMode(string body)
    {
        if (_controlPlane.AskModeHandler is not { } set)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        try
        {
            var request = JsonSerializer.Deserialize<AskModeRequest>(body, AnyCase);
            var status = request?.Enabled is { } enabled ? set(enabled) : null;
            if (request?.AskWhenMetered is { } whenMetered)
                status = _controlPlane.AskWhenMeteredHandler?.Invoke(whenMetered);
            return status is null
                ? RestApiResponse.Error(400, "say whether Ask mode is on, {\"enabled\": true}, or comes on by itself on metered connections, {\"askWhenMetered\": true}", JsonOptions)
                : RestApiResponse.Json(200, status, JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (InvalidOperationException ex)
        {
            return RestApiResponse.Error(503, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse AnswerAsk(string body)
    {
        if (_controlPlane.AskAnswerHandler is not { } answer)
            return RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
        try
        {
            var parsed = JsonSerializer.Deserialize<AskAnswer>(body, AnyCase);
            if (parsed is null || parsed.Id == Guid.Empty)
                return RestApiResponse.Error(400, "say which prompt this answers (id)", JsonOptions);
            return RestApiResponse.Json(200, answer(parsed), JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (KeyNotFoundException ex)
        {
            return RestApiResponse.Error(404, ex.Message, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
        catch (InvalidOperationException ex)
        {
            return RestApiResponse.Error(503, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse SetPcLimit(string body) =>
        WholePcLimit.Parse(body, out var problem) is { } limit
            ? ApplyPcLimit(limit)
            : RestApiResponse.Error(400, problem!, JsonOptions);

    private RestApiResponse ApplyPcLimit(WholePcLimit limit)
    {
        if (limit.Problem() is { } problem)
            return RestApiResponse.Error(400, problem, JsonOptions);
        return _controlPlane.PcLimitHandler is { } set
            ? RestApiResponse.Json(200, set(limit), JsonOptions)
            : RestApiResponse.Error(503, "engine control unavailable", JsonOptions);
    }

    private RestApiResponse ChangePcLimit(WholePcLimitChange change) =>
        _controlPlane.PcLimitChangeHandler is { } apply
            ? RestApiResponse.Json(200, apply(change), JsonOptions)
            : RestApiResponse.Error(503, "engine control unavailable", JsonOptions);

    private RestApiResponse SetHistoryRetention(string body)
    {
        if (HistoryRetentionChange.Parse(body, out var problem) is not { } change)
            return RestApiResponse.Error(400, problem!, JsonOptions);
        return _controlPlane.HistoryRetentionHandler is { } apply
            ? RestApiResponse.Json(200, apply(change), JsonOptions)
            : RestApiResponse.Error(503, "history settings unavailable", JsonOptions);
    }

    private RestApiResponse AddAlertRule(string body)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthAlertRule>(body, JsonOptions);
            if (rule is null)
                return RestApiResponse.Error(400, "invalid alert rule", JsonOptions);

            _alertTracker.AddRule(rule);
            return RestApiResponse.Json(201, new { ok = true, id = rule.Id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse UpdateRule(Guid id, string body)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthRule>(body, JsonOptions);
            if (rule is null)
                return RestApiResponse.Error(400, "invalid rule", JsonOptions);

            rule.Id = id;
            // A rule deleted since the caller read it stays deleted, as over the pipe. Checked before
            // any signature is.
            if (_ruleEngine.GetRule(id) is not { } previous)
                return RestApiResponse.Error(404, IpcProtocol.RuleNotFound, JsonOptions);
            ProgramRules.RememberPublisher(rule, previous, _trafficMonitor, _controlPlane.Signers);
            if (!_ruleEngine.TryUpdateRule(rule))
                return RestApiResponse.Error(404, IpcProtocol.RuleNotFound, JsonOptions);
            return RestApiResponse.Json(200, new { ok = true, id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse DeleteRule(Guid id)
    {
        _ruleEngine.RemoveRule(id);
        return RestApiResponse.Json(200, new { ok = true }, JsonOptions);
    }

    private RestApiResponse ImportRules(string body, bool replace)
    {
        try
        {
            _ruleEngine.ImportRules(body, replace);
            return RestApiResponse.Json(200, new { ok = true, replace }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse HandleRuleById(string method, string path, string body)
    {
        const string prefix = "/api/v1/rules/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return RestApiResponse.Error(404, "not found", JsonOptions);

        var rawId = path[prefix.Length..];
        if (!Guid.TryParse(rawId, out var id))
            return RestApiResponse.Error(400, "invalid rule id", JsonOptions);

        return method switch
        {
            "GET" => GetRule(id),
            "PUT" => UpdateRule(id, body),
            "DELETE" => DeleteRule(id),
            _ => RestApiResponse.Error(405, "method not allowed", JsonOptions)
        };
    }

    private RestApiResponse HandleGroupByName(string path)
    {
        const string prefix = "/api/v1/groups/";
        var name = Uri.UnescapeDataString(path[prefix.Length..].Trim('/'));
        if (string.IsNullOrEmpty(name))
            return RestApiResponse.Error(400, "group name required", JsonOptions);
        return RestApiResponse.Json(200, _ruleEngine.GetRulesByGroup(name), JsonOptions);
    }

    private RestApiResponse HandleAlertRuleById(string method, string path, string body)
    {
        const string prefix = "/api/v1/alerts/rules/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return RestApiResponse.Error(404, "not found", JsonOptions);

        var rawId = path[prefix.Length..];
        if (!Guid.TryParse(rawId, out var id))
            return RestApiResponse.Error(400, "invalid alert rule id", JsonOptions);

        return method switch
        {
            "GET" => _alertTracker.GetRule(id) is { } rule
                ? RestApiResponse.Json(200, rule, JsonOptions)
                : RestApiResponse.Error(404, "alert rule not found", JsonOptions),
            "PUT" => UpdateAlertRule(id, body),
            "DELETE" => DeleteAlertRule(id),
            _ => RestApiResponse.Error(405, "method not allowed", JsonOptions)
        };
    }

    private RestApiResponse UpdateAlertRule(Guid id, string body)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthAlertRule>(body, JsonOptions);
            if (rule is null)
                return RestApiResponse.Error(400, "invalid alert rule", JsonOptions);

            rule.Id = id;
            if (!_alertTracker.TryUpdateRule(rule))
                return RestApiResponse.Error(404, IpcProtocol.AlertRuleNotFound, JsonOptions);
            return RestApiResponse.Json(200, new { ok = true, id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return RestApiResponse.Error(400, $"invalid JSON: {ex.Message}", JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return RestApiResponse.Error(400, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse DeleteAlertRule(Guid id)
    {
        _alertTracker.RemoveRule(id);
        return RestApiResponse.Json(200, new { ok = true }, JsonOptions);
    }

    private RestApiResponse GetRule(Guid id)
    {
        var rule = _ruleEngine.GetRule(id);
        return rule is null
            ? RestApiResponse.Error(404, IpcProtocol.RuleNotFound, JsonOptions)
            : RestApiResponse.Json(200, RuleList.Of(_ruleEngine, rule, JsonOptions, _trafficMonitor.GetAllProcesses, _controlPlane), JsonOptions);
    }

    private RestApiResponse GetHourlyStats(IReadOnlyDictionary<string, string> query)
    {
        // Read once: a service stop takes it away between two reads.
        if (_controlPlane.StatsProvider is not { } stats)
            return RestApiResponse.Error(503, "stats unavailable", JsonOptions);

        var hours = GetInt(query, "hours", 24, 1, 24 * 365);
        query.TryGetValue("processName", out var processName);
        var entries = stats.GetHourlyStats(BlankToNull(ProcessNames.Normalize(processName)), hours);
        return WantsCsv(query)
            ? new RestApiResponse(200, FormatStatsCsv(entries), "text/csv; charset=utf-8")
            : RestApiResponse.Json(200, entries, JsonOptions);
    }

    private RestApiResponse GetDailyStats(IReadOnlyDictionary<string, string> query)
    {
        if (_controlPlane.StatsProvider is not { } stats)
            return RestApiResponse.Error(503, "stats unavailable", JsonOptions);

        var days = GetInt(query, "days", 30, 1, 3650);
        query.TryGetValue("processName", out var processName);
        var entries = stats.GetDailyStats(BlankToNull(ProcessNames.Normalize(processName)), days);
        return WantsCsv(query)
            ? new RestApiResponse(200, FormatStatsCsv(entries), "text/csv; charset=utf-8")
            : RestApiResponse.Json(200, entries, JsonOptions);
    }

    private static bool WantsCsv(IReadOnlyDictionary<string, string> query) =>
        query.TryGetValue("format", out var format) && format.Equals("csv", StringComparison.OrdinalIgnoreCase);

    internal static string FormatStatsCsv(IReadOnlyList<Storage.TrafficStatEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("process_name,period,bytes_received,bytes_sent,internet_received,internet_sent,local_received,local_sent");
        foreach (var entry in entries)
        {
            sb.Append(EscapeCsv(entry.ProcessName)).Append(',')
              .Append(EscapeCsv(entry.Period)).Append(',')
              .Append(entry.BytesReceived).Append(',')
              .Append(entry.BytesSent).Append(',')
              // Empty where the period isn't split.
              .Append(entry.InternetBytesReceived).Append(',')
              .Append(entry.InternetBytesSent).Append(',')
              .Append(entry.LocalBytesReceived).Append(',')
              .Append(entry.LocalBytesSent).AppendLine();
        }
        return sb.ToString();
    }

    internal static string EscapeCsv(string value)
    {
        // A process name is whatever its program file is called, so "=HYPERLINK(...)" or
        // "+cmd|..." would run as a formula when the export opens in Excel or Sheets. A leading
        // quote makes the cell text.
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>A history read, or 503 with why: another program has the file locked.</summary>
    private static RestApiResponse HistoryRead(Func<RestApiResponse> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException ex)
        {
            return RestApiResponse.Error(503, ex.Message, JsonOptions);
        }
    }

    private RestApiResponse GetTopProcesses(IReadOnlyDictionary<string, string> query)
    {
        if (_controlPlane.StatsProvider is not { } stats)
            return RestApiResponse.Error(503, "stats unavailable", JsonOptions);

        var days = GetInt(query, "days", 7, 1, 3650);
        var limit = GetInt(query, "limit", 20, 1, 200);
        return RestApiResponse.Json(200, stats.GetTopProcesses(days, limit), JsonOptions);
    }

    private async Task<RestApiResponse> VerifyProcessAsync(IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        if (!query.TryGetValue("path", out var processPath) || string.IsNullOrWhiteSpace(processPath))
            return RestApiResponse.Error(400, "path query parameter is required", JsonOptions);

        var result = await _processVerifier.VerifyFileAsync(processPath, ct).ConfigureAwait(false);
        return RestApiResponse.Json(200, result, JsonOptions);
    }

    private async Task<RestApiResponse> ResolveGeoIpAsync(IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        if (!query.TryGetValue("ip", out var rawIp) || !System.Net.IPAddress.TryParse(rawIp, out var ipAddress))
            return RestApiResponse.Error(400, "valid ip query parameter is required", JsonOptions);

        var result = await _geoIpResolver.ResolveAsync(ipAddress, ct).ConfigureAwait(false);
        return RestApiResponse.Json(200, result, JsonOptions);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "/";

        var trimmed = path.Split('?', 2)[0].TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed.ToLowerInvariant();
    }

    private static Dictionary<string, string> ParseQuery(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var query = queryString.TrimStart('?');
        if (query.Length == 0)
            return result;

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            result[key] = value;
        }

        return result;
    }

    private static int GetInt(IReadOnlyDictionary<string, string> query, string key, int fallback, int min, int max)
    {
        if (!query.TryGetValue(key, out var raw) || !int.TryParse(raw, out var value))
            return fallback;

        return Math.Clamp(value, min, max);
    }

    private static bool GetBool(IReadOnlyDictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var raw)
        && (raw.Equals("1", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static string? BlankToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
