using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.UI;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class LineFollowerTests : IDisposable
{
    private const long Set = 12_500_000;
    private const double QuietMs = 20;

    private readonly ProcessRateLimiter _limiter = new();
    private readonly TrafficMonitor _monitor;
    private readonly CancellationTokenSource _end = new();

    // A line with one queue in front of it, and one transfer that fills whatever the limit allows.
    private bool _upload;
    private bool _transferring = true;
    private bool _holding = true;
    private double _lineSpeed = Set * 1.1;
    private double _queued;
    private double _nowMs;
    private int _pings;

    public LineFollowerTests() => _monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), _limiter, sampleOnTimer: false);

    public void Dispose()
    {
        _monitor.Dispose();
        _end.Dispose();
    }

    private double AddedMs => _queued / _lineSpeed * 1000;

    private long InForce => _upload ? _limiter.PcLimit!.UploadBytesPerSecond : _limiter.PcLimit!.DownloadBytesPerSecond;

    private void Pass(double ms)
    {
        const double step = 10;
        for (double passed = 0; passed < ms; passed += step)
        {
            double sent = _transferring ? InForce * step / 1000 : 0;
            double arrived = Math.Min(_queued + sent, _lineSpeed * step / 1000);
            // No more than a second's worth fits in the queue.
            _queued = Math.Min(_queued + sent - arrived, _lineSpeed);
            // An upload counts as it leaves for the queue, and a download once it's through.
            int moved = (int)(_upload ? sent : arrived);
            _monitor.RecordInternetBytes(moved, moved, _upload);
            _nowMs += step;
        }
    }

    /// <summary>Follows the line over what <paramref name="each"/> does to it after every wait, until it returns false.</summary>
    private async Task Run(Func<double, bool> each)
    {
        var set = new WholePcLimit
        {
            DownloadBytesPerSecond = _upload ? 0 : Set,
            UploadBytesPerSecond = _upload ? Set : 0,
            FollowLine = true
        };
        _limiter.SetPcLimit(set);
        var follower = new LineFollower(_limiter, _monitor, () => _holding,
            _ =>
            {
                _pings++;
                double ms = QuietMs + AddedMs;
                Pass(ms);
                return Task.FromResult<long?>((long)Math.Round(ms));
            },
            (wait, ct) =>
            {
                Pass(wait.TotalMilliseconds);
                if (!each(_nowMs / 1000))
                    _end.Cancel();
                return ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;
            },
            () => (long)_nowMs);
        await follower.RunAsync(set, _end.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALineCutInHalf_LowersTheLimitWithin10Seconds_AndItComesBackWithTheLine(bool upload)
    {
        _upload = upload;
        const double cut = 60, back = 240, end = 330;
        double lowestBefore = Set, latest = 0;
        int late = 0, looks = 0;

        await Run(seconds =>
        {
            if (seconds < cut)
                lowestBefore = Math.Min(lowestBefore, InForce);
            else if (seconds < back)
            {
                _lineSpeed = Set * 0.55;
                if (seconds > cut + 10)
                {
                    looks++;
                    if (AddedMs >= LineFollower.LateMs)
                        late++;
                    // It stays put for half a minute before it tries whether the line got faster.
                    if (seconds < cut + 30)
                        latest = Math.Max(latest, AddedMs);
                }
            }
            else
                _lineSpeed = Set * 1.1;
            return seconds < end;
        });

        Assert.Equal(Set, lowestBefore);
        Assert.InRange(latest, 0, LineFollower.LateMs);
        // It has to go a little over now and then to find out, but not for long.
        Assert.InRange(late, 0, looks / 10);
        Assert.Equal(Set, InForce);
    }

    /// <summary>
    /// A 6 MB/s download on a line it fills, so round trips run late, with a 256 KB/s upload limit.
    /// The download's acknowledgements go up as 66-byte packets with no data, one for every
    /// <paramref name="packetsPerAck"/> full packets (1460 bytes of data, 1514 on the wire).
    /// </summary>
    [Theory]
    [InlineData(0, 2, 0)]
    [InlineData(0, 4, 160_000)]
    [InlineData(10_000_000, 2, 0)]
    public async Task ADownloadsAcknowledgements_DontLowerAnUploadLimit(long downloadLimit, int packetsPerAck, int uploadData)
    {
        const long upload = 262_144;
        var set = new WholePcLimit { DownloadBytesPerSecond = downloadLimit, UploadBytesPerSecond = upload, FollowLine = true };
        _limiter.SetPcLimit(set);
        long lowestUpload = upload;
        var follower = new LineFollower(_limiter, _monitor, () => true,
            _ => Task.FromResult<long?>((long)(_nowMs < 10_000 ? QuietMs : QuietMs + 300)),
            (wait, ct) =>
            {
                double seconds = wait.TotalMilliseconds / 1000;
                _nowMs += wait.TotalMilliseconds;
                if (_nowMs > 10_000)
                {
                    double packets = 6 * 1024 * 1024 / 1460.0 * seconds;
                    _monitor.RecordInternetBytes((int)(packets * 1514), (int)(packets * 1460), isUpload: false);
                    _monitor.RecordInternetBytes((int)(packets / packetsPerAck * 66 + uploadData * seconds * 1514 / 1460),
                        (int)(uploadData * seconds), isUpload: true);
                }
                lowestUpload = Math.Min(lowestUpload, _limiter.PcLimit!.UploadBytesPerSecond);
                if (_nowMs >= 40_000)
                    _end.Cancel();
                return ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;
            },
            () => (long)_nowMs);

        await follower.RunAsync(set, _end.Token);

        Assert.Equal(upload, lowestUpload);
        // A download that has its own limit is the one lowered.
        if (downloadLimit > 0)
            Assert.True(_limiter.PcLimit!.DownloadBytesPerSecond < downloadLimit);
    }

    [Fact]
    public void TheLimitAsSet_StaysKnownWhileALowerOneIsInForce()
    {
        // A profile check compares with it, so a lowered limit isn't taken for a new one and the
        // line isn't followed again from the start.
        var set = new WholePcLimit { DownloadBytesPerSecond = Set, FollowLine = true };
        var follower = new LineFollower(_limiter, _monitor, () => false);
        follower.Follow(set);
        _limiter.SetPcLimit(set with { DownloadBytesPerSecond = Set / 2 });

        Assert.Equal(set, follower.Set);
        Assert.NotEqual(set, _limiter.PcLimit);
        follower.Stop();
    }

    [Fact]
    public async Task ItPingsOnlyWhileItsOnAndTheEngineRuns_AndTheDialogNamesTheServerFirst()
    {
        var off = new WholePcLimit { DownloadBytesPerSecond = Set };
        var follower = new LineFollower(_limiter, _monitor, () => true,
            _ => throw new InvalidOperationException("it's off, so nothing is pinged"));
        follower.Follow(off);
        Assert.Null(follower.Status);
        Assert.Equal(off, _limiter.PcLimit);
        Assert.DoesNotContain("follow", JsonSerializer.Serialize(off, JsonSerializerOptions.Web));
        Assert.True(WholePcLimit.Parse("""{"downloadBytesPerSecond":1,"followLine":true}""", out _)!.FollowLine);

        // Paused for a minute, then a minute with the line quiet.
        _transferring = false;
        int whilePaused = 0;
        await Run(seconds =>
        {
            if (seconds <= 60)
                whilePaused = _pings;
            _holding = seconds >= 60;
            return seconds < 120;
        });
        Assert.Equal(0, whilePaused);
        Assert.InRange(_pings, 10, 13);

        WpfApp.Run(() =>
        {
            var dialog = SetLimitDialog.ForWholePc(off);
            try
            {
                Assert.False(dialog.FollowLine);
                Assert.Contains(RoundTripCheck.Server, dialog.FollowLineHint.Text);
                dialog.FollowLineBox.IsChecked = true;
                Assert.True(dialog.FollowLineChanged);
            }
            finally { dialog.Close(); }
        });
    }
}
