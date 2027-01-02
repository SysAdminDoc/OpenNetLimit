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
    /// <summary>How long a looked-up name is kept at least, past a shorter TTL.</summary>
    internal const long KeptAtLeastMs = 60 * 60 * 1000;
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

    /// <param name="processId">The program that made the lookup, or 0 when that isn't known.</param>
    public void RecordMapping(IPAddress ip, string domain, TimeSpan? ttl = null, uint processId = 0)
    {
        long now = _nowMs();
        Store(ip, domain, [domain], now + Ms(ttl ?? DefaultTtl), now, processId);

        if (_ipToDomain.Count > MaxEntries)
            TrimToCapacity();
    }

    /// <summary>
    /// Records one parsed response: each address gets the name its address record has, which
    /// <see cref="LookupDomain"/> returns, and up to <see cref="MaxNamesPerAddress"/> names in
    /// all with the aliases (CNAMEs) that led to it, which <see cref="LookupDomains"/> returns.
    /// One write per address, however many aliases the response had.
    /// </summary>
    /// <param name="processId">The program that made the lookup, or 0 when that isn't known.</param>
    public void RecordResponse(IReadOnlyList<DnsRecord> records, uint processId = 0)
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

        long now = _nowMs();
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
            Store(ip, domain, [.. names], now + Ms(ttl), now, processId);
        }

        if (_ipToDomain.Count > MaxEntries)
            TrimToCapacity();
    }

    /// <summary>
    /// Puts in what a lookup named an address. Many sites behind a CDN share one address, and the
    /// last lookup needn't be the one a connection was opened for, so the address counts as shared
    /// once a lookup leaves out a name the one before gave it while that was still good. One that
    /// came through aliases is shared from the start: the alias is one site and the name it led to
    /// another, and a CDN's name is behind every site it carries. Names are
    /// kept for <see cref="KeptAtLeastMs"/> however short their TTL: a CDN's answer often lasts a
    /// minute or less, and an app that connects again from its own cache after that still goes by
    /// the name it looked up. A newer lookup replaces them at once.
    /// </summary>
    private void Store(IPAddress ip, string domain, string[] names, long expiresAtMs, long now, uint processId)
    {
        bool shared = names.Length > 1;
        if (_ipToDomain.TryGetValue(ip, out var earlier) && now < earlier.ExpiresAtMs)
        {
            shared |= earlier.Shared;
            foreach (var name in earlier.Names)
                shared |= !names.Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        _ipToDomain[ip] = new DomainEntry(domain, names, expiresAtMs, Math.Max(expiresAtMs, now + KeptAtLeastMs), shared,
            processId);
    }

    private static long Ms(TimeSpan ttl) => (long)Math.Clamp(ttl.TotalMilliseconds, 0, long.MaxValue / 4);

    /// <summary>
    /// Whether lookups gave <paramref name="ip"/> more than one name while each was good (see
    /// <see cref="Store"/>), or its names are past their TTL: another site can have the address by
    /// then, so a connection's hello says more.
    /// </summary>
    public bool IsShared(IPAddress ip)
    {
        long now = _nowMs();
        return _ipToDomain.TryGetValue(ip, out var entry) && now < entry.KeptUntilMs
            && (entry.Shared || now >= entry.ExpiresAtMs);
    }

    /// <summary>The name the address record for <paramref name="ip"/> has, or null when none is known.</summary>
    public string? LookupDomain(IPAddress ip)
    {
        if (_ipToDomain.TryGetValue(ip, out var entry) && _nowMs() < entry.KeptUntilMs)
            return entry.Domain;
        return null;
    }

    /// <summary>
    /// Every name <paramref name="ip"/> was looked up by, <see cref="LookupDomain"/>'s first and
    /// then the aliases that led to it, at most <see cref="MaxNamesPerAddress"/>. Null when none is known.
    /// </summary>
    public IReadOnlyList<string>? LookupDomains(IPAddress ip) => LookupDomains(ip, out _);

    /// <summary><see cref="LookupDomains(IPAddress)"/>, and the program whose lookup gave them (0 when not known).</summary>
    public IReadOnlyList<string>? LookupDomains(IPAddress ip, out uint lookedUpBy)
    {
        lookedUpBy = 0;
        if (_ipToDomain.TryGetValue(ip, out var entry) && _nowMs() < entry.KeptUntilMs)
        {
            lookedUpBy = entry.LookedUpBy;
            return entry.Names;
        }
        return null;
    }

    public void PruneExpired()
    {
        long now = _nowMs();
        foreach (var kvp in _ipToDomain)
        {
            if (now >= kvp.Value.KeptUntilMs)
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

    /// <param name="LookedUpBy">The program whose lookup gave the names, or 0 when that isn't known.</param>
    private readonly record struct DomainEntry(string Domain, string[] Names, long ExpiresAtMs, long KeptUntilMs, bool Shared,
        uint LookedUpBy);

    private readonly record struct QueryKey(IPAddress Local, int LocalPort, IPAddress Server, ushort Id);

    private readonly record struct PendingQuery(string Name, long ExpiresAtMs);
}
