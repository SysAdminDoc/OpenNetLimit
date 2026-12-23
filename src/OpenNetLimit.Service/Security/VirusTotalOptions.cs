using OpenNetLimit.Core;

namespace OpenNetLimit.Service.Security;

public sealed class VirusTotalOptions
{
    public bool Enabled { get; init; } = true;
    public string? ApiKey { get; init; }
    public TimeSpan CacheDuration { get; init; } = TimeSpan.FromHours(12);

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(ApiKey);

    public static VirusTotalOptions FromEnvironment()
    {
        return new VirusTotalOptions
        {
            Enabled = !EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_VIRUSTOTAL_DISABLED")),
            ApiKey = Environment.GetEnvironmentVariable("OPENNETLIMIT_VIRUSTOTAL_API_KEY"),
            CacheDuration = EnvHelper.CacheHours(Environment.GetEnvironmentVariable("OPENNETLIMIT_VIRUSTOTAL_CACHE_HOURS"), 12)
        };
    }
}
