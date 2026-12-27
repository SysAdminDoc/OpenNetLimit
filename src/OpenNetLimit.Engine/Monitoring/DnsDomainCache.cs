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

    /// <summary>The most lookups waiting for an answer at once.</summary>
    internal const int MaxPendingQueries = 1024;

    /// <summary>
    /// How long a lookup waits for its answer. Windows tries a server again after one, two and
    /// four seconds, and each try is sent, and so remembered, again.
    /// </summary>
    internal const long QueryWaitMs = 15_000;

    private readonly Func<long> _nowMs;

    public DnsDomainCache() : this(() => Environment.TickCount64)
    {
    }

    /// <param name="nowMs">Milliseconds on a monotonic clock; tests pass their own.</param>
    internal DnsDomainCache(Func<long> nowMs)
    {
        _nowMs = nowMs;
    }

    /// <summary>Lookups sent and not answered yet, by where they went and their id, with the name each asked about.</summary>
    private readonly ConcurrentDictionary<QueryKey, PendingQuery> _queries = new();
    private int _trimmingQueries;

    /// <summary>Lookups sent but not yet answered.</summary>
    internal int PendingQueries => _queries.Count;

    /// <summary>
    /// Remembers a lookup this PC sent from <paramref name="local"/>:<paramref name="localPort"/>
    /// to <paramref name="server"/>, so its answer can be told from one nobody asked for.
    /// </summary>
    public void RecordQuery(IPAddress local, int localPort, IPAddress server, ReadOnlySpan<byte> query)
    {
        if (!DnsResponseParser.TryReadQuestion(query, out var id, out var isResponse, out var name) || isResponse)
            return;
        if (_queries.Count >= MaxPendingQueries)
            TrimQueries();
        _queries[new QueryKey(local, localPort, server, id)] = new PendingQuery(name, _nowMs() + QueryWaitMs);
    }

    /// <summary>
    /// Caches what an answer says when it answers a lookup <see cref="RecordQuery"/> saw: from the
    /// server it went to, back to the port it came from, with its id and its name, and only the
    /// records that name leads to. Each lookup takes one answer. Returns true when it did and
    /// yielded at least one record.
    /// </summary>
    public bool RecordAnswer(IPAddress local, int localPort, IPAddress server, ReadOnlySpan<byte> response)
    {
        if (!DnsResponseParser.TryReadQuestion(response, out var id, out var isResponse, out var name) || !isResponse)
            return false;
        var key = new QueryKey(local, localPort, server, id);
        // One for another name leaves the lookup waiting for its own answer.
        if (!_queries.TryGetValue(key, out var pending) || _nowMs() >= pending.ExpiresAtMs
            || !pending.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            || !_queries.TryRemove(new KeyValuePair<QueryKey, PendingQuery>(key, pending)))
            return false;

        var records = DnsResponseParser.Answering(DnsResponseParser.ParseResponse(response), name);
        RecordResponse(records);
        return records.Count > 0;
    }

    /// <summary>
    /// Drops lookups whose wait is over, and when that isn't enough, about a tenth of the rest, so
    /// a flood of lookups can't grow this without end. The one about to be added isn't in yet.
    /// </summary>
    private void TrimQueries()
    {
        if (Interlocked.Exchange(ref _trimmingQueries, 1) != 0)
            return;
        try
        {
            long now = _nowMs();
            foreach (var (key, pending) in _queries)
            {
                if (now >= pending.ExpiresAtMs)
                    _queries.TryRemove(key, out _);
            }
            int toRemove = _queries.Count - (MaxPendingQueries * 9 / 10);
            foreach (var key in _queries.Keys)
            {
                if (toRemove <= 0)
                    break;
                if (_queries.TryRemove(key, out _))
                    toRemove--;
            }
        }
        finally
        {
            Volatile.Write(ref _trimmingQueries, 0);
        }
    }

    public void RecordMapping(IPAddress ip, string domain, TimeSpan? ttl = null)
    {
        var now = DateTime.UtcNow;
        Store(ip, domain, [domain], now + (ttl ?? DefaultTtl), now);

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
            Store(ip, domain, [.. names], now + ttl, now);
        }

        if (_ipToDomain.Count > MaxEntries)
            TrimToCapacity();
    }

    /// <summary>
    /// Puts in what a lookup named an address. Many sites behind a CDN share one address, and the
    /// last lookup needn't be the one a connection was opened for, so the address counts as shared
    /// once a lookup leaves out a name the one before gave it while that was still good.
    /// </summary>
    private void Store(IPAddress ip, string domain, string[] names, DateTime expiresAt, DateTime now)
    {
        bool shared = false;
        if (_ipToDomain.TryGetValue(ip, out var earlier) && now < earlier.ExpiresAt)
        {
            shared = earlier.Shared;
            foreach (var name in earlier.Names)
                shared |= !names.Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        _ipToDomain[ip] = new DomainEntry(domain, names, expiresAt, shared);
    }

    /// <summary>Whether lookups gave <paramref name="ip"/> more than one name while each was good; see <see cref="Store"/>.</summary>
    public bool IsShared(IPAddress ip) =>
        _ipToDomain.TryGetValue(ip, out var entry) && entry.Shared && DateTime.UtcNow < entry.ExpiresAt;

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

    private readonly record struct DomainEntry(string Domain, string[] Names, DateTime ExpiresAt, bool Shared);

    private readonly record struct QueryKey(IPAddress Local, int LocalPort, IPAddress Server, ushort Id);

    private readonly record struct PendingQuery(string Name, long ExpiresAtMs);
}
