using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

public class TrafficStatsDbTests : IDisposable
{
    private readonly string _dbPath;
    private readonly TrafficStatsDb _db;

    public TrafficStatsDbTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        _db = new TrafficStatsDb(_dbPath);
    }

    [Fact]
    public void DisposedDb_ReturnsEmptyAndIgnoresWritesWithoutThrowing()
    {
        _db.RecordUsage(Usage(("chrome", 1000, 500)));
        _db.Dispose();

        Assert.Empty(_db.GetHourlyStats("chrome", 1));
        Assert.Empty(_db.GetDailyStats("chrome", 1));
        Assert.Empty(_db.GetTopProcesses(days: 1));
        _db.RecordUsage(Usage(("chrome", 100, 100)));
        _db.PurgeOlderThan(HistoryRetention.Default);
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    public void Dates_AreGregorian_WhateverCalendarThePcUses(string culture)
    {
        // The service runs in the PC's own format, and the app reads these dates in a fixed one.
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            _db.RecordUsage(Usage(("chrome", 1000, 500)));
            _db.PurgeOlderThan(new HistoryRetention { HourlyDays = 30 });

            var hour = Assert.Single(_db.GetHourlyStats("chrome", 1)).Period;
            var day = Assert.Single(_db.GetDailyStats("chrome", 1)).Period;
            Assert.InRange(DateTime.UtcNow - DateTime.ParseExact(hour, "yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture),
                TimeSpan.Zero, TimeSpan.FromHours(2));
            Assert.InRange(DateTime.UtcNow - DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeSpan.Zero, TimeSpan.FromDays(2));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("en-US")]
    // A year of 2569 would put every cutoff after every date, and take the whole history.
    [InlineData("th-TH")]
    public void Purge_TakesHoursAndDaysAtTheirOwnAge(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            WithDbAt(new DateTime(2026, 12, 24, 10, 30, 0, DateTimeKind.Utc), (db, path) =>
            {
                db.RecordUsage([
                    At("2026-11-24T10:00", "steam"), // 30 days and half an hour ago: the hour the limit falls in
                    At("2026-11-24T09:59", "steam"), // the hour before it
                    At("2026-09-25T00:00", "steam"), // 90 days ago: the day the limit falls in
                    At("2026-09-24T23:59", "steam"), // the day before it
                    At("2026-12-24T10:29", "steam")]);

                db.PurgeOlderThan(new HistoryRetention { HourlyDays = 30, DailyDays = 90 });

                Assert.Equal(["2026-11-24T10", "2026-12-24T10"], Periods(path, "traffic_hourly", "hour_utc"));
                Assert.Equal(["2026-09-25", "2026-11-24", "2026-12-24"], Periods(path, "traffic_daily", "date_utc"));
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Purge_LeavesDailyTotalsThatAreKeptForGood()
    {
        WithDbAt(new DateTime(2036, 12, 24, 10, 30, 0, DateTimeKind.Utc), (db, path) =>
        {
            db.RecordUsage([At("2026-12-24T10:00", "steam"), At("2035-12-24T10:00", "steam"), At("2035-12-25T10:00", "steam")]);

            db.PurgeOlderThan(HistoryRetention.Longest);

            Assert.Equal(["2035-12-25T10"], Periods(path, "traffic_hourly", "hour_utc"));
            Assert.Equal(["2026-12-24", "2035-12-24", "2035-12-25"], Periods(path, "traffic_daily", "date_utc"));
        });
    }

    /// <summary>
    /// Nettle 1.2.0 (December 2026) fixed totals that shrank once the rows behind them were pruned.
    /// Here what the monitor writes about once a minute goes into the hour and the day as it's
    /// written, so taking old hours away leaves every day's total and the kept hours as they were.
    /// </summary>
    [Fact]
    public void HourAndDayTotals_StayTheSame_WhenOlderRowsArePruned()
    {
        WithDbAt(new DateTime(2026, 12, 24, 10, 30, 0, DateTimeKind.Utc), (db, _) =>
        {
            db.RecordUsage([
                .. Enumerable.Range(0, 180).Select(m => At($"2026-10-01T{8 + m / 60:00}:{m % 60:00}", "steam")),
                .. Enumerable.Range(0, 30).Select(m => At($"2026-12-24T10:{m:00}", "steam"))]);
            List<(string, long, long)> Days() =>
                [.. db.GetDailyStats("steam", 90).Select(day => (day.Period, day.BytesReceived, day.BytesSent))];
            List<(string, long, long)> Hours() =>
                [.. db.GetHourlyStats("steam", 24).Select(hour => (hour.Period, hour.BytesReceived, hour.BytesSent))];
            var days = Days();
            var hours = Hours();

            db.PurgeOlderThan(new HistoryRetention { HourlyDays = 30, DailyDays = 90 });

            Assert.Equal(new[] { ("2026-10-01", 180_000L, 18_000L), ("2026-12-24", 30_000L, 3_000L) }, days);
            Assert.Equal(new[] { ("2026-12-24T10", 30_000L, 3_000L) }, hours);
            Assert.Equal(days, Days());
            Assert.Equal(hours, Hours());
        });
    }

    [Fact]
    public void AYearOfDailyTotals_For200Apps_StaysUnder50MB()
    {
        var now = new DateTime(2026, 12, 24, 10, 30, 0, DateTimeKind.Utc);
        long size = 0;
        WithDbAt(now, (db, path) =>
        {
            db.RecordUsage([.. Enumerable.Range(0, 366).Select(daysAgo => new TrafficUsageDelta
            {
                Timestamp = now.AddDays(-daysAgo),
                Processes = [.. Enumerable.Range(0, 200).Select(app =>
                    new ProcessUsageDelta((uint)app, $"SomeCompany.Product.Helper{app}", 5_000_000_000 + app, 400_000_000 + app))]
            })]);
            db.PurgeOlderThan(new HistoryRetention { HourlyDays = 30, DailyDays = 365 });

            Assert.Equal(366, db.GetDailyStats(null, 365).Count);
            Assert.Equal(200, db.GetTopProcesses(365, 1000).Count);
            db.Dispose();
            size = new FileInfo(path).Length;
        });

        Assert.InRange(size, 1024 * 1024, 50 * 1024 * 1024);
    }

    private static TrafficUsageDelta At(string utc, string app) => new()
    {
        Timestamp = DateTime.ParseExact(utc, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
        Processes = [new ProcessUsageDelta(1, app, 1000, 100)]
    };

    /// <summary>Runs <paramref name="test"/> on a new database that takes <paramref name="utcNow"/> for the time.</summary>
    private static void WithDbAt(DateTime utcNow, Action<TrafficStatsDb, string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        try
        {
            using var db = new TrafficStatsDb(path, () => utcNow);
            test(db, path);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(path + suffix); } catch (IOException) { }
        }
    }

    private static List<string> Periods(string path, string table, string column)
    {
        using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
        raw.Open();
        using var read = raw.CreateCommand();
        read.CommandText = $"SELECT DISTINCT {column} FROM {table} ORDER BY {column};";
        using var rows = read.ExecuteReader();
        var periods = new List<string>();
        while (rows.Read())
            periods.Add(rows.GetString(0));
        return periods;
    }

    [Fact]
    public void HistoryFromBeforeTheSplit_StillShows_AndCountsAsNeitherInternetNorLocal()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        var now = new DateTime(2026, 12, 24, 10, 30, 0, DateTimeKind.Utc);
        try
        {
            // The tables as versions before the split made them.
            using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                raw.Open();
                using var create = raw.CreateCommand();
                create.CommandText = """
                    CREATE TABLE traffic_hourly (process_name TEXT NOT NULL, hour_utc TEXT NOT NULL,
                        bytes_received INTEGER NOT NULL DEFAULT 0, bytes_sent INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (process_name, hour_utc));
                    CREATE TABLE traffic_daily (process_name TEXT NOT NULL, date_utc TEXT NOT NULL,
                        bytes_received INTEGER NOT NULL DEFAULT 0, bytes_sent INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (process_name, date_utc));
                    INSERT INTO traffic_hourly VALUES ('robocopy', '2026-12-24T09', 700, 70);
                    INSERT INTO traffic_daily VALUES ('robocopy', '2026-12-24', 700, 70);
                    """;
                create.ExecuteNonQuery();
            }
            using (new TrafficStatsDb(path, () => now)) { }
            using var db = new TrafficStatsDb(path, () => now);
            db.RecordUsage(new TrafficUsageDelta { Timestamp = now, Processes = [new ProcessUsageDelta(1, "robocopy", 1000, 100, 900, 50)] });

            var hours = db.GetHourlyStats("robocopy", 5);
            Assert.Equal([(700, null, null), (1000, 100, 900)],
                hours.Select(h => (h.BytesReceived, h.InternetBytesReceived, h.LocalBytesReceived)));
            // The day of the update holds both, so none of it is split.
            var day = Assert.Single(db.GetDailyStats("robocopy", 1));
            Assert.Equal((1700, null, null), (day.BytesReceived, day.InternetBytesReceived, day.LocalBytesReceived));
            var top = Assert.Single(db.GetTopProcesses(days: 1));
            Assert.Equal((1700, 170, 100, 50, 900, 50), (top.TotalBytesReceived, top.TotalBytesSent,
                top.InternetBytesReceived, top.InternetBytesSent, top.LocalBytesReceived, top.LocalBytesSent));

            Assert.Equal(150, db.GetUsageSince(now, _ => true, TrafficScope.Internet));
            Assert.Null(db.GetUsageSince(now.AddHours(-1), _ => true, TrafficScope.Internet));
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                File.Delete(file);
        }
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    public void HistorySavedInThePcsOwnCalendar_MovesToItsRealDate(string culture)
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        var then = DateTime.UtcNow.AddHours(-3);
        var local = new CultureInfo(culture);
        try
        {
            using (new TrafficStatsDb(path)) { }
            using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                raw.Open();
                using var insert = raw.CreateCommand();
                insert.CommandText = """
                    INSERT INTO traffic_hourly (process_name, hour_utc, bytes_received, bytes_sent)
                    VALUES ('chrome', @oldHour, 700, 70), ('chrome', @hour, 300, 30);
                    INSERT INTO traffic_daily (process_name, date_utc, bytes_received, bytes_sent) VALUES ('chrome', @oldDay, 700, 70);
                    """;
                insert.Parameters.AddWithValue("@oldHour", then.ToString("yyyy-MM-dd'T'HH", local));
                insert.Parameters.AddWithValue("@hour", then.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("@oldDay", then.ToString("yyyy-MM-dd", local));
                insert.ExecuteNonQuery();
            }

            using var db = new TrafficStatsDb(path);

            var hour = Assert.Single(db.GetHourlyStats("chrome", 5));
            Assert.Equal(then.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture), hour.Period);
            Assert.Equal((1000, 100), (hour.BytesReceived, hour.BytesSent));
            Assert.Equal(then.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Assert.Single(db.GetDailyStats("chrome", 2)).Period);
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                File.Delete(file);
        }
    }

    [Theory]
    [InlineData("0.5", 0.5)]
    [InlineData("0,5", 0.5)]
    [InlineData("1.5", 1.5)]
    [InlineData("500", 168)]
    [InlineData("soon", 12)]
    [InlineData(null, 12)]
    public void CacheHours_ReadTheSameOnAGermanPc(string? value, double hours)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            Assert.Equal(TimeSpan.FromHours(hours), OpenNetLimit.Core.EnvHelper.CacheHours(value, 12));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void RecordUsage_StoresHourlyData()
    {
        _db.RecordUsage(Usage(("chrome", 1000, 500)));

        var stats = _db.GetHourlyStats("chrome", 1);
        Assert.Single(stats);
        Assert.Equal(1000, stats[0].BytesReceived);
        Assert.Equal(500, stats[0].BytesSent);
    }

    [Fact]
    public void RecordUsage_AccumulatesBytes()
    {
        _db.RecordUsage(Usage(("chrome", 1000, 500)));
        _db.RecordUsage(Usage(("chrome", 2000, 1000)));

        var stats = _db.GetHourlyStats("chrome", 1);
        Assert.Single(stats);
        Assert.Equal(3000, stats[0].BytesReceived);
        Assert.Equal(1500, stats[0].BytesSent);
    }

    [Fact]
    public void RecordUsage_StoresDailyData()
    {
        _db.RecordUsage(Usage(("firefox", 5000, 3000)));

        var stats = _db.GetDailyStats("firefox", 1);
        Assert.Single(stats);
        Assert.Equal(5000, stats[0].BytesReceived);
    }

    [Fact]
    public void GetHourlyStats_AllProcesses_AggregatesCorrectly()
    {
        _db.RecordUsage(Usage(("chrome", 1000, 500)));
        _db.RecordUsage(Usage(("firefox", 2000, 1000)));

        var stats = _db.GetHourlyStats(null, 1);
        Assert.Single(stats);
        Assert.Equal(3000, stats[0].BytesReceived);
    }

    [Fact]
    public void WhatWentThroughAVpn_IsInTheTotalOfAllAppsOnce_AndInEachAppsRowInFull()
    {
        var usage = new TrafficUsageDelta
        {
            Processes =
            [
                new ProcessUsageDelta(1, "chrome", 1000, 100, RepeatedBytesReceived: 1000, RepeatedBytesSent: 100),
                new ProcessUsageDelta(2, "vpn", 1050, 105),
                new ProcessUsageDelta(3, "robocopy", 40, 4, LocalBytesReceived: 40, LocalBytesSent: 4)
            ]
        };
        _db.RecordUsage(usage);
        _db.RecordUsage(usage);

        foreach (var all in new[] { Assert.Single(_db.GetHourlyStats(null, 1)), Assert.Single(_db.GetDailyStats(null, 1)) })
        {
            Assert.Equal((2180, 218), (all.BytesReceived, all.BytesSent));
            Assert.Equal((2100, 210, 80, 8),
                (all.InternetBytesReceived, all.InternetBytesSent, all.LocalBytesReceived, all.LocalBytesSent));
        }
        Assert.Equal([("vpn", 2100), ("chrome", 2000), ("robocopy", 80)],
            _db.GetTopProcesses(days: 1).Select(app => (app.ProcessName, app.TotalBytesReceived)));
        Assert.Equal(2000, Assert.Single(_db.GetHourlyStats("chrome", 1)).BytesReceived);
    }

    [Fact]
    public void GetTopProcesses_OrdersByTotalBytes()
    {
        _db.RecordUsage(Usage(("chrome", 100, 50)));
        _db.RecordUsage(Usage(("firefox", 5000, 3000)));

        var top = _db.GetTopProcesses(days: 1);
        Assert.Equal(2, top.Count);
        Assert.Equal("firefox", top[0].ProcessName);
    }

    [Fact]
    public void SkipsZeroTrafficProcesses()
    {
        _db.RecordUsage(Usage(("idle", 0, 0)));
        var stats = _db.GetHourlyStats("idle", 1);
        Assert.Empty(stats);
    }

    [Fact]
    public void Stats_FindAnAppWhateverCaseItsNameIsIn()
    {
        _db.RecordUsage(Usage(("Steam", 1000, 500)));
        _db.RecordUsage(Usage(("steam", 2000, 1000)));
        _db.RecordUsage(Usage(("chrome", 100, 50)));

        var hour = Assert.Single(_db.GetHourlyStats("STEAM", 1));
        Assert.Equal(3000, hour.BytesReceived);
        Assert.Equal(1500, hour.BytesSent);

        var day = Assert.Single(_db.GetDailyStats("steam", 1));
        Assert.Equal(3000, day.BytesReceived);
        Assert.Equal(1500, day.BytesSent);

        var top = _db.GetTopProcesses(days: 1);
        Assert.Equal(2, top.Count);
        Assert.Equal("steam", top[0].ProcessName, ignoreCase: true);
        Assert.Equal(3000, top[0].TotalBytesReceived);
        Assert.Equal(1500, top[0].TotalBytesSent);
    }

    [Fact]
    public void Stats_ForOneApp_LeaveOtherAppsOut()
    {
        _db.RecordUsage(Usage(("Steam", 1000, 500)));
        _db.RecordUsage(Usage(("steamwebhelper", 7000, 7000)));

        Assert.Equal(1000, Assert.Single(_db.GetHourlyStats("steam", 1)).BytesReceived);
        Assert.Equal(1000, Assert.Single(_db.GetDailyStats("steam", 1)).BytesReceived);
        Assert.Empty(_db.GetHourlyStats("stea", 1));
    }

    [Fact]
    public void RecordUsage_StoresRawByteDeltasDirectly()
    {
        var delta = new TrafficUsageDelta
        {
            Processes =
            [
                new ProcessUsageDelta(10, "firefox", 4096, 1024),
                new ProcessUsageDelta(11, "idle", 0, 0)
            ],
            TotalBytesReceived = 4096,
            TotalBytesSent = 1024
        };

        _db.RecordUsage(delta);

        var hourly = Assert.Single(_db.GetHourlyStats("firefox", 1));
        Assert.Equal(4096, hourly.BytesReceived);
        Assert.Equal(1024, hourly.BytesSent);
        Assert.Empty(_db.GetHourlyStats("idle", 1));
    }

    [Fact]
    public void Dispose_LetsGoOfTheFile_AndASecondDisposeIsHarmless()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        var db = new TrafficStatsDb(path);
        db.RecordUsage(Usage(("chrome", 1000, 500)));

        db.Dispose();
        db.Dispose();
        bool walLeft = File.Exists(path + "-wal");
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            try { File.Delete(file); } catch (IOException) { }

        // Out of the pool, so traffic.db really closes, and closing the last connection
        // checkpoints the WAL into it and deletes it. A pooled connection kept it open.
        Assert.False(walLeft);
    }

    [Theory]
    [InlineData(0L, "0 B/s", "0 B")]
    [InlineData(512L, "512 B/s", "512 B")]
    [InlineData(1024L, "1.0 KB/s", "1.0 KB")]
    [InlineData(1024L * 1024, "1.0 MB/s", "1.0 MB")]
    [InlineData(1024L * 1024 * 1024, "1.00 GB/s", "1.00 GB")]
    public void ByteFormatting_FormatsRatesAndTotalsConsistently(long bytes, string expectedRate, string expectedBytes)
    {
        Assert.Equal(expectedRate, OpenNetLimit.Core.ByteFormatting.FormatRate(bytes));
        Assert.Equal(expectedBytes, OpenNetLimit.Core.ByteFormatting.FormatBytes(bytes));
    }

    [Fact]
    public void GetUsageSince_AddsUpTheHoursFromThenOn_ForTheProgramsAsked()
    {
        var since = new DateTime(2026, 12, 15, 5, 0, 0, DateTimeKind.Utc);
        WriteHours(("chrome", "2026-12-15T04", 1, 1), ("chrome", "2026-12-15T05", 100, 10), ("Chrome", "2026-12-20T23", 200, 20),
            ("steam", "2026-12-16T00", 4000, 400));

        Assert.Equal(330, _db.GetUsageSince(since, name => name.Equals("chrome", StringComparison.OrdinalIgnoreCase)));
        // An hour that's half over at that time counts whole: some of it may be from before.
        Assert.Equal(330, _db.GetUsageSince(since.AddMinutes(30), name => name.Equals("chrome", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(4730, _db.GetUsageSince(since, _ => true));
        Assert.Equal(0, _db.GetUsageSince(since, _ => false));
    }

    [Fact]
    public void GetUsageSince_SaysItCantTell_WhenTheHistoryStartsLater()
    {
        var since = new DateTime(2026, 12, 15, 5, 0, 0, DateTimeKind.Utc);
        Assert.Null(_db.GetUsageSince(since, _ => true));

        WriteHours(("chrome", "2026-12-15T06", 100, 10));
        Assert.Null(_db.GetUsageSince(since, _ => true));

        _db.Dispose();
        Assert.Null(_db.GetUsageSince(since, _ => true));
    }

    [Fact]
    public void AHistoryRead_DoesntWaitForAWriteThatWaitsOnAnotherProgram_AndTheWriteStillLands()
    {
        _db.RecordUsage(Usage(("chrome", 1000, 500)));
        using var other = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        other.Open();
        using (var hold = other.CreateCommand())
        {
            hold.CommandText = "BEGIN IMMEDIATE;";
            hold.ExecuteNonQuery();
        }
        Exception? failed = null;
        using var writing = new ManualResetEventSlim();
        var writer = new Thread(() =>
        {
            writing.Set();
            try
            {
                _db.RecordUsage(Usage(("chrome", 100, 100)));
            }
            catch (Exception ex)
            {
                failed = ex;
            }
        });
        writer.Start();
        writing.Wait();
        // Into its wait for the other program, with the history's write lock held.
        Thread.Sleep(300);

        var watch = Stopwatch.StartNew();
        Assert.Equal(1000, Assert.Single(_db.GetHourlyStats("chrome", 1)).BytesReceived);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"The read took {watch.Elapsed}.");

        using (var release = other.CreateCommand())
        {
            release.CommandText = "ROLLBACK;";
            release.ExecuteNonQuery();
        }
        writer.Join();
        Assert.Null(failed);
        Assert.Equal(1100, Assert.Single(_db.GetHourlyStats("chrome", 1)).BytesReceived);
    }

    private void WriteHours(params (string Name, string Hour, long Received, long Sent)[] rows)
    {
        using var raw = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        raw.Open();
        foreach (var (name, hour, received, sent) in rows)
        {
            using var insert = raw.CreateCommand();
            insert.CommandText = "INSERT INTO traffic_hourly (process_name, hour_utc, bytes_received, bytes_sent) VALUES (@name, @hour, @received, @sent);";
            insert.Parameters.AddWithValue("@name", name);
            insert.Parameters.AddWithValue("@hour", hour);
            insert.Parameters.AddWithValue("@received", received);
            insert.Parameters.AddWithValue("@sent", sent);
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>A usage record, as the history writer takes it: each app's name with the bytes it received and sent.</summary>
    internal static TrafficUsageDelta Usage(params (string Name, long Received, long Sent)[] apps) => new()
    {
        Processes = [.. apps.Select((app, i) => new ProcessUsageDelta((uint)(i + 1), app.Name, app.Received, app.Sent))],
        TotalBytesReceived = apps.Sum(app => app.Received),
        TotalBytesSent = apps.Sum(app => app.Sent)
    };

    public void Dispose()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { }
        try { File.Delete(_dbPath + "-wal"); } catch { }
        try { File.Delete(_dbPath + "-shm"); } catch { }
    }
}
