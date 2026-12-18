using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OpenNetLimit.Core.Models;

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
    }

    public async Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
        {
            return new ProcessVerificationInfo
            {
                ProcessPath = processPath,
                Status = ProcessVerificationStatus.NotConfigured,
                Error = "OPENNETLIMIT_VIRUSTOTAL_API_KEY is not configured"
            };
        }

        if (string.IsNullOrWhiteSpace(processPath))
            return Error(processPath, ProcessVerificationStatus.FileNotFound, "process path is required");

        if (!TryValidateLocalPath(processPath, out var fullPath, out var pathError))
            return Error(processPath, ProcessVerificationStatus.AccessDenied, pathError);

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
            request.Headers.Add("x-apikey", _options.ApiKey);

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
    internal static bool TryValidateLocalPath(string rawPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        var trimmed = rawPath.Trim();
        if (trimmed.Length < 3 || trimmed.IndexOf('\0') >= 0)
        {
            error = "process path must be a full local drive path";
            return false;
        }
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            error = "network (UNC) and device paths are not allowed";
            return false;
        }
        if (!char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            error = "process path must be a full local drive path";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "invalid process path";
            return false;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':')
        {
            error = "network (UNC) and device paths are not allowed";
            return false;
        }

        return StaysLocal(fullPath, depth: 0, out error);
    }

    private const int MaxLinkHops = 8;

    /// <summary>
    /// Walks the path from its drive down and follows each symbolic link or junction one hop at a
    /// time by reading the link itself, never its target, so a link to a share is turned away
    /// before anything opens it. A mapped network drive is turned away too.
    /// </summary>
    private static bool StaysLocal(string fullPath, int depth, out string error)
    {
        if (depth > MaxLinkHops)
        {
            error = "too many links in the process path";
            return false;
        }
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root) || IsNetworkDrive(root))
        {
            error = "network drives are not allowed";
            return false;
        }

        var parts = fullPath[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileAttributes attributes;
            try
            {
                // Reads the entry itself: a link's own attributes, not its target's.
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Nothing further down exists to be a link. The file check after this says so.
                error = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                error = "the process path can't be checked for links";
                return false;
            }
            if (!attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;

            string? target;
            try
            {
                target = attributes.HasFlag(FileAttributes.Directory)
                    ? new DirectoryInfo(current).LinkTarget
                    : new FileInfo(current).LinkTarget;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                error = "the process path can't be checked for links";
                return false;
            }
            // Other reparse points (cloud placeholders, deduplicated files) aren't links.
            if (target is null)
                continue;

            var local = LocalLinkTarget(target);
            if (local is null)
            {
                error = "links to network or device paths are not allowed";
                return false;
            }
            // A volume GUID path names a local volume, but can't be walked on as a drive path.
            if (local.Length == 0)
            {
                error = string.Empty;
                return true;
            }

            string next;
            try
            {
                var resolved = Path.IsPathFullyQualified(local)
                    ? local
                    : Path.Combine(Path.GetDirectoryName(current) ?? root, local);
                var rest = string.Join('\\', parts, i + 1, parts.Length - i - 1);
                next = Path.GetFullPath(rest.Length == 0 ? resolved : Path.Join(resolved, rest));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = "invalid link target in the process path";
                return false;
            }
            if (next.Length < 3 || next.StartsWith(@"\\", StringComparison.Ordinal)
                || !char.IsAsciiLetter(next[0]) || next[1] != ':')
            {
                error = "links to network or device paths are not allowed";
                return false;
            }
            return StaysLocal(next, depth + 1, out error);
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// A link's target as a drive or relative path, an empty string for a local volume GUID path,
    /// or null when it points at a share, a device, or a path with no drive.
    /// </summary>
    private static string? LocalLinkTarget(string target)
    {
        var path = target;
        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (path.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            return null;
        if (path.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (path.Length >= 2 && path[1] == ':')
            return char.IsAsciiLetter(path[0]) ? path : null;
        // "\\server\share", "\Device\Mup\...", or rooted with no drive to say which one.
        if (path.StartsWith('\\') || path.StartsWith('/'))
            return null;
        return path;
    }

    private static bool IsNetworkDrive(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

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
