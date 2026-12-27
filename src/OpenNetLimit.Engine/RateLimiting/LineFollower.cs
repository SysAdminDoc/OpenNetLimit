using System.Diagnostics;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.RateLimiting;

/// <summary>
/// Puts the whole-PC limit in force. One set to follow the line is lowered while round trips take
/// longer than they do on the quiet line, which means the line is slower than the limit and data
/// waits in front of it, and raised again after, never past what the user set. It pings
/// <see cref="RoundTripCheck.Server"/> for that, and only for a limit that follows the line.
/// </summary>
/// <param name="holding">Whether the engine holds traffic now. While it's paused nothing is pinged.</param>
/// <param name="ping">One round trip in milliseconds, or null when nothing came back.</param>
/// <param name="delay">Waits between two looks. Tests move their clock instead.</param>
/// <param name="tickMs">Milliseconds on a monotonic clock.</param>
public sealed class LineFollower(
    IRateLimiter limiter,
    ITrafficMonitor monitor,
    Func<bool> holding,
    Func<CancellationToken, Task<long?>>? ping = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<long>? tickMs = null)
{
    /// <summary>How much longer than on the quiet line a round trip may take.</summary>
    internal const double LateMs = 30;

    /// <summary>From here on one round trip is enough to act on, and the limit drops further.</summary>
    private const double VeryLateMs = 100;

    /// <summary>What a ping that got no answer on a busy line counts as.</summary>
    private const double LostMs = 1000;

    /// <summary>
    /// After this many in a row without an answer the server can't be reached, which says nothing
    /// about the line, and the limit goes back up.
    /// </summary>
    private const int MostLost = 3;

    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMilliseconds(500);
    private const long BetweenQuietPingsMs = 5000;

    private readonly Func<CancellationToken, Task<long?>> _ping = ping
        ?? (ct => RoundTripCheck.PingServerAsync(TimeSpan.FromMilliseconds(LostMs), ct));
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Func<long> _tickMs = tickMs ?? (() => Environment.TickCount64);
    private readonly object _lock = new();
    private CancellationTokenSource? _run;
    private WholePcLimit? _set;

    /// <summary>
    /// The limit last given to <see cref="Follow"/>, as it was set. While the line is followed, the
    /// one in force can be lower, so compare a new limit with this one before following it again.
    /// </summary>
    public WholePcLimit? Set
    {
        get
        {
            lock (_lock)
                return _set;
        }
    }

    /// <summary>What it pings and the limit it has in force now, or null when it isn't following the line.</summary>
    public LineFollowing? Status
    {
        get
        {
            lock (_lock)
            {
                return _run is null || limiter.PcLimit is not { } now ? null
                    : new LineFollowing(RoundTripCheck.Server, now.DownloadBytesPerSecond, now.UploadBytesPerSecond);
            }
        }
    }

    /// <summary>Puts <paramref name="limit"/> in force in place of the last one, and follows the line if it says to.</summary>
    public void Follow(WholePcLimit limit)
    {
        lock (_lock)
        {
            Stop();
            _set = limit;
            limiter.SetPcLimit(limit);
            if (!limit.FollowLine || limit.IsOff)
                return;
            _run = new CancellationTokenSource();
            var token = _run.Token;
            _ = Task.Run(() => RunAsync(limit, token), CancellationToken.None);
        }
    }

    /// <summary>Sends no more pings. The limit stays as it is.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _run?.Cancel();
            _run = null;
        }
    }

    internal async Task RunAsync(WholePcLimit set, CancellationToken ct)
    {
        try
        {
            await FollowLineAsync(set, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"The whole-PC limit stopped following the line: {ex}");
            Apply(set, ct);
        }
    }

    private async Task FollowLineAsync(WholePcLimit set, CancellationToken ct)
    {
        var down = new Direction(set.DownloadBytesPerSecond);
        var up = new Direction(set.UploadBytesPerSecond);
        double? quietMs = null;
        double before = 0;
        int lost = 0;
        long pinged = _tickMs() - BetweenQuietPingsMs;
        long looked = _tickMs();
        var moved = monitor.InternetBytesMoved;
        var data = monitor.InternetDataMoved;
        while (true)
        {
            await _delay(BetweenLooks, ct);
            long now = _tickMs();
            var total = monitor.InternetBytesMoved;
            var totalData = monitor.InternetDataMoved;
            double seconds = Math.Max(1, now - looked) / 1000.0;
            down.Speed = (total.Received - moved.Received) / seconds;
            up.Speed = (total.Sent - moved.Sent) / seconds;
            down.Data = (totalData.Received - data.Received) / seconds;
            up.Data = (totalData.Sent - data.Sent) / seconds;
            (looked, moved, data) = (now, total, totalData);

            bool busy = down.IsBusy || up.IsBusy;
            if (!holding() || (!busy && now - pinged < BetweenQuietPingsMs))
                continue;
            pinged = now;
            var answer = await _ping(ct);
            lost = answer is null ? lost + 1 : 0;
            if (answer is { } ms)
            {
                // A busy line's round trips say little about the quiet one, unless the limit is
                // as low as it goes and they still take longer: then that's how the line is now.
                double share = !busy ? 1.0 / 8 : down.IsLowest || up.IsLowest ? 1.0 / 32 : 1.0 / 1000;
                quietMs = quietMs is { } quiet && ms > quiet ? quiet + (ms - quiet) * share : ms;
            }
            if (quietMs is not { } usual)
                continue;

            double added = (answer ?? (busy && lost <= MostLost ? usual + LostMs : usual)) - usual;
            if (added <= LateMs)
            {
                down.Raise(now);
                up.Raise(now);
            }
            // One round trip a little late is chance, and data that's draining fast needs no more help.
            else if ((before > LateMs || added > VeryLateMs) && !(before > LateMs && added <= before * 0.7))
            {
                double factor = added > VeryLateMs ? 0.7 : 0.9;
                // Both looked at first: lowering one changes how much of its limit it uses.
                var (lowerDown, lowerUp) = (down.Fills(up), up.Fills(down));
                if (lowerDown)
                    down.Lower(factor, now);
                if (lowerUp)
                    up.Lower(factor, now);
            }
            before = added;
            Apply(set with { DownloadBytesPerSecond = down.Limit, UploadBytesPerSecond = up.Limit }, ct);
        }
    }

    /// <summary>Puts a limit in force, unless the user set another since.</summary>
    private void Apply(WholePcLimit limit, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!ct.IsCancellationRequested && limiter.PcLimit != limit)
                limiter.SetPcLimit(limit);
        }
    }

    /// <summary>One way of the line, in bytes a second. One the user set no limit for is never touched.</summary>
    private sealed class Direction(long set)
    {
        /// <summary>How long a speed that was too much for the line is remembered.</summary>
        private const long TooFastMs = 30_000;

        private readonly double _lowest = set / 5.0;
        private double _limit = set;
        private double _tooFast;
        private long _tooFastAt;

        /// <summary>Bytes on the wire, headers and acknowledgements included, which is what the limit counts.</summary>
        public double Speed { get; set; }

        /// <summary>The data alone. A download's acknowledgements go the other way and carry none.</summary>
        public double Data { get; set; }

        public long Limit => (long)Math.Ceiling(_limit);

        public bool IsBusy => set > 0 && Speed >= _limit / 16;

        /// <summary>Whether it was lowered as far as it goes, a fifth of what the user set.</summary>
        public bool IsLowest => set > 0 && _limit <= _lowest;

        /// <summary>
        /// Whether it's busy with more than the replies to what <paramref name="other"/> moves. The
        /// data decides, since a fast download's acknowledgements alone can take half an upload
        /// limit. While the other way has no limit and carries most of the data, that's what fills
        /// the line, and lowering this one would only starve what it carries.
        /// </summary>
        public bool Fills(Direction other) => IsBusy && !(other.IsUnlimited && other.Data > Data)
            && (Data >= other.Data / 10 || Data >= _limit / 2);

        private bool IsUnlimited => set <= 0;

        /// <summary>
        /// Lowers it from the speed it really ran at, which on a download is what the line could
        /// carry, however far above that the limit was.
        /// </summary>
        public void Lower(double factor, long now)
        {
            _tooFast = Math.Clamp(Speed, _limit / 2, _limit);
            _tooFastAt = now;
            _limit = Math.Max(_tooFast * factor, _lowest);
        }

        /// <summary>
        /// Raises it while it's what holds the traffic back: quickly to just under the speed that
        /// was too much, then after a while slowly past it, to see whether the line got faster.
        /// </summary>
        public void Raise(long now)
        {
            if (_limit >= set || Speed < _limit * 0.75)
                return;
            _limit = now - _tooFastAt < TooFastMs
                ? Math.Max(_limit, Math.Min(_limit * 1.05, _tooFast * 0.95))
                : _limit * 1.02;
            _limit = Math.Min(_limit, set);
        }
    }
}
