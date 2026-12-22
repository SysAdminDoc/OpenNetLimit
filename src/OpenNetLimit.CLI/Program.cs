using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.CLI;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string BaseUrl = "http://127.0.0.1:47719";
    private static string? ApiKey;

    public static async Task<int> Main(string[] args)
    {
        BaseUrl = Environment.GetEnvironmentVariable("OPENNETLIMIT_API_URL") ?? BaseUrl;
        ApiKey = Environment.GetEnvironmentVariable("OPENNETLIMIT_API_KEY");

        if (args.Length == 0)
            return PrintUsage();

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "status" => await GetJson("/api/v1/status"),
                "snapshot" => await GetJson("/api/v1/snapshot"),
                "processes" => await GetJson("/api/v1/processes"),
                "rules" => await HandleRules(args[1..]),
                "stats" => await HandleStats(args[1..]),
                "groups" => await HandleGroups(args[1..]),
                "quotas" => await GetJson("/api/v1/quotas"),
                "connections" => await HandleConnections(args[1..]),
                "ask" => await HandleAsk(args[1..]),
                "alerts" => await GetJson("/api/v1/alerts/events"),
                "health" => await GetJson("/health"),
                "selftest" => await RunSelfTest(args[1..]),
                "diagnose" => await RunDiagnose(args[1..]),
                "pause" => await PauseEngine(args[1..]),
                "resume" => await ResumeEngine(),
                "auto-pause" => await HandleAutoPause(args[1..]),
                "profile" or "profiles" => await HandleProfiles(args[1..]),
                "pc-limit" => await HandlePcLimit(args[1..]),
                "api-key" => await ApiKeyCommand.RunAsync(args[1..], ApiKeyCommand.Terminal.FromConsole(), SendPipeAsync),
                "help" or "--help" or "-h" => PrintUsage(),
                _ => PrintUsage()
            };
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine("Is the OpenNetLimit service running?");
            return 1;
        }
        catch (SelfTestException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file onl reads or writes (rules import, the diagnose bundle) couldn't be opened.
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunDiagnose(string[] args)
    {
        bool includeApps = args.Contains("--include-apps", StringComparer.OrdinalIgnoreCase);
        var outputPath = GetArg(args, "--output", null) ?? GetArg(args, "-o", DiagnoseBundle.NewFileName())!;
        var dataDir = DiagnoseBundle.ServiceDataFolder;

        using var client = CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);

        var result = await DiagnoseBundle.CreateAsync(
            outputPath,
            includeApps,
            dataDir,
            async (endpoint, ct) =>
            {
                // A service that's down or turns the read down leaves that part out of the
                // bundle, and the bundle's warnings say why.
                var reply = await LocalPipeTransport.SendAsync(
                    client, BaseUrl, LocalPipeTransport.CanFallbackToLocalPipe(BaseUrl, ApiKey),
                    HttpMethod.Get, endpoint, null, SendPipeAsync, ct);
                return reply.Succeeded ? reply.Body : throw new InvalidOperationException(reply.Body);
            });

        Console.WriteLine($"Diagnostics bundle written to: {result.OutputPath}");
        Console.WriteLine($"Included {result.Entries.Count} files (API keys, secrets, email addresses, user profile names and remote IPs redacted).");
        Console.WriteLine(includeApps
            ? "App names/rules were included (--include-apps)."
            : "App names/paths and rules were omitted (pass --include-apps to include them).");
        foreach (var warning in result.Warnings)
            Console.Error.WriteLine($"Note: {warning}");
        return 0;
    }

    private static async Task<int> RunSelfTest(string[] args)
    {
        var limit = GetArg(args, "--limit", "256");
        if (!long.TryParse(limit, out var limitKb) || limitKb <= 0)
        {
            Console.Error.WriteLine($"Error: --limit value '{limit}' is not a positive number");
            return 1;
        }

        // Ctrl+C cancels the test instead of killing the process, so the test rule still gets removed.
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            using var client = CreateClient();
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var test = new SelfTest(
                new RestSelfTestService(client, BaseUrl, allowPipeFallback: LocalPipeTransport.CanFallbackToLocalPipe(BaseUrl, ApiKey)),
                new LoopbackProbe(warmup: TimeSpan.FromSeconds(2), window: TimeSpan.FromSeconds(3)),
                Console.Out,
                self.ProcessName)
            {
                // onl diagnose and the app's bundle pick it up from there.
                ResultFile = DiagnoseBundle.LastSelfTestPath
            };
            return await test.RunAsync(limitKb * 1024, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.Error.WriteLine("Self test cancelled.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task<int> PauseEngine(string[] args)
    {
        bool stay = args.Contains("--stay-paused", StringComparer.OrdinalIgnoreCase);
        var (succeeded, body) = await PostEmpty($"/api/v1/engine/pause?stay={stay}");
        PrintFormatted(body);
        return succeeded ? PauseOutcome(body, Console.Error, stay) : 1;
    }

    private static async Task<int> ResumeEngine()
    {
        var (succeeded, body) = await PostEmpty("/api/v1/engine/resume");
        PrintFormatted(body);
        return succeeded ? ResumeOutcome(body, Console.Error) : 1;
    }

    /// <summary>
    /// 0 when paused with the driver unloaded, 2 when paused but the driver is still loaded
    /// (why goes to stderr), 1 when the engine isn't paused. A stay-paused choice the service
    /// couldn't save or clear gets a warning on stderr.
    /// </summary>
    internal static int PauseOutcome(string statusJson, TextWriter error, bool stayRequested = false)
    {
        if (!TryParseStatus(statusJson, error, out var status))
            return 1;
        if (!IsTrue(status, "paused"))
        {
            error.WriteLine($"Error: the engine isn't paused. {Text(status, "engineError")}".TrimEnd());
            return 1;
        }
        bool stayPaused = IsTrue(status, "stayPaused");
        if (stayRequested && !stayPaused)
            error.WriteLine("Warning: paused, but the choice to stay paused couldn't be saved, so the pause ends when the service restarts.");
        else if (!stayRequested && stayPaused)
            error.WriteLine("Warning: paused, but an earlier choice to stay paused couldn't be cleared, so the engine stays paused after a restart until you run `onl resume`.");
        if (Text(status, "driverLoadedReason") is { } reason)
        {
            error.WriteLine(reason);
            return 2;
        }
        return 0;
    }

    /// <summary>
    /// 0 when the engine runs again, 1 (with why on stderr) when it doesn't. A stay-paused choice
    /// the service couldn't clear gets a warning on stderr.
    /// </summary>
    internal static int ResumeOutcome(string statusJson, TextWriter error)
    {
        if (!TryParseStatus(statusJson, error, out var status))
            return 1;
        if (IsTrue(status, "running"))
        {
            if (IsTrue(status, "stayPaused"))
                error.WriteLine("Warning: resumed, but the choice to stay paused couldn't be cleared, so the engine comes up paused again after a restart.");
            return 0;
        }
        error.WriteLine($"Error: the engine didn't start. {Text(status, "engineError")}".TrimEnd());
        return 1;
    }

    private static bool TryParseStatus(string json, TextWriter error, out JsonElement status)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            status = doc.RootElement.Clone();
            return status.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            error.WriteLine("Error: the service's answer wasn't a status.");
            status = default;
            return false;
        }
    }

    private static bool IsTrue(JsonElement status, string name) =>
        status.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement status, string name) =>
        status.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<int> HandleConnections(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("log", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/connections");
        if (!args[0].Equals("open", StringComparison.OrdinalIgnoreCase))
            return PrintUsage();
        var pid = GetArg(args, "--pid", null);
        if (pid is null)
            return await GetJson("/api/v1/connections/open");
        if (!uint.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
        {
            Console.Error.WriteLine($"Error: --pid value '{pid}' is not a process ID");
            return 1;
        }
        return await GetJson($"/api/v1/connections/open?pid={processId}");
    }

    private static async Task<int> HandleAutoPause(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase) || args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/auto-pause");

        var (ok, currentBody) = await SendWithPipeFallbackAsync(HttpMethod.Get, "/api/v1/auto-pause", null);
        if (!ok || !AutoPauseConfig.TryParseJson(currentBody, out var current, out _) || current is null)
        {
            PrintFormatted(currentBody);
            return 1;
        }

        var updated = ApplyAutoPauseArgs(current, args, Console.Error);
        if (updated is null)
            return 1;

        return await PutJson("/api/v1/auto-pause", updated);
    }

    internal static AutoPauseConfig? ApplyAutoPauseArgs(AutoPauseConfig current, string[] args, TextWriter error)
    {
        var next = current.Normalized();
        switch (args[0].ToLowerInvariant())
        {
            case "on":
                next.Enabled = true;
                return next;
            case "off":
                next.Enabled = false;
                return next;
            case "clear":
                next.Processes.Clear();
                return next;
            case "add":
                if (args.Length < 2)
                {
                    error.WriteLine("Error: give a process name to add (e.g. `onl auto-pause add VALORANT-Win64-Shipping`).");
                    return null;
                }
                var toAdd = AutoPauseConfig.NormalizeSingleName(args[1]);
                if (toAdd is null)
                {
                    error.WriteLine($"Error: '{args[1]}' is not a valid process name.");
                    return null;
                }
                if (!next.Processes.Contains(toAdd, StringComparer.OrdinalIgnoreCase))
                {
                    if (next.Processes.Count >= AutoPauseConfig.MaxEntries)
                    {
                        error.WriteLine($"Error: auto-pause watchlist cannot exceed {AutoPauseConfig.MaxEntries} entries.");
                        return null;
                    }
                    next.Processes.Add(toAdd);
                }
                return next;
            case "remove":
            case "rm":
                if (args.Length < 2)
                {
                    error.WriteLine("Error: give a process name to remove.");
                    return null;
                }
                var toRemove = AutoPauseConfig.NormalizeSingleName(args[1]);
                if (toRemove is null)
                {
                    error.WriteLine($"Error: '{args[1]}' is not a valid process name.");
                    return null;
                }
                next.Processes.RemoveAll(p => p.Equals(toRemove, StringComparison.OrdinalIgnoreCase));
                return next;
            case "set":
                if (args.Length < 2)
                {
                    error.WriteLine("Error: give a comma-separated list of process names.");
                    return null;
                }
                next.Processes = AutoPauseConfig.ParseProcessList(string.Join(",", args[1..]));
                return next;
            default:
                error.WriteLine($"Error: unknown auto-pause subcommand '{args[0]}'. Use list, on, off, add, remove, set, or clear.");
                return null;
        }
    }

    private static async Task<int> HandleAsk(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/ask");
        switch (args[0].ToLowerInvariant())
        {
            case "on":
                return await PutJson("/api/v1/ask", new Dictionary<string, object> { ["enabled"] = true });
            case "off":
                return await PutJson("/api/v1/ask", new Dictionary<string, object> { ["enabled"] = false });
            case "answer":
                return AskAnswerBody(args[1..], Console.Error) is { } body
                    ? await PostJson("/api/v1/ask/answer", body)
                    : 1;
            default:
                return PrintUsage();
        }
    }

    /// <summary>
    /// The answer <c>ask answer &lt;id&gt; allow|once|block|limit</c> sends, with the limit's
    /// rates from KB/s. Null, with why on <paramref name="error"/>, when the arguments don't make one.
    /// </summary>
    internal static Dictionary<string, object>? AskAnswerBody(string[] args, TextWriter error)
    {
        if (args.Length < 2 || !Guid.TryParse(args[0], out var id))
        {
            error.WriteLine("Error: give the prompt's id (from `onl ask`) and allow, once, block or limit.");
            return null;
        }
        string? choice = args[1].ToLowerInvariant() switch
        {
            "allow" => "Allow",
            "once" or "allow-once" => "AllowOnce",
            "block" => "Block",
            "limit" => "Limit",
            _ => null
        };
        if (choice is null)
        {
            error.WriteLine($"Error: '{args[1]}' isn't an answer. Use allow, once, block or limit.");
            return null;
        }
        var body = new Dictionary<string, object> { ["id"] = id, ["choice"] = choice };
        if (choice != "Limit")
            return body;
        if (!TryKilobytes(args, "--download", error, out long download)
            || !TryKilobytes(args, "--upload", error, out long upload))
            return null;
        if (download == 0 && upload == 0)
        {
            error.WriteLine("Error: a limit needs --download, --upload or both, in KB/s.");
            return null;
        }
        body["downloadBytesPerSecond"] = download * 1024;
        body["uploadBytesPerSecond"] = upload * 1024;
        return body;
    }

    private static async Task<int> HandleProfiles(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/profiles");

        switch (args[0].ToLowerInvariant())
        {
            case "add":
            case "create":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Error: give a profile name (for example `onl profile add Gaming`).");
                    return 1;
                }
                return await PostJson("/api/v1/profiles", new { name = args[1] });
            case "use":
            case "switch":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Error: give a profile name (for example `onl profile use Gaming`).");
                    return 1;
                }
                return await PutJson("/api/v1/profiles/active", new { name = args[1] });
            case "delete":
            case "remove":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Error: give a profile name to delete.");
                    return 1;
                }
                return await DeleteJson($"/api/v1/profiles/{Uri.EscapeDataString(args[1])}");
            default:
                return PrintUsage();
        }
    }

    private static async Task<int> HandlePcLimit(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("show", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/pc-limit");

        switch (args[0].ToLowerInvariant())
        {
            case "set":
                return PcLimitBody(args[1..], Console.Error) is { } body
                    ? await PutJson("/api/v1/pc-limit", body)
                    : 1;
            case "off":
                return await DeleteJson("/api/v1/pc-limit");
            default:
                return PrintUsage();
        }
    }

    /// <summary>
    /// The whole-PC limit that <c>pc-limit set</c> asks for, from KB/s on the command line. A
    /// direction left out has no limit. Null, with why on <paramref name="error"/>, when the
    /// arguments don't make a limit.
    /// </summary>
    internal static Dictionary<string, object>? PcLimitBody(string[] args, TextWriter error)
    {
        if (!TryKilobytes(args, "--download", error, out long download)
            || !TryKilobytes(args, "--upload", error, out long upload))
            return null;
        if (download == 0 && upload == 0)
        {
            error.WriteLine("Error: give --download, --upload or both. To turn the limit off, run `onl pc-limit off`.");
            return null;
        }
        return new Dictionary<string, object>
        {
            ["downloadBytesPerSecond"] = download * 1024,
            ["uploadBytesPerSecond"] = upload * 1024,
            ["includeLan"] = args.Contains("--include-lan", StringComparer.OrdinalIgnoreCase)
        };
    }

    private static bool TryKilobytes(string[] args, string flag, TextWriter error, out long kilobytes)
    {
        kilobytes = 0;
        var value = GetArg(args, flag, null);
        if (value is null)
            return true;
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out kilobytes)
            && kilobytes > 0 && kilobytes <= long.MaxValue / 1024)
            return true;
        error.WriteLine($"Error: {flag} value '{value}' is not a whole number of KB/s above 0");
        return false;
    }

    private static async Task<int> HandleRules(string[] args)
    {
        if (args.Length == 0 || args[0] == "list")
            return await GetJson("/api/v1/rules");

        return args[0].ToLowerInvariant() switch
        {
            "add" => await AddRule(args[1..]),
            "remove" or "delete" => await RemoveRule(args[1..]),
            "export" => await GetJson("/api/v1/rules"),
            "import" => await ImportRules(args[1..]),
            _ => PrintUsage()
        };
    }

    private static async Task<int> HandleStats(string[] args)
    {
        var path = args.Length == 0 ? null : StatsPath(args);
        if (path is null)
            return PrintUsage();
        if (!path.Contains("format=csv", StringComparison.OrdinalIgnoreCase))
            return await GetJson(path);

        var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Get, path, null);
        if (!succeeded)
        {
            PrintFormatted(body);
            return 1;
        }
        using var stdout = Console.OpenStandardOutput();
        WriteUtf8(stdout, body);
        return 0;
    }

    /// <summary>
    /// Writes text as UTF-8 without a byte order mark, whatever the console's code page, so app
    /// names outside ASCII survive <c>onl stats daily --csv &gt; usage.csv</c>.
    /// </summary>
    internal static void WriteUtf8(Stream output, string text)
    {
        Console.Out.Flush();
        output.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
        output.Flush();
    }

    internal static string? StatsPath(string[] args)
    {
        // App names can hold spaces or '&', so they go into the query string escaped.
        var process = Uri.EscapeDataString(GetArg(args, "--process", "") ?? "");
        var csv = args.Contains("--csv", StringComparer.OrdinalIgnoreCase) ? "&format=csv" : "";
        return args[0].ToLowerInvariant() switch
        {
            "top" => $"/api/v1/stats/top?days={GetArg(args, "--days", "7")}&limit={GetArg(args, "--limit", "20")}",
            "hourly" => $"/api/v1/stats/hourly?processName={process}&hours={GetArg(args, "--hours", "24")}{csv}",
            "daily" => $"/api/v1/stats/daily?processName={process}&days={GetArg(args, "--days", "30")}{csv}",
            _ => null
        };
    }

    private static async Task<int> HandleGroups(string[] args)
    {
        if (args.Length == 0 || args[0] == "list")
            return await GetJson("/api/v1/groups");

        return await GetJson($"/api/v1/groups/{Uri.EscapeDataString(args[0])}");
    }

    /// <summary>
    /// What <c>rules add</c> puts the rule on: the app from --process or the Windows service from
    /// --service. Null, with why on <paramref name="error"/>, unless exactly one was given.
    /// </summary>
    internal static Dictionary<string, object?>? RuleTarget(string[] args, TextWriter error)
    {
        var process = GetArg(args, "--process", null);
        var service = GetArg(args, "--service", null);
        if ((process is null) == (service is null))
        {
            error.WriteLine("Error: give --process or --service (one of them)");
            return null;
        }
        return service is not null
            ? new Dictionary<string, object?> { ["serviceName"] = service }
            : new Dictionary<string, object?> { ["processName"] = process };
    }

    /// <summary>
    /// Puts the network a rule follows into its body: --metered-only, and one --network per network
    /// name. Each name is taken whole, commas and all, since a Wi-Fi name can hold one. False, with
    /// why on <paramref name="error"/>, when a --network has no name after it.
    /// </summary>
    internal static bool AddNetworkCondition(string[] args, Dictionary<string, object?> body, TextWriter error)
    {
        var networks = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--network", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = i + 1 < args.Length ? args[i + 1] : null;
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith("--", StringComparison.Ordinal))
            {
                error.WriteLine("Error: --network needs the network's name as Windows shows it (in quotes when it has spaces)");
                return false;
            }
            networks.Add(name);
            i++;
        }
        if (args.Contains("--metered-only", StringComparer.OrdinalIgnoreCase))
            body["meteredOnly"] = true;
        if (networks.Count > 0)
            body["networkNames"] = networks;
        return true;
    }

    private static async Task<int> AddRule(string[] args)
    {
        var body = BuildAddRuleBody(args, Console.Error);
        if (body is null)
            return 1;
        return await PostJson("/api/v1/rules", body);
    }

    internal static Dictionary<string, object?>? BuildAddRuleBody(string[] args, TextWriter error, DateTime? utcNow = null)
    {
        var body = RuleTarget(args, error);
        if (body is null)
            return null;

        var download = GetArg(args, "--download", null);
        if (download is not null)
        {
            if (!long.TryParse(download, NumberStyles.None, CultureInfo.InvariantCulture, out var dlValue)
                || dlValue > long.MaxValue / 1024)
            {
                error.WriteLine($"Error: --download value '{download}' is not a valid number of KB/s");
                return null;
            }
            body["downloadBytesPerSecond"] = dlValue * 1024;
        }

        var upload = GetArg(args, "--upload", null);
        if (upload is not null)
        {
            if (!long.TryParse(upload, NumberStyles.None, CultureInfo.InvariantCulture, out var ulValue)
                || ulValue > long.MaxValue / 1024)
            {
                error.WriteLine($"Error: --upload value '{upload}' is not a valid number of KB/s");
                return null;
            }
            body["uploadBytesPerSecond"] = ulValue * 1024;
        }

        body["action"] = GetArg(args, "--action", "Limit");

        var priority = GetArg(args, "--priority", null);
        if (priority is not null)
        {
            var known = new[] { "Low", "Normal", "High" }
                .FirstOrDefault(p => p.Equals(priority, StringComparison.OrdinalIgnoreCase));
            if (known is null)
            {
                error.WriteLine($"Error: --priority value '{priority}' isn't Low, Normal or High");
                return null;
            }
            body["trafficPriority"] = known;
        }

        var group = GetArg(args, "--group", null);
        if (group is not null) body["groupName"] = group;

        if (TryOption(args, "--profile", out var profile))
        {
            if (!ProfilesState.TryNormalizeName(profile, out var normalizedProfile, out var profileError))
            {
                error.WriteLine($"Error: --profile: {profileError}");
                return null;
            }
            body["profileName"] = normalizedProfile;
        }

        var name = GetArg(args, "--name", null);
        if (name is not null) body["name"] = name;

        var protocol = GetArg(args, "--protocol", null);
        if (protocol is not null) body["protocolFilter"] = protocol;

        if (TryOption(args, "--publisher", out var publisher))
        {
            var trimmed = publisher?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                error.WriteLine("Error: --publisher needs a verified Authenticode publisher name (for example \"Discord Inc.\")");
                return null;
            }
            body["publisherFilter"] = trimmed;
        }

        var ip = GetArg(args, "--ip", null);
        if (ip is not null) body["remoteAddressFilter"] = ip;

        var port = GetArg(args, "--port", null);
        if (port is not null)
        {
            if (!int.TryParse(port, out var portValue) || portValue < 1 || portValue > 65535)
            {
                error.WriteLine($"Error: --port value '{port}' must be a port number between 1 and 65535");
                return null;
            }
            body["remotePortFilter"] = portValue;
        }

        if (TryOption(args, "--domain", out var domain))
        {
            var trimmed = domain?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                error.WriteLine("Error: --domain needs a domain name or wildcard (for example *.example.com)");
                return null;
            }
            body["dnsDomainFilter"] = trimmed;
        }

        if (TryOption(args, "--country", out var country))
        {
            if (country is null || !RuleDuration.TryParseCountryCodes(country, out var codes) || codes is null)
            {
                error.WriteLine($"Error: --country value '{country}' must be comma-separated 2-letter country codes (for example US,DE)");
                return null;
            }
            body["countryFilter"] = codes;
        }

        if (TryOption(args, "--duration", out var duration))
        {
            if (duration is null || !RuleDuration.TryParse(duration, out var span))
            {
                error.WriteLine($"Error: --duration value '{duration}' isn't valid (use forms like 15m, 1h, 4h, 1h30m, or 2d)");
                return null;
            }
            body["activeUntil"] = RuleDuration.ActiveUntilFrom(span, utcNow);
        }

        if (!AddNetworkCondition(args, body, error))
            return null;

        return body;
    }

    /// <summary>
    /// Detects <paramref name="flag"/> anywhere in <paramref name="args"/>, returning true when present.
    /// <paramref name="value"/> is null if the flag sits at the end or is followed immediately by another --flag.
    /// </summary>
    private static bool TryOption(string[] args, string flag, out string? value)
    {
        value = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                value = args[i + 1];
            return true;
        }
        return false;
    }

    private static async Task<int> RemoveRule(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Error: rule ID is required");
            return 1;
        }
        return await DeleteJson($"/api/v1/rules/{Uri.EscapeDataString(args[0])}");
    }

    private static async Task<int> ImportRules(string[] args)
    {
        const int MaxImportBytes = 1024 * 1024; // 1 MB limit matching REST API
        string json;
        if (args.Length > 0 && File.Exists(args[0]))
        {
            var fileInfo = new FileInfo(args[0]);
            if (fileInfo.Length > MaxImportBytes)
            {
                Console.Error.WriteLine($"Error: import file exceeds {MaxImportBytes / 1024}KB limit");
                return 1;
            }
            json = await File.ReadAllTextAsync(args[0]);
        }
        else
        {
            var buffer = new char[MaxImportBytes + 1];
            int totalRead = await Console.In.ReadBlockAsync(buffer, 0, buffer.Length);
            if (totalRead > MaxImportBytes)
            {
                Console.Error.WriteLine($"Error: stdin input exceeds {MaxImportBytes / 1024}KB limit");
                return 1;
            }
            json = new string(buffer, 0, totalRead);
        }

        var replace = args.Contains("--replace");
        return await PostJson($"/api/v1/rules/import?replace={replace}", json);
    }

    private static async Task<int> GetJson(string path)
    {
        var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Get, path, null);
        PrintFormatted(body);
        return succeeded ? 0 : 1;
    }

    private static async Task<int> PostJson(string path, object body)
    {
        var json = body is string s ? s : JsonSerializer.Serialize(body, JsonOptions);
        var (succeeded, responseBody) = await SendWithPipeFallbackAsync(HttpMethod.Post, path, json);
        PrintFormatted(responseBody);
        return succeeded ? 0 : 1;
    }

    private static async Task<int> PutJson(string path, object body)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        var (succeeded, responseBody) = await SendWithPipeFallbackAsync(HttpMethod.Put, path, json);
        PrintFormatted(responseBody);
        return succeeded ? 0 : 1;
    }

    private static Task<(bool Succeeded, string Body)> PostEmpty(string path) =>
        SendWithPipeFallbackAsync(HttpMethod.Post, path, string.Empty);

    private static async Task<int> DeleteJson(string path)
    {
        var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Delete, path, null);
        PrintFormatted(body);
        return succeeded ? 0 : 1;
    }

    /// <summary>
    /// REST first; a key refusal (401 or 403) or a service REST can't reach goes over the local
    /// pipe when that's allowed. What the user can do about a refusal goes to stderr.
    /// </summary>
    private static async Task<(bool Succeeded, string Body)> SendWithPipeFallbackAsync(
        HttpMethod method, string path, string? jsonBody)
    {
        using var client = CreateClient();
        var reply = await LocalPipeTransport.SendAsync(
            client, BaseUrl, LocalPipeTransport.CanFallbackToLocalPipe(BaseUrl, ApiKey),
            method, path, jsonBody, SendPipeAsync);
        if (reply.Hint is not null)
            Console.Error.WriteLine(reply.Hint);
        return (reply.Succeeded, reply.Body);
    }

    private static Task<(bool Succeeded, string Body)> SendPipeAsync(string command, CancellationToken ct) =>
        LocalPipeTransport.SendCommandAsync(command, ct: ct);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        if (ApiKey is not null)
            client.DefaultRequestHeaders.Add("X-OpenNetLimit-Key", ApiKey);
        return client;
    }

    private static void PrintFormatted(string json)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            Console.WriteLine(JsonSerializer.Serialize(doc, JsonOptions));
        }
        catch
        {
            Console.WriteLine(json);
        }
    }

    private static string? GetArg(string[] args, string name, string? defaultValue)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return defaultValue;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            OpenNetLimit CLI: scriptable bandwidth rule management

            Usage: onl <command> [options]

            Commands:
              status                          Service status and diagnostics
              snapshot                        Current per-process traffic snapshot
              processes                       Tracked processes
              health                          Liveness check
              selftest [--limit <KB/s>]       Limit this client, measure loopback traffic,
                                              then remove the limit (default 256 KB/s)
              diagnose [--output <file.zip>]  Create a redacted diagnostics zip for bug reports
                [--include-apps]              (API keys and remote IPs are redacted; pass
                                              --include-apps to include app names and rules)
              pause [--stay-paused]           Stop limiting and unload the driver, for games
                                              whose anti-cheat won't start beside it. Exits 2
                                              if the driver is still loaded, and says why.
                                              --stay-paused keeps it paused after a restart
              resume                          Start limiting again
              auto-pause [on|off|add|remove|set|clear]
                                              Manage the anti-cheat auto-pause process watchlist

              profile list                    List rule profiles and the active profile
              profile add <name>              Create a named rule profile
              profile use <name>              Switch the active rule profile immediately
              profile delete <name>           Delete a named rule profile (except Default)

              pc-limit                        Show the whole-PC limit
              pc-limit set                    Cap the whole PC's internet traffic, shared
                [--download <KB/s>]             by every app. A direction left out has no
                [--upload <KB/s>]               cap. Apps with their own limit stay under it
                [--include-lan]                 Count the local network too
              pc-limit off                    Turn the whole-PC limit off

              rules list                      List all bandwidth rules
              rules add --process <name>      Add a bandwidth rule
                | --service <name>              or one on a Windows service (DoSvc, BITS)
                [--download <KB/s>]             Download limit in KB/s
                [--upload <KB/s>]               Upload limit in KB/s
                [--action Limit|Block|Allow]     Rule action (default: Limit)
                [--priority Low|Normal|High]    Its share of the whole-PC limit beside
                                                other apps (High gets 4x Normal, Normal
                                                4x Low). Allow with a priority limits nothing
                [--group <name>]                Assign to a rule group
                [--profile <name>]              Apply only when this rule profile is active
                [--name <label>]                Human-readable rule name
                [--protocol Tcp|Udp]            Protocol filter
                [--ip <addr or CIDR>]           Remote IP/subnet filter
                [--port <port>]                 Remote port filter
                [--domain <pattern>]            DNS domain filter (e.g. *.example.com)
                [--country <codes>]             Comma-separated 2-letter country codes (e.g. US,DE)
                [--publisher <name>]            Require verified Authenticode publisher name
                [--duration <span>]             Temporary expiry from now (e.g. 15m, 1h, 4h, 2d)
                [--metered-only]                Apply only while the connection is metered
                [--network <name>]              Apply only on this network, by the name
                                                Windows shows. Repeat for more networks
              rules remove <id>               Remove a rule by ID
              rules export                    Export rules as JSON
              rules import <file> [--replace] Import rules from JSON file or stdin

              stats top [--days N] [--limit N] Top processes by bandwidth
              stats hourly [--process <name>] [--csv]  Hourly stats
              stats daily [--process <name>] [--csv]   Daily stats

              groups list                     List rule group names
              groups <name>                   Show rules in a group

              quotas                          Quota states
              connections                     Recent connection log
              connections open [--pid <id>]   Open connections, of one process or all

              ask                             Ask mode: on or off, and what's waiting
              ask on | ask off                Hold programs no rule names off the network
                                              until they're answered
              ask answer <id> allow|once|block|limit [--download <KB/s>] [--upload <KB/s>]
                                              Answer one: allow, block or limit adds a rule;
                                              once lets it through until it exits
              alerts                          Recent alert events

              api-key set                     Save the REST API key where only the service can
                                              read it. Pipe the key in, or type it at the
                                              prompt. Needs an Administrator terminal
              api-key set --generate          Make a random key, save it and print it once
              api-key clear                   Remove the saved key

            Environment:
              OPENNETLIMIT_API_URL            REST API base URL (default: http://127.0.0.1:47719)
              OPENNETLIMIT_API_KEY            API key for mutations and remote access (optional
                                              when running elevated locally: falls back to the
                                              local Named Pipe automatically)
            """);
        return 1;
    }
}
