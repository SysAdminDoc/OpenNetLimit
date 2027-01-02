using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.CLI;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private const string DefaultBaseUrl = "http://127.0.0.1:47719";
    private static string BaseUrl = DefaultBaseUrl;
    private static string? ApiKey;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        // Before anything that reads the service's address, so it works with no service at all.
        if (args.Length == 1 && args[0].ToLowerInvariant() is "--version" or "version")
        {
            Console.WriteLine($"OpenNetLimit v{Version}");
            return 0;
        }

        if (WordsOfPlainCommand(args) is { } words && CommandOptions.Parse(args[words..], Console.Error) is null)
            return 1;

        if (ServiceUrl(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_URL"), Console.Error) is not { } baseUrl)
            return 1;
        BaseUrl = baseUrl;
        ApiKey = Environment.GetEnvironmentVariable("OPENNETLIMIT_API_KEY");

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "status" => await ShowStatus(),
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
                "metered" => await HandleMetered(args[1..]),
                "backup" => await BackUp(args[1..]),
                "restore" => await Restore(args[1..]),
                "profile" or "profiles" => await HandleProfiles(args[1..]),
                "pc-limit" => await HandlePcLimit(args[1..]),
                "history" => await HandleHistory(args[1..]),
                "api-key" => await ApiKeyCommand.RunAsync(args[1..], ApiKeyCommand.Terminal.FromConsole(), SendPipeAsync),
                "api" => await ApiKeyCommand.RunSwitchAsync(args[1..], Console.Out, Console.Error, SendPipeAsync),
                "virustotal-key" => await ApiKeyCommand.RunAsync(ApiKeyCommand.VirusTotal, args[1..], ApiKeyCommand.Terminal.FromConsole(), SendPipeAsync),
                "data" => await DataCommand.RunAsync(args[1..], DataCommand.Target.ThisPc(), Console.Out, Console.Error, SendPipeAsync),
                "update" => await UpdateCommand.RunAsync(args[1..]),
                "help" or "--help" or "-h" => PrintUsage(),
                _ => NoSuchCommand(args[0])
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

    /// <summary>
    /// How many words a command that takes nothing after them has, or null for one that does and
    /// reads the rest itself. Anything more is an error: `onl pc-limit off --download` would
    /// otherwise turn off the upload limit too.
    /// </summary>
    internal static int? WordsOfPlainCommand(string[] args)
    {
        var second = args.Length > 1 ? args[1].ToLowerInvariant() : null;
        return (args[0].ToLowerInvariant(), second) switch
        {
            ("status" or "snapshot" or "processes" or "quotas" or "alerts" or "health" or "resume", _) => 1,
            ("rules", "list" or "export" or "missing") => 2,
            ("groups", "list") => 2,
            ("connections", "log") => 2,
            ("ask", "status" or "on" or "off") => 2,
            ("auto-pause", "list" or "status") => 2,
            ("metered", "list") => 2,
            ("profile" or "profiles", "list") => 2,
            ("pc-limit", "show" or "off" or "suggest" or "check") => 2,
            ("data", "remove") => 2,
            ("history", "show") => 2,
            _ => null
        };
    }

    /// <summary>
    /// The service's address from OPENNETLIMIT_API_URL, or the usual one when it isn't set. Null,
    /// with why on <paramref name="error"/>, when it isn't an http address.
    /// </summary>
    internal static string? ServiceUrl(string? configured, TextWriter error)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return DefaultBaseUrl;
        var url = configured.Trim().TrimEnd('/');
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return url;
        error.WriteLine($"Error: OPENNETLIMIT_API_URL is '{configured}', which isn't an address like {DefaultBaseUrl}");
        return null;
    }

    private static async Task<int> ShowStatus()
    {
        var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Get, "/api/v1/status", null);
        PrintFormatted(body);
        if (!succeeded)
            return 1;
        NotePlannedDriverBlock(body, Console.Error);
        NoteMeteredByUser(body, Console.Error);
        NotePausedUntil(body, Console.Error);
        bool thisPc = LocalPipeTransport.IsThisPc(BaseUrl);
        NoteOtherVersion(body, Version, Console.Error, thisPc);
        // The services looked through are this PC's, so a status read from another PC gets no such note.
        if (!thisPc)
            return 0;
        NoteStartType(ServiceStartValue.Read("OpenNetLimit"), Console.Error);
        try
        {
            NoteTrafficShapers(await new DiagnoseSources().RunningServices(CancellationToken.None), Console.Error);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            Console.Error.WriteLine($"Note: couldn't check for other programs that slow apps down: {ex.Message}");
        }
        return 0;
    }

    /// <summary>This onl's version, such as 1.4.1.</summary>
    internal static readonly string Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    /// <summary>
    /// Says when the service runs another version than this onl, as when an update replaced the
    /// files but the service wasn't restarted. A service that sends no version is older than any
    /// onl that reads one. The restart is advised only for this PC's service: the one at another
    /// address isn't the one those commands reach. <c>net stop</c> waits for the stop, and
    /// <c>sc stop</c> doesn't, so a start right after it finds the service still stopping.
    /// </summary>
    internal static void NoteOtherVersion(string statusJson, string onlVersion, TextWriter error, bool thisPc = true)
    {
        if (!TryParseStatus(statusJson, TextWriter.Null, out var status) || !status.TryGetProperty("running", out _))
            return;
        string? service = status.TryGetProperty("serviceVersion", out var version) && version.ValueKind == JsonValueKind.String
            ? version.GetString()
            : null;
        if (service == onlVersion)
            return;
        bool serviceIsOlder = service is null
            || (System.Version.TryParse(service, out var serviceNumber) && System.Version.TryParse(onlVersion, out var onlNumber)
                && serviceNumber < onlNumber);
        string line = $"Note: the service runs {service ?? "an older version"} and this onl is {onlVersion}.";
        if (!serviceIsOlder)
            line += " Use the onl that came with the service.";
        else if (thisPc)
            line += " After an update, restart the service (`net stop OpenNetLimit`, then `net start OpenNetLimit` in an "
                + "administrator prompt) so it runs the new one.";
        error.WriteLine(line);
    }

    /// <summary>Says when the connection counts as metered because the user said so, on stderr like the driver's note.</summary>
    internal static void NoteMeteredByUser(string statusJson, TextWriter error)
    {
        if (NetworkIn(statusJson)?.MeteredByUser is { } name)
            error.WriteLine($"Note: '{name}' counts as metered because you set it. `onl metered remove` goes back to what Windows says.");
    }

    /// <summary>
    /// Says when the service won't start with Windows, from its registry Start value, so limits would
    /// stop after a restart. Nothing when it will start with Windows or Windows doesn't say.
    /// </summary>
    internal static void NoteStartType(int? startValue, TextWriter error)
    {
        var how = startValue switch
        {
            ServiceStartValue.Manual => "set to start only by hand",
            ServiceStartValue.Disabled => "turned off in Windows",
            _ => null
        };
        if (how is not null)
            error.WriteLine($"Note: the service is {how}, so it won't start with Windows and limits stop after a restart. "
                + "`sc.exe config OpenNetLimit start= auto` in an administrator prompt sets it back.");
    }

    /// <summary>The network in the status, or null when the service couldn't read one.</summary>
    private static NetworkState? NetworkIn(string statusJson) =>
        TryParseStatus(statusJson, TextWriter.Null, out var status) && status.TryGetProperty("network", out var network)
            ? network.Deserialize<NetworkState>(JsonSerializerOptions.Web)
            : null;

    /// <summary>Names the other traffic shapers running on the PC and where to turn them off, on stderr as well.</summary>
    internal static void NoteTrafficShapers(string runningServices, TextWriter error)
    {
        foreach (var shaper in TrafficShapers.In(runningServices))
            error.WriteLine($"Note: {shaper.Text}");
    }

    /// <summary>
    /// Says in words what <c>driverBlockWarnedAt</c> in the status means, while the engine runs. It
    /// goes to stderr, so a script that reads the status still gets only the JSON.
    /// </summary>
    internal static void NotePlannedDriverBlock(string statusJson, TextWriter error)
    {
        if (TryParseStatus(statusJson, TextWriter.Null, out var status) && IsTrue(status, "running")
            && Text(status, "driverBlockWarnedAt") is not null)
            error.WriteLine($"Note: {DriverBlockEvents.PlannedBlockText}");
    }

    private static async Task<int> RunDiagnose(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, valued: ["--output", "-o"], switches: ["--include-apps"]) is not { } options)
            return 1;
        bool includeApps = options.Has("--include-apps");
        var outputPath = options.Value("--output") ?? options.Value("-o") ?? DiagnoseBundle.NewFileName();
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
                    HttpMethod.Get, endpoint, null, SendPipeAsync, ct, pipeWhenDown: LocalPipeTransport.CanReachLocalPipe(BaseUrl));
                return reply.Succeeded ? reply.Body : throw new InvalidOperationException(reply.Body);
            });

        Console.WriteLine($"Diagnostics bundle written to: {result.OutputPath}");
        Console.WriteLine($"Included {result.Entries.Count} files (API keys, secrets, email addresses, user profile names and remote IPs redacted).");
        Console.WriteLine(includeApps
            ? "App names/rules were included (--include-apps)."
            : "App names/paths and rules were omitted (pass --include-apps to include them).");
        if (result.DriverPolicy is { } driverPolicy)
            Console.WriteLine($"Windows Driver Policy: {driverPolicy}");
        foreach (var warning in result.Warnings)
            Console.Error.WriteLine($"Note: {warning.Text}");
        foreach (var caution in result.Cautions)
            Console.Error.WriteLine($"Warning: {caution.Text}");
        return 0;
    }

    private static async Task<int> RunSelfTest(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, valued: ["--limit"]) is not { } options)
            return 1;
        if (!TrySpeed(options, "--limit", Console.Error, out var limit))
            return 1;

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
            return await test.RunAsync(limit ?? 256 * 1024, cancel.Token);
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
        if (CommandOptions.Parse(args, Console.Error, valued: ["--for"], switches: ["--stay-paused"]) is not { } options)
            return 1;
        bool stay = options.Has("--stay-paused");
        int? minutes = null;
        if (options.Value("--for") is { } span)
        {
            if (PauseMinutes(span) is not { } parsed)
            {
                Console.Error.WriteLine($"Error: --for takes 15m, 1h or a number of minutes from 1 to {MaxPauseMinutes}, not '{span}'.");
                return 1;
            }
            if (stay)
            {
                Console.Error.WriteLine("Error: a pause --for a while ends by itself, so it can't also --stay-paused.");
                return 1;
            }
            minutes = parsed;
        }
        var (succeeded, body) = await PostEmpty($"/api/v1/engine/pause?stay={stay}"
            + (minutes is { } m ? $"&forMinutes={m.ToString(CultureInfo.InvariantCulture)}" : ""));
        PrintFormatted(body);
        if (!succeeded)
            return 1;
        NotePausedUntil(body, Console.Error);
        return PauseOutcome(body, Console.Error, stay);
    }

    /// <summary>The longest pause --for takes, a day, as the service does.</summary>
    private const int MaxPauseMinutes = 24 * 60;

    /// <summary>
    /// Minutes from what <c>pause --for</c> was given: <c>15m</c>, <c>1h</c> or a number of minutes.
    /// Null when it isn't one of those, or not from 1 minute to a day.
    /// </summary>
    internal static int? PauseMinutes(string span)
    {
        span = span.Trim();
        int unit = 1;
        if (span.EndsWith('h') || span.EndsWith('H'))
            unit = 60;
        if (unit == 60 || span.EndsWith('m') || span.EndsWith('M'))
            span = span[..^1];
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            && count is >= 1 and <= MaxPauseMinutes && count * unit <= MaxPauseMinutes
            ? count * unit
            : null;
    }

    /// <summary>Says in this PC's time when a timed pause ends, on stderr like the other notes.</summary>
    internal static void NotePausedUntil(string statusJson, TextWriter error)
    {
        if (TryParseStatus(statusJson, TextWriter.Null, out var status) && IsTrue(status, "paused")
            && status.TryGetProperty("pausedUntil", out var until) && until.ValueKind == JsonValueKind.String
            && until.TryGetDateTime(out var at))
            error.WriteLine($"Note: paused until {at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}, then it resumes by itself.");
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
        if (args[0].Equals("close", StringComparison.OrdinalIgnoreCase))
            return await CloseConnections(args[1..]);
        if (!args[0].Equals("open", StringComparison.OrdinalIgnoreCase))
            return NoSuchCommand($"connections {args[0]}");
        if (CommandOptions.Parse(args[1..], Console.Error, valued: ["--pid"]) is not { } options)
            return 1;
        var pid = options.Value("--pid");
        if (pid is null)
            return await GetJson("/api/v1/connections/open");
        if (!uint.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
        {
            Console.Error.WriteLine($"Error: --pid value '{pid}' is not a process ID");
            return 1;
        }
        return await GetJson($"/api/v1/connections/open?pid={processId}");
    }

    /// <summary>Closes a process's TCP connections: all of them, or the ones on one local port.</summary>
    private static async Task<int> CloseConnections(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, valued: ["--pid", "--local-port"]) is not { } options)
            return 1;
        if (!uint.TryParse(options.Value("--pid"), NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
        {
            Console.Error.WriteLine("Error: say whose connections with --pid <id>");
            return 1;
        }
        ushort localPort = 0;
        if (options.Value("--local-port") is { } port
            && !ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out localPort))
        {
            Console.Error.WriteLine($"Error: --local-port value '{port}' is not a port");
            return 1;
        }

        var (listed, reply) = await SendWithPipeFallbackAsync(HttpMethod.Get, $"/api/v1/connections/open?pid={processId}", null);
        if (!listed)
        {
            PrintFormatted(reply);
            return 1;
        }
        var open = (JsonSerializer.Deserialize<List<OpenConnection>>(reply, JsonOptions) ?? [])
            .Where(c => c.Protocol.Equals("Tcp", StringComparison.OrdinalIgnoreCase) && (localPort == 0 || c.LocalPort == localPort));
        int closed = 0;
        foreach (var connection in open)
        {
            var (succeeded, answer) = await SendWithPipeFallbackAsync(HttpMethod.Post, "/api/v1/connections/close",
                JsonSerializer.Serialize(connection, JsonOptions));
            // One that closed by itself meanwhile is what was asked for.
            if (!succeeded && LocalPipeTransport.ErrorOf(answer) != IpcProtocol.ConnectionNotOpen)
            {
                PrintFormatted(answer);
                return 1;
            }
            closed++;
        }
        Console.WriteLine(closed == 0 ? "No open TCP connections to close." : $"Closed {closed}.");
        return 0;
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
        var verb = args[0].ToLowerInvariant();
        // A name with a space in it and no quotes comes in as two arguments, and only the first
        // half of it would go on the list.
        if (verb != "set" && CommandOptions.Parse(args[1..], error, maxArguments: verb is "add" or "remove" or "rm" ? 1 : 0) is null)
            return null;
        switch (verb)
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
                var list = string.Join(",", args[1..]);
                if (AutoPauseConfig.InvalidNames(list) is { Count: > 0 } invalid)
                {
                    error.WriteLine($"Error: '{string.Join("', '", invalid)}' can't be a process name. The list wasn't changed.");
                    return null;
                }
                next.Processes = AutoPauseConfig.ParseProcessList(list);
                return next;
            default:
                error.WriteLine($"Error: unknown auto-pause subcommand '{args[0]}'. Use list, on, off, add, remove, set, or clear.");
                return null;
        }
    }

    private static async Task<int> HandleMetered(string[] args)
    {
        const string path = "/api/v1/metered-networks";
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            return await GetJson(path);
        var verb = args[0].ToLowerInvariant();
        if (verb is not ("add" or "remove"))
            return NoSuchCommand($"metered {args[0]}");
        if (CommandOptions.Parse(args[1..], Console.Error, maxArguments: 1) is not { } options)
            return 1;

        IReadOnlyList<string> names = options.Arguments;
        if (names.Count == 0)
        {
            var (answered, status) = await SendWithPipeFallbackAsync(HttpMethod.Get, "/api/v1/status", null);
            if (!answered)
            {
                PrintFormatted(status);
                return 1;
            }
            if (MeteredNamesFromStatus(status, add: verb == "add", Console.Error) is not { } fromStatus)
                return 1;
            names = fromStatus;
        }

        var (ok, body) = await SendWithPipeFallbackAsync(HttpMethod.Get, path, null);
        if (!ok)
        {
            PrintFormatted(body);
            return 1;
        }
        return await PutJson(path, new { names = ChangeMeteredNames(MeteredNetworks.Parse(body), names, add: verb == "add").Names });
    }

    /// <summary>
    /// What <c>metered add</c> or <c>remove</c> without a name takes. Add takes the network the PC's
    /// traffic goes out on, not a VPN or a virtual switch beside it, and lists them when several
    /// are, since only the user knows which one costs money. Remove takes every connected network,
    /// so it undoes any of them. Null, with why on <paramref name="error"/>, when there's none to take.
    /// </summary>
    internal static IReadOnlyList<string>? MeteredNamesFromStatus(string statusJson, bool add, TextWriter error)
    {
        var network = NetworkIn(statusJson);
        string[] names = (add ? network?.InUse() : network?.NetworkNames) ?? [];
        if (names.Length == 0)
        {
            error.WriteLine("Error: the PC isn't on a network the service can name. Give the name Windows shows, like `onl metered add \"My phone\"`.");
            return null;
        }
        if (add && names.Length > 1)
        {
            error.WriteLine($"Error: the PC's traffic goes out on more than one network: {string.Join(", ", names.Select(name => $"'{name}'"))}. Say which one, like `onl metered add \"{names[0]}\"`.");
            return null;
        }
        return names;
    }

    /// <summary>The list with <paramref name="names"/> on it, or off it.</summary>
    internal static MeteredNetworks ChangeMeteredNames(MeteredNetworks current, IReadOnlyList<string> names, bool add)
    {
        var others = current.Names.Where(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase));
        return new MeteredNetworks { Names = add ? [.. others, .. names] : [.. others] }.Normalized();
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
            case "metered":
                return AskWhenMeteredBody(args[1..], Console.Error) is { } metered
                    ? await PutJson("/api/v1/ask", metered)
                    : 1;
            case "answer":
                return AskAnswerBody(args[1..], Console.Error) is { } body
                    ? await PostJson("/api/v1/ask/answer", body)
                    : 1;
            default:
                return NoSuchCommand($"ask {args[0]}");
        }
    }

    /// <summary>What <c>ask metered on|off</c> sends. Null, with why on <paramref name="error"/>, for anything else.</summary>
    internal static Dictionary<string, object>? AskWhenMeteredBody(string[] args, TextWriter error)
    {
        if (CommandOptions.Parse(args, error, maxArguments: 1) is not { } options)
            return null;
        switch (options.Arguments.FirstOrDefault()?.ToLowerInvariant())
        {
            case "on":
                return new() { ["askWhenMetered"] = true };
            case "off":
                return new() { ["askWhenMetered"] = false };
            default:
                error.WriteLine("Error: say on or off, like `onl ask metered on`.");
                return null;
        }
    }

    /// <summary>
    /// The answer <c>ask answer &lt;id&gt; allow|once|block|limit</c> sends, with the limit's
    /// speeds in bytes a second. Null, with why on <paramref name="error"/>, when the arguments don't make one.
    /// </summary>
    internal static Dictionary<string, object>? AskAnswerBody(string[] args, TextWriter error)
    {
        if (CommandOptions.Parse(args, error, valued: ["--download", "--upload"], maxArguments: 2) is not { } options)
            return null;
        if (options.Arguments.Count < 2 || !Guid.TryParse(options.Arguments[0], out var id))
        {
            error.WriteLine("Error: give the prompt's id (from `onl ask`) and allow, once, block or limit.");
            return null;
        }
        string? choice = options.Arguments[1].ToLowerInvariant() switch
        {
            "allow" => "Allow",
            "once" or "allow-once" => "AllowOnce",
            "block" => "Block",
            "limit" => "Limit",
            _ => null
        };
        if (choice is null)
        {
            error.WriteLine($"Error: '{options.Arguments[1]}' isn't an answer. Use allow, once, block or limit.");
            return null;
        }
        var body = new Dictionary<string, object> { ["id"] = id, ["choice"] = choice };
        if (choice != "Limit")
        {
            if (options.Value("--download") is null && options.Value("--upload") is null)
                return body;
            error.WriteLine("Error: --download and --upload only go with the limit answer.");
            return null;
        }
        if (!TrySpeed(options, "--download", error, out var download)
            || !TrySpeed(options, "--upload", error, out var upload))
            return null;
        if (download is null && upload is null)
        {
            error.WriteLine("Error: a limit needs --download, --upload or both.");
            return null;
        }
        body["downloadBytesPerSecond"] = download ?? 0;
        body["uploadBytesPerSecond"] = upload ?? 0;
        return body;
    }

    private static async Task<int> HandleProfiles(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/profiles");
        if (args[0].Equals("when", StringComparison.OrdinalIgnoreCase))
            return ProfileTriggersBody(args[1..], Console.Error) is { } change
                ? await PutJson($"/api/v1/profiles/{Uri.EscapeDataString(change.Name)}/triggers", change.Body)
                : 1;
        if (args[0].Equals("pc-limit", StringComparison.OrdinalIgnoreCase))
        {
            if (ProfilePcLimit(args[1..], Console.Error) is not { } own)
                return 1;
            var path = $"/api/v1/profiles/{Uri.EscapeDataString(own.Name)}/pc-limit";
            return own.Body is { } limit ? await PutJson(path, limit) : await DeleteJson(path);
        }

        if (CommandOptions.Parse(args[1..], Console.Error, maxArguments: 1) is null)
            return 1;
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
            case "automatic" or "auto" when args.Length == 1:
                return await PutJson("/api/v1/profiles/active", new { automatic = true });
            case "delete":
            case "remove":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Error: give a profile name to delete.");
                    return 1;
                }
                return await DeleteJson($"/api/v1/profiles/{Uri.EscapeDataString(args[1])}");
            default:
                return NoSuchCommand($"profile {args[0]}");
        }
    }

    /// <summary>
    /// What <c>profile when &lt;name&gt; --program x --network y</c> sends. A list that isn't given stays
    /// as it is, and <c>--clear</c> empties the ones that aren't. Null, with why on
    /// <paramref name="error"/>, when the arguments don't make a change.
    /// </summary>
    internal static (string Name, Dictionary<string, object> Body)? ProfileTriggersBody(string[] args, TextWriter error)
    {
        if (CommandOptions.Parse(args, error, repeated: ["--program", "--network"], switches: ["--clear"], maxArguments: 1) is not { } options)
            return null;
        var programs = options.Values("--program");
        var networks = options.Values("--network");
        bool clear = options.Has("--clear");
        if (options.Arguments.Count == 0 || (programs.Count == 0 && networks.Count == 0 && !clear))
        {
            error.WriteLine("Error: give a profile and what switches to it, like `onl profile when Gaming --program steam`. --clear empties its lists.");
            return null;
        }
        var body = new Dictionary<string, object>();
        if (programs.Count > 0 || clear)
            body["programs"] = programs;
        if (networks.Count > 0 || clear)
            body["networks"] = networks;
        return (options.Arguments[0], body);
    }

    private static async Task<int> HandlePcLimit(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("show", StringComparison.OrdinalIgnoreCase))
            return await WithProfileNote(GetJson("/api/v1/pc-limit"));

        switch (args[0].ToLowerInvariant())
        {
            case "set":
                return PcLimitBody(args[1..], Console.Error) is { } body
                    ? await WithProfileNote(PutJson("/api/v1/pc-limit", body))
                    : 1;
            case "off":
                return await WithProfileNote(DeleteJson("/api/v1/pc-limit"));
            case "suggest":
                return await GetJson("/api/v1/pc-limit/suggestion");
            case "check":
                return await CheckRoundTrip();
            default:
                return NoSuchCommand($"pc-limit {args[0]}");
        }
    }

    /// <summary>Shows or changes the limit for every profile, then says when the active one goes by its own.</summary>
    private static async Task<int> WithProfileNote(Task<int> request)
    {
        int outcome = await request;
        if (outcome == 1)
            return outcome;
        var (succeeded, profiles) = await SendWithPipeFallbackAsync(HttpMethod.Get, "/api/v1/profiles", null);
        if (succeeded)
            NoteProfilePcLimit(profiles, Console.Error);
        return outcome;
    }

    internal static void NoteProfilePcLimit(string profilesJson, TextWriter error)
    {
        var active = JsonSerializer.Deserialize<ProfilesSnapshot>(profilesJson, JsonOptions)?.Profiles.Find(p => p.IsActive);
        if (active?.PcLimit is not null)
            error.WriteLine($"Note: the profile {active.Name} is active and has its own whole-PC limit, so this one waits until another profile takes over. `onl profile list` shows it.");
    }

    /// <summary>
    /// What <c>profile pc-limit &lt;name&gt; --download x --upload y</c> sends. Without a body it takes
    /// the profile's own limit away, for <c>--clear</c>. Null, with why on <paramref name="error"/>,
    /// when the arguments don't make a limit.
    /// </summary>
    internal static (string Name, Dictionary<string, object>? Body)? ProfilePcLimit(string[] args, TextWriter error)
    {
        if (args.Length < 2 || args[0].StartsWith('-'))
        {
            error.WriteLine("Error: give a profile and its limit, like `onl profile pc-limit Gaming --download 1024`. --clear takes its own limit away.");
            return null;
        }
        if (args is [_, var only] && only.Equals("--clear", StringComparison.OrdinalIgnoreCase))
            return (args[0], null);
        return PcLimitBody(args[1..], error) is { } body ? (args[0], body) : null;
    }

    /// <summary>
    /// The whole-PC limit that <c>pc-limit set</c> asks for, in bytes a second. A direction left out has no limit. Null, with why on <paramref name="error"/>, when the
    /// arguments don't make a limit.
    /// </summary>
    internal static Dictionary<string, object>? PcLimitBody(string[] args, TextWriter error)
    {
        if (CommandOptions.Parse(args, error, valued: ["--download", "--upload"], switches: ["--include-lan", "--follow-line"]) is not { } options
            || !TrySpeed(options, "--download", error, out var download)
            || !TrySpeed(options, "--upload", error, out var upload))
            return null;
        if (download is null && upload is null)
        {
            error.WriteLine("Error: give --download, --upload or both. To turn the limit off, run `onl pc-limit off`.");
            return null;
        }
        return new Dictionary<string, object>
        {
            ["downloadBytesPerSecond"] = download ?? 0,
            ["uploadBytesPerSecond"] = upload ?? 0,
            ["includeLan"] = options.Has("--include-lan"),
            ["followLine"] = options.Has("--follow-line")
        };
    }

    /// <summary>
    /// Shows the round trip with the line quiet and during a download the user starts. The steps go
    /// to stderr, and the result to stdout.
    /// </summary>
    private static async Task<int> CheckRoundTrip()
    {
        if (!LocalPipeTransport.IsThisPc(BaseUrl))
        {
            Console.Error.WriteLine("Error: this measures the PC it runs on, so run it on the PC with the service.");
            return 1;
        }
        var check = new RoundTripCheck(RoundTripCheck.PingServerAsync, async _ =>
        {
            var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Get, "/api/v1/snapshot", null);
            return succeeded && JsonSerializer.Deserialize<TrafficSnapshot>(body, JsonOptions) is { } snapshot
                ? snapshot.InternetDownloadBytesPerSecond ?? snapshot.TotalDownloadBytesPerSecond
                : throw new HttpRequestException(body);
        });
        Console.Error.WriteLine($"This sends small pings to {RoundTripCheck.Server} (Cloudflare) while it runs.");
        var report = await check.RunAsync((step, quiet) => Console.Error.WriteLine(RoundTripText.Of(step, quiet)));
        (report.Outcome == RoundTripOutcome.Done ? Console.Out : Console.Error).WriteLine(RoundTripText.Of(report));
        return report.Outcome == RoundTripOutcome.Done ? 0 : 1;
    }

    private static async Task<int> HandleHistory(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("show", StringComparison.OrdinalIgnoreCase))
            return await GetJson("/api/v1/history");
        if (!args[0].Equals("set", StringComparison.OrdinalIgnoreCase))
            return NoSuchCommand($"history {args[0]}");
        if (HistoryChange(args[1..], Console.Error) is not { } change)
            return 1;

        var (succeeded, reply) = await SendWithPipeFallbackAsync(
            HttpMethod.Put, "/api/v1/history", JsonSerializer.Serialize(change, JsonOptions));
        PrintFormatted(reply);
        if (succeeded && HistoryRemovalNote(reply, TimeZoneInfo.Local) is { } note)
            Console.Error.WriteLine(note);
        return succeeded ? 0 : 1;
    }

    /// <summary>
    /// What <c>history set</c> asks for. A time left out stays as it is. Null, with why on
    /// <paramref name="error"/>, when the arguments don't make a change.
    /// </summary>
    internal static HistoryRetentionChange? HistoryChange(string[] args, TextWriter error)
    {
        if (CommandOptions.Parse(args, error, valued: ["--hourly", "--daily"]) is not { } options
            || !TryDays(options, "--hourly", error, out var hourly))
            return null;
        int? daily = HistoryRetention.Keep;
        if (!"keep".Equals(options.Value("--daily"), StringComparison.OrdinalIgnoreCase)
            && !TryDays(options, "--daily", error, out daily))
            return null;
        var change = new HistoryRetentionChange { HourlyDays = hourly, DailyDays = daily };
        var problem = change.IsEmpty
            ? "give --hourly, --daily or both, in days. --daily keep keeps daily totals for good."
            : change.ApplyTo(HistoryRetention.Default).Problem(forGood: "`keep`");
        if (problem is null)
            return change;
        error.WriteLine($"Error: {problem}");
        return null;
    }

    private static bool TryDays(CommandOptions options, string flag, TextWriter error, out int? days)
    {
        days = null;
        if (options.Value(flag) is not { } value)
            return true;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            days = parsed;
            return true;
        }
        error.WriteLine($"Error: {flag} value '{value}' is not a number of days, like 90"
            + (flag == "--daily" ? ". To keep daily totals for good, use keep" : ""));
        return false;
    }

    /// <summary>
    /// What a change that keeps less removes, when, and the command that stops it. Null when the
    /// reply says nothing goes that would have stayed.
    /// </summary>
    internal static string? HistoryRemovalNote(string reply, TimeZoneInfo zone)
    {
        HistoryRetentionStatus? saved;
        try
        {
            saved = JsonSerializer.Deserialize<HistoryRetentionStatus>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        if (saved is not { Previous: { } before, NextCleanupAt: { } next })
            return null;

        var goes = new List<string>();
        var back = "onl history set";
        if (saved.Retention.ShortensHourly(before))
        {
            goes.Add($"hourly history older than {saved.HourlyDays} days");
            back += $" --hourly {before.HourlyDays}";
        }
        if (saved.Retention.ShortensDaily(before))
        {
            goes.Add($"daily totals older than {saved.DailyDays} days");
            back += before.DailyDays == HistoryRetention.Keep ? " --daily keep" : $" --daily {before.DailyDays}";
        }
        if (goes.Count == 0)
            return null;
        var at = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(next, DateTimeKind.Utc), zone)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return $"The next cleanup, after {at}, removes {string.Join(" and ", goes)}. To keep it, run `{back}` before then.";
    }

    /// <summary>
    /// Reads a speed option into bytes a second, or null when it isn't there. A bare number is in
    /// KB/s. False, with why on <paramref name="error"/>, when it isn't a speed.
    /// </summary>
    private static bool TrySpeed(CommandOptions options, string flag, TextWriter error, out long? bytesPerSecond, bool allowZero = false)
    {
        bytesPerSecond = null;
        var value = options.Value(flag);
        if (value is null)
            return true;
        if (!SpeedText.TryParse(value, RateDisplayUnit.BytesPerSecond, out var speed) || (!allowZero && speed.BytesPerSecond == 0))
        {
            error.WriteLine($"Error: {flag} value '{value}' is not a speed{(allowZero ? "" : " above 0")}. "
                + "Use a whole number of KB/s, like 1500, or say the unit, like 20Mbps or 2.5MB/s");
            return false;
        }
        // The app shows the speed back in both units while it's typed. Nothing does here, and a
        // guess that's wrong is a limit eight times off.
        if (speed.EitherUnit)
        {
            error.WriteLine($"Error: {flag} value '{value}' could mean bits or bytes. "
                + "Write 20Mbps for megabits or 2.5MB/s for megabytes");
            return false;
        }
        bytesPerSecond = speed.BytesPerSecond;
        return true;
    }

    private static async Task<int> HandleRules(string[] args)
    {
        if (args.Length == 0)
            return await GetJson("/api/v1/rules");

        return args[0].ToLowerInvariant() switch
        {
            "add" => await AddRule(args[1..]),
            "remove" or "delete" => await RemoveRule(args[1..]),
            "list" or "export" => await GetJson("/api/v1/rules"),
            "missing" => await MissingRules.ListAsync(LocalPipeTransport.IsThisPc(BaseUrl), SendWithPipeFallbackAsync, PrintFormatted, Console.Error),
            "import" => await ImportRules(args[1..]),
            "explain" => await ExplainRules(args[1..]),
            _ => NoSuchCommand($"rules {args[0]}")
        };
    }

    /// <summary>Says which rule decides for a program and why each other one doesn't, in words.</summary>
    private static async Task<int> ExplainRules(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, valued: ["--process"]) is not { } options)
            return 1;
        if (options.Value("--process") is not { } program)
        {
            Console.Error.WriteLine("Error: say which program: onl rules explain --process <name>");
            return 1;
        }

        var (succeeded, body) = await SendWithPipeFallbackAsync(
            HttpMethod.Get, $"/api/v1/rules/explain?process={Uri.EscapeDataString(program)}", null);
        if (!succeeded)
        {
            PrintFormatted(body);
            return 1;
        }
        Console.Write(RuleExplanationText.OfReply(body));
        return 0;
    }

    private static async Task<int> HandleStats(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Error: say which stats: top, hourly or daily.");
            return 1;
        }
        var path = StatsPath(args, Console.Error);
        if (path is null)
            return 1;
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

    /// <summary>
    /// The request a stats command makes. Null, with why on <paramref name="error"/>, when an
    /// option isn't one of that command's or its number isn't one: the service would answer with
    /// its usual span, which looks like the one asked for.
    /// </summary>
    internal static string? StatsPath(string[] args, TextWriter error)
    {
        var period = args[0].ToLowerInvariant();
        var rest = args[1..];
        var options = period switch
        {
            "top" => CommandOptions.Parse(rest, error, valued: ["--days", "--limit"]),
            "hourly" => CommandOptions.Parse(rest, error, valued: ["--process", "--hours"], switches: ["--csv"]),
            "daily" => CommandOptions.Parse(rest, error, valued: ["--process", "--days"], switches: ["--csv"]),
            _ => null
        };
        if (options is null)
        {
            if (period is not ("top" or "hourly" or "daily"))
                error.WriteLine($"Error: there are no '{args[0]}' stats. Use top, hourly or daily.");
            return null;
        }
        foreach (var option in new[] { "--days", "--hours", "--limit" })
        {
            if (options.Value(option) is { } value
                && (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1))
            {
                error.WriteLine($"Error: {option} value '{value}' is not a whole number above 0");
                return null;
            }
        }

        // App names can hold spaces or '&', so they go into the query string escaped.
        var process = Uri.EscapeDataString(options.Value("--process") ?? "");
        var csv = options.Has("--csv") ? "&format=csv" : "";
        return period switch
        {
            "top" => $"/api/v1/stats/top?days={options.Value("--days") ?? "7"}&limit={options.Value("--limit") ?? "20"}",
            "hourly" => $"/api/v1/stats/hourly?processName={process}&hours={options.Value("--hours") ?? "24"}{csv}",
            _ => $"/api/v1/stats/daily?processName={process}&days={options.Value("--days") ?? "30"}{csv}"
        };
    }

    private static async Task<int> HandleGroups(string[] args)
    {
        if (args.Length == 0 || args[0] == "list")
            return await GetJson("/api/v1/groups");
        if (CommandOptions.Parse(args, Console.Error, maxArguments: 1) is null)
            return 1;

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

    private static readonly string[] AddRuleOptions =
    [
        "--process", "--service", "--download", "--upload", "--action", "--priority", "--group", "--profile", "--name",
        "--scope", "--protocol", "--ip", "--port", "--domain", "--country", "--publisher", "--duration", "--note", "--days"
    ];

    internal static Dictionary<string, object?>? BuildAddRuleBody(string[] args, TextWriter error, DateTime? utcNow = null)
    {
        // Everything typed has to be used. A filter that was dropped for a typo or a missing value
        // would leave a rule on all of the app's traffic, and nothing would say so.
        if (CommandOptions.Parse(args, error, valued: AddRuleOptions, repeated: ["--network", "--hours"], switches: ["--metered-only", "--each-process", "--include-children", "--skip-pc-limit"]) is not { } options)
            return null;
        var body = RuleTarget(args, error);
        if (body is null)
            return null;

        if (!TrySpeed(options, "--download", error, out var download, allowZero: true)
            || !TrySpeed(options, "--upload", error, out var upload, allowZero: true))
            return null;
        if (download is { } downloadBytes)
            body["downloadBytesPerSecond"] = downloadBytes;
        if (upload is { } uploadBytes)
            body["uploadBytesPerSecond"] = uploadBytes;

        body["action"] = options.Value("--action") ?? "Limit";
        if (options.Has("--each-process"))
            body["limitEachProcess"] = true;
        if (options.Has("--include-children"))
            body["includeChildren"] = true;
        if (options.Has("--skip-pc-limit"))
            body["skipPcLimit"] = true;

        var priority = options.Value("--priority");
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

        var group = options.Value("--group");
        if (group is not null) body["groupName"] = group;

        if (options.Value("--profile") is { } profile)
        {
            if (!ProfilesState.TryNormalizeName(profile, out var normalizedProfile, out var profileError))
            {
                error.WriteLine($"Error: --profile: {profileError}");
                return null;
            }
            body["profileName"] = normalizedProfile;
        }

        var name = options.Value("--name");
        if (name is not null) body["name"] = name;

        if (options.Value("--note") is { } note) body["note"] = note;

        if (options.Value("--scope") is { } scope)
        {
            var known = Enum.GetNames<TrafficScope>().FirstOrDefault(s => s.Equals(scope, StringComparison.OrdinalIgnoreCase));
            if (known is null)
            {
                error.WriteLine($"Error: --scope value '{scope}' isn't All, Internet or Local");
                return null;
            }
            body["trafficScope"] = known;
        }

        var protocol = options.Value("--protocol");
        if (protocol is not null)
        {
            if (!BandwidthRule.IsValidProtocolFilter(protocol))
            {
                error.WriteLine($"Error: --protocol value '{protocol}' isn't Tcp or Udp");
                return null;
            }
            body["protocolFilter"] = protocol.Trim();
        }

        if (options.Value("--publisher") is { } publisher)
            body["publisherFilter"] = publisher.Trim();

        var ip = options.Value("--ip");
        if (ip is not null)
        {
            if (!BandwidthRule.IsValidRemoteAddressFilter(ip))
            {
                error.WriteLine($"Error: --ip value '{ip}' isn't an IP address or a range like 10.0.0.0/8");
                return null;
            }
            body["remoteAddressFilter"] = ip.Trim();
        }

        var port = options.Value("--port");
        if (port is not null)
        {
            var ports = PortFilter.Parse(port);
            if (ports.Error is { } wrong)
            {
                error.WriteLine($"Error: --port value '{port}' won't do. {wrong}");
                return null;
            }
            body["remotePortFilter"] = ports.Number is { } single ? single : ports.Text;
        }

        if (options.Value("--domain") is { } domain)
        {
            if (!BandwidthRule.IsValidDomainFilter(domain))
            {
                error.WriteLine($"Error: --domain value '{domain}' isn't a domain name like example.com, or *.example.com for everything under it");
                return null;
            }
            body["dnsDomainFilter"] = domain.Trim();
        }

        if (options.Value("--country") is { } country)
        {
            if (!RuleDuration.TryParseCountryCodes(country, out var codes) || codes is null)
            {
                error.WriteLine($"Error: --country value '{country}' must be comma-separated 2-letter country codes (for example US,DE)");
                return null;
            }
            body["countryFilter"] = codes;
        }

        if (options.Value("--duration") is { } duration)
        {
            if (!RuleDuration.TryParse(duration, out var span))
            {
                error.WriteLine($"Error: --duration value '{duration}' isn't valid (use forms like 15m, 1h, 4h, 1h30m, or 2d)");
                return null;
            }
            body["activeUntil"] = RuleDuration.ActiveUntilFrom(span, utcNow);
        }

        if (!AddSchedule(options, body, error) || !AddNetworkCondition(args, body, error))
            return null;

        return body;
    }

    /// <summary>
    /// Puts the hours and days a rule applies in into its body. The first --hours is the schedule's
    /// own, and any more go beside it. False, with why on <paramref name="error"/>, for a time or a
    /// day that isn't one.
    /// </summary>
    private static bool AddSchedule(CommandOptions options, Dictionary<string, object?> body, TextWriter error)
    {
        var hours = new List<Dictionary<string, object?>>();
        foreach (var value in options.Values("--hours"))
        {
            if (value.Split('-', StringSplitOptions.TrimEntries) is not [var from, var to]
                || !TimeOnly.TryParseExact(from, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                || !TimeOnly.TryParseExact(to, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            {
                error.WriteLine($"Error: --hours value '{value}' isn't a start and an end like 08:00-12:00");
                return false;
            }
            hours.Add(new() { ["startTime"] = start, ["endTime"] = end });
        }
        var days = new List<string>();
        foreach (var value in options.Value("--days")?.Split(',', StringSplitOptions.TrimEntries) ?? [])
        {
            if (value.Length < 3 || Enum.GetNames<DayOfWeek>().FirstOrDefault(d => d.StartsWith(value, StringComparison.OrdinalIgnoreCase)) is not { } day)
            {
                error.WriteLine($"Error: --days value '{value}' isn't a day. Use names like Mon,Tue,Wed");
                return false;
            }
            days.Add(day);
        }
        if (hours.Count == 0 && days.Count == 0)
            return true;
        var schedule = hours.FirstOrDefault() ?? [];
        if (hours.Count > 1)
            schedule["moreHours"] = hours[1..];
        if (days.Count > 0)
            schedule["activeDays"] = days;
        body["schedule"] = schedule;
        return true;
    }

    private static async Task<int> RemoveRule(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, switches: ["--missing"], maxArguments: 1) is not { } options)
            return 1;
        var id = options.Arguments.FirstOrDefault();
        if (options.Has("--missing") == (id is not null))
        {
            Console.Error.WriteLine(id is null
                ? "Error: give a rule ID, or --missing for every rule whose program is gone"
                : "Error: give a rule ID or --missing, not both");
            return 1;
        }
        return id is null
            ? await MissingRules.RemoveAsync(LocalPipeTransport.IsThisPc(BaseUrl), SendWithPipeFallbackAsync, Console.Out, Console.Error)
            : await DeleteJson($"/api/v1/rules/{Uri.EscapeDataString(id)}");
    }

    private static async Task<int> ImportRules(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, switches: ["--replace"], maxArguments: 1) is not { } options)
            return 1;
        var json = await ReadImportAsync(options.Arguments.FirstOrDefault(), Console.In, Console.IsInputRedirected, Console.Error);
        return json is null
            ? 1
            : await PostJson($"/api/v1/rules/import?replace={options.Has("--replace")}", json);
    }

    private static async Task<int> BackUp(string[] args)
    {
        const string path = "/api/v1/backup";
        if (CommandOptions.Parse(args, Console.Error, maxArguments: 1) is not { } options)
            return 1;
        if (options.Arguments.Count == 0)
            return await GetJson(path);

        var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Get, path, null);
        if (!succeeded)
        {
            PrintFormatted(body);
            return 1;
        }
        var file = Path.GetFullPath(options.Arguments[0]);
        using var backup = JsonDocument.Parse(body);
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(backup, JsonOptions));
        Console.WriteLine($"Saved to {file}");
        return 0;
    }

    private static async Task<int> Restore(string[] args)
    {
        if (CommandOptions.Parse(args, Console.Error, switches: ["--preview"], maxArguments: 1) is not { } options)
            return 1;
        var json = await ReadImportAsync(options.Arguments.FirstOrDefault(), Console.In, Console.IsInputRedirected, Console.Error,
            restore: true);
        return json is null
            ? 1
            : await PostJson($"/api/v1/restore?preview={options.Has("--preview")}", json);
    }

    /// <summary>
    /// The JSON to import or restore, from <paramref name="file"/>, or from what's piped in when
    /// there's no file or it's "-". Null, with why on <paramref name="error"/>, when there is none.
    /// </summary>
    /// <param name="restore">It's a setup file for <c>onl restore</c>, so a refusal says so rather than "import".</param>
    internal static async Task<string?> ReadImportAsync(string? file, TextReader input, bool inputRedirected, TextWriter error,
        bool restore = false)
    {
        const int MaxImportBytes = 1024 * 1024; // 1 MB limit matching REST API
        if (file is not null and not "-")
        {
            // Never the piped input for a file that isn't there: with nothing piped in, a mistyped
            // name would wait on the keyboard for ever.
            if (!File.Exists(file))
            {
                error.WriteLine($"Error: there's no file '{file}'");
                return null;
            }
            if (new FileInfo(file).Length > MaxImportBytes)
            {
                error.WriteLine(TooBig("import file"));
                return null;
            }
            return await File.ReadAllTextAsync(file);
        }

        if (!inputRedirected)
        {
            error.WriteLine("Error: give a file, or pipe its text in.");
            return null;
        }
        var buffer = new char[MaxImportBytes + 1];
        int totalRead = await input.ReadBlockAsync(buffer, 0, buffer.Length);
        if (totalRead > MaxImportBytes)
        {
            error.WriteLine(TooBig("stdin input"));
            return null;
        }
        return new string(buffer, 0, totalRead);

        string TooBig(string what) => restore
            ? $"Error: the setup file is too big for a restore, which takes up to {MaxImportBytes / 1024}KB"
            : $"Error: {what} exceeds {MaxImportBytes / 1024}KB limit";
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
        return ChangeOutcome(succeeded, responseBody, Console.Error);
    }

    private static async Task<int> PutJson(string path, object body)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        var (succeeded, responseBody) = await SendWithPipeFallbackAsync(HttpMethod.Put, path, json);
        PrintFormatted(responseBody);
        return ChangeOutcome(succeeded, responseBody, Console.Error);
    }

    private static Task<(bool Succeeded, string Body)> PostEmpty(string path) =>
        SendWithPipeFallbackAsync(HttpMethod.Post, path, string.Empty);

    private static async Task<int> DeleteJson(string path)
    {
        var (succeeded, body) = await SendWithPipeFallbackAsync(HttpMethod.Delete, path, null);
        PrintFormatted(body);
        return ChangeOutcome(succeeded, body, Console.Error);
    }

    /// <summary>
    /// 0 when a change is made and saved, 1 when it was turned down, and 2 when it's in force but
    /// the service couldn't save it. Why goes to stderr, with the file.
    /// </summary>
    internal static int ChangeOutcome(bool succeeded, string body, TextWriter error)
    {
        if (!succeeded)
            return 1;
        if (ServiceProblem.NotSavedIn(body) is not { } problem)
            return 0;
        error.WriteLine($"Warning: {problem.Message}");
        return 2;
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
            method, path, jsonBody, SendPipeAsync, pipeWhenDown: LocalPipeTransport.CanReachLocalPipe(BaseUrl));
        if (reply.Hint is not null)
            Console.Error.WriteLine(reply.Hint);
        return (reply.Succeeded, reply.Body);
    }

    private static Task<(bool Succeeded, string Body)> SendPipeAsync(string command, CancellationToken ct) =>
        LocalPipeTransport.SendCommandAsync(command, ct: ct);

    private static HttpClient CreateClient() =>
        CreateClient(BaseUrl, ApiKey, EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_TUNNEL")));

    /// <summary>
    /// A client that sends the key with every request. To an address on this PC it sends nothing
    /// until the connection turns out to lead to the service, unless <paramref name="throughTunnel"/>
    /// says the port belongs to a tunnel (SSH, say) to another PC's service.
    /// </summary>
    /// <param name="requireTheService">Throws when a connection leads somewhere else, the real check when null. Tests pass their own.</param>
    internal static HttpClient CreateClient(string baseUrl, string? apiKey, bool throughTunnel,
        Action<Socket, string>? requireTheService = null)
    {
        if (apiKey is null)
            return new HttpClient();

        var handler = new SocketsHttpHandler();
        if (!throughTunnel && LocalPipeTransport.IsThisPc(baseUrl))
        {
            handler.UseProxy = false;
            handler.ConnectCallback = async (connect, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(connect.DnsEndPoint, ct);
                    (requireTheService ?? RequireTheService)(socket, new Uri(baseUrl).Scheme);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("X-OpenNetLimit-Key", apiKey);
        return client;
    }

    private static void RequireTheService(Socket connection, string scheme) => RestServerCheck.RequireTheService(connection, scheme);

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

    private static int NoSuchCommand(string typed)
    {
        Console.Error.WriteLine($"Error: there's no '{typed}' command. Run `onl help` for the ones there are.");
        return 1;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            OpenNetLimit CLI: scriptable bandwidth rule management

            Usage: onl <command> [options]

            Commands:
              --version                       This onl's version (works without the service)
              status                          Service status and diagnostics
              snapshot                        Current per-process traffic snapshot
              processes                       Tracked processes
              health                          Liveness check
              selftest [--limit <speed>]      Limit this client, measure loopback traffic,
                                              then remove the limit (default 256 KB/s)
              diagnose [--output <file.zip>]  Create a redacted diagnostics zip for bug reports
                [--include-apps]              (API keys and remote IPs are redacted; pass
                                              --include-apps to include app names and rules)
              pause [--for 15m|1h|<minutes>] [--stay-paused]
                                              Stop limiting and unload the driver, for games
                                              whose anti-cheat won't start beside it. Exits 2
                                              if the driver is still loaded, and says why.
                                              --for resumes by itself after that long.
                                              --stay-paused keeps it paused after a restart
              resume                          Start limiting again
              auto-pause [on|off|add|remove|set|clear]
                                              Manage the anti-cheat auto-pause process watchlist
              metered                         List the networks you set as metered
              metered add [<name>]            Treat a network as metered whatever Windows says.
                                              Without a name it's the one the traffic goes out on
              metered remove [<name>]         Stop. Without a name it's every connected one

              profile list                    List rule profiles and the active profile
              profile add <name>              Create a named rule profile
              profile use <name>              Switch the active rule profile immediately
              profile when <name>             Switch to it while a program runs or on a network
                [--program <name>]              Program to switch on. Give it again for more
                [--network <name>]              Network to switch on. Give it again for more
                [--clear]                       Empty the lists you don't give
              profile pc-limit <name>         Give it a whole-PC limit of its own, used instead
                [--download <speed>]            of the one from `pc-limit set` while it's
                [--upload <speed>]              active. 0 both ways is no limit
                [--include-lan]                 Count the local network too
                [--clear]                       Go back to the one from `pc-limit set`
              profile automatic               Let programs and networks switch the profile
                                              again after you picked one
              profile delete <name>           Delete a named rule profile (except Default)

              pc-limit                        Show the whole-PC limit
              pc-limit set                    Cap the whole PC's internet traffic, shared
                [--download <speed>]            by every app. A direction left out has no
                [--upload <speed>]              cap. Apps with their own limit stay under it
                [--include-lan]                 Count the local network too
                [--follow-line]                 Lower the cap while the line is slower than
                                              it. While it's on, the service pings 1.1.1.1
              pc-limit off                   Turn the whole-PC limit off
              pc-limit suggest                Show the highest speeds seen and 90% of them, a
                                              good place to start a limit
              pc-limit check                  Measure the round trip to 1.1.1.1 with the line
                                              quiet, then during a download you start

              history                         Show how long traffic history is kept
              history set                     Change it. A time left out stays as it is
                [--hourly <days>]               Hour by hour, 30 to 365 days
                [--daily <days>|keep]           Daily totals, 90 days or more, or for good

              rules list                      List all bandwidth rules
              rules add --process <name>      Add a bandwidth rule
                | --service <name>              or one on a Windows service (DoSvc, BITS)
                [--download <speed>]            Download limit: KB/s, or say the unit, like
                [--upload <speed>]              20Mbps or 2.5MB/s. Upload limit the same way
                [--each-process]                Give each process the whole limit. Without it
                                                all processes of the program share one,
                                                except under dotnet, java, node, python,
                                                powershell and msedgewebview2, which run
                                                other apps
                [--include-children]            Cover the programs it starts too, like the
                                                helpers a launcher downloads with
                [--action Limit|Block|Allow]     Rule action (default: Limit)
                [--priority Low|Normal|High]    Its share of the whole-PC limit beside
                                                other apps (High gets 4x Normal, Normal
                                                4x Low). Allow with a priority limits nothing
                [--skip-pc-limit]               Leave it out of the whole-PC limit. It still
                                                counts toward data caps
                [--group <name>]                Assign to a rule group
                [--profile <name>]              Apply only when this rule profile is active
                [--name <label>]                Human-readable rule name
                [--note <text>]                 Why the rule is there, for you to read later
                [--scope All|Internet|Local]    Only internet traffic, or only the local network
                [--protocol Tcp|Udp]            Protocol filter
                [--ip <addr or CIDR>]           Remote IP/subnet filter
                [--port <ports>]                Remote port filter: 443, 27015-27050, or a
                                                list in quotes, "80,443,8000-8100"
                [--domain <pattern>]            DNS domain filter (e.g. *.example.com)
                [--country <codes>]             Comma-separated 2-letter country codes (e.g. US,DE)
                [--publisher <name>]            Require verified Authenticode publisher name
                [--duration <span>]             Temporary expiry from now (e.g. 15m, 1h, 4h, 2d)
                [--hours <from-to>]             Apply only in these hours, like 08:00-12:00.
                                                Repeat for more hours on the same days
                [--days <names>]                Apply only on these days, like Mon,Tue,Wed
                [--metered-only]                Apply only while the connection is metered
                [--network <name>]              Apply only on this network, by the name
                                                Windows shows. Repeat for more networks
              rules explain --process <name>  Say which rule decides for a program, and why
                                              each other one doesn't apply. Takes a full
                                              path too, for one copy of the program
              rules remove <id>               Remove a rule by ID
              rules missing                   List the rules whose program isn't on this PC
                                              any more
              rules remove --missing          Remove all of those
              rules export                    Export rules as JSON
              rules import <file> [--replace] Import rules from a JSON file, or piped in

              backup [<file>]                 Save the whole setup to one file: rules, alerts,
                                              profiles, limits, auto-pause, Ask mode and
                                              metered networks. No keys, webhook addresses or
                                              history. Without a file it's printed
              restore <file> [--preview]      Put a backup in place of what's here, on this PC
                                              or another one. It's all checked first, and one
                                              bad part stops it before anything changes.
                                              --preview only says what it would replace

              stats top [--days N] [--limit N] Top processes by bandwidth
              stats hourly [--process <name>] [--hours N] [--csv]  Hourly stats
              stats daily [--process <name>] [--days N] [--csv]    Daily stats

              groups list                     List rule group names
              groups <name>                   Show rules in a group

              quotas                          Quota states
              connections                     Recent connection log
              connections open [--pid <id>]   Open connections, of one process or all
              connections close --pid <id> [--local-port <port>]
                                              Close a process's TCP connections, or only
                                              the ones on one local port

              ask                             Ask mode: on or off, and what's waiting
              ask on | ask off                Hold programs no rule names off the network
                                              until they're answered
              ask metered on | off            Also do that by itself on a metered connection
              ask answer <id> allow|once|block|limit [--download <speed>] [--upload <speed>]
                                              Answer one: allow, block or limit adds a rule;
                                              once lets it through until it exits
              alerts                          Recent alert events

              api-key set                     Save the REST API key where only the service can
                                              read it. Pipe the key in, or type it at the
                                              prompt. Needs an Administrator terminal
              api-key set --generate          Make a random key, save it and print it once
              api-key clear                   Remove the saved key
              api on | off                    Turn the REST API on or off, after restarts too.
                                              The app and onl go on over the local pipe
              virustotal-key set              Save your VirusTotal key the same way, for looking
                                              programs up by their hash
              virustotal-key clear            Remove the saved VirusTotal key

            A change that's in force but couldn't be saved exits 2 and says why. A restart loses it.

              data remove                     Stop the service and delete your rules, history,
                                              settings and saved API key. Nothing asks first.
                                              Needs an Administrator terminal. Exits 2 if an
                                              API key may be left, since only a running
                                              service can remove that

              update                          Say whether there's a newer version on GitHub
              update install                  Download its setup from this project's releases,
                                              check it against GitHub's own SHA-256 and start
                                              it. Windows asks for administrator rights

            Environment:
              OPENNETLIMIT_API_URL            REST API base URL (default: http://127.0.0.1:47719)
              OPENNETLIMIT_API_KEY            API key for mutations and remote access (optional
                                              when running elevated locally: falls back to the
                                              local Named Pipe automatically). On this PC it's
                                              only sent to the service, never to another
                                              program on its port
              OPENNETLIMIT_API_TUNNEL=1       The address is a tunnel to another PC, so send the
                                              key to the program that holds the port here
              OPENNETLIMIT_NO_UPDATE_CHECK=1  Turns update off, in the app too
            """);
        return 0;
    }
}
