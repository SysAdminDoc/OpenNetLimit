using System.Collections.Concurrent;
using System.Net;

namespace OpenNetLimit.Engine.Monitoring;

public class DnsDomainCache
{
    private readonly ConcurrentDictionary<IPAddress, DomainEntry> _ipToDomain = new();
    internal const int MaxEntries = 50_000;

    /// <summary>The most names kept for one address: the name its address record has, then aliases.</summary>
    internal const int MaxNamesPerAddress = 8;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);
    private int _pruning;

    public void RecordMapping(IPAddress ip, string domain, TimeSpan? ttl = null)
    {
        var expiry = DateTime.UtcNow + (ttl ?? DefaultTtl);
        _ipToDomain[ip] = new DomainEntry(domain, [domain], expiry);

        if (_ipToDomain.Count > MaxEntries)
            TrimToCapacity();
    }

    /// <summary>
    /// Records one parsed response: each address gets the name its address record has, which
    /// <see cref="LookupDomain"/> returns, and up to <see cref="MaxNamesPerAddress"/> names in
    /// all with the aliases (CNAMEs) that led to it, which <see cref="LookupDomains"/> returns.
    /// One write per address, however many aliases the response had.
    /// </summary>
    public void RecordResponse(IReadOnlyList<DnsRecord> records)
    {
        if (records.Count == 0)
            return;
        var byAddress = new Dictionary<IPAddress, (string? Primary, TimeSpan Ttl, List<string> Aliases)>();
        foreach (var record in records)
        {
            if (!byAddress.TryGetValue(record.Address, out var entry))
                entry = (null, record.Ttl, new List<string>());
            if (record.IsAlias)
            {
                if (entry.Aliases.Count < MaxNamesPerAddress
                    && !entry.Aliases.Contains(record.Domain, StringComparer.OrdinalIgnoreCase))
                    entry.Aliases.Add(record.Domain);
            }
            else
            {
                // The last address record for it wins, as writing each record in turn did.
                entry = (record.Domain, record.Ttl, entry.Aliases);
            }
            byAddress[record.Address] = entry;
        }

        var now = DateTime.UtcNow;
        foreach (var (ip, (primary, ttl, aliases)) in byAddress)
        {
            // An alias with no address record of its own: the last alias stands in for it.
            var domain = primary ?? aliases[^1];
            var names = new List<string>(Math.Min(aliases.Count + 1, MaxNamesPerAddress)) { domain };
            foreach (var alias in aliases)
            {
                if (names.Count >= MaxNamesPerAddress)
                    break;
                if (!alias.Equals(domain, StringComparison.OrdinalIgnoreCase))
                    names.Add(alias);
            }
            _ipToDomain[ip] = new DomainEntry(domain, [.. names], now + ttl);
        }

        if (_ipToDomain.Count > MaxEntries)
            TrimToCapacity();
    }

    /// <summary>The name the address record for <paramref name="ip"/> has, or null when none is known.</summary>
    public string? LookupDomain(IPAddress ip)
    {
        if (_ipToDomain.TryGetValue(ip, out var entry) && DateTime.UtcNow < entry.ExpiresAt)
            return entry.Domain;
        return null;
    }

    /// <summary>
    /// Every name <paramref name="ip"/> was looked up by, <see cref="LookupDomain"/>'s first and
    /// then the aliases that led to it, at most <see cref="MaxNamesPerAddress"/>. Null when none is known.
    /// </summary>
    public IReadOnlyList<string>? LookupDomains(IPAddress ip)
    {
        if (_ipToDomain.TryGetValue(ip, out var entry) && DateTime.UtcNow < entry.ExpiresAt)
            return entry.Names;
        return null;
    }

    public void PruneExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in _ipToDomain)
        {
            if (now >= kvp.Value.ExpiresAt)
                _ipToDomain.TryRemove(kvp.Key, out _);
        }
    }

    private void TrimToCapacity()
    {
        if (Interlocked.Exchange(ref _pruning, 1) != 0)
            return;
        try
        {
            PruneExpired();
            // If all entries are still unexpired, drop ~10% to guarantee bounded memory and
            // avoid scanning 50,000+ entries on every subsequent DNS packet.
            int toRemove = _ipToDomain.Count - (MaxEntries * 9 / 10);
            if (toRemove <= 0)
                return;
            foreach (var kvp in _ipToDomain)
            {
                if (toRemove <= 0)
                    break;
                if (_ipToDomain.TryRemove(kvp.Key, out _))
                    toRemove--;
            }
        }
        finally
        {
            Volatile.Write(ref _pruning, 0);
        }
    }

    public int Count => _ipToDomain.Count;

    private readonly record struct DomainEntry(string Domain, string[] Names, DateTime ExpiresAt);
}
