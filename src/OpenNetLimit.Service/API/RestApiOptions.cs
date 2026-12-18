using System.Net;
using OpenNetLimit.Core;

namespace OpenNetLimit.Service.API;

public sealed class RestApiOptions
{
    public const string DefaultUrl = "http://127.0.0.1:47719/";

    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Urls { get; init; } = [DefaultUrl];
    public bool RemoteEnabled { get; init; }

    /// <summary>Whether remote access was asked for, which it gets only with a key at start.</summary>
    public bool RemoteRequested { get; init; }

    /// <summary>
    /// The key in use. <c>onl api-key</c> changes it while the service runs, so the API reads it
    /// on every request.
    /// </summary>
    public string? ApiKey
    {
        get => _key.Key;
        init => _key = new KeyInUse(value, FromEnvironment: false);
    }

    /// <summary>
    /// The key in the service's environment (OPENNETLIMIT_API_KEY, from its registry Environment
    /// value or a system variable), which every local user can read. Used only when none is saved.
    /// </summary>
    public string? EnvironmentApiKey { get; init; }

    /// <summary>Whether the key in use is <see cref="EnvironmentApiKey"/>, since none is saved.</summary>
    public bool KeyFromEnvironment => _key.FromEnvironment;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    private volatile KeyInUse _key = new(null, FromEnvironment: false);

    private sealed record KeyInUse(string? Key, bool FromEnvironment);

    /// <summary>Puts a key just saved with <c>onl api-key set</c> in use.</summary>
    internal void UseSavedKey(string key) => _key = new KeyInUse(key, FromEnvironment: false);

    /// <summary>
    /// Goes back to the key the service would start with once the saved one is gone: the one in
    /// its environment, or none.
    /// </summary>
    internal void ForgetSavedKey() => _key = new KeyInUse(EnvironmentApiKey, EnvironmentApiKey is not null);

    public static RestApiOptions FromEnvironment() =>
        Create(
            Environment.GetEnvironmentVariable("OPENNETLIMIT_API_URLS"),
            savedKey: ProtectedKeyStore.LoadKey(),
            environmentKey: Environment.GetEnvironmentVariable("OPENNETLIMIT_API_KEY"),
            EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_ENABLE_REMOTE_API")),
            EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_API_DISABLED")));

    public static RestApiOptions Create(string? rawUrls, string? apiKey, bool remoteRequested, bool disabled) =>
        Create(rawUrls, savedKey: apiKey, environmentKey: null, remoteRequested, disabled);

    /// <summary>
    /// A key saved with <c>onl api-key set</c> wins over one in the service's environment, so the
    /// key an administrator set last is the one in use, and the readable one can be retired.
    /// </summary>
    public static RestApiOptions Create(string? rawUrls, string? savedKey, string? environmentKey, bool remoteRequested, bool disabled)
    {
        if (string.IsNullOrWhiteSpace(savedKey))
            savedKey = null;
        if (string.IsNullOrWhiteSpace(environmentKey))
            environmentKey = null;
        var apiKey = savedKey ?? environmentKey;
        var remoteEnabled = remoteRequested && apiKey is not null;

        var urls = ParseUrls(rawUrls);
        if (!remoteEnabled)
            urls = urls.Where(IsLoopbackPrefix).ToArray();
        if (urls.Length == 0)
            urls = [DefaultUrl];

        return new RestApiOptions
        {
            Enabled = !disabled,
            Urls = urls,
            RemoteEnabled = remoteEnabled,
            RemoteRequested = remoteRequested,
            EnvironmentApiKey = environmentKey,
            _key = new KeyInUse(apiKey, FromEnvironment: savedKey is null && environmentKey is not null)
        };
    }

    internal static bool IsLoopbackPrefix(string prefix)
    {
        if (!Uri.TryCreate(prefix, UriKind.Absolute, out var uri))
            return false;

        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        // Uri.Host keeps an IPv6 address in brackets, so [::1] never matched "::1" and was
        // dropped as a remote prefix.
        return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    private static string[] ParseUrls(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [DefaultUrl];

        return raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(EnsureTrailingSlash)
            .Where(IsSupportedPrefix)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsSupportedPrefix(string url) =>
        IsStandardPrefix(url) || IsWildcardHttpListenerPrefix(url);

    private static bool IsStandardPrefix(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static bool IsWildcardHttpListenerPrefix(string url)
    {
        var normalized = url
            .Replace("://+:", "://localhost:", StringComparison.Ordinal)
            .Replace("://*:", "://localhost:", StringComparison.Ordinal);

        return !normalized.Equals(url, StringComparison.Ordinal)
            && IsStandardPrefix(normalized);
    }

    private static string EnsureTrailingSlash(string url) =>
        url.EndsWith("/", StringComparison.Ordinal) ? url : url + "/";

}
