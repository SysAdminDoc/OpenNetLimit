using System.Collections.Concurrent;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.RateLimiting;

public class ProcessRateLimiter : IRateLimiter
{
    private readonly ConcurrentDictionary<uint, ProcessBuckets> _buckets = new();
    private readonly ConcurrentDictionary<Guid, RuleBuckets> _ruleBuckets = new();
    private readonly Func<long> _clockMs;
    private volatile MachineBuckets? _machine;

    /// <summary>
    /// The buckets of limits that were switched off, while they may still owe time. Switched on
    /// again, a limit carries on from its own bucket: a full new one let a burst out ahead of the
    /// packets still queued behind the old one. One that has filled up again is no different from
    /// a new one, so it goes.
    /// </summary>
    private volatile MachineBuckets? _offMachine;
    private readonly ConcurrentDictionary<Guid, RuleBuckets> _offRules = new();
    private readonly ConcurrentDictionary<uint, Budget> _offLimits = new();

    /// <summary>Limits change one at a time, so two processes of an app can't each make its budget. Packets don't wait for it.</summary>
    private readonly object _changeLock = new();

    /// <summary>The app each process belongs to, and the number its share of the whole-PC limit goes by.</summary>
    private readonly ConcurrentDictionary<uint, (string Name, long ShareId)> _apps = new();

    /// <summary>Above every process ID, which stand for the shares of processes with no app.</summary>
    private long _lastShareId = uint.MaxValue;

    public ProcessRateLimiter() : this(TokenBucket.MonotonicMilliseconds)
    {
    }

    /// <param name="clockMs">Milliseconds on a monotonic clock; tests pass their own.</param>
    internal ProcessRateLimiter(Func<long> clockMs)
    {
        _clockMs = clockMs;
    }

    public WholePcLimit? PcLimit => _machine?.Limit;

    public void SetPcLimit(WholePcLimit? limit)
    {
        if (limit is null || limit.IsOff)
        {
            _offMachine = _machine ?? _offMachine;
            _machine = null;
            return;
        }
        // A direction whose rate didn't change keeps its bucket, and with it the debt that
        // queued packets wait behind, so changing the other direction lets no burst out.
        var current = _machine ?? _offMachine;
        _offMachine = null;
        _machine = new MachineBuckets(limit,
            Keep(current?.Download, limit.DownloadBytesPerSecond),
            Keep(current?.Upload, limit.UploadBytesPerSecond),
            KeepShares(current?.DownloadShares, limit.DownloadBytesPerSecond),
            KeepShares(current?.UploadShares, limit.UploadBytesPerSecond),
            Keep(current?.UnheldDownload, UnheldRate(limit.DownloadBytesPerSecond)),
            Keep(current?.UnheldUpload, UnheldRate(limit.UploadBytesPerSecond)));
    }

    /// <summary>Three quarters of the limit, for the packets that never wait; see <see cref="ChargeWholePc"/>.</summary>
    private static long UnheldRate(long bytesPerSecond) => bytesPerSecond - bytesPerSecond / 4;

    // Like Keep: a new rate carries each app's share debt over, or its next packets would go out
    // ahead of the ones it already queued.
    private FairShare? KeepShares(FairShare? shares, long bytesPerSecond) =>
        bytesPerSecond <= 0 ? null
        : shares is null ? new FairShare(bytesPerSecond, _clockMs, WeightOf)
        : shares.Rate == bytesPerSecond ? shares
        : shares.WithRate(bytesPerSecond);

    private int WeightOf(uint processId) => TrafficPriorities.WeightOf(PriorityOf(processId));

    private TokenBucket? Keep(TokenBucket? bucket, long bytesPerSecond) =>
        bytesPerSecond <= 0 ? null
        : bucket is null ? new TokenBucket(bytesPerSecond, _clockMs)
        : bucket.RefillBytesPerSecond == bytesPerSecond ? bucket
        : bucket.WithRate(bytesPerSecond);

    private static bool IsFull(RuleBuckets rates) => IsFull(rates.Download) && IsFull(rates.Upload);

    private static bool IsFull(TokenBucket? bucket) => bucket is null || bucket.AvailableTokens >= bucket.CapacityBytes;

    /// <summary>
    /// The budget a process gets: the one it has when that's under the same key, else the one
    /// another process has under it, else a new one. The debt of the one the process had goes along
    /// either way, so joining or leaving a shared limit lets no burst out.
    /// </summary>
    private Budget BudgetFor(Budget? held, string? key, long download, long upload, Func<ProcessBuckets, Budget?> budgetOf)
    {
        var budget = held?.Key == key ? held : null;
        if (budget is null && key is not null)
        {
            foreach (var (_, other) in _buckets)
            {
                if (budgetOf(other) is { } shared && shared.Key == key)
                {
                    budget = shared;
                    break;
                }
            }
        }
        if (budget is null)
            return new Budget(key, new RuleBuckets(StartFrom(held?.Rates.Download, download), StartFrom(held?.Rates.Upload, upload)));
        if (!budget.Rates.Has(download, upload))
            budget.Rates = new RuleBuckets(Keep(budget.Rates.Download, download), Keep(budget.Rates.Upload, upload));
        if (held is not null && held != budget)
        {
            budget.Rates.Download?.WaitLike(held.Rates.Download);
            budget.Rates.Upload?.WaitLike(held.Rates.Upload);
        }
        return budget;
    }

    /// <summary>Like <see cref="Keep"/>, but always a bucket of its own: the old one may still be another process's.</summary>
    private TokenBucket? StartFrom(TokenBucket? bucket, long bytesPerSecond) =>
        bytesPerSecond <= 0 ? null : bucket?.WithRate(bytesPerSecond) ?? new TokenBucket(bytesPerSecond, _clockMs);

    public long ShareOf(uint processId) => _apps.TryGetValue(processId, out var app) ? app.ShareId : processId;

    public void SetApp(uint processId, string? app)
    {
        lock (_changeLock)
        {
            if (app is null)
            {
                _apps.TryRemove(processId, out _);
                return;
            }
            if (_apps.TryGetValue(processId, out var current) && current.Name == app)
                return;
            long shareId = 0;
            foreach (var (_, other) in _apps)
            {
                if (other.Name == app)
                {
                    shareId = other.ShareId;
                    break;
                }
            }
            _apps[processId] = (app, shareId != 0 ? shareId : ++_lastShareId);
        }
    }

    public bool TryConsume(uint processId, int byteCount, bool isUpload)
    {
        if (!_buckets.TryGetValue(processId, out var buckets))
            return true;
        if (buckets.Blocked)
            return false;

        var bucket = isUpload ? buckets.Upload : buckets.Download;
        return bucket?.TryConsume(byteCount) ?? true;
    }

    public TimeSpan GetDelay(uint processId, int byteCount, bool isUpload)
    {
        if (!_buckets.TryGetValue(processId, out var buckets))
            return TimeSpan.Zero;

        var bucket = isUpload ? buckets.Upload : buckets.Download;
        return bucket?.GetDelay(byteCount) ?? TimeSpan.Zero;
    }

    public bool TryReserve(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay) =>
        TryReserve(processId, byteCount, isUpload, wholePc: false, maxDelay, out delay);

    public bool TryReserve(uint processId, int byteCount, bool isUpload, bool wholePc, TimeSpan maxDelay, out TimeSpan delay,
        int headerBytes = 0)
    {
        delay = TimeSpan.Zero;
        TokenBucket? app = null;
        TokenBucket? quota = null;
        if (_buckets.TryGetValue(processId, out var buckets))
        {
            if (buckets.Blocked)
                return false;
            app = isUpload ? buckets.Upload : buckets.Download;
            quota = isUpload ? buckets.QuotaUpload : buckets.QuotaDownload;
        }

        if (app is not null && !app.TryReserve(byteCount, maxDelay, out delay))
            return false;
        if (quota is not null)
        {
            if (!quota.TryReserve(byteCount, maxDelay, out var quotaDelay))
            {
                app?.Refund(byteCount);
                delay = TimeSpan.Zero;
                return false;
            }
            if (quotaDelay > delay)
                delay = quotaDelay;
        }
        if (!wholePc)
            return true;
        if (!TryReserveShared(processId, byteCount + headerBytes, isUpload, maxDelay, out var sharedDelay))
        {
            // Dropped after all, so the app's and quota's limits get their shares back.
            quota?.Refund(byteCount);
            app?.Refund(byteCount);
            delay = TimeSpan.Zero;
            return false;
        }
        // It leaves once every limit has room for it.
        if (sharedDelay > delay)
            delay = sharedDelay;
        return true;
    }

    public bool TryReserveWholePc(int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay) =>
        TryReserveWholePc(0, byteCount, isUpload, maxDelay, out delay);

    public bool TryReserveWholePc(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay) =>
        TryReserveShared(processId, byteCount, isUpload, maxDelay, out delay);

    public void ChargeWholePc(int byteCount, bool isUpload)
    {
        if (_machine is not { } machine
            || (isUpload ? machine.Upload : machine.Download) is not { } shared
            || (isUpload ? machine.UnheldUpload : machine.UnheldDownload)?.TryConsume(byteCount) == false)
            return;
        (isUpload ? machine.UploadShares : machine.DownloadShares)?.CountUnheld(byteCount);
        shared.TryReserve(byteCount, TimeSpan.MaxValue, out _);
    }

    /// <summary>
    /// Charges the app's share of the whole-PC limit, then the limit itself, which still caps
    /// the total while shares are being worked out again. False leaves both uncharged.
    /// </summary>
    private bool TryReserveShared(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        var machine = _machine;
        var shared = isUpload ? machine?.Upload : machine?.Download;
        if (shared is null)
            return true;
        var shares = isUpload ? machine!.UploadShares : machine!.DownloadShares;
        var shareDelay = TimeSpan.Zero;
        long shareId = ShareOf(processId);
        if (shares is not null && !shares.TryReserve(shareId, processId, byteCount, maxDelay, out shareDelay))
            return false;
        if (!shared.TryReserve(byteCount, maxDelay, out delay))
        {
            shares?.Refund(shareId, byteCount);
            delay = TimeSpan.Zero;
            return false;
        }
        if (shareDelay > delay)
            delay = shareDelay;
        return true;
    }

    public void SetPriority(uint processId, TrafficPriority priority)
    {
        lock (_changeLock)
            _buckets[processId] = Current(processId) with { Priority = priority };
    }

    public void SetSkipsPcLimit(uint processId, bool skips)
    {
        lock (_changeLock)
            _buckets[processId] = Current(processId) with { SkipsPcLimit = skips };
    }

    public bool SkipsPcLimit(uint processId) =>
        _buckets.TryGetValue(processId, out var buckets) && buckets.SkipsPcLimit;

    private ProcessBuckets Current(uint processId) =>
        _buckets.TryGetValue(processId, out var buckets) ? buckets : ProcessBuckets.None;

    public TrafficPriority PriorityOf(uint processId) =>
        _buckets.TryGetValue(processId, out var buckets) ? buckets.Priority : TrafficPriority.Normal;

    public bool TryGetLimit(uint processId, out long downloadBytesPerSecond, out long uploadBytesPerSecond)
    {
        downloadBytesPerSecond = uploadBytesPerSecond = 0;
        if (!_buckets.TryGetValue(processId, out var buckets))
            return false;

        downloadBytesPerSecond = Tighter(buckets.Download, buckets.QuotaDownload);
        uploadBytesPerSecond = Tighter(buckets.Upload, buckets.QuotaUpload);
        return true;
    }

    private static long Tighter(TokenBucket? limit, TokenBucket? quota) =>
        limit is null ? quota?.RefillBytesPerSecond ?? 0
        : quota is null ? limit.RefillBytesPerSecond
        : Math.Min(limit.RefillBytesPerSecond, quota.RefillBytesPerSecond);

    public void SetLimit(uint processId, long downloadBytesPerSecond, long uploadBytesPerSecond) =>
        SetLimit(processId, downloadBytesPerSecond, uploadBytesPerSecond, sharedBy: null);

    public void SetLimit(uint processId, long downloadBytesPerSecond, long uploadBytesPerSecond, string? sharedBy)
    {
        long download = Math.Max(downloadBytesPerSecond, 0);
        long upload = Math.Max(uploadBytesPerSecond, 0);
        // Setting the same rate keeps the buckets; changing a rate carries any queued debt over
        // scaled to the new rate so packets already in PacketScheduler aren't overtaken.
        lock (_changeLock)
        {
            var current = Current(processId);
            _offLimits.TryRemove(processId, out var off);
            _buckets[processId] = current with
            {
                Limit = BudgetFor(current.Limit ?? off, sharedBy, download, upload, static b => b.Limit),
                Blocked = false
            };
        }
    }

    public void Block(uint processId)
    {
        lock (_changeLock)
        {
            var current = Current(processId);
            _buckets[processId] = ProcessBuckets.BlockAll with { Priority = current.Priority, SkipsPcLimit = current.SkipsPcLimit };
        }
    }

    public bool IsBlocked(uint processId)
    {
        return _buckets.TryGetValue(processId, out var buckets) && buckets.Blocked;
    }

    public void RemoveLimit(uint processId)
    {
        lock (_changeLock)
        {
            foreach (var (id, off) in _offLimits)
            {
                if (IsFull(off.Rates))
                    _offLimits.TryRemove(KeyValuePair.Create(id, off));
            }
            if (_buckets.TryRemove(processId, out var removed) && removed.Limit is { } limit)
                _offLimits[processId] = limit;
        }
        // An app's share stays: its other processes may be using it, and it goes once it's idle.
        var machine = _machine;
        machine?.DownloadShares?.Remove(processId);
        machine?.UploadShares?.Remove(processId);
    }

    /// <summary>
    /// Removes every app's limit. The whole-PC limit stays, and so do the shares of it of apps that
    /// had no entry here: dropping those lost their debt and let their next packets overtake the
    /// ones they had queued.
    /// </summary>
    public void RemoveAll()
    {
        foreach (var processId in _buckets.Keys)
            RemoveLimit(processId);
        foreach (var ruleId in _ruleBuckets.Keys)
            SwitchOff(ruleId);
    }

    private void SwitchOff(Guid ruleId)
    {
        if (_ruleBuckets.TryRemove(ruleId, out var off))
            _offRules[ruleId] = off;
    }

    public void SetRuleLimit(Guid ruleId, long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        long download = Math.Max(downloadBytesPerSecond, 0);
        long upload = Math.Max(uploadBytesPerSecond, 0);
        if (download == 0 && upload == 0)
        {
            SwitchOff(ruleId);
            return;
        }
        _offRules.TryRemove(ruleId, out var off);
        _ruleBuckets.AddOrUpdate(ruleId,
            _ => new RuleBuckets(Keep(off?.Download, download), Keep(off?.Upload, upload)),
            (_, current) => current.Has(download, upload) ? current
                : new RuleBuckets(
                    Keep(current.Download, download),
                    Keep(current.Upload, upload)));
    }

    public void SyncRuleLimits(IReadOnlyDictionary<Guid, (long Download, long Upload)> activeLimits)
    {
        foreach (var (ruleId, rates) in activeLimits)
            SetRuleLimit(ruleId, rates.Download, rates.Upload);

        foreach (var existingId in _ruleBuckets.Keys)
        {
            if (!activeLimits.ContainsKey(existingId))
                SwitchOff(existingId);
        }
        foreach (var (id, off) in _offRules)
        {
            if (IsFull(off))
                _offRules.TryRemove(KeyValuePair.Create(id, off));
        }
    }

    public void SetQuotaThrottle(uint processId, long bytesPerSecond) =>
        SetQuotaThrottle(processId, bytesPerSecond, sharedBy: null);

    public void SetQuotaThrottle(uint processId, long bytesPerSecond, string? sharedBy)
    {
        long rate = Math.Max(bytesPerSecond, 0);
        lock (_changeLock)
        {
            if (rate == 0)
            {
                if (_buckets.TryGetValue(processId, out var throttled) && throttled.Quota is not null)
                    _buckets[processId] = throttled with { Quota = null };
                return;
            }
            var current = Current(processId);
            _buckets[processId] = current with { Quota = BudgetFor(current.Quota, sharedBy, rate, rate, static b => b.Quota) };
        }
    }

    public bool HasQuotaThrottle(uint processId) =>
        _buckets.TryGetValue(processId, out var pb) && pb.Quota is not null;

    public bool HasRuleRateLimit(Guid ruleId, bool isUpload) =>
        _ruleBuckets.TryGetValue(ruleId, out var rb)
        && (isUpload ? rb.Upload is not null : rb.Download is not null);

    public bool TryReserveRule(Guid ruleId, uint processId, int byteCount, bool isUpload, bool wholePc,
        TimeSpan maxDelay, out TimeSpan delay, int headerBytes = 0)
    {
        delay = TimeSpan.Zero;
        TokenBucket? quotaBucket = null;
        if (_buckets.TryGetValue(processId, out var pb))
        {
            if (pb.Blocked)
                return false;
            quotaBucket = isUpload ? pb.QuotaUpload : pb.QuotaDownload;
        }

        TokenBucket? ruleBucket = null;
        if (ruleId != Guid.Empty && _ruleBuckets.TryGetValue(ruleId, out var rb))
            ruleBucket = isUpload ? rb.Upload : rb.Download;

        if (ruleBucket is not null && !ruleBucket.TryReserve(byteCount, maxDelay, out delay))
            return false;
        if (quotaBucket is not null)
        {
            if (!quotaBucket.TryReserve(byteCount, maxDelay, out var quotaDelay))
            {
                ruleBucket?.Refund(byteCount);
                delay = TimeSpan.Zero;
                return false;
            }
            if (quotaDelay > delay)
                delay = quotaDelay;
        }
        if (!wholePc)
            return true;
        if (!TryReserveShared(processId, byteCount + headerBytes, isUpload, maxDelay, out var sharedDelay))
        {
            quotaBucket?.Refund(byteCount);
            ruleBucket?.Refund(byteCount);
            delay = TimeSpan.Zero;
            return false;
        }
        if (sharedDelay > delay)
            delay = sharedDelay;
        return true;
    }

    public bool HasLimit(uint processId)
    {
        return _buckets.ContainsKey(processId);
    }

    public bool HasRateLimit(uint processId)
    {
        return _buckets.TryGetValue(processId, out var buckets)
            && (buckets.Download is not null || buckets.Upload is not null || buckets.Quota is not null);
    }

    public bool HasOwnLimit(uint processId) =>
        _buckets.TryGetValue(processId, out var buckets) && buckets.Limit is { Key: null };

    private sealed record ProcessBuckets(Budget? Limit = null, bool Blocked = false,
        TrafficPriority Priority = TrafficPriority.Normal, Budget? Quota = null, bool SkipsPcLimit = false)
    {
        public static readonly ProcessBuckets BlockAll = new(Blocked: true);

        /// <summary>No limit either way: a priority with nothing else.</summary>
        public static readonly ProcessBuckets None = new();

        public TokenBucket? Download => Limit?.Rates.Download;
        public TokenBucket? Upload => Limit?.Rates.Upload;
        public TokenBucket? QuotaDownload => Quota?.Rates.Download;
        public TokenBucket? QuotaUpload => Quota?.Rates.Upload;
    }

    /// <summary>
    /// What a limit lets through each way. The processes of an app hold the same one, under one key,
    /// so together they get the limit once. Without a key it's one process's own.
    /// </summary>
    private sealed class Budget(string? key, RuleBuckets rates)
    {
        private volatile RuleBuckets _rates = rates;

        public string? Key { get; } = key;
        public RuleBuckets Rates { get => _rates; set => _rates = value; }
    }

    private sealed record RuleBuckets(TokenBucket? Download, TokenBucket? Upload)
    {
        public bool Has(long download, long upload) =>
            (Download?.RefillBytesPerSecond ?? 0) == download
            && (Upload?.RefillBytesPerSecond ?? 0) == upload;
    }

    private sealed record MachineBuckets(WholePcLimit Limit, TokenBucket? Download, TokenBucket? Upload,
        FairShare? DownloadShares, FairShare? UploadShares, TokenBucket? UnheldDownload, TokenBucket? UnheldUpload);
}
