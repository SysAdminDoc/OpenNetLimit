using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.RateLimiting;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Notices a limit that isn't holding, from the speeds the traffic monitor samples. What shares a
/// limit is added up first, since it's the sum the limit holds. Not safe for two threads at once.
/// </summary>
internal sealed class LimitWatch
{
    /// <summary>How far past its limit an app has to be, in every sample.</summary>
    internal const double OverBy = 1.25;

    /// <summary>For how long. A limit that goes this long without being over has recovered.</summary>
    internal const double LastsSeconds = 10;

    private static readonly RuleDirection[] Ways = [RuleDirection.Download, RuleDirection.Upload];

    private readonly Dictionary<(long Share, RuleDirection Way), Track> _tracks = [];

    /// <summary>A process with a limit on it, 0 for a direction that has none.</summary>
    /// <param name="Share">The same number for every process that shares the limit.</param>
    internal readonly record struct Limited(ProcessTrafficInfo Info, long Share, long Download, long Upload, BandwidthRule? Rule)
    {
        public long LimitOf(RuleDirection way) => way == RuleDirection.Upload ? Upload : Download;

        public long SpeedOf(RuleDirection way) =>
            way == RuleDirection.Upload ? Info.CurrentUploadBytesPerSecond : Info.CurrentDownloadBytesPerSecond;
    }

    /// <summary>
    /// Takes one sample of every limited process, and writes on each whether its limit is being
    /// passed. Returns the limits that just turned out not to hold, each with the process that
    /// moved the most.
    /// </summary>
    /// <param name="seconds">How long the sample was.</param>
    public IReadOnlyList<(LimitOverrun Overrun, uint ProcessId)> Sample(IReadOnlyList<Limited> processes, double seconds, DateTime utcNow)
    {
        List<(LimitOverrun, uint)> found = [];
        var seen = new HashSet<(long, RuleDirection)>();
        foreach (var share in processes.GroupBy(p => p.Share))
        {
            var together = share.ToList();
            foreach (var way in Ways)
            {
                long limit = together[0].LimitOf(way);
                var rule = together[0].Rule;
                long speed = together.Sum(p => p.SpeedOf(way));
                bool over = false;
                // Processes that share a limit but show different ones are in the middle of a change.
                if (limit > 0 && together.TrueForAll(p => p.LimitOf(way) == limit && p.Rule?.Id == rule?.Id))
                {
                    var key = (share.Key, way);
                    seen.Add(key);
                    // The sample a limit changed in has traffic from before the change.
                    if (!_tracks.TryGetValue(key, out var track) || track.Limit != limit || track.RuleId != rule?.Id)
                        _tracks[key] = new Track(limit, rule?.Id);
                    else
                        over = track.Add(speed, seconds);
                    if (over && !track!.Recorded)
                    {
                        track.Recorded = true;
                        found.Add((new LimitOverrun
                        {
                            Time = utcNow,
                            ProcessName = together[0].Info.ProcessName,
                            RuleId = rule?.Id,
                            RuleName = rule?.Name,
                            Direction = way,
                            LimitBytesPerSecond = limit,
                            MeasuredBytesPerSecond = track.AverageSpeed
                        }, together.MaxBy(p => p.SpeedOf(way)).Info.ProcessId));
                    }
                }
                foreach (var process in together)
                {
                    if (way == RuleDirection.Upload)
                        process.Info.UploadOverLimitBytesPerSecond = over ? speed : null;
                    else
                        process.Info.DownloadOverLimitBytesPerSecond = over ? speed : null;
                }
            }
        }
        foreach (var gone in _tracks.Keys.Where(key => !seen.Contains(key)).ToList())
            _tracks.Remove(gone);
        return found;
    }

    /// <summary>One limit, one way, for as long as it stays the same.</summary>
    private sealed class Track(long limit, Guid? ruleId)
    {
        /// <summary>
        /// The most a limit that holds can count ahead of its rate: a full bucket, what then waits
        /// its turn (packets count when they join the queue), and one 64 KB packet a full bucket
        /// lets go whole. A slow limit can look well over for 10 seconds on that alone.
        /// </summary>
        private readonly double _headStart = new TokenBucket(limit).CapacityBytes
            + limit * PacketScheduler.MaxDelay.TotalSeconds + ushort.MaxValue;

        private double _overSeconds;
        private double _overBytes;
        private double _withinSeconds;

        public long Limit { get; } = limit;
        public Guid? RuleId { get; } = ruleId;

        /// <summary>It has been recorded since the limit last held.</summary>
        public bool Recorded { get; set; }

        /// <summary>The average since it went over.</summary>
        public long AverageSpeed => (long)Math.Round(_overBytes / _overSeconds);

        /// <summary>Adds a sample. True while the limit has been passed for long enough to say so.</summary>
        public bool Add(long bytesPerSecond, double seconds)
        {
            if (bytesPerSecond <= Limit * OverBy)
            {
                _overSeconds = _overBytes = 0;
                _withinSeconds += seconds;
                if (_withinSeconds >= LastsSeconds)
                    Recorded = false;
                return false;
            }
            _withinSeconds = 0;
            _overSeconds += seconds;
            _overBytes += bytesPerSecond * seconds;
            return _overSeconds >= LastsSeconds && _overBytes > Limit * _overSeconds + _headStart;
        }
    }
}
