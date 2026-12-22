using System.Collections.Concurrent;
using System.Net;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Geo;

/// <summary>
/// Offline local-first <see cref="IGeoIpResolver"/> backed by a MaxMind DB / DB-IP Country Lite
/// (<c>.mmdb</c>) file. Resolves IPv4 and IPv6 addresses in memory with zero outbound HTTP calls.
/// </summary>
public sealed class LocalMmdbGeoIpResolver : IGeoIpResolver
{
    private const int MaxCacheEntries = 4096;
    private const int EvictBatchSize = 1024;

    private readonly MmdbReader? _reader;
    private readonly string? _loadError;
    private readonly ConcurrentDictionary<string, GeoIpInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<IPAddress, string?> _countryCache = new();
    private readonly object _evictLock = new();

    public bool IsLoaded => _reader is not null;
    public string? LoadError => _loadError;
    public string DatabasePath { get; }

    public LocalMmdbGeoIpResolver(string databasePath, ILogger<LocalMmdbGeoIpResolver> logger)
    {
        DatabasePath = databasePath;
        try
        {
            _reader = MmdbReader.Load(databasePath);
            logger.LogInformation("Loaded offline GeoIP MMDB database ({Type}, IPv{IpVersion}, {Nodes} nodes)",
                _reader.DatabaseType, _reader.IpVersion, _reader.NodeCount);
        }
        catch (Exception ex)
        {
            _loadError = ex.Message;
            logger.LogWarning(ex, "Could not load offline GeoIP MMDB database from {Path}", databasePath);
        }
    }

    internal LocalMmdbGeoIpResolver(MmdbReader reader, string databasePath = "<memory>")
    {
        _reader = reader;
        DatabasePath = databasePath;
    }

    public Task<GeoIpInfo> ResolveAsync(IPAddress ipAddress, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ResolveCore(ipAddress));
    }

    public GeoIpInfo? GetCached(IPAddress ipAddress)
    {
        if (_reader is null || FreeIpApiGeoIpResolver.IsNonPublicAddress(ipAddress))
            return null;

        var ip = Normalize(ipAddress);
        if (_cache.TryGetValue(ip, out var cached))
            return cached.Status == GeoIpStatus.Located ? Copy(cached) : null;

        // Offline MMDB lookups are sub-microsecond and make zero network calls, so resolving on
        // cache miss lets CountryFilter rules match immediately on the first packet.
        var resolved = LookupFromReader(ip, ipAddress);
        CacheResult(ip, ipAddress, resolved);
        return resolved.Status == GeoIpStatus.Located ? Copy(resolved) : null;
    }

    public string? GetCachedCountryCode(IPAddress ipAddress)
    {
        if (_reader is null || FreeIpApiGeoIpResolver.IsNonPublicAddress(ipAddress))
            return null;

        if (_countryCache.TryGetValue(ipAddress, out var code))
            return code;

        var ip = Normalize(ipAddress);
        if (_cache.TryGetValue(ip, out var cached))
        {
            var cachedCode = cached.Status == GeoIpStatus.Located ? cached.CountryCode : null;
            CacheCountryCode(ipAddress, cachedCode);
            return cachedCode;
        }

        var resolved = LookupFromReader(ip, ipAddress);
        CacheResult(ip, ipAddress, resolved);
        return resolved.Status == GeoIpStatus.Located ? resolved.CountryCode : null;
    }

    public IReadOnlyList<GeoIpInfo> GetCachedResults() =>
        _cache.Values.Select(Copy).OrderByDescending(g => g.CheckedAt).ToList();

    private GeoIpInfo ResolveCore(IPAddress ipAddress)
    {
        var ip = Normalize(ipAddress);

        if (FreeIpApiGeoIpResolver.IsNonPublicAddress(ipAddress))
            return new GeoIpInfo { IpAddress = ip, Status = GeoIpStatus.PrivateAddress, Error = "Non-public address" };

        if (_reader is null)
            return new GeoIpInfo { IpAddress = ip, Status = GeoIpStatus.Error, Error = _loadError ?? "Offline GeoIP database is not loaded" };

        if (_cache.TryGetValue(ip, out var cached))
        {
            var copy = Copy(cached);
            copy.FromCache = true;
            return copy;
        }

        var result = LookupFromReader(ip, ipAddress);
        CacheResult(ip, ipAddress, result);
        return Copy(result);
    }

    private GeoIpInfo LookupFromReader(string normalizedIp, IPAddress ipAddress)
    {
        try
        {
            var location = _reader!.Lookup(ipAddress);
            if (location is null)
            {
                return new GeoIpInfo
                {
                    IpAddress = normalizedIp,
                    Status = GeoIpStatus.Unknown
                };
            }

            return new GeoIpInfo
            {
                IpAddress = normalizedIp,
                Status = GeoIpStatus.Located,
                CountryCode = location.CountryCode,
                CountryName = location.CountryName,
                RegionName = location.RegionName,
                CityName = location.CityName
            };
        }
        catch (Exception ex)
        {
            return new GeoIpInfo
            {
                IpAddress = normalizedIp,
                Status = GeoIpStatus.Error,
                Error = ex.Message
            };
        }
    }

    private void CacheResult(string ip, IPAddress ipAddress, GeoIpInfo result)
    {
        if (_cache.Count >= MaxCacheEntries && Monitor.TryEnter(_evictLock))
        {
            try
            {
                if (_cache.Count >= MaxCacheEntries)
                {
                    int toRemove = Math.Max(EvictBatchSize, _cache.Count - MaxCacheEntries + EvictBatchSize);
                    foreach (var oldest in _cache.OrderBy(kv => kv.Value.CheckedAt).Take(toRemove).Select(kv => kv.Key).ToList())
                        _cache.TryRemove(oldest, out _);
                }
            }
            finally
            {
                Monitor.Exit(_evictLock);
            }
        }
        _cache[ip] = Copy(result);
        CacheCountryCode(ipAddress, result.Status == GeoIpStatus.Located ? result.CountryCode : null);
    }

    private void CacheCountryCode(IPAddress ipAddress, string? countryCode)
    {
        if (_countryCache.Count >= MaxCacheEntries)
            _countryCache.Clear();
        _countryCache[ipAddress] = countryCode;
    }

    private static string Normalize(IPAddress ipAddress) =>
        ipAddress.IsIPv4MappedToIPv6
            ? ipAddress.MapToIPv4().ToString()
            : ipAddress.ToString();

    private static GeoIpInfo Copy(GeoIpInfo source) =>
        new()
        {
            IpAddress = source.IpAddress,
            Status = source.Status,
            CountryName = source.CountryName,
            CountryCode = source.CountryCode,
            RegionName = source.RegionName,
            CityName = source.CityName,
            Latitude = source.Latitude,
            Longitude = source.Longitude,
            TimeZone = source.TimeZone,
            Asn = source.Asn,
            Organization = source.Organization,
            Error = source.Error,
            CheckedAt = source.CheckedAt,
            FromCache = source.FromCache
        };
}
