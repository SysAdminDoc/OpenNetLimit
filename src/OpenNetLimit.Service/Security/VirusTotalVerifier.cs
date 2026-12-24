using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;

namespace OpenNetLimit.Service.Security;

public sealed class VirusTotalVerifier : IProcessVerifier, IDisposable
{
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const int MaxCacheEntries = 4096;

    private readonly VirusTotalOptions _options;
    private readonly ILogger<VirusTotalVerifier> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ConcurrentDictionary<string, ProcessVerificationInfo> _cache = new(StringComparer.OrdinalIgnoreCase);

    public VirusTotalVerifier(VirusTotalOptions options, ILogger<VirusTotalVerifier> logger)
        : this(options, logger, null)
    {
    }

    public VirusTotalVerifier(VirusTotalOptions options, ILogger<VirusTotalVerifier> logger, HttpClient? httpClient)
    {
        _options = options;
        _logger = logger;
        _httpClient = httpClient ?? new HttpClient
        {
            BaseAddress = new Uri("https://www.virustotal.com/api/v3/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        _ownsHttpClient = httpClient is null;
        // The service makes one verifier, as it starts.
        if (options.EnvironmentKeyWarning() is { } warning)
            _logger.LogWarning("{Warning}", warning);
    }

    public async Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default)
    {
        // Read once: `onl virustotal-key clear` can take it away while the file is hashed.
        var apiKey = _options.ApiKey;
        if (!_options.Enabled || string.IsNullOrWhiteSpace(apiKey))
        {
            return new ProcessVerificationInfo
            {
                ProcessPath = processPath,
                Status = ProcessVerificationStatus.NotConfigured,
                Error = _options.Enabled
                    ? "no VirusTotal key is set. Save one with `onl virustotal-key set` in an Administrator terminal"
                    : "VirusTotal lookups are turned off (OPENNETLIMIT_VIRUSTOTAL_DISABLED)"
            };
        }

        if (string.IsNullOrWhiteSpace(processPath))
            return Error(processPath, ProcessVerificationStatus.FileNotFound, "process path is required");

        if (!TryValidateLocalPath(processPath, out var fullPath, out var pathStatus, out var pathError))
        {
            var failureStatus = pathStatus == LocalPathValidationStatus.NotFound
                ? ProcessVerificationStatus.FileNotFound
                : ProcessVerificationStatus.AccessDenied;
            return Error(processPath, failureStatus, pathError);
        }

        if (!File.Exists(fullPath))
            return Error(processPath, ProcessVerificationStatus.FileNotFound, "file not found");

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Attributes.HasFlag(FileAttributes.Directory) || info.Attributes.HasFlag(FileAttributes.Device))
                return Error(processPath, ProcessVerificationStatus.AccessDenied, "only regular local files can be verified");
            if (info.Length > MaxFileBytes)
                return Error(processPath, ProcessVerificationStatus.Error, $"file exceeds the {MaxFileBytes / (1024 * 1024)} MB verification limit");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Error(processPath, ProcessVerificationStatus.AccessDenied, ex.Message);
        }
        catch (IOException ex)
        {
            return Error(processPath, ProcessVerificationStatus.Error, ex.Message);
        }

        string sha256;
        try
        {
            sha256 = await ComputeSha256Async(fullPath, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Error(processPath, ProcessVerificationStatus.AccessDenied, ex.Message);
        }
        catch (IOException ex)
        {
            return Error(processPath, ProcessVerificationStatus.Error, ex.Message);
        }

        if (_cache.TryGetValue(sha256, out var cached) &&
            DateTime.UtcNow - cached.CheckedAt < _options.CacheDuration)
        {
            var copy = Copy(cached);
            copy.FromCache = true;
            copy.ProcessPath = processPath;
            return copy;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"files/{sha256}");
            request.Headers.Add("x-apikey", apiKey);

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                var unknown = new ProcessVerificationInfo
                {
                    ProcessPath = processPath,
                    Sha256 = sha256,
                    Status = ProcessVerificationStatus.Unknown,
                    Summary = "No VirusTotal report for this hash",
                    Permalink = BuildPermalink(sha256)
                };
                CacheResult(sha256, unknown);
                return unknown;
            }

            if ((int)response.StatusCode == 429)
                return Error(processPath, ProcessVerificationStatus.Error, "VirusTotal rate limit exceeded", sha256);

            if (!response.IsSuccessStatusCode)
                return Error(processPath, ProcessVerificationStatus.Error, $"VirusTotal returned {(int)response.StatusCode}", sha256);

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseReport(processPath, sha256, json);
            CacheResult(sha256, parsed);
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // HttpClient's own timeout is an OperationCanceledException too. It isn't the caller
            // cancelling, so it's answered as an error instead of dropping the caller's connection.
            _logger.LogWarning(ex, "VirusTotal verification failed for {ProcessPath}", processPath);
            var message = ex is OperationCanceledException ? "VirusTotal didn't answer in time" : ex.Message;
            return Error(processPath, ProcessVerificationStatus.Error, message, sha256);
        }
    }

    private void CacheResult(string sha256, ProcessVerificationInfo info)
    {
        if (_cache.Count >= MaxCacheEntries)
        {
            var now = DateTime.UtcNow;
            foreach (var (key, entry) in _cache)
            {
                if (now - entry.CheckedAt >= _options.CacheDuration)
                    _cache.TryRemove(key, out _);
            }
            if (_cache.Count >= MaxCacheEntries)
            {
                foreach (var oldest in _cache.OrderBy(kv => kv.Value.CheckedAt).Take(_cache.Count - MaxCacheEntries + 1).Select(kv => kv.Key).ToList())
                    _cache.TryRemove(oldest, out _);
            }
        }
        _cache[sha256] = Copy(info);
    }

    /// <summary>
    /// Ensures the path refers to a regular local drive file so the SYSTEM service never initiates
    /// outbound SMB authentication to a UNC share or opens raw Windows device paths.
    /// </summary>
    internal static bool TryValidateLocalPath(
        string rawPath,
        out string fullPath,
        out LocalPathValidationStatus status,
        out string error) =>
        LocalDrivePathValidator.TryResolveLocalFile(
            rawPath,
            out fullPath,
            out status,
            out error,
            allowNonLinkReparsePoints: true,
            maxHops: 8);

    public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() =>
        _cache.Values.Select(Copy).OrderByDescending(v => v.CheckedAt).ToList();

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1024 * 64,
            useAsync: true);

        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static ProcessVerificationInfo ParseReport(string processPath, string sha256, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var attributes = doc.RootElement.GetProperty("data").GetProperty("attributes");
        var stats = attributes.GetProperty("last_analysis_stats");

        var result = new ProcessVerificationInfo
        {
            ProcessPath = processPath,
            Sha256 = sha256,
            Harmless = GetInt(stats, "harmless"),
            Malicious = GetInt(stats, "malicious"),
            Suspicious = GetInt(stats, "suspicious"),
            Undetected = GetInt(stats, "undetected"),
            Timeout = GetInt(stats, "timeout"),
            Permalink = BuildPermalink(sha256)
        };

        result.Status = result.Malicious > 0
            ? ProcessVerificationStatus.Malicious
            : result.Suspicious > 0
                ? ProcessVerificationStatus.Suspicious
                : result.Harmless > 0 || result.Undetected > 0
                    ? ProcessVerificationStatus.Clean
                    : ProcessVerificationStatus.Unknown;

        result.Summary = $"{result.Malicious} malicious, {result.Suspicious} suspicious, {result.Harmless} harmless";
        return result;
    }

    private static int GetInt(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.TryGetInt32(out var parsed)
            ? parsed
            : 0;

    private static ProcessVerificationInfo Error(
        string? processPath,
        ProcessVerificationStatus status,
        string message,
        string? sha256 = null) =>
        new()
        {
            ProcessPath = processPath,
            Sha256 = sha256,
            Status = status,
            Error = message,
            Permalink = sha256 is null ? null : BuildPermalink(sha256)
        };

    private static string BuildPermalink(string sha256) =>
        $"https://www.virustotal.com/gui/file/{sha256}";

    private static ProcessVerificationInfo Copy(ProcessVerificationInfo source) =>
        new()
        {
            Source = source.Source,
            ProcessPath = source.ProcessPath,
            Sha256 = source.Sha256,
            Status = source.Status,
            Harmless = source.Harmless,
            Malicious = source.Malicious,
            Suspicious = source.Suspicious,
            Undetected = source.Undetected,
            Timeout = source.Timeout,
            Summary = source.Summary,
            Permalink = source.Permalink,
            Error = source.Error,
            CheckedAt = source.CheckedAt,
            FromCache = source.FromCache
        };

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
