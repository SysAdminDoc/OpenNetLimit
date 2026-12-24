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
        _db.PurgeOlderThan(1);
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
            _db.PurgeOlderThan(30);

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
                    INSERT INTO traffic_hourly VALUES ('chrome', @oldHour, 700, 70), ('chrome', @hour, 300, 30);
                    INSERT INTO traffic_daily VALUES ('chrome', @oldDay, 700, 70);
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

    private void WriteHours(params (string Name, string Hour, long Received, long Sent)[] rows)
    {
        using var raw = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        raw.Open();
        foreach (var (name, hour, received, sent) in rows)
        {
            using var insert = raw.CreateCommand();
            insert.CommandText = "INSERT INTO traffic_hourly VALUES (@name, @hour, @received, @sent);";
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
