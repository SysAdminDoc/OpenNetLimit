using OpenNetLimit.Core;

namespace OpenNetLimit.Service.Geo;

public sealed class GeoIpOptions
{
    public const string DefaultDatabaseFileName = "dbip-country-lite.mmdb";

    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OpenNetLimit");

    public bool Enabled { get; init; }
    public string? DatabasePath { get; init; }
    public bool UsesOfflineDatabase => !string.IsNullOrWhiteSpace(DatabasePath);
    public Uri Endpoint { get; init; } = new("https://free.freeipapi.com/api/json/");
    public TimeSpan CacheDuration { get; init; } = TimeSpan.FromHours(24);

    public static string? ResolveDatabasePath(string? envPath, string? dataDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath.Trim();

        var dir = dataDirectory ?? DefaultDataDirectory;
        var defaultFile = Path.Combine(dir, DefaultDatabaseFileName);
        return File.Exists(defaultFile) ? defaultFile : null;
    }

    public static GeoIpOptions FromEnvironment(string? dataDirectory = null)
    {
        var hoursRaw = Environment.GetEnvironmentVariable("OPENNETLIMIT_GEOIP_CACHE_HOURS");
        var cacheHours = double.TryParse(hoursRaw, out var parsedHours)
            ? Math.Clamp(parsedHours, 0.25, 168)
            : 24;

        var endpointRaw = Environment.GetEnvironmentVariable("OPENNETLIMIT_GEOIP_ENDPOINT");
        var endpoint = Uri.TryCreate(endpointRaw, UriKind.Absolute, out var parsedEndpoint)
            ? parsedEndpoint
            : new Uri("https://free.freeipapi.com/api/json/");

        var databasePath = ResolveDatabasePath(
            Environment.GetEnvironmentVariable("OPENNETLIMIT_GEOIP_DB"),
            dataDirectory);

        return new GeoIpOptions
        {
            Enabled = EnvHelper.IsEnabled(Environment.GetEnvironmentVariable("OPENNETLIMIT_GEOIP_ENABLED")),
            DatabasePath = databasePath,
            Endpoint = endpoint,
            CacheDuration = TimeSpan.FromHours(cacheHours)
        };
    }

    public static IGeoIpResolver CreateResolver(
        GeoIpOptions options,
        ILoggerFactory loggerFactory,
        HttpClient? httpClient = null)
    {
        // Local MMDB takes precedence over freeipapi.com (and fails closed rather than leaking IPs online).
        if (options.UsesOfflineDatabase)
            return new LocalMmdbGeoIpResolver(options.DatabasePath!, loggerFactory.CreateLogger<LocalMmdbGeoIpResolver>());

        return new FreeIpApiGeoIpResolver(options, loggerFactory.CreateLogger<FreeIpApiGeoIpResolver>(), httpClient);
    }
}
