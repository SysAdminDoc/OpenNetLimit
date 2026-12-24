using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>What the runner does with the traffic history. Its loops are covered in <see cref="EngineWorkerTests"/>.</summary>
public sealed class PeriodicMaintenanceRunnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"onl-maintenance-{Guid.NewGuid():N}");
    private readonly QueuedUsage _monitor = new();
    private readonly ControlPlaneState _controlPlane = new();
    private readonly RecordingLogger _log = new();
    private readonly List<PeriodicMaintenanceRunner> _started = [];

    private string DbPath => Path.Combine(_dir, "traffic.db");

    [Fact]
    public void AWriteThatFailsOnce_GoesInWithTheNextOne()
    {
        var runner = Start();
        int calls = 0;
        runner.WriteUsage = (db, intervals) =>
        {
            if (++calls == 1)
                throw new SqliteException("database is locked", 5);
            db.RecordUsage(intervals);
        };

        _monitor.Next(Now, ("steam", 1000, 100), ("chrome", 50, 5));
        runner.RecordStats();
        var whileFailing = _controlPlane.HistoryProblem;
        _monitor.Next(Now, ("steam", 2000, 200));
        runner.RecordStats();
        _monitor.Next(Now, ("steam", 4000, 400));
        runner.RecordStats();

        // Every interval once: the first late, and none of them again with the third write.
        var stats = _controlPlane.StatsProvider!;
        Assert.Equal((7000, 700), Total(stats.GetHourlyStats("steam", 2)));
        Assert.Equal((7000, 700), Total(stats.GetDailyStats("steam", 1)));
        Assert.Equal((50, 5), Total(stats.GetHourlyStats("chrome", 2)));
        Assert.Contains("database is locked", whileFailing);
        Assert.Null(_controlPlane.HistoryProblem);
    }

    [Fact]
    public void AWriteThatFailsForHours_PutsEachHourWhereItsTrafficMoved()
    {
        var runner = Start();
        bool broken = true;
        runner.WriteUsage = (db, intervals) =>
        {
            if (broken)
                throw new SqliteException("database or disk is full", 13);
            db.RecordUsage(intervals);
        };

        for (int hoursAgo = 30; hoursAgo >= 1; hoursAgo--)
        {
            _monitor.Next(Now.AddHours(-hoursAgo), ("steam", 1000 + hoursAgo, 10), ("Steam", 1, 1));
            runner.RecordStats();
            _monitor.Next(Now.AddHours(-hoursAgo), ("steam", 1000, 10));
            runner.RecordStats();
        }
        Assert.Empty(_controlPlane.StatsProvider!.GetHourlyStats(null, 48));
        broken = false;
        _monitor.Next(Now, ("steam", 7, 7));
        runner.RecordStats();

        var hourly = _controlPlane.StatsProvider!.GetHourlyStats("steam", 48).ToDictionary(e => e.Period);
        Assert.Equal(31, hourly.Count);
        for (int hoursAgo = 30; hoursAgo >= 1; hoursAgo--)
        {
            var hour = hourly[Now.AddHours(-hoursAgo).ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture)];
            Assert.Equal((2000 + hoursAgo + 1, 21), (hour.BytesReceived, hour.BytesSent));
        }
        foreach (var day in _controlPlane.StatsProvider!.GetDailyStats("steam", 3))
            Assert.Equal(hourly.Values.Where(h => h.Period.StartsWith(day.Period, StringComparison.Ordinal)).Sum(h => h.BytesReceived), day.BytesReceived);

        // Sixty failures and one recovery are two lines, not sixty.
        Assert.Single(_log.Lines, line => line.Level == LogLevel.Warning);
        Assert.Single(_log.Lines, line => line.Text.Contains("saved again", StringComparison.Ordinal));
    }

    [Fact]
    public void AWriteThatFailsForever_KeepsASetAmountAndSaysOnceWhatIsLost()
    {
        var unsaved = new UnsavedHistory(maxRows: 100);
        var runner = Start(unsaved);
        runner.WriteUsage = (_, _) => throw new SqliteException("database or disk is full", 13);
        var start = Now.AddHours(-500);
        int most = 0;

        for (int hour = 0; hour < 500; hour++)
        {
            _monitor.Next(start.AddHours(hour), [.. Enumerable.Range(0, 10).Select(app => ($"app{app}", 100L, 10L))]);
            runner.RecordStats();
            most = Math.Max(most, unsaved.Rows);
        }

        Assert.Equal(100, most);
        // The newest ten hours are the ones kept.
        Assert.Equal(start.AddHours(490), unsaved.ByHour().First().Timestamp);
        Assert.Equal(start.AddHours(499), unsaved.ByHour().Last().Timestamp);
        var problem = _controlPlane.GetDiagnostics().HistoryProblem;
        Assert.Contains("database or disk is full", problem);
        Assert.Contains(start.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture), problem);
        Assert.Contains(start.AddHours(490).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture), problem);
        // One line when it started failing and one when the first hour went.
        Assert.Equal(2, _log.Lines.Count(line => line.Level >= LogLevel.Warning));
        Assert.Single(_log.Lines, line => line.Text.Contains("oldest hours are lost", StringComparison.Ordinal));
    }

    [Fact]
    public void HoursThatWereDropped_StayInTheStatusAfterItWorksAgain()
    {
        var unsaved = new UnsavedHistory(maxRows: 2);
        var runner = Start(unsaved);
        bool broken = true;
        runner.WriteUsage = (db, intervals) =>
        {
            if (broken)
                throw new SqliteException("database or disk is full", 13);
            db.RecordUsage(intervals);
        };
        for (int hoursAgo = 4; hoursAgo >= 1; hoursAgo--)
        {
            _monitor.Next(Now.AddHours(-hoursAgo), ("steam", 1000, 0));
            runner.RecordStats();
        }
        broken = false;
        _monitor.Next(Now, ("steam", 1, 0));
        runner.RecordStats();

        var problem = _controlPlane.HistoryProblem;
        Assert.StartsWith("Some traffic from", problem);
        Assert.Contains(Now.AddHours(-4).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture), problem);
        Assert.Contains(Now.AddHours(-2).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture), problem);
        Assert.DoesNotContain("full", problem);
        Assert.Equal((2001, 0), Total(_controlPlane.StatsProvider!.GetHourlyStats("steam", 6)));
        Assert.Equal(0, unsaved.Rows);
    }

    [Fact]
    public void AnHourWithMoreAppsThanFit_KeepsTheOnesItHas()
    {
        var unsaved = new UnsavedHistory(maxRows: 3);
        unsaved.Add(Usage(Now, ("a", 1, 0), ("b", 1, 0), ("c", 1, 0), ("d", 1, 0)));
        unsaved.Add(Usage(Now, ("a", 1, 0), ("idle", 0, 0)));

        Assert.Equal(3, unsaved.Rows);
        var kept = Assert.Single(unsaved.ByHour());
        Assert.Equal(["a", "b", "c"], kept.Processes.Select(p => p.ProcessName).Order());
        Assert.Equal(4, kept.TotalBytesReceived);
        Assert.Equal((Now, Now), unsaved.DroppedHours);
    }

    [Fact]
    public void AWriteThatStopsHalfway_IsCountedOnce()
    {
        var runner = Start();
        // The hourly rows and chrome's daily one are written by the time steam's daily one fails.
        Sql("CREATE TRIGGER halfway BEFORE INSERT ON traffic_daily WHEN NEW.process_name = 'steam' BEGIN SELECT RAISE(ABORT, 'halfway'); END;");
        _monitor.Next(Now, ("chrome", 300, 30), ("steam", 1000, 100));
        runner.RecordStats();
        var whileFailing = _controlPlane.HistoryProblem;
        Assert.Empty(_controlPlane.StatsProvider!.GetHourlyStats(null, 2));

        Sql("DROP TRIGGER halfway;");
        _monitor.Next(Now, ("chrome", 1, 1));
        runner.RecordStats();

        Assert.Contains("halfway", whileFailing);
        var stats = _controlPlane.StatsProvider!;
        Assert.Equal((301, 31), Total(stats.GetHourlyStats("chrome", 2)));
        Assert.Equal((301, 31), Total(stats.GetDailyStats("chrome", 1)));
        Assert.Equal((1000, 100), Total(stats.GetHourlyStats("steam", 2)));
        Assert.Equal((1000, 100), Total(stats.GetDailyStats("steam", 1)));
    }

    [Fact]
    public void AWriteTheDiskTurnsDownAtItsVeryEnd_DoesNotStopTheNextOne()
    {
        // A full disk shows at the commit, when SQLite appends to the -wal file, and SQLite ends
        // the transaction by itself then. Locking the bytes it's about to write does the same.
        var runner = Start();
        _monitor.Next(Now, ("steam", 1000, 100));
        runner.RecordStats();
        using (var wal = new FileStream(DbPath + "-wal", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            wal.Lock(wal.Length, 1 << 20);
            _monitor.Next(Now, ("steam", 2000, 200));
            runner.RecordStats();
            // SQLite's own reason, and not that there was nothing left to roll back.
            Assert.Contains("disk I/O error", _controlPlane.HistoryProblem);
            wal.Unlock(wal.Length, 1 << 20);
        }

        _monitor.Next(Now, ("steam", 4000, 400));
        runner.RecordStats();

        Assert.Null(_controlPlane.HistoryProblem);
        Assert.Equal((7000, 700), Total(_controlPlane.StatsProvider!.GetHourlyStats("steam", 2)));
        Assert.Equal((7000, 700), Total(_controlPlane.StatsProvider!.GetDailyStats("steam", 1)));
    }

    [Fact]
    public async Task TrafficStillUnsavedAtTheStop_GoesInWithTheLastWrite()
    {
        var runner = Start();
        bool broken = true;
        runner.WriteUsage = (db, intervals) =>
        {
            if (broken)
                throw new SqliteException("database is locked", 5);
            db.RecordUsage(intervals);
        };
        _monitor.Next(Now, ("steam", 1000, 100));
        runner.RecordStats();
        broken = false;
        _monitor.Next(Now, ("steam", 1, 1));

        await runner.StopAsync();
        runner.FlushAndDisposeStatsDb();

        using var saved = new TrafficStatsDb(DbPath);
        Assert.Equal((1001, 101), Total(saved.GetHourlyStats("steam", 2)));
    }

    [Fact]
    public void ADatabaseThatWontOpen_ShowsInTheStatus()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(DbPath, "this isn't a database, and it's long enough for SQLite to see that at once");

        Start();

        Assert.Null(_controlPlane.StatsProvider);
        Assert.Contains("traffic.db wouldn't open", _controlPlane.GetDiagnostics().HistoryProblem);
    }

    /// <summary>The start of this hour, so a test that runs over an hour's end still counts in one.</summary>
    private static readonly DateTime Now = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc);

    private static (long, long) Total(List<TrafficStatEntry> entries) =>
        (entries.Sum(e => e.BytesReceived), entries.Sum(e => e.BytesSent));

    private static TrafficUsageDelta Usage(DateTime at, params (string Name, long Received, long Sent)[] apps) => new()
    {
        Timestamp = at,
        Processes = [.. apps.Select((app, i) => new ProcessUsageDelta((uint)(i + 1), app.Name, app.Received, app.Sent))]
    };

    private PeriodicMaintenanceRunner Start(UnsavedHistory? unsaved = null)
    {
        var runner = new PeriodicMaintenanceRunner(_monitor, new FlowTracker(), new BandwidthAlertTracker(_monitor), _controlPlane,
            DbPath, () => null, () => null, _ => { },
            new DriverBlockWatch(_log, _ => Task.FromResult<IReadOnlyList<DriverBlockEvent>>([]), () => DbPath), _log, unsaved: unsaved);
        _started.Add(runner);
        runner.Start();
        return runner;
    }

    private void Sql(string sql)
    {
        using var raw = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        raw.Open();
        using var command = raw.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        foreach (var runner in _started)
        {
            runner.StopAsync().GetAwaiter().GetResult();
            runner.FlushAndDisposeStatsDb();
        }
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Hands out the usage a test queued, and nothing when the runner's own timer asks.</summary>
    private sealed class QueuedUsage : ITrafficMonitor
    {
        private readonly Queue<TrafficUsageDelta> _next = new();

        public void Next(DateTime at, params (string Name, long Received, long Sent)[] apps)
        {
            lock (_next)
                _next.Enqueue(Usage(at, apps));
        }

        public TrafficUsageDelta TakeUsage()
        {
            lock (_next)
                return _next.TryDequeue(out var usage) ? usage : new TrafficUsageDelta();
        }

        public void RecordBytes(uint processId, string processName, int byteCount, bool isUpload, string? processPath = null,
            DateTime? namedAt = null, long? namedAtTickMs = null)
        {
        }

        public ProcessTrafficInfo? GetProcessInfo(uint processId) => null;
        public IReadOnlyList<ProcessTrafficInfo> GetAllProcesses() => [];
        public TrafficSnapshot TakeSnapshot() => new();
        public event Action<TrafficSnapshot>? OnSnapshot { add { } remove { } }
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel, string)> _lines = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
                _lines.Add((logLevel, formatter(state, exception)));
        }
    }
}
