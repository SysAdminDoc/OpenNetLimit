using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenNetLimit.CLI;

/// <summary>
/// Builds a privacy-safe diagnostic .zip bundle for bug reports. Automatically redacts API keys,
/// tokens, webhook secrets, user-profile names, and remote IP addresses. Process names, paths,
/// and rules are excluded by default unless <c>--include-apps</c> is passed.
/// </summary>
internal static partial class DiagnoseBundle
{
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
        "processName", "processPath", "serviceName", "services", "appxPackage", "name", "ruleName"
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
    internal static readonly string[] DataFiles = ["alerts.json", "quotas.json", "pc-limit.json", "ask-mode.json"];

    public static async Task<DiagnoseResult> CreateAsync(
        string outputPath,
        bool includeApps,
        string dataDir,
        Func<string, CancellationToken, Task<string?>> fetchEndpoint,
        Func<string, CancellationToken, Task<string>>? queryServiceState = null,
        CancellationToken ct = default)
    {
        var fullOutput = Path.GetFullPath(outputPath);
        var outDir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var entries = new List<string>();
        var warnings = new List<string>();
        queryServiceState ??= QueryWindowsServiceAsync;

        // A file already at the path is replaced, as with any other output file.
        using var archive = new ZipArchive(
            new FileStream(fullOutput, FileMode.Create, FileAccess.Write, FileShare.None),
            ZipArchiveMode.Create);

        // 1. Environment & Windows service/driver status
        var envBuilder = new StringBuilder();
        envBuilder.AppendLine($"OpenNetLimit CLI version: {typeof(Program).Assembly.GetName().Version}");
        envBuilder.AppendLine($"Generated UTC: {DateTime.UtcNow:O}");
        envBuilder.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        envBuilder.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}");
        envBuilder.AppendLine($"OPENNETLIMIT_API_URL set: {!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_URL"))}");
        envBuilder.AppendLine($"OPENNETLIMIT_API_KEY set: {!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_KEY"))}");
        envBuilder.AppendLine($"OPENNETLIMIT_NO_UPDATE_CHECK: {Environment.GetEnvironmentVariable("OPENNETLIMIT_NO_UPDATE_CHECK") ?? "(unset)"}");
        envBuilder.AppendLine($"IncludeApps: {includeApps}");
        envBuilder.AppendLine();
        envBuilder.AppendLine("--- Service: OpenNetLimit ---");
        envBuilder.AppendLine(RedactText(await queryServiceState("OpenNetLimit", ct)));
        envBuilder.AppendLine("--- Driver: WinDivert ---");
        envBuilder.AppendLine(RedactText(await queryServiceState("WinDivert", ct)));
        WriteEntry(archive, "environment.txt", envBuilder.ToString(), entries);

        // 2. Live service status & whole-PC limit
        await TryCollectEndpointAsync(archive, "service-status.json", "/api/v1/status",
            includeApps: true, fetchEndpoint, entries, warnings, ct);
        await TryCollectEndpointAsync(archive, "pc-limit.json", "/api/v1/pc-limit",
            includeApps: true, fetchEndpoint, entries, warnings, ct);

        // 3. Rules summary (always safe) and opt-in app details
        string? rulesJson = await SafeFetchAsync("/api/v1/rules", fetchEndpoint, warnings, ct);
        if (rulesJson is null)
        {
            var localRules = Path.Combine(dataDir, "rules.json");
            if (File.Exists(localRules))
            {
                try { rulesJson = await File.ReadAllTextAsync(localRules, ct); }
                catch (Exception ex) { warnings.Add($"Could not read {Path.GetFileName(localRules)}: {ex.Message}"); }
            }
        }
        if (rulesJson is not null)
        {
            WriteEntry(archive, "rules-summary.json", SummarizeRules(rulesJson), entries);
            if (includeApps)
                WriteEntry(archive, "rules.json", RedactJson(rulesJson, includeApps: true), entries);
        }

        if (includeApps)
        {
            await TryCollectEndpointAsync(archive, "snapshot.json", "/api/v1/snapshot",
                includeApps: true, fetchEndpoint, entries, warnings, ct);
            await TryCollectEndpointAsync(archive, "quotas.json", "/api/v1/quotas",
                includeApps: true, fetchEndpoint, entries, warnings, ct);
        }

        // 4. The service's data folder: last-error.txt and its state files, redacted
        await TryCollectTextFileAsync(archive, Path.Combine(dataDir, "last-error.txt"), "last-error.txt", entries, warnings, ct);
        foreach (var file in DataFiles)
            await TryCollectJsonFileAsync(archive, Path.Combine(dataDir, file), $"data/{file}", includeApps, entries, warnings, ct);
        if (includeApps)
            await TryCollectJsonFileAsync(archive, Path.Combine(dataDir, "rules.json"), "data/rules.json", includeApps, entries, warnings, ct);

        if (File.Exists(Path.Combine(dataDir, "paused")))
            WriteEntry(archive, "data/paused.txt", "stay-paused marker is present", entries);

        // 5. Manifest (written last so it lists all collected entries)
        var manifest = new
        {
            version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown",
            generatedAtUtc = DateTime.UtcNow.ToString("O"),
            includeApps,
            redacted = new[]
            {
                "API keys & tokens", "Webhook addresses", "Remote IP addresses and domains",
                "Windows user profile names", "Email addresses", "Tokens in web addresses"
            },
            entries,
            warnings
        };
        WriteEntry(archive, "manifest.json", JsonSerializer.Serialize(manifest, IndentedJson), entries);

        return new DiagnoseResult(fullOutput, entries, warnings);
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
            return RedactText(json);
        }
    }

    internal static string SummarizeRules(string rulesJson)
    {
        int total = 0, enabled = 0, limit = 0, block = 0, allow = 0;
        int withSchedule = 0, withQuota = 0, withConnFilters = 0, serviceRules = 0;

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
                    // The filters BandwidthRule.HasConnectionFilters counts. The protocol can be a number or a name.
                    if (HasNonEmptyString(rule, "remoteAddressFilter")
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
            serviceTargetedRules = serviceRules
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
                    obj[key] = "[REDACTED]";
                    continue;
                }

                if (!includeApps && AppIdentityKeys.Contains(key))
                {
                    obj[key] = "[OMITTED]";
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
                    obj[key] = RedactText(text);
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
                    arr[i] = RedactText(text);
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
        ZipArchive archive,
        string entryName,
        string endpoint,
        bool includeApps,
        Func<string, CancellationToken, Task<string?>> fetchEndpoint,
        List<string> entries,
        List<string> warnings,
        CancellationToken ct)
    {
        var body = await SafeFetchAsync(endpoint, fetchEndpoint, warnings, ct);
        if (body is not null)
            WriteEntry(archive, entryName, RedactJson(body, includeApps), entries);
    }

    private static async Task<string?> SafeFetchAsync(
        string endpoint,
        Func<string, CancellationToken, Task<string?>> fetchEndpoint,
        List<string> warnings,
        CancellationToken ct)
    {
        try
        {
            return await fetchEndpoint(endpoint, ct);
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not fetch {endpoint}: {RedactText(ex.Message)}");
            return null;
        }
    }

    private static async Task TryCollectTextFileAsync(
        ZipArchive archive,
        string filePath,
        string entryName,
        List<string> entries,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
            return;
        try
        {
            var text = await File.ReadAllTextAsync(filePath, ct);
            WriteEntry(archive, entryName, RedactText(text), entries);
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not read {entryName}: {RedactText(ex.Message)}");
        }
    }

    private static async Task TryCollectJsonFileAsync(
        ZipArchive archive,
        string filePath,
        string entryName,
        bool includeApps,
        List<string> entries,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
            return;
        try
        {
            var text = await File.ReadAllTextAsync(filePath, ct);
            WriteEntry(archive, entryName, RedactJson(text, includeApps), entries);
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not read {entryName}: {RedactText(ex.Message)}");
        }
    }

    private static void WriteEntry(ZipArchive archive, string entryName, string content, List<string> entries)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
        entries.Add(entryName);
    }

    private static async Task<string> QueryWindowsServiceAsync(string serviceName, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return "(not Windows)";
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo("sc.exe", $"query {serviceName}")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            return stdout.Trim();
        }
        catch (Exception ex)
        {
            return $"(sc.exe query failed: {ex.Message})";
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

    [GeneratedRegex(@"\b\d{1,3}(?:\.\d{1,3}){3}\b")]
    private static partial Regex Ipv4Regex();

    // Matches standard IPv6 addresses containing at least two colons (e.g. 2001:db8::1, fe80::1234:5678, ::ffff:10.0.0.1).
    [GeneratedRegex(@"(?<![A-Za-z0-9:])(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?:\.\d{1,3}){0,3}(?![A-Za-z0-9:])")]
    private static partial Regex Ipv6Regex();
}

internal sealed record DiagnoseResult(
    string OutputPath,
    IReadOnlyList<string> Entries,
    IReadOnlyList<string> Warnings);
