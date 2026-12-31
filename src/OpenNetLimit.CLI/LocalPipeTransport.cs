using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.CLI;

/// <summary>What a request sent over REST, or over the local pipe when REST turned it down, came back with.</summary>
/// <param name="Hint">What the user can do about a refusal, for stderr. Null when there's nothing to add.</param>
internal sealed record FallbackReply(bool Succeeded, string Body, string? Hint);

/// <summary>
/// Local Named Pipe fallback transport for <c>onl</c>. When targeting the local service without
/// an explicit <c>OPENNETLIMIT_API_KEY</c>, mutations (or requests when REST is unavailable) fall
/// back to <c>\\.\pipe\OpenNetLimit</c>, authenticating automatically via Windows administrator
/// token impersonation.
/// </summary>
internal static class LocalPipeTransport
{
    public const string DefaultPipeName = "OpenNetLimit";

    /// <summary>How long a reply may take before the service counts as not answering.</summary>
    internal static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Pausing unloads the driver and resuming loads it again, which can take a while.</summary>
    internal static readonly TimeSpan EngineReplyTimeout = TimeSpan.FromSeconds(30);

    internal const string AdminHint =
        "This change needs administrator rights. Run onl from an Administrator terminal, or set OPENNETLIMIT_API_KEY to the service's API key.";

    internal const string KeyHint =
        "The service wants its API key for this. Set OPENNETLIMIT_API_KEY to the service's API key.";

    // The defaults the pipe's stats commands use, since they take no other parameters.
    private const string DefaultHours = "24";
    private const string DefaultDailyDays = "30";
    private const string DefaultTopDays = "7";
    private const string DefaultTopLimit = "20";

    public static bool CanFallbackToLocalPipe(string baseUrl, string? apiKey)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (!string.IsNullOrWhiteSpace(apiKey))
            return false;
        return IsThisPc(baseUrl);
    }

    /// <summary>
    /// Whether a request the REST API didn't answer at all may go over the pipe, key or not: the
    /// API can be turned off (<c>onl api off</c>), and the pipe asks Windows who the caller is.
    /// </summary>
    public static bool CanReachLocalPipe(string baseUrl) => OperatingSystem.IsWindows() && IsThisPc(baseUrl);

    internal const string ApiDownAdminHint =
        "The REST API didn't answer, so this went over the local pipe, which takes changes only from an administrator. Run onl from an Administrator terminal, or turn the API back on with onl api on.";

    /// <summary>The service's address is on this PC, so its rules are about the programs here.</summary>
    internal static bool IsThisPc(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The REST API turned the request down for want of a key: 401 when the service has one and
    /// none (or a wrong one) was sent, 403 when the service has none configured at all.
    /// </summary>
    internal static bool IsKeyRefusal(HttpStatusCode? status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    /// <summary>The pipe turned the command down because the caller isn't an administrator.</summary>
    internal static bool IsAdminRefusal(string? reply) =>
        ErrorOf(reply) is { } error && error.StartsWith("unauthorized", StringComparison.OrdinalIgnoreCase);

    /// <summary>The pipe isn't there, didn't answer in time, or won't let this user in.</summary>
    internal static bool IsUnreachable(Exception ex) =>
        ex is IOException or TimeoutException or UnauthorizedAccessException;

    /// <summary>
    /// Sends the request to the REST API. When that's down, or turns the request down for want of
    /// an API key, and <paramref name="pipeAllowed"/> (the service is this PC's and no key is set,
    /// see <see cref="CanFallbackToLocalPipe"/>), the same request goes over the local pipe
    /// instead, where Windows says whether the caller is an administrator. With a key set, only a
    /// REST API that didn't answer at all sends it there, when <paramref name="pipeWhenDown"/>
    /// (<see cref="CanReachLocalPipe"/>). Throws an <see cref="HttpRequestException"/> when neither answers.
    /// </summary>
    internal static async Task<FallbackReply> SendAsync(
        HttpClient client,
        string baseUrl,
        bool pipeAllowed,
        HttpMethod method,
        string path,
        string? jsonBody,
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe,
        CancellationToken ct = default,
        bool pipeWhenDown = false)
    {
        HttpStatusCode? refusal = null;
        string? restBody = null;
        HttpRequestException? httpError = null;
        try
        {
            using var request = new HttpRequestMessage(method, baseUrl + path);
            if (jsonBody is not null)
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, ct);
            restBody = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode || !IsKeyRefusal(response.StatusCode))
                return new FallbackReply(response.IsSuccessStatusCode, restBody, null);
            refusal = response.StatusCode;
        }
        catch (HttpRequestException ex)
        {
            // Another program on the port. The client's own message puts the address after it.
            httpError = ex.InnerException is NotTheServiceException other ? new HttpRequestException(other.Message, other) : ex;
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // HttpClient's own timeout: the REST API is up but stuck, so the pipe gets a try too.
            httpError = new HttpRequestException("The OpenNetLimit service didn't answer in time.", ex);
        }

        var command = pipeAllowed || (pipeWhenDown && restBody is null) ? TryMapToPipeCommand(method, path, jsonBody) : null;
        bool piped = command is not null;
        NotTheServiceException? impostor = null;
        if (command is not null)
        {
            try
            {
                var (ok, body) = await sendPipe(command, ct);
                return new FallbackReply(ok, body, !ok && IsAdminRefusal(body) ? (pipeAllowed ? AdminHint : ApiDownAdminHint) : null);
            }
            catch (Exception ex) when (IsUnreachable(ex))
            {
                // The pipe isn't there either: say what REST said below.
            }
            catch (NotTheServiceException ex)
            {
                impostor = ex;
            }
        }

        if (restBody is not null)
            return new FallbackReply(false, restBody, impostor?.Message ?? (refusal is null ? null : piped ? AdminHint : KeyHint));
        throw impostor is null ? httpError! : new HttpRequestException(impostor.Message, impostor);
    }

    /// <summary>
    /// Maps a REST API request to an equivalent single-line Named Pipe command, or returns
    /// <c>null</c> when the endpoint/options have no direct pipe equivalent (e.g. CSV export,
    /// <c>rules import --replace</c>, or stats over a span the pipe can't ask for), or when a
    /// value would break the one-command-per-line protocol.
    /// </summary>
    internal static string? TryMapToPipeCommand(HttpMethod method, string pathAndQuery, string? jsonBody = null)
    {
        var queryIdx = pathAndQuery.IndexOf('?');
        var path = queryIdx >= 0 ? pathAndQuery[..queryIdx] : pathAndQuery;
        var query = queryIdx >= 0 ? ParseQuery(pathAndQuery[(queryIdx + 1)..]) : new Dictionary<string, string>();

        // The pipe reads one command per line, so a line break in a value would be a second command.
        if (HasLineBreak(Uri.UnescapeDataString(path)) || query.Any(kv => HasLineBreak(kv.Key) || HasLineBreak(kv.Value)))
            return null;

        if (query.TryGetValue("format", out var fmt) && fmt.Equals("csv", StringComparison.OrdinalIgnoreCase))
            return null;

        if (method == HttpMethod.Get)
        {
            if (path.Equals("/api/v1/status", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/health", StringComparison.OrdinalIgnoreCase))
                return "STATUS";
            if (path.Equals("/api/v1/snapshot", StringComparison.OrdinalIgnoreCase))
                return "SNAPSHOT";
            if (path.Equals("/api/v1/processes", StringComparison.OrdinalIgnoreCase))
                return "PROCESSES";
            if (path.Equals("/api/v1/rules", StringComparison.OrdinalIgnoreCase))
                return "RULES";
            if (path.Equals("/api/v1/rules/explain", StringComparison.OrdinalIgnoreCase))
            {
                return query.TryGetValue("process", out var program) && !string.IsNullOrWhiteSpace(program)
                    ? $"EXPLAIN_RULES {program}"
                    : null;
            }
            if (path.Equals("/api/v1/quotas", StringComparison.OrdinalIgnoreCase))
                return "QUOTAS";
            if (path.Equals("/api/v1/alerts/events", StringComparison.OrdinalIgnoreCase))
                return "ALERT_EVENTS";
            if (path.Equals("/api/v1/groups", StringComparison.OrdinalIgnoreCase))
                return "GROUPS";
            if (path.StartsWith("/api/v1/groups/", StringComparison.OrdinalIgnoreCase))
            {
                var group = Uri.UnescapeDataString(path["/api/v1/groups/".Length..]);
                return string.IsNullOrWhiteSpace(group) ? "GROUPS" : $"GROUP_RULES {group}";
            }
            if (path.Equals("/api/v1/connections", StringComparison.OrdinalIgnoreCase))
                return "CONNECTION_LOG";
            if (path.Equals("/api/v1/connections/open", StringComparison.OrdinalIgnoreCase))
            {
                return query.TryGetValue("pid", out var pid) && !string.IsNullOrWhiteSpace(pid)
                    ? $"CONNECTIONS {pid}"
                    : "CONNECTIONS";
            }
            if (path.Equals("/api/v1/ask", StringComparison.OrdinalIgnoreCase))
                return "ASK";
            if (path.Equals("/api/v1/auto-pause", StringComparison.OrdinalIgnoreCase))
                return "AUTO_PAUSE";
            if (path.Equals("/api/v1/metered-networks", StringComparison.OrdinalIgnoreCase))
                return "METERED_NETWORKS";
            if (path.Equals("/api/v1/backup", StringComparison.OrdinalIgnoreCase))
                return "BACKUP";
            if (path.Equals("/api/v1/profiles", StringComparison.OrdinalIgnoreCase))
                return "PROFILES";
            if (path.Equals("/api/v1/pc-limit", StringComparison.OrdinalIgnoreCase))
                return "PC_LIMIT";
            if (path.Equals("/api/v1/pc-limit/suggestion", StringComparison.OrdinalIgnoreCase))
                return "PC_LIMIT_SUGGESTION";
            if (path.Equals("/api/v1/history", StringComparison.OrdinalIgnoreCase))
                return "HISTORY";
            // The pipe's stats commands always cover their default span, so any other one stays on REST.
            if (path.Equals("/api/v1/stats/top", StringComparison.OrdinalIgnoreCase))
            {
                return IsDefault(query, "days", DefaultTopDays) && IsDefault(query, "limit", DefaultTopLimit)
                    ? "STATS_TOP"
                    : null;
            }
            if (path.Equals("/api/v1/stats/hourly", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDefault(query, "hours", DefaultHours))
                    return null;
                return query.TryGetValue("processName", out var proc) && !string.IsNullOrWhiteSpace(proc)
                    ? $"STATS_HOURLY {proc}"
                    : "STATS_HOURLY";
            }
            if (path.Equals("/api/v1/stats/daily", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDefault(query, "days", DefaultDailyDays))
                    return null;
                return query.TryGetValue("processName", out var proc) && !string.IsNullOrWhiteSpace(proc)
                    ? $"STATS_DAILY {proc}"
                    : "STATS_DAILY";
            }
            return null;
        }

        if (method == HttpMethod.Post)
        {
            if (path.Equals("/api/v1/rules", StringComparison.OrdinalIgnoreCase))
                return $"ADD_RULE {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/profiles", StringComparison.OrdinalIgnoreCase))
                return $"ADD_PROFILE {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/rules/import", StringComparison.OrdinalIgnoreCase))
            {
                if (query.TryGetValue("replace", out var rep) && rep.Equals("true", StringComparison.OrdinalIgnoreCase))
                    return null;
                return $"IMPORT_RULES {CompactJson(jsonBody)}";
            }
            if (path.Equals("/api/v1/restore", StringComparison.OrdinalIgnoreCase))
            {
                bool preview = query.TryGetValue("preview", out var pre) && pre.Equals("true", StringComparison.OrdinalIgnoreCase);
                return $"{(preview ? "PREVIEW_RESTORE" : "RESTORE")} {CompactJson(jsonBody)}";
            }
            if (path.Equals("/api/v1/ask/answer", StringComparison.OrdinalIgnoreCase))
                return $"ASK_ANSWER {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/connections/close", StringComparison.OrdinalIgnoreCase))
                return $"CLOSE_CONNECTION {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/engine/pause", StringComparison.OrdinalIgnoreCase))
            {
                bool stay = query.TryGetValue("stay", out var stayVal)
                    && stayVal.Equals("true", StringComparison.OrdinalIgnoreCase);
                if (query.TryGetValue("forMinutes", out var forMinutes))
                {
                    return int.TryParse(forMinutes, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
                        ? $"PAUSE {{\"stayPaused\":{(stay ? "true" : "false")},\"forMinutes\":{minutes}}}"
                        : null;
                }
                return $"PAUSE {{\"stayPaused\":{(stay ? "true" : "false")}}}";
            }
            if (path.Equals("/api/v1/engine/resume", StringComparison.OrdinalIgnoreCase))
                return "RESUME";
            return null;
        }

        if (method == HttpMethod.Put)
        {
            if (path.Equals("/api/v1/ask", StringComparison.OrdinalIgnoreCase))
                return $"SET_ASK_MODE {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/auto-pause", StringComparison.OrdinalIgnoreCase))
                return $"SET_AUTO_PAUSE {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/metered-networks", StringComparison.OrdinalIgnoreCase))
                return $"SET_METERED_NETWORKS {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/profiles/active", StringComparison.OrdinalIgnoreCase))
                return $"USE_PROFILE {CompactJson(jsonBody)}";
            if (path.StartsWith("/api/v1/profiles/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/triggers", StringComparison.OrdinalIgnoreCase)
                && path.Length >= "/api/v1/profiles/".Length + "/triggers".Length
                && JsonNode.Parse(jsonBody ?? "{}") is JsonObject triggers)
            {
                triggers["name"] = Uri.UnescapeDataString(path["/api/v1/profiles/".Length..^"/triggers".Length]);
                return $"SET_PROFILE_TRIGGERS {triggers.ToJsonString()}";
            }
            if (ProfileOfPcLimitPath(path) is { } limited)
                return $"SET_PROFILE_PC_LIMIT {{\"name\":{JsonSerializer.Serialize(limited)},\"limit\":{CompactJson(jsonBody)}}}";
            if (path.Equals("/api/v1/pc-limit", StringComparison.OrdinalIgnoreCase))
                return $"SET_PC_LIMIT {CompactJson(jsonBody)}";
            if (path.Equals("/api/v1/history", StringComparison.OrdinalIgnoreCase))
                return $"SET_HISTORY {CompactJson(jsonBody)}";
            return null;
        }

        if (method == HttpMethod.Delete)
        {
            if (path.StartsWith("/api/v1/rules/", StringComparison.OrdinalIgnoreCase))
            {
                var id = Uri.UnescapeDataString(path["/api/v1/rules/".Length..]);
                return string.IsNullOrWhiteSpace(id) ? null : $"REMOVE_RULE {id}";
            }
            if (ProfileOfPcLimitPath(path) is { } limited)
                return $"SET_PROFILE_PC_LIMIT {{\"name\":{JsonSerializer.Serialize(limited)},\"limit\":null}}";
            if (path.StartsWith("/api/v1/profiles/", StringComparison.OrdinalIgnoreCase))
            {
                var name = Uri.UnescapeDataString(path["/api/v1/profiles/".Length..]);
                return string.IsNullOrWhiteSpace(name) ? null : $"DELETE_PROFILE {{\"name\":{JsonSerializer.Serialize(name)}}}";
            }
            if (path.Equals("/api/v1/pc-limit", StringComparison.OrdinalIgnoreCase))
                return "CHANGE_PC_LIMIT {\"downloadBytesPerSecond\":0,\"uploadBytesPerSecond\":0}";
            return null;
        }

        return null;
    }

    /// <summary>
    /// The profile whose own whole-PC limit the path is, or null for any other path, such as
    /// /api/v1/profiles/pc-limit, which is the profile named pc-limit.
    /// </summary>
    private static string? ProfileOfPcLimitPath(string path) =>
        path.StartsWith("/api/v1/profiles/", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("/pc-limit", StringComparison.OrdinalIgnoreCase)
            && path.Length >= "/api/v1/profiles/".Length + "/pc-limit".Length
            ? Uri.UnescapeDataString(path["/api/v1/profiles/".Length..^"/pc-limit".Length])
            : null;

    /// <summary>
    /// Sends one command and reads its one-line reply. Throws <see cref="TimeoutException"/> when
    /// the pipe can't be opened in <paramref name="connectTimeoutMs"/> or the reply takes longer
    /// than <paramref name="replyTimeout"/> (5 seconds, 30 for pausing and resuming), and
    /// <see cref="NotTheServiceException"/>, with nothing sent, when the pipe isn't the service's.
    /// </summary>
    /// <param name="trusts">Which owners of the pipe count as the service, the real rule when null.</param>
    public static async Task<(bool Succeeded, string Body)> SendCommandAsync(
        string command,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 2000,
        CancellationToken ct = default,
        TimeSpan? replyTimeout = null,
        Func<SecurityIdentifier, bool>? trusts = null)
    {
        // Identification lets the service see who's asking without being able to act as this
        // user, which a program holding the pipe name in its place could otherwise do.
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(connectTimeoutMs, ct);
        PipeServerCheck.RequireTheService(pipe, trusts);

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var writer = new StreamWriter(pipe, utf8NoBom, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, utf8NoBom, leaveOpen: true);

        var timeout = replyTimeout ?? ReplyTimeoutFor(command);
        using var replyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        replyCts.CancelAfter(timeout);
        string? reply;
        try
        {
            await writer.WriteLineAsync(command.AsMemory(), replyCts.Token);
            reply = await reader.ReadLineAsync(replyCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The OpenNetLimit service didn't answer within {timeout.TotalSeconds:0} seconds.");
        }
        if (reply is null)
            throw new IOException("The OpenNetLimit service closed the pipe without replying.");

        return (!IsErrorReply(reply), reply);
    }

    internal static TimeSpan ReplyTimeoutFor(string command)
    {
        var verb = command.Split(' ', 2)[0];
        return verb.Equals("PAUSE", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("RESUME", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("SET_AUTO_PAUSE", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("RESTORE", StringComparison.OrdinalIgnoreCase)
            ? EngineReplyTimeout
            : DefaultReplyTimeout;
    }

    internal static bool IsErrorReply(string reply) => ErrorOf(reply) is not null;

    /// <summary>The error a reply carries (<c>{"error": "..."}</c>), or null when it isn't one.</summary>
    internal static string? ErrorOf(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var err)
                && err.ValueKind == JsonValueKind.String
                    ? err.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string CompactJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";
        try
        {
            return JsonNode.Parse(json)?.ToJsonString() ?? "{}";
        }
        catch (JsonException)
        {
            return json.Replace('\r', ' ').Replace('\n', ' ');
        }
    }

    private static bool HasLineBreak(string value) => value.AsSpan().IndexOfAny('\r', '\n') >= 0;

    /// <summary>The query leaves the parameter out or gives the value the pipe's command uses anyway.</summary>
    private static bool IsDefault(Dictionary<string, string> query, string name, string pipeDefault) =>
        !query.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value) || value.Trim() == pipeDefault;

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
                result[Uri.UnescapeDataString(pair)] = string.Empty;
            else
                result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return result;
    }
}
