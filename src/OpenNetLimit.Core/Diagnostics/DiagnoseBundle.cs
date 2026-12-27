using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// Builds a privacy-safe diagnostic .zip bundle for bug reports, for <c>onl diagnose</c> and the
/// desktop app alike. Automatically redacts API keys, tokens, webhook secrets, user-profile names,
/// remote IP addresses, the PC's name, and the names and SIDs of its accounts. Process names,
/// paths, and rules are excluded by default unless <c>--include-apps</c> is passed.
/// </summary>
public static partial class DiagnoseBundle
{
    private const string ServiceName = "OpenNetLimit";
    private const string DriverName = "WinDivert";

    /// <summary>What environment.txt says for a part that couldn't be read. The warning says why.</summary>
    private const string Unreadable = "(couldn't read, see the warnings)";

    private const int MaxEventsText = 256 * 1024;
    private const int MaxSelfTestText = 64 * 1024;

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>A key holding any of these is a secret, whatever else its name says.</summary>
    private static readonly string[] SecretKeyMarkers =
    [
        "apikey", "api_key", "api-key", "secret", "token", "password", "passwd", "pwd", "authorization",
        "webhook", "credential", "privatekey", "private_key", "private-key", "cookie", "session"
    ];

    /// <summary>Keys that are secrets only when that's the whole name ("key", not "keyboard").</summary>
    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "key", "auth", "pass", "pin", "sig", "signature"
    };

    private static readonly HashSet<string> IpOrHostKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "remoteAddress", "remoteEndpoint", "remoteAddressFilter",
        "localAddress", "localEndpoint", "remoteHost",
        "ip", "ipAddress", "host"
    };

    private static readonly HashSet<string> DomainKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dnsDomainFilter", "domain", "resolvedDomain"
    };

    private static readonly HashSet<string> AppIdentityKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "processName", "processPath", "serviceName", "services", "appxPackage", "name", "ruleName", "autoPausedByProcess", "publisherFilter", "programName"
    };

    /// <summary>
    /// Network names: the networks the PC is on, the ones a rule follows and the one that switched
    /// the profile. A Wi-Fi name can say whose home it is, so these go even with --include-apps. How
    /// many there were stays.
    /// </summary>
    private static readonly HashSet<string> NetworkNameKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "networkNames", "networkName", "meteredByUser", "inUseNames"
    };

    /// <summary>Comments and trailing commas are allowed, as in the files people edit by hand.</summary>
    private static readonly JsonDocumentOptions LenientJson = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// The state files the service keeps in its data folder, collected redacted. rules.json is
    /// collected only with <c>--include-apps</c>.
    /// </summary>
    internal static readonly string[] DataFiles = ["alerts.json", "quotas.json", "pc-limit.json", "ask-mode.json", "history.json"];

    /// <summary>
    /// Writes a bundle to <paramref name="outputPath"/>. <paramref name="fetchEndpoint"/> reads one
    /// of the REST API's endpoints from the service. <paramref name="sources"/> reads what Windows
    /// knows, and defaults to the real thing. Every part is optional: one that can't be read is
    /// left out with a warning, and the rest is still written.
    /// </summary>
    public static async Task<DiagnoseResult> CreateAsync(
        string outputPath,
        bool includeApps,
        string dataDir,
        Func<string, CancellationToken, Task<string?>> fetchEndpoint,
        DiagnoseSources? sources = null,
        CancellationToken ct = default)
    {
        sources ??= new DiagnoseSources();
        var fullOutput = Path.GetFullPath(outputPath);
        var outDir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var warnings = new List<DiagnoseWarning>();
        var cautions = new List<DiagnoseCaution>();

        // A file already at the path is replaced, as with any other output file.
        using var archive = new ZipArchive(
            new FileStream(fullOutput, FileMode.Create, FileAccess.Write, FileShare.None),
            ZipArchiveMode.Create);

        var accounts = await ReadPartAsync(() => sources.Accounts(ct), ct);
        if (accounts.Value is null)
            warnings.Add(LeftOut(DiagnoseWarningKind.Accounts,
                "Could not read the names of the accounts on this PC, so look for them in the files before you share this", accounts.Error));
        var zip = new BundleZip(archive, LocalAccounts.Pattern(accounts.Value ?? []));

        // Read side by side, since most of these wait on a program of Windows' own.
        var build = ReadPartAsync(() => sources.WindowsBuild(ct), ct);
        var memoryIntegrity = ReadPartAsync(() => sources.MemoryIntegrity(ct), ct);
        var driverPolicy = ReadPartAsync(() => sources.DriverPolicy(ct), ct);
        var antivirus = ReadPartAsync(() => sources.Antivirus(ct), ct);
        var shapers = ReadPartAsync(async () => TrafficShapers.In(await sources.RunningServices(ct)), ct);
        var events = ReadPartAsync(() => sources.ServiceEvents(ct), ct);
        var driverBlocks = ReadPartAsync(() => sources.DriverBlocks(ct), ct);
        var serviceState = ReadPartAsync(() => sources.QueryService(ServiceName, ct), ct);
        var serviceConfig = ReadPartAsync(() => sources.QueryServiceConfig(ServiceName, ct), ct);
        var driverState = ReadPartAsync(() => sources.QueryService(DriverName, ct), ct);
        var driverConfig = ReadPartAsync(() => sources.QueryServiceConfig(DriverName, ct), ct);

        // 1. Environment, Windows, the service and its driver
        var envBuilder = new StringBuilder();
        envBuilder.AppendLine($"OpenNetLimit version: {typeof(DiagnoseBundle).Assembly.GetName().Version}");
        envBuilder.AppendLine($"Made by: {Assembly.GetEntryAssembly()?.GetName().Name ?? "unknown"}");
        envBuilder.AppendLine($"Generated UTC: {DateTime.UtcNow:O}");
        envBuilder.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        envBuilder.AppendLine($"Windows build: {Show(await build, DiagnoseWarningKind.WindowsBuild, "Could not read the Windows build", warnings)}");
        envBuilder.AppendLine($"Memory Integrity: {Show(await memoryIntegrity, DiagnoseWarningKind.MemoryIntegrity, "Could not read the Memory Integrity setting", warnings)}");
        var driverPolicyPart = await driverPolicy;
        envBuilder.AppendLine($"Windows Driver Policy: {Show(driverPolicyPart, DiagnoseWarningKind.DriverPolicy, "Could not read the Windows Driver Policy's mode", warnings)}");
        envBuilder.AppendLine($"Antivirus: {Show(await antivirus, DiagnoseWarningKind.Antivirus, "Could not read the antivirus products", warnings)}");
        var (running, shapersError) = await shapers;
        var shaperNames = running is { Count: > 0 } ? string.Join(", ", running.Select(shaper => shaper.Shaper)) : "none running";
        envBuilder.AppendLine($"Other traffic shapers: {Show((shaperNames, shapersError), DiagnoseWarningKind.RunningServices, "Could not read which services are running", warnings)}");
        cautions.AddRange(running ?? []);
        envBuilder.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}");
        envBuilder.AppendLine($"OPENNETLIMIT_API_URL set: {!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_URL"))}");
        envBuilder.AppendLine($"OPENNETLIMIT_API_KEY set: {!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_KEY"))}");
        envBuilder.AppendLine($"OPENNETLIMIT_NO_UPDATE_CHECK: {Environment.GetEnvironmentVariable("OPENNETLIMIT_NO_UPDATE_CHECK") ?? "(unset)"}");
        envBuilder.AppendLine($"IncludeApps: {includeApps}");
        envBuilder.AppendLine();
        var serviceConfigText = (await serviceConfig).Value;
        var driverConfigText = (await driverConfig).Value;
        envBuilder.AppendLine($"--- Service: {ServiceName} ---");
        envBuilder.AppendLine(RedactText(Show(await serviceState, DiagnoseWarningKind.ServiceState, $"Could not run sc query {ServiceName}", warnings, ServiceName)));
        envBuilder.AppendLine(RedactText(Show(await serviceConfig, DiagnoseWarningKind.ServiceConfig, $"Could not run sc qc {ServiceName}", warnings, ServiceName)));
        envBuilder.AppendLine($"--- Driver: {DriverName} ---");
        envBuilder.AppendLine(RedactText(Show(await driverState, DiagnoseWarningKind.ServiceState, $"Could not run sc query {DriverName}", warnings, DriverName)));
        envBuilder.AppendLine(RedactText(Show(await driverConfig, DiagnoseWarningKind.ServiceConfig, $"Could not run sc qc {DriverName}", warnings, DriverName)));
        envBuilder.AppendLine("--- Driver files ---");
        var driverCandidates = DriverCandidatePaths(driverConfigText, serviceConfigText);
        AppendDriverFiles(envBuilder, driverCandidates.Where(File.Exists).ToList(),
            anyCandidateChecked: driverCandidates.Count > 0, sources.ReadDriverSignature, warnings);
        envBuilder.AppendLine("--- Last self test ---");
        var selfTest = await ReadSelfTestAsync(sources.LastSelfTestFile, envBuilder, warnings, ct);
        zip.Write("environment.txt", envBuilder.ToString());

        // The service's warnings and errors, newest first, and what onl selftest said last.
        var eventsPart = await events;
        if (eventsPart.Error is not null)
            warnings.Add(LeftOut(DiagnoseWarningKind.ServiceEvents, "Could not read the service's entries in the event log", eventsPart.Error));
        else
            zip.Write("service-events.txt", string.IsNullOrWhiteSpace(eventsPart.Value)
                ? "The Application event log has no entries from OpenNetLimit."
                : RedactLog(Capped(eventsPart.Value, MaxEventsText), includeApps));

        // Whether Windows refused to load the driver, or would have, and which policy it was
        var blocksPart = await driverBlocks;
        if (blocksPart.Value is null)
            warnings.Add(LeftOut(DiagnoseWarningKind.DriverBlockEvents, "Could not read the Code Integrity event log", blocksPart.Error));
        else
            zip.Write("driver-block-events.txt", RedactText(Capped(
                DriverBlockEvents.Describe(DriverBlockEvents.Match(blocksPart.Value, ServiceDriverPaths(serviceConfigText))), MaxEventsText)));
        if (selfTest is not null)
            zip.Write("last-selftest.txt", RedactText(Capped(selfTest, MaxSelfTestText)));

        // 2. Live service status & whole-PC limit
        var status = await SafeFetchAsync("/api/v1/status", fetchEndpoint, warnings, ct);
        if (status is not null)
        {
            zip.Write("service-status.json", RedactJson(status, includeApps));
            if (ReadableVirusTotalKey(status) is { } caution)
                cautions.Add(caution);
        }
        await TryCollectEndpointAsync(zip, "pc-limit.json", "/api/v1/pc-limit",
            includeApps, fetchEndpoint, warnings, ct);

        // 3. Rules summary (always safe) and opt-in app details
        string? rulesJson = await SafeFetchAsync("/api/v1/rules", fetchEndpoint, warnings, ct);
        if (rulesJson is null)
        {
            var localRules = Path.Combine(dataDir, "rules.json");
            if (File.Exists(localRules))
            {
                try { rulesJson = await File.ReadAllTextAsync(localRules, ct); }
                catch (Exception ex)
                {
                    var name = Path.GetFileName(localRules);
                    warnings.Add(LeftOut(DiagnoseWarningKind.File, $"Could not read {name}", ex.Message, name));
                }
            }
        }
        if (rulesJson is not null)
        {
            zip.Write("rules-summary.json", SummarizeRules(rulesJson));
            if (includeApps)
                zip.Write("rules.json", RedactJson(rulesJson, includeApps: true));
        }

        if (includeApps)
        {
            await TryCollectEndpointAsync(zip, "snapshot.json", "/api/v1/snapshot",
                includeApps: true, fetchEndpoint, warnings, ct);
            await TryCollectEndpointAsync(zip, "quotas.json", "/api/v1/quotas",
                includeApps: true, fetchEndpoint, warnings, ct);
        }

        // 4. The service's data folder: last-error.txt and its state files, redacted
        await TryCollectTextFileAsync(zip, Path.Combine(dataDir, "last-error.txt"), "last-error.txt", includeApps, warnings, ct);
        foreach (var file in DataFiles)
            await TryCollectJsonFileAsync(zip, Path.Combine(dataDir, file), $"data/{file}", includeApps, warnings, ct);
        if (includeApps)
            await TryCollectJsonFileAsync(zip, Path.Combine(dataDir, "rules.json"), "data/rules.json", includeApps, warnings, ct);

        if (File.Exists(Path.Combine(dataDir, "paused")))
            zip.Write("data/paused.txt", "stay-paused marker is present");

        // 5. Manifest (written last so it lists all collected entries)
        var manifest = new
        {
            version = typeof(DiagnoseBundle).Assembly.GetName().Version?.ToString() ?? "unknown",
            generatedAtUtc = DateTime.UtcNow.ToString("O"),
            includeApps,
            redacted = new List<string>(includeApps ? [] : ["App names and paths"])
            {
                "API keys & tokens", "Webhook addresses", "Remote IP addresses and domains",
                "Windows user profile names", "Email addresses", "Tokens in web addresses",
                "The PC's name, and the names and SIDs of its accounts"
            },
            entries = zip.Entries,
            warnings = warnings.Select(warning => warning.Text).ToList(),
            cautions = cautions.Select(caution => caution.Text).ToList()
        };
        zip.Write("manifest.json", JsonSerializer.Serialize(manifest, IndentedJson));

        return new DiagnoseResult(fullOutput, zip.Entries, warnings) { Cautions = cautions, DriverPolicy = driverPolicyPart.Value };
    }

    /// <summary>What to say when the service's status says its environment holds a VirusTotal key, or null.</summary>
    private static DiagnoseCaution? ReadableVirusTotalKey(string status)
    {
        try
        {
            using var doc = JsonDocument.Parse(status);
            if (!IsTrue("virusTotalKeyInEnvironment"))
                return null;
            const string variable = "OPENNETLIMIT_VIRUSTOTAL_API_KEY";
            bool saved = IsTrue("virusTotalKeySaved");
            return new DiagnoseCaution(DiagnoseCautionKind.ReadableVirusTotalKey,
                $"every account on this PC can read the VirusTotal key in {variable}. " + (saved
                    ? "The service uses the saved key and ignores this one, so remove the variable."
                    : "Save the key with `onl virustotal-key set` in an Administrator terminal, then remove the variable and restart the service."))
            {
                Variable = variable,
                KeySaved = saved
            };

            bool IsTrue(string name) => doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            // Not a status, and the entry in the bundle shows what it was.
            return null;
        }
    }

    internal static string RedactText(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        // Redact Bearer tokens
        var result = BearerTokenRegex().Replace(input, "$1[REDACTED]");
        // Redact key/secret/token/password assignments, JSON's "key": "value" included
        result = SecretAssignmentRegex().Replace(result, "$1$2[REDACTED]");
        // Webhook addresses carry their secret in the path, so only the scheme and host stay
        result = WebhookUrlRegex().Replace(result, match =>
            Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://[REDACTED-HOST]/[REDACTED]" : "[REDACTED]");
        // Redact tokens, keys and signatures in web address query strings
        result = QueryTokenRegex().Replace(result, "$1[REDACTED]");
        // Redact email addresses
        result = EmailRegex().Replace(result, "[REDACTED-EMAIL]");
        // Redact Windows user profile folder names, with either slash
        result = UserProfilePathRegex().Replace(result, "$1<user>");
        // An event log entry names the PC, and an account by name or by SID
        result = ComputerLineRegex().Replace(result, "$1[REDACTED-PC]");
        result = AccountSidRegex().Replace(result, "$1-[REDACTED]");
        result = RedactThisPc(result);
        // Redact IPv4 addresses (validating 0..255 octets so Windows build numbers like 10.0.26100.2605 stay intact)
        result = Ipv4Regex().Replace(result, match =>
        {
            var text = match.Value;
            if (text is "127.0.0.1" or "0.0.0.0")
                return text;
            return IPAddress.TryParse(text, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? "[REDACTED-IP]"
                : text;
        });
        // Redact IPv6 addresses (preserving ::1 loopback)
        result = Ipv6Regex().Replace(result, match =>
        {
            var text = match.Value;
            if (text is "::1" or "::")
                return text;
            return IPAddress.TryParse(text, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? "[REDACTED-IP]"
                : text;
        });

        return result;
    }

    /// <summary>
    /// Text the service logged. It names apps in quota and alert warnings and in the paths of
    /// programs it checked, so those go too unless they were asked for.
    /// </summary>
    internal static string RedactLog(string text, bool includeApps)
    {
        if (!includeApps)
        {
            text = AppInMessageRegex().Replace(text, "$1$2$3[REDACTED-APP]");
            text = AppInDriverMessageRegex().Replace(text, "[REDACTED-APP]");
            text = ProgramFileRegex().Replace(text, match =>
                OwnProgramRegex().IsMatch(match.Value) ? match.Value : "[REDACTED-APP]");
        }
        return RedactText(text);
    }

    internal static string RedactJson(string json, bool includeApps)
    {
        if (string.IsNullOrWhiteSpace(json))
            return json;

        try
        {
            var node = JsonNode.Parse(json, documentOptions: LenientJson);
            if (node is null)
                return json;
            RedactNode(node, includeApps);
            return node.ToJsonString(IndentedJson);
        }
        catch (JsonException)
        {
            return RedactLog(json, includeApps);
        }
    }

    internal static string SummarizeRules(string rulesJson)
    {
        int total = 0, enabled = 0, limit = 0, block = 0, allow = 0;
        int withSchedule = 0, withQuota = 0, withConnFilters = 0, serviceRules = 0, withNetwork = 0;

        try
        {
            using var doc = JsonDocument.Parse(rulesJson, LenientJson);
            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                array = doc.RootElement;
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                     && doc.RootElement.TryGetProperty("rules", out var prop)
                     && prop.ValueKind == JsonValueKind.Array)
                array = prop;
            else
                array = default;

            if (array.ValueKind == JsonValueKind.Array)
            {
                foreach (var rule in array.EnumerateArray())
                {
                    if (rule.ValueKind != JsonValueKind.Object)
                        continue;
                    total++;
                    if (!rule.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False)
                        enabled++;

                    if (rule.TryGetProperty("action", out var act))
                    {
                        var actionText = act.ValueKind == JsonValueKind.Number
                            ? act.GetInt32() switch { 0 => "Limit", 1 => "Block", 2 => "Allow", _ => "" }
                            : act.GetString() ?? "";
                        if (actionText.Equals("Limit", StringComparison.OrdinalIgnoreCase)) limit++;
                        else if (actionText.Equals("Block", StringComparison.OrdinalIgnoreCase)) block++;
                        else if (actionText.Equals("Allow", StringComparison.OrdinalIgnoreCase)) allow++;
                    }

                    if (HasNonNullProperty(rule, "schedule")) withSchedule++;
                    if (HasNonNullProperty(rule, "quota")) withQuota++;
                    if (HasNonEmptyString(rule, "serviceName")) serviceRules++;
                    if ((rule.TryGetProperty("meteredOnly", out var metered) && metered.ValueKind == JsonValueKind.True)
                        || HasNonEmptyArray(rule, "networkNames"))
                        withNetwork++;
                    // The filters BandwidthRule.HasConnectionFilters counts. The protocol can be a number or a name.
                    if (rule.TryGetProperty("trafficScope", out var scope) && scope.ToString() is not ("0" or "All")
                        || HasNonEmptyString(rule, "remoteAddressFilter")
                        || HasNonNullProperty(rule, "protocolFilter")
                        || HasNonEmptyString(rule, "dnsDomainFilter")
                        || HasNonEmptyArray(rule, "countryFilter")
                        || HasNonNullProperty(rule, "remotePortFilter"))
                        withConnFilters++;
                }
            }
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { error = "Could not parse rules JSON" }, IndentedJson);
        }

        return JsonSerializer.Serialize(new
        {
            totalRules = total,
            enabledRules = enabled,
            limitRules = limit,
            blockRules = block,
            allowRules = allow,
            withSchedule,
            withQuota,
            withConnectionFilters = withConnFilters,
            serviceTargetedRules = serviceRules,
            withNetworkCondition = withNetwork
        }, IndentedJson);
    }

    private static void RedactNode(JsonNode node, bool includeApps)
    {
        if (node is JsonObject obj)
        {
            var keys = obj.Select(kv => kv.Key).ToList();
            foreach (var key in keys)
            {
                var child = obj[key];
                if (child is null)
                    continue;

                if (IsSecretKey(key))
                {
                    // Boolean status indicators (e.g. apiKeyConfigured: true/false) carry no secret value.
                    if (child is JsonValue boolVal && boolVal.TryGetValue<bool>(out _))
                        continue;
                    obj[key] = "[REDACTED]";
                    continue;
                }

                // A rule's note is in the user's own words, and nobody needs it to find a bug.
                if (key.Equals("note", StringComparison.OrdinalIgnoreCase) || (!includeApps && AppIdentityKeys.Contains(key)))
                {
                    obj[key] = "[OMITTED]";
                    continue;
                }

                if (NetworkNameKeys.Contains(key) && child is JsonValue)
                {
                    obj[key] = "[REDACTED-NETWORK]";
                    continue;
                }

                if (NetworkNameKeys.Contains(key) && child is JsonArray networks)
                {
                    for (int i = 0; i < networks.Count; i++)
                        networks[i] = "[REDACTED-NETWORK]";
                    continue;
                }

                if (IpOrHostKeys.Contains(key) && child is JsonValue ipVal && ipVal.TryGetValue<string>(out var ipStr) && !string.IsNullOrWhiteSpace(ipStr))
                {
                    obj[key] = ipStr.StartsWith("127.0.0.1", StringComparison.Ordinal) ? ipStr : "[REDACTED-IP]";
                    continue;
                }

                if (DomainKeys.Contains(key) && child is JsonValue domainVal && domainVal.TryGetValue<string>(out var domain) && !string.IsNullOrWhiteSpace(domain))
                {
                    obj[key] = "[REDACTED-DOMAIN]";
                    continue;
                }

                if (child is JsonValue strVal && strVal.TryGetValue<string>(out var text))
                {
                    obj[key] = RedactLog(text, includeApps);
                }
                else
                {
                    RedactNode(child, includeApps);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                if (item is JsonValue strVal && strVal.TryGetValue<string>(out var text))
                    arr[i] = RedactLog(text, includeApps);
                else if (item is not null)
                    RedactNode(item, includeApps);
            }
        }
    }

    private static bool IsSecretKey(string key)
    {
        if (SecretKeys.Contains(key))
            return true;
        foreach (var marker in SecretKeyMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool HasNonNullProperty(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static bool HasNonEmptyString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.GetString());

    private static bool HasNonEmptyArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array && prop.GetArrayLength() > 0;

    private static async Task TryCollectEndpointAsync(
        BundleZip zip,
        string entryName,
        string endpoint,
        bool includeApps,
        Func<string, CancellationToken, Task<string?>> fetchEndpoint,
        List<DiagnoseWarning> warnings,
        CancellationToken ct)
    {
        var body = await SafeFetchAsync(endpoint, fetchEndpoint, warnings, ct);
        if (body is not null)
            zip.Write(entryName, RedactJson(body, includeApps));
    }

    private static async Task<string?> SafeFetchAsync(
        string endpoint,
        Func<string, CancellationToken, Task<string?>> fetchEndpoint,
        List<DiagnoseWarning> warnings,
        CancellationToken ct)
    {
        try
        {
            return await fetchEndpoint(endpoint, ct);
        }
        catch (PipeReplyException ex)
        {
            warnings.Add(new DiagnoseWarning(ex.Error is null ? DiagnoseWarningKind.NoAnswer : DiagnoseWarningKind.ErrorAnswer,
                $"Could not fetch {endpoint}: {RedactText(ex.Message)}")
            {
                Subject = ex.Command,
                Detail = ex.Error is null ? null : RedactText(ex.Error)
            });
            return null;
        }
        catch (Exception ex)
        {
            warnings.Add(LeftOut(DiagnoseWarningKind.Fetch, $"Could not fetch {endpoint}", ex.Message, endpoint));
            return null;
        }
    }

    private static async Task TryCollectTextFileAsync(
        BundleZip zip,
        string filePath,
        string entryName,
        bool includeApps,
        List<DiagnoseWarning> warnings,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
            return;
        try
        {
            var text = await File.ReadAllTextAsync(filePath, ct);
            zip.Write(entryName, RedactLog(text, includeApps));
        }
        catch (Exception ex)
        {
            warnings.Add(LeftOut(DiagnoseWarningKind.File, $"Could not read {entryName}", ex.Message, entryName));
        }
    }

    private static async Task TryCollectJsonFileAsync(
        BundleZip zip,
        string filePath,
        string entryName,
        bool includeApps,
        List<DiagnoseWarning> warnings,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
            return;
        try
        {
            var text = await File.ReadAllTextAsync(filePath, ct);
            zip.Write(entryName, RedactJson(text, includeApps));
        }
        catch (Exception ex)
        {
            warnings.Add(LeftOut(DiagnoseWarningKind.File, $"Could not read {entryName}", ex.Message, entryName));
        }
    }

    /// <summary>The bundle being written. Every file goes through <see cref="Write"/>, which takes the accounts' names out.</summary>
    private sealed class BundleZip(ZipArchive archive, Regex? accounts)
    {
        public List<string> Entries { get; } = [];

        public void Write(string entryName, string content)
        {
            if (accounts is not null)
                content = accounts.Replace(content, match => match.Groups[1].Success ? "[REDACTED-ACCOUNT]" : "<user>");
            var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(content);
            Entries.Add(entryName);
        }
    }

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*")]
    private static partial Regex BearerTokenRegex();

    // The optional quote before the colon lets JSON's "apiKey": "value" match as well as apiKey=value.
    [GeneratedRegex(@"(?i)(api[_-]?key|x-opennetlimit-key|authorization|secret|token|password|passwd|pwd|credential|private[_-]?key|cookie|webhook(?:url)?)(""?\s*[:=]\s*""?)([^\s"",;'}\]]+)")]
    private static partial Regex SecretAssignmentRegex();

    [GeneratedRegex(@"(?i)\bhttps?://[^\s""'<>]*hook[^\s""'<>]*")]
    private static partial Regex WebhookUrlRegex();

    [GeneratedRegex(@"(?i)([?&][^=&\s#""'<>]*(?:token|key|sig|secret|code|auth|pass|pwd|session)[^=&\s#""'<>]*=)[^&\s#""'<>]+")]
    private static partial Regex QueryTokenRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    // Backslashes, doubled backslashes (JSON) or forward slashes: C:\Users\x, C:\\Users\\x, C:/Users/x.
    [GeneratedRegex(@"(?i)([A-Z]:[\\/]+Users[\\/]+)([^\\/:*?""<>|\r\n]+)")]
    private static partial Regex UserProfilePathRegex();

    /// <summary>The service's own messages that name an app, up to the name.</summary>
    [GeneratedRegex(@"(?i)(\bQuota (?:warning|exceeded) for |\bA quota alert handler for )[^\r\n]+?(?=: [\d.,]+[%/]| failed\b)|(\bBandwidth alert: )[^\r\n]+|(\bfor auto-pause \()[^)\r\n]+")]
    private static partial Regex AppInMessageRegex();

    /// <summary>
    /// The programs named as holding the driver. Their file names can have spaces in them, and
    /// nothing marks where one starts but the words around it.
    /// </summary>
    [GeneratedRegex(@"(?i)(?<=\bhave WinDivert loaded: )[^\r\n]+?(?=\. (?:It unloads|Close|Restart)\b|\.?\r?$)|(?<=\. |^)(?:(?!\. )[^\r\n])+?\.exe(?= has WinDivert loaded\b)|(?<=\bclose )(?:(?!\. )[^\r\n])+?\.exe(?=, or restart\b| and pause\b)", RegexOptions.Multiline)]
    private static partial Regex AppInDriverMessageRegex();

    /// <summary>A program, with its folders when they're there. Only a full path is taken with spaces in it.</summary>
    [GeneratedRegex(@"(?i)(?:[A-Z]:\\|\\\\)[^""'<>|*?:\r\n]*?\.exe\b|[^\s\\/:""'<>|*?()\[\]]+\.exe\b")]
    private static partial Regex ProgramFileRegex();

    /// <summary>OpenNetLimit's own programs and the Windows ones it runs or watches, which say nothing about the person.</summary>
    [GeneratedRegex(@"(?i)(?:^|\\)(?:OpenNetLimit[^\\]*|onl|svchost|sc|wevtutil)\.exe$")]
    private static partial Regex OwnProgramRegex();

    [GeneratedRegex(@"\b\d{1,3}(?:\.\d{1,3}){3}\b")]
    private static partial Regex Ipv4Regex();

    // Matches standard IPv6 addresses containing at least two colons (e.g. 2001:db8::1, fe80::1234:5678, ::ffff:10.0.0.1).
    [GeneratedRegex(@"(?<![A-Za-z0-9:])(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?:\.\d{1,3}){0,3}(?![A-Za-z0-9:])")]
    private static partial Regex Ipv6Regex();

    /// <summary>One part of the bundle, read. A part that throws comes back as its error instead.</summary>
    private static async Task<(T? Value, string? Error)> ReadPartAsync<T>(Func<Task<T>> read, CancellationToken ct) where T : class
    {
        try
        {
            return (await read(), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Every part is optional. What went wrong goes in the warnings, and the rest is still written.
            return (null, ex.Message);
        }
    }

    /// <summary>A part as environment.txt shows it, or <see cref="Unreadable"/> with a warning that says why.</summary>
    private static string Show((string? Value, string? Error) part, DiagnoseWarningKind kind, string failure,
        List<DiagnoseWarning> warnings, string? subject = null)
    {
        if (part.Error is not null)
        {
            warnings.Add(LeftOut(kind, failure, part.Error, subject));
            return Unreadable;
        }
        return string.IsNullOrWhiteSpace(part.Value) ? "(nothing reported)" : part.Value.Trim();
    }

    /// <summary>A part left out, said in English as what failed and why, with the why kept apart for the app.</summary>
    private static DiagnoseWarning LeftOut(DiagnoseWarningKind kind, string failure, string? error, string? subject = null)
    {
        var detail = RedactText(error ?? string.Empty);
        return new DiagnoseWarning(kind, $"{failure}: {detail}") { Subject = subject, Detail = detail };
    }

    private static string Capped(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + Environment.NewLine + "(cut off here)";

    /// <summary>
    /// The WinDivert files that exist: the driver Windows has registered and the WinDivert.dll beside
    /// it, and the pair OpenNetLimit's service ships with. The driver is registered only while it's
    /// loaded, so the service's own folder is checked too.
    /// </summary>
    internal static List<string> DriverFiles(string? driverConfig, string? serviceConfig) =>
        DriverCandidatePaths(driverConfig, serviceConfig).Where(File.Exists).ToList();

    private static List<string> DriverCandidatePaths(string? driverConfig, string? serviceConfig)
    {
        var candidates = new List<string>();
        if (driverConfig is not null && BinaryPath(driverConfig) is { } driver)
        {
            candidates.Add(driver);
            if (Path.GetDirectoryName(driver) is { Length: > 0 } driverFolder)
                candidates.Add(Path.Combine(driverFolder, "WinDivert.dll"));
        }
        foreach (var ours in ServiceDriverPaths(serviceConfig))
        {
            candidates.Add(ours);
            candidates.Add(Path.Combine(Path.GetDirectoryName(ours)!, "WinDivert.dll"));
        }
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Where the service's own driver file can be: beside it, or under runtimes\ in a
    /// framework-dependent build. None when its folder isn't known.
    /// </summary>
    private static List<string> ServiceDriverPaths(string? serviceConfig) =>
        serviceConfig is not null && BinaryPath(serviceConfig) is { } service
        && Path.GetDirectoryName(service) is { Length: > 0 } folder
            ? [Path.Combine(folder, WinDivertDriverFile.Name),
               Path.Combine(folder, "runtimes", RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64", "native",
                   WinDivertDriverFile.Name)]
            : [];

    /// <summary>Each driver file's size, SHA-256, and Authenticode signer/expiry status, without echoing install paths.</summary>
    private static void AppendDriverFiles(StringBuilder envBuilder, List<string> files, bool anyCandidateChecked,
        Func<string, string?> readDriverSignature, List<DiagnoseWarning> warnings)
    {
        if (files.Count == 0)
        {
            envBuilder.AppendLine(anyCandidateChecked
                ? $"{WinDivertDriverFile.Name} status: missing (may have been quarantined by antivirus)"
                : $"{WinDivertDriverFile.Name} status: unknown (no driver or service path configured)");
            envBuilder.AppendLine(Unreadable);
            warnings.Add(new DiagnoseWarning(DiagnoseWarningKind.DriverFilesNotFound,
                "Could not find the WinDivert driver files. Neither sc qc WinDivert nor sc qc OpenNetLimit led to them."));
            return;
        }
        bool hasSys = false;
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            bool isSys = fileName.EndsWith(".sys", StringComparison.OrdinalIgnoreCase);
            if (isSys)
                hasSys = true;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                envBuilder.AppendLine($"{fileName}  {stream.Length} bytes  SHA-256 {hash}");
                if (isSys)
                {
                    var sig = readDriverSignature(file);
                    var sigText = string.IsNullOrWhiteSpace(sig) ? "unsigned or unreadable" : RedactText(sig.Trim());
                    envBuilder.AppendLine($"{fileName} status: present  signature: {sigText}");
                }
            }
            catch (FileNotFoundException)
            {
                envBuilder.AppendLine($"{fileName}  {Unreadable}");
                if (isSys)
                    envBuilder.AppendLine($"{fileName} status: missing (may have been quarantined by antivirus)");
                warnings.Add(new DiagnoseWarning(DiagnoseWarningKind.DriverFileNotFound,
                    $"Could not read the driver file {fileName}: file not found.") { Subject = fileName });
            }
            catch (UnauthorizedAccessException)
            {
                envBuilder.AppendLine($"{fileName}  {Unreadable}");
                if (isSys)
                    envBuilder.AppendLine($"{fileName} status: present (unreadable)  signature: unreadable");
                warnings.Add(new DiagnoseWarning(DiagnoseWarningKind.DriverFileDenied,
                    $"Could not read the driver file {fileName}: access denied.") { Subject = fileName });
            }
            catch (IOException)
            {
                envBuilder.AppendLine($"{fileName}  {Unreadable}");
                if (isSys)
                    envBuilder.AppendLine($"{fileName} status: present (unreadable)  signature: unreadable");
                warnings.Add(new DiagnoseWarning(DiagnoseWarningKind.DriverFileLocked,
                    $"Could not read the driver file {fileName}: I/O error or file locked.") { Subject = fileName });
            }
        }
        if (!hasSys)
            envBuilder.AppendLine($"{WinDivertDriverFile.Name} status: missing (may have been quarantined by antivirus)");
    }

    /// <summary>The last self test's result, or null when there's none or it couldn't be read.</summary>
    private static async Task<string?> ReadSelfTestAsync(string path, StringBuilder envBuilder, List<DiagnoseWarning> warnings, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            envBuilder.AppendLine("None yet. Run onl selftest to check that limits work on this PC.");
            return null;
        }
        try
        {
            var text = await File.ReadAllTextAsync(path, ct);
            envBuilder.AppendLine($"Saved {File.GetLastWriteTimeUtc(path):O} UTC, in last-selftest.txt");
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            envBuilder.AppendLine(Unreadable);
            warnings.Add(LeftOut(DiagnoseWarningKind.SelfTest, "Could not read the last self test", ex.Message));
            return null;
        }
    }

    /// <summary>
    /// The file a service runs, from what <c>sc qc</c> printed: quoted or not, its arguments left
    /// off, and a driver's <c>\??\</c> or <c>\SystemRoot\</c> spelled as a plain path. Null when
    /// there's no BINARY_PATH_NAME line, as for a service that isn't installed.
    /// </summary>
    internal static string? BinaryPath(string scQcOutput)
    {
        foreach (var rawLine in scQcOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase))
                continue;
            var colon = line.IndexOf(':');
            if (colon < 0)
                return null;
            var value = line[(colon + 1)..].Trim();
            if (value.StartsWith(@"\??\", StringComparison.Ordinal))
                value = value[4..];

            string path;
            if (value.StartsWith('"'))
            {
                var end = value.IndexOf('"', 1);
                if (end < 0)
                    return null;
                path = value[1..end];
            }
            else
            {
                var program = ProgramPathRegex().Match(value);
                path = program.Success ? program.Groups[1].Value : value;
            }
            return path.Length == 0 ? null : UnderWindowsFolder(path);
        }
        return null;
    }

    /// <summary>A driver path Windows writes relative to its own folder, as a full path.</summary>
    private static string UnderWindowsFolder(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        const string systemRoot = @"\SystemRoot\";
        if (path.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(windows, path[systemRoot.Length..]);
        if (!Path.IsPathRooted(path) && windows.Length > 0)
            return Path.Combine(windows, path);
        return path;
    }

    /// <summary>This PC's name, and the DOMAIN\name of whoever made the bundle, wherever they show up.</summary>
    private static string RedactThisPc(string text)
    {
        if (Environment.UserName.Length > 0)
            text = text.Replace($"{Environment.UserDomainName}\\{Environment.UserName}", "[REDACTED-ACCOUNT]",
                StringComparison.OrdinalIgnoreCase);
        var machine = Environment.MachineName;
        if (machine.Length >= 3)
            text = Regex.Replace(text, $"(?<![A-Za-z0-9-]){Regex.Escape(machine)}(?![A-Za-z0-9-])", "[REDACTED-PC]",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text;
    }

    /// <summary>The folder the service keeps its state in.</summary>
    public static string ServiceDataFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenNetLimit");

    /// <summary>Where the app saves bundles unless told otherwise: %LOCALAPPDATA%\OpenNetLimit\Diagnostics.</summary>
    public static string DefaultFolder => Path.Combine(UserFolder, "Diagnostics");

    /// <summary>Where <c>onl selftest</c> leaves its last result for the bundle, one per Windows user.</summary>
    public static string LastSelfTestPath => Path.Combine(UserFolder, "last-selftest.txt");

    private static string UserFolder
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "OpenNetLimit");
        }
    }

    /// <summary>A new bundle's file name, with the time it was made.</summary>
    public static string NewFileName() =>
        string.Create(CultureInfo.InvariantCulture, $"opennetlimit-diagnose-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");

    /// <summary>
    /// Writes a bundle for the desktop app into <paramref name="folder"/> (<see cref="DefaultFolder"/>
    /// unless given), asking the service over its pipe. <paramref name="sendPipeCommand"/> sends one
    /// command, like <c>STATUS</c>, and returns the reply, or null when the service is gone. What the
    /// service can't give is a warning in the result. Open <see cref="DiagnoseResult.Folder"/> to show it.
    /// </summary>
    public static Task<DiagnoseResult> CreateInFolderAsync(
        Func<string, Task<string?>> sendPipeCommand,
        bool includeApps = false,
        string? folder = null,
        string? dataDir = null,
        DiagnoseSources? sources = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sendPipeCommand);
        var outputPath = Path.Combine(folder ?? DefaultFolder, NewFileName());
        return CreateAsync(outputPath, includeApps, dataDir ?? ServiceDataFolder,
            (endpoint, _) => AskPipeAsync(sendPipeCommand, endpoint), sources, ct);
    }

    /// <summary>The pipe command that reads what each endpoint the bundle collects does.</summary>
    private static readonly Dictionary<string, string> PipeCommands = new(StringComparer.Ordinal)
    {
        ["/api/v1/status"] = "STATUS",
        ["/api/v1/pc-limit"] = "PC_LIMIT",
        ["/api/v1/rules"] = "RULES",
        ["/api/v1/snapshot"] = "SNAPSHOT",
        ["/api/v1/quotas"] = "QUOTAS"
    };

    private static async Task<string?> AskPipeAsync(Func<string, Task<string?>> sendPipeCommand, string endpoint)
    {
        var command = PipeCommands[endpoint];
        var reply = await sendPipeCommand(command)
            ?? throw new PipeReplyException(command, error: null);
        if (PipeError(reply) is { } error)
            throw new PipeReplyException(command, error);
        return reply;
    }

    /// <summary>The service didn't answer a pipe command, or answered it with an error, which the bundle's warning names.</summary>
    private sealed class PipeReplyException(string command, string? error) : InvalidOperationException(error is null
        ? $"The service didn't answer {command}."
        : $"The service answered {command} with an error: {error}")
    {
        public string Command { get; } = command;
        public string? Error { get; } = error;
    }

    /// <summary>The text of a pipe reply that's only <c>{"error":"..."}</c>, or null for any other reply.</summary>
    private static string? PipeError(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                && root.EnumerateObject().Count() == 1
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"(?im)^([ \t]*Computer:[ \t]*)[^\r\n]+")]
    private static partial Regex ComputerLineRegex();

    // A user or group SID from a PC or domain (S-1-5-21), which carries that PC's or domain's own
    // number, or from a work or school account (S-1-12-1), which is that person's own.
    [GeneratedRegex(@"(?i)\b(S-1-(?:5-21|12-1))(?:-\d+)+")]
    private static partial Regex AccountSidRegex();

    [GeneratedRegex(@"(?i)^(.+?\.(?:exe|sys|dll))(?:\s|$)")]
    private static partial Regex ProgramPathRegex();
}

/// <summary>Where a bundle went, what's in it, and what couldn't be read.</summary>
public sealed record DiagnoseResult(
    string OutputPath,
    IReadOnlyList<string> Entries,
    IReadOnlyList<DiagnoseWarning> Warnings)
{
    /// <summary>What the bundle's maker should fix or check on this PC, unlike <see cref="Warnings"/>, which name the parts left out.</summary>
    public IReadOnlyList<DiagnoseCaution> Cautions { get; init; } = [];

    /// <summary>Which mode the Windows Driver Policy is in, in words, or null when it couldn't be read. A warning says why.</summary>
    public string? DriverPolicy { get; init; }

    /// <summary>The folder the bundle is in, for the app to open.</summary>
    public string Folder => Path.GetDirectoryName(OutputPath)!;
}
