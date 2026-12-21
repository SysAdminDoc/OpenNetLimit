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
            _machine = null;
            return;
        }
        // A direction whose rate didn't change keeps its bucket, and with it the debt that
        // queued packets wait behind, so changing the other direction lets no burst out.
        var current = _machine;
        _machine = new MachineBuckets(limit,
            Keep(current?.Download, limit.DownloadBytesPerSecond),
            Keep(current?.Upload, limit.UploadBytesPerSecond),
            KeepShares(current?.DownloadShares, limit.DownloadBytesPerSecond),
            KeepShares(current?.UploadShares, limit.UploadBytesPerSecond));
    }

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

    public bool TryReserve(uint processId, int byteCount, bool isUpload, bool wholePc, TimeSpan maxDelay, out TimeSpan delay)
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
        if (!TryReserveShared(processId, byteCount, isUpload, maxDelay, out var sharedDelay))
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
        if (shares is not null && !shares.TryReserve(processId, byteCount, maxDelay, out shareDelay))
            return false;
        if (!shared.TryReserve(byteCount, maxDelay, out delay))
        {
            shares?.Refund(processId, byteCount);
            delay = TimeSpan.Zero;
            return false;
        }
        if (shareDelay > delay)
            delay = shareDelay;
        return true;
    }

    public void SetPriority(uint processId, TrafficPriority priority) =>
        _buckets.AddOrUpdate(processId,
            _ => ProcessBuckets.None with { Priority = priority },
            (_, current) => current.Priority == priority ? current : current with { Priority = priority });

    public TrafficPriority PriorityOf(uint processId) =>
        _buckets.TryGetValue(processId, out var buckets) ? buckets.Priority : TrafficPriority.Normal;

    public bool TryGetLimit(uint processId, out long downloadBytesPerSecond, out long uploadBytesPerSecond)
    {
        downloadBytesPerSecond = uploadBytesPerSecond = 0;
        if (!_buckets.TryGetValue(processId, out var buckets))
            return false;

        downloadBytesPerSecond = buckets.Download?.RefillBytesPerSecond ?? 0;
        uploadBytesPerSecond = buckets.Upload?.RefillBytesPerSecond ?? 0;
        return true;
    }

    public void SetLimit(uint processId, long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        long download = Math.Max(downloadBytesPerSecond, 0);
        long upload = Math.Max(uploadBytesPerSecond, 0);
        // Setting the same rate keeps the buckets; changing a rate carries any queued debt over
        // scaled to the new rate so packets already in PacketScheduler aren't overtaken.
        _buckets.AddOrUpdate(processId,
            _ => ForRates(download, upload),
            (_, current) => current.Has(download, upload) ? current
                : new ProcessBuckets(
                    Keep(current.Download, download),
                    Keep(current.Upload, upload),
                    Blocked: false,
                    Priority: current.Priority,
                    QuotaDownload: current.QuotaDownload,
                    QuotaUpload: current.QuotaUpload));
    }

    private ProcessBuckets ForRates(long download, long upload) => new(
        download > 0 ? new TokenBucket(download, _clockMs) : null,
        upload > 0 ? new TokenBucket(upload, _clockMs) : null);

    public void Block(uint processId)
    {
        _buckets.AddOrUpdate(processId,
            _ => ProcessBuckets.BlockAll,
            (_, current) => ProcessBuckets.BlockAll with { Priority = current.Priority });
    }

    public bool IsBlocked(uint processId)
    {
        return _buckets.TryGetValue(processId, out var buckets) && buckets.Blocked;
    }

    public void RemoveLimit(uint processId)
    {
        _buckets.TryRemove(processId, out _);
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
        var machine = _machine;
        foreach (var processId in _buckets.Keys)
        {
            if (!_buckets.TryRemove(processId, out _))
                continue;
            machine?.DownloadShares?.Remove(processId);
            machine?.UploadShares?.Remove(processId);
        }
        _ruleBuckets.Clear();
    }

    public void SetRuleLimit(Guid ruleId, long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        long download = Math.Max(downloadBytesPerSecond, 0);
        long upload = Math.Max(uploadBytesPerSecond, 0);
        if (download == 0 && upload == 0)
        {
            _ruleBuckets.TryRemove(ruleId, out _);
            return;
        }
        _ruleBuckets.AddOrUpdate(ruleId,
            _ => new RuleBuckets(
                download > 0 ? new TokenBucket(download, _clockMs) : null,
                upload > 0 ? new TokenBucket(upload, _clockMs) : null),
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
                _ruleBuckets.TryRemove(existingId, out _);
        }
    }

    public void SetQuotaThrottle(uint processId, long bytesPerSecond)
    {
        long rate = Math.Max(bytesPerSecond, 0);
        if (rate == 0)
        {
            while (_buckets.TryGetValue(processId, out var current))
            {
                if (current.QuotaDownload is null && current.QuotaUpload is null)
                    break;
                if (_buckets.TryUpdate(processId, current with { QuotaDownload = null, QuotaUpload = null }, current))
                    break;
            }
            return;
        }
        _buckets.AddOrUpdate(processId,
            _ => ProcessBuckets.None with
            {
                QuotaDownload = new TokenBucket(rate, _clockMs),
                QuotaUpload = new TokenBucket(rate, _clockMs)
            },
            (_, current) => current.HasQuota(rate) ? current
                : current with
                {
                    QuotaDownload = Keep(current.QuotaDownload, rate),
                    QuotaUpload = Keep(current.QuotaUpload, rate)
                });
    }

    public bool HasQuotaThrottle(uint processId) =>
        _buckets.TryGetValue(processId, out var pb)
        && (pb.QuotaDownload is not null || pb.QuotaUpload is not null);

    public bool HasRuleRateLimit(Guid ruleId, bool isUpload) =>
        _ruleBuckets.TryGetValue(ruleId, out var rb)
        && (isUpload ? rb.Upload is not null : rb.Download is not null);

    public bool TryReserveRule(Guid ruleId, uint processId, int byteCount, bool isUpload, bool wholePc,
        TimeSpan maxDelay, out TimeSpan delay)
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
        if (!TryReserveShared(processId, byteCount, isUpload, maxDelay, out var sharedDelay))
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
            && (buckets.Download is not null || buckets.Upload is not null);
    }

    private sealed record ProcessBuckets(TokenBucket? Download, TokenBucket? Upload, bool Blocked = false,
        TrafficPriority Priority = TrafficPriority.Normal,
        TokenBucket? QuotaDownload = null, TokenBucket? QuotaUpload = null)
    {
        public static readonly ProcessBuckets BlockAll = new(null, null, Blocked: true);

        /// <summary>No limit either way: a priority with nothing else.</summary>
        public static readonly ProcessBuckets None = new(null, null);

        public bool Has(long download, long upload) =>
            !Blocked
            && (Download?.RefillBytesPerSecond ?? 0) == download
            && (Upload?.RefillBytesPerSecond ?? 0) == upload;

        public bool HasQuota(long rate) =>
            (QuotaDownload?.RefillBytesPerSecond ?? 0) == rate
            && (QuotaUpload?.RefillBytesPerSecond ?? 0) == rate;
    }

    private sealed record RuleBuckets(TokenBucket? Download, TokenBucket? Upload)
    {
        public bool Has(long download, long upload) =>
            (Download?.RefillBytesPerSecond ?? 0) == download
            && (Upload?.RefillBytesPerSecond ?? 0) == upload;
    }

    private sealed record MachineBuckets(WholePcLimit Limit, TokenBucket? Download, TokenBucket? Upload,
        FairShare? DownloadShares, FairShare? UploadShares);
}
