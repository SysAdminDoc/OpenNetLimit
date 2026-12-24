using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Service.API;

namespace OpenNetLimit.Service.Security;

public sealed class VirusTotalOptions
{
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// The key in use. <c>onl virustotal-key</c> changes it while the service runs, so every lookup
    /// reads it again.
    /// </summary>
    public string? ApiKey
    {
        get => _key.Key;
        init => _key = new KeyInUse(value, FromEnvironment: false);
    }

    /// <summary>
    /// The key in the service's environment (OPENNETLIMIT_VIRUSTOTAL_API_KEY), which every account
    /// on the PC can read. Used only when none is saved.
    /// </summary>
    public string? EnvironmentApiKey { get; init; }

    /// <summary>Whether the key in use is <see cref="EnvironmentApiKey"/>, since none is saved.</summary>
    public bool KeyFromEnvironment => _key.FromEnvironment;

    public TimeSpan CacheDuration { get; init; } = TimeSpan.FromHours(12);

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(ApiKey);

    private volatile KeyInUse _key = new(null, FromEnvironment: false);

    private sealed record KeyInUse(string? Key, bool FromEnvironment);

    /// <summary>Puts a key just saved with <c>onl virustotal-key set</c> in use.</summary>
    internal void UseSavedKey(string key) => _key = new KeyInUse(key, FromEnvironment: false);

    /// <summary>Goes back to the key in the service's environment, or none, as the next start would.</summary>
    internal void ForgetSavedKey() => _key = new KeyInUse(EnvironmentApiKey, EnvironmentApiKey is not null);

    public static VirusTotalOptions FromEnvironment() =>
        Create(
            savedKey: ProtectedKeyStore.LoadVirusTotalKey(),
            environmentKey: Environment.GetEnvironmentVariable("OPENNETLIMIT_VIRUSTOTAL_API_KEY"),
            disabled: EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_VIRUSTOTAL_DISABLED")),
            EnvHelper.CacheHours(Environment.GetEnvironmentVariable("OPENNETLIMIT_VIRUSTOTAL_CACHE_HOURS"), 12));

    /// <summary>
    /// A key saved with <c>onl virustotal-key set</c> wins over one in the service's environment, as
    /// the REST API's does.
    /// </summary>
    internal static VirusTotalOptions Create(string? savedKey, string? environmentKey, bool disabled, TimeSpan cacheDuration)
    {
        if (string.IsNullOrWhiteSpace(savedKey))
            savedKey = null;
        if (string.IsNullOrWhiteSpace(environmentKey))
            environmentKey = null;
        return new VirusTotalOptions
        {
            Enabled = !disabled,
            EnvironmentApiKey = environmentKey,
            CacheDuration = cacheDuration,
            _key = new KeyInUse(savedKey ?? environmentKey, FromEnvironment: savedKey is null && environmentKey is not null)
        };
    }

    /// <summary>Says how VirusTotal is set up in the service's status, and never the key.</summary>
    internal void Describe(DiagnosticInfo diagnostics)
    {
        diagnostics.VirusTotalConfigured = IsConfigured;
        diagnostics.VirusTotalKeySaved = !string.IsNullOrWhiteSpace(ApiKey) && !KeyFromEnvironment;
        diagnostics.VirusTotalKeyInEnvironment = EnvironmentApiKey is not null;
    }

    /// <summary>
    /// What to warn about when the key sits in the service's environment, where every account on the
    /// PC can read it. Null when it isn't there.
    /// </summary>
    internal string? EnvironmentKeyWarning()
    {
        if (EnvironmentApiKey is null)
            return null;
        if (KeyFromEnvironment)
            return "The VirusTotal key comes from OPENNETLIMIT_VIRUSTOTAL_API_KEY in the service's environment, which every "
                + "account on this PC can read. Run `onl virustotal-key set` in an Administrator terminal to keep it where "
                + "only the service can read it, then remove the variable and restart the service.";
        return "OPENNETLIMIT_VIRUSTOTAL_API_KEY is still in the service's environment, where every account on this PC can "
            + "read it. The service uses the key saved with `onl virustotal-key set` and ignores this one, so remove the variable.";
    }
}
