using System.Globalization;
using Microsoft.Data.Sqlite;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

public sealed class TrafficStatsDb : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _dbLock = new();

    /// <summary>
    /// History reads have a connection and a lock of their own. A write can wait 5 seconds for
    /// another program that holds the file, and a read waiting behind it hung the History tab and
    /// <c>onl history</c>. In WAL mode a read doesn't wait for a write.
    /// </summary>
    private readonly SqliteConnection _reader;
    private readonly object _readLock = new();

    /// <summary>What a history read says when another program has the file locked even for reading.</summary>
    internal const string LockedMessage =
        "Another program has the traffic history locked, so it can't be read right now. Try again in a moment.";

    private readonly Func<DateTime> _utcNow;
    private bool _disposed;
    private const string NameCollation = "APP_NAME";

    private static string HourKey(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture);
    private static string DayKey(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public TrafficStatsDb(string dbPath, Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        var dir = Path.GetDirectoryName(dbPath);
        if (dir is not null)
            Directory.CreateDirectory(dir);

        _connection = new SqliteConnection($"Data Source={dbPath}");
        try
        {
            _connection.Open();
            // Windows names apps case-insensitively, so "Steam" and "steam" are one app. The
            // collation lives on the connection only; the file stays readable by any sqlite tool.
            _connection.CreateCollation(NameCollation, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            InitializeSchema();
            RewriteLocalCalendarDates();
            _reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            _reader.Open();
            _reader.CreateCollation(NameCollation, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            using var wait = _reader.CreateCommand();
            // Short, so a read answers within a second either way.
            wait.CommandText = "PRAGMA busy_timeout=750;";
            wait.ExecuteNonQuery();
        }
        catch
        {
            // Or the file stays open, and nobody can replace it before the next try.
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Versions up to 1.2.0 wrote dates in the PC's own calendar, so on a Thai Windows 2026 was
    /// saved as 2569, which no chart could place and no purge would ever reach. Puts those rows
    /// under their real date. Does nothing where every row has one.
    /// </summary>
    private void RewriteLocalCalendarDates()
    {
        using var transaction = _connection.BeginTransaction();
        foreach (var (table, column) in new[] { ("traffic_hourly", "hour_utc"), ("traffic_daily", "date_utc") })
        {
            var keys = new List<string>();
            using (var find = _connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = $"SELECT DISTINCT {column} FROM {table} WHERE {column} < '2000' OR {column} >= '2200';";
                using var reader = find.ExecuteReader();
                while (reader.Read())
                    keys.Add(reader.GetString(0));
            }

            foreach (var key in keys)
            {
                if (FromLocalCalendar(key) is not { } time)
                    continue;
                using var move = _connection.CreateCommand();
                move.Transaction = transaction;
                move.CommandText = $"""
                    INSERT INTO {table} (process_name, {column}, bytes_received, bytes_sent, local_received, local_sent)
                    SELECT process_name, @new, bytes_received, bytes_sent, local_received, local_sent FROM {table} WHERE {column} = @old
                    ON CONFLICT(process_name, {column}) DO UPDATE SET
                        bytes_received = bytes_received + excluded.bytes_received,
                        bytes_sent = bytes_sent + excluded.bytes_sent,
                        local_received = local_received + excluded.local_received,
                        local_sent = local_sent + excluded.local_sent;
                    DELETE FROM {table} WHERE {column} = @old;
                    """;
                move.Parameters.AddWithValue("@new", key.Contains('T') ? HourKey(time) : DayKey(time));
                move.Parameters.AddWithValue("@old", key);
                move.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    /// <summary>
    /// The calendars Windows formats dates in by default somewhere, besides the Gregorian one. A
    /// date read in the wrong one lands decades off, so only one reading falls in this app's lifetime.
    /// </summary>
    private static DateTime? FromLocalCalendar(string key)
    {
        var parts = key.Split('-', 'T');
        if (parts.Length < 3 || !parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            return null;
        var numbers = parts.Select(part => int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
        foreach (var calendar in new Calendar[] { new ThaiBuddhistCalendar(), new PersianCalendar(), new UmAlQuraCalendar(), new HijriCalendar() })
        {
            try
            {
                var time = calendar.ToDateTime(numbers[0], numbers[1], numbers[2], numbers.Length > 3 ? numbers[3] : 0, 0, 0, 0);
                if (time.Year >= 2025 && time <= DateTime.UtcNow.AddDays(2))
                    return time;
            }
            catch (ArgumentOutOfRangeException)
            {
                // Not a date in this calendar.
            }
        }
        return null;
    }

    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS traffic_hourly (
                process_name TEXT NOT NULL,
                hour_utc TEXT NOT NULL,
                bytes_received INTEGER NOT NULL DEFAULT 0,
                bytes_sent INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (process_name, hour_utc)
            );
            CREATE TABLE IF NOT EXISTS traffic_daily (
                process_name TEXT NOT NULL,
                date_utc TEXT NOT NULL,
                bytes_received INTEGER NOT NULL DEFAULT 0,
                bytes_sent INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (process_name, date_utc)
            );
            CREATE TABLE IF NOT EXISTS line_speed_daily (
                date_utc TEXT NOT NULL PRIMARY KEY,
                highest_received INTEGER NOT NULL DEFAULT 0,
                highest_sent INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_hourly_hour ON traffic_hourly(hour_utc);
            CREATE INDEX IF NOT EXISTS idx_daily_date ON traffic_daily(date_utc);
            """;
        cmd.ExecuteNonQuery();
        AddMissingColumns();

        using var walCmd = _connection.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        walCmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The local network's part of each row. It's NULL in a row an older version wrote, which was
    /// never split, and stays NULL when more is added to that row: the hour and the day of the
    /// update aren't split either. The repeated part counts for the PC in another app's row, a
    /// VPN's own, so the total of all apps leaves it out. An older version counted those bytes in both.
    /// </summary>
    private void AddMissingColumns()
    {
        using var transaction = _connection.BeginTransaction();
        foreach (var table in new[] { "traffic_hourly", "traffic_daily" })
        {
            foreach (var (column, type) in new[]
            {
                ("local_received", "INTEGER"), ("local_sent", "INTEGER"),
                ("repeated_received", "INTEGER NOT NULL DEFAULT 0"), ("repeated_sent", "INTEGER NOT NULL DEFAULT 0")
            })
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}');";
                if (cmd.ExecuteScalar() is 1L)
                    continue;
                cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type};";
                cmd.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    /// <summary>
    /// What a period moved, and how much of it was internet and local traffic. SUM leaves out the
    /// rows that aren't split, and is NULL when none of them is.
    /// </summary>
    private const string SumColumns = """
        SUM(bytes_received),
        SUM(bytes_sent),
        SUM(bytes_received - local_received),
        SUM(bytes_sent - local_sent),
        SUM(local_received),
        SUM(local_sent)
        """;

    /// <summary><see cref="SumColumns"/> for all apps together, where what went through a VPN counts once.</summary>
    private const string PcSumColumns = """
        SUM(bytes_received - repeated_received),
        SUM(bytes_sent - repeated_sent),
        SUM(bytes_received - repeated_received - local_received),
        SUM(bytes_sent - repeated_sent - local_sent),
        SUM(local_received),
        SUM(local_sent)
        """;

    private static long? NullableInt64(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetInt64(column);

    public void RecordUsage(TrafficUsageDelta usage) => RecordUsage([usage]);

    /// <summary>
    /// Writes intervals in one transaction, so either all of them are in the history or none is,
    /// and one that failed can be sent again whole. Each counts in the UTC hour and day of its own
    /// <see cref="TrafficUsageDelta.Timestamp"/>, however late it's written.
    /// </summary>
    public void RecordUsage(IReadOnlyList<TrafficUsageDelta> intervals)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return;
            using var transaction = _connection.BeginTransaction();
            try
            {
                using var hourlyCmd = _connection.CreateCommand();
                hourlyCmd.Transaction = transaction;
                hourlyCmd.CommandText = """
                    INSERT INTO traffic_hourly (process_name, hour_utc, bytes_received, bytes_sent, local_received, local_sent,
                        repeated_received, repeated_sent)
                    VALUES (@name, @hour, @recv, @sent, @localRecv, @localSent, @repeatRecv, @repeatSent)
                    ON CONFLICT(process_name, hour_utc) DO UPDATE SET
                        bytes_received = bytes_received + @recv,
                        bytes_sent = bytes_sent + @sent,
                        local_received = local_received + @localRecv,
                        local_sent = local_sent + @localSent,
                        repeated_received = repeated_received + @repeatRecv,
                        repeated_sent = repeated_sent + @repeatSent;
                    """;
                var hName = hourlyCmd.Parameters.Add("@name", SqliteType.Text);
                var hHour = hourlyCmd.Parameters.Add("@hour", SqliteType.Text);
                var hRecv = hourlyCmd.Parameters.Add("@recv", SqliteType.Integer);
                var hSent = hourlyCmd.Parameters.Add("@sent", SqliteType.Integer);
                var hLocalRecv = hourlyCmd.Parameters.Add("@localRecv", SqliteType.Integer);
                var hLocalSent = hourlyCmd.Parameters.Add("@localSent", SqliteType.Integer);
                var hRepeatRecv = hourlyCmd.Parameters.Add("@repeatRecv", SqliteType.Integer);
                var hRepeatSent = hourlyCmd.Parameters.Add("@repeatSent", SqliteType.Integer);

                using var dailyCmd = _connection.CreateCommand();
                dailyCmd.Transaction = transaction;
                dailyCmd.CommandText = """
                    INSERT INTO traffic_daily (process_name, date_utc, bytes_received, bytes_sent, local_received, local_sent,
                        repeated_received, repeated_sent)
                    VALUES (@name, @date, @recv, @sent, @localRecv, @localSent, @repeatRecv, @repeatSent)
                    ON CONFLICT(process_name, date_utc) DO UPDATE SET
                        bytes_received = bytes_received + @recv,
                        bytes_sent = bytes_sent + @sent,
                        local_received = local_received + @localRecv,
                        local_sent = local_sent + @localSent,
                        repeated_received = repeated_received + @repeatRecv,
                        repeated_sent = repeated_sent + @repeatSent;
                    """;
                var dName = dailyCmd.Parameters.Add("@name", SqliteType.Text);
                var dDate = dailyCmd.Parameters.Add("@date", SqliteType.Text);
                var dRecv = dailyCmd.Parameters.Add("@recv", SqliteType.Integer);
                var dSent = dailyCmd.Parameters.Add("@sent", SqliteType.Integer);
                var dLocalRecv = dailyCmd.Parameters.Add("@localRecv", SqliteType.Integer);
                var dLocalSent = dailyCmd.Parameters.Add("@localSent", SqliteType.Integer);
                var dRepeatRecv = dailyCmd.Parameters.Add("@repeatRecv", SqliteType.Integer);
                var dRepeatSent = dailyCmd.Parameters.Add("@repeatSent", SqliteType.Integer);

                foreach (var usage in intervals)
                {
                    RecordLineSpeed(usage, transaction);
                    hHour.Value = HourKey(usage.Timestamp);
                    dDate.Value = DayKey(usage.Timestamp);
                    foreach (var proc in usage.Processes)
                    {
                        if (proc.BytesReceived == 0 && proc.BytesSent == 0)
                            continue;

                        hName.Value = proc.ProcessName;
                        hRecv.Value = proc.BytesReceived;
                        hSent.Value = proc.BytesSent;
                        hLocalRecv.Value = proc.LocalBytesReceived;
                        hLocalSent.Value = proc.LocalBytesSent;
                        hRepeatRecv.Value = proc.RepeatedBytesReceived;
                        hRepeatSent.Value = proc.RepeatedBytesSent;
                        hourlyCmd.ExecuteNonQuery();

                        dName.Value = proc.ProcessName;
                        dRecv.Value = proc.BytesReceived;
                        dSent.Value = proc.BytesSent;
                        dLocalRecv.Value = proc.LocalBytesReceived;
                        dLocalSent.Value = proc.LocalBytesSent;
                        dRepeatRecv.Value = proc.RepeatedBytesReceived;
                        dRepeatSent.Value = proc.RepeatedBytesSent;
                        dailyCmd.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    /// <summary>Keeps each day's highest line speed. It says nothing about which program ran.</summary>
    private void RecordLineSpeed(TrafficUsageDelta usage, SqliteTransaction transaction)
    {
        if (usage.LineDownloadBytesPerSecond <= 0 && usage.LineUploadBytesPerSecond <= 0)
            return;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO line_speed_daily (date_utc, highest_received, highest_sent)
            VALUES (@date, @recv, @sent)
            ON CONFLICT(date_utc) DO UPDATE SET
                highest_received = MAX(highest_received, @recv),
                highest_sent = MAX(highest_sent, @sent);
            """;
        cmd.Parameters.AddWithValue("@date", DayKey(usage.Timestamp));
        cmd.Parameters.AddWithValue("@recv", usage.LineDownloadBytesPerSecond);
        cmd.Parameters.AddWithValue("@sent", usage.LineUploadBytesPerSecond);
        cmd.ExecuteNonQuery();
    }

    /// <summary>A whole-PC limit from the highest speeds in the history.</summary>
    public PcLimitSuggestion SuggestPcLimit() => Read(new PcLimitSuggestion(), cmd =>
    {
        cmd.CommandText = "SELECT COALESCE(MAX(highest_received), 0), COALESCE(MAX(highest_sent), 0) FROM line_speed_daily";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new PcLimitSuggestion
        {
            HighestDownloadBytesPerSecond = reader.GetInt64(0),
            HighestUploadBytesPerSecond = reader.GetInt64(1)
        };
    });

    /// <summary>
    /// Runs a history read on the read connection. <paramref name="closed"/> is the answer once
    /// the history is closed. A file another program has locked even for reading throws
    /// <see cref="InvalidOperationException"/> with <see cref="LockedMessage"/> within a second.
    /// </summary>
    private T Read<T>(T closed, Func<SqliteCommand, T> read)
    {
        lock (_readLock)
        {
            if (_disposed)
                return closed;
            using var cmd = _reader.CreateCommand();
            try
            {
                return read(cmd);
            }
            // SQLITE_BUSY and SQLITE_LOCKED.
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                throw new InvalidOperationException(LockedMessage, ex);
            }
        }
    }

    public List<TrafficStatEntry> GetHourlyStats(string? processName, int hours = 24)
    {
        return Read<List<TrafficStatEntry>>([], cmd =>
        {
            var since = HourKey(_utcNow().AddHours(-hours));

            if (processName is not null)
            {
                cmd.CommandText = $"""
                    SELECT MIN(process_name) as process_name, hour_utc, {SumColumns}
                    FROM traffic_hourly
                    WHERE process_name = @name COLLATE APP_NAME AND hour_utc >= @since
                    GROUP BY hour_utc
                    ORDER BY hour_utc;
                    """;
                cmd.Parameters.AddWithValue("@name", processName);
            }
            else
            {
                cmd.CommandText = $"""
                    SELECT 'ALL' as process_name, hour_utc, {PcSumColumns}
                    FROM traffic_hourly
                    WHERE hour_utc >= @since
                    GROUP BY hour_utc
                    ORDER BY hour_utc;
                    """;
            }
            cmd.Parameters.AddWithValue("@since", since);

            return ExecuteStatQuery(cmd);
        });
    }

    /// <summary>
    /// Bytes both ways since <paramref name="sinceUtc"/> for the programs <paramref name="counts"/>
    /// takes by name, from the start of that hour, and only in the hours <paramref name="countsHour"/>
    /// takes by their start in UTC when it's given. Null when the history doesn't go back that far,
    /// or when only <paramref name="scope"/>'s side of the network counts and some of it isn't split.
    /// </summary>
    public long? GetUsageSince(DateTime sinceUtc, Func<string, bool> counts, TrafficScope scope = TrafficScope.All,
        Func<DateTime, bool>? countsHour = null)
    {
        return Read<long?>(null, cmd =>
        {
            var since = HourKey(sinceUtc);
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM traffic_hourly WHERE hour_utc <= @since);";
            cmd.Parameters.AddWithValue("@since", since);
            if (cmd.ExecuteScalar() is not 1L)
                return null;

            var bytes = scope switch
            {
                TrafficScope.Internet => "bytes_received + bytes_sent - local_received - local_sent",
                TrafficScope.Local => "local_received + local_sent",
                _ => "bytes_received + bytes_sent"
            };
            // One row per program and hour, so each hour can be asked about.
            cmd.CommandText = $"""
                SELECT process_name, hour_utc, {bytes}
                FROM traffic_hourly
                WHERE hour_utc >= @since;
                """;
            using var reader = cmd.ExecuteReader();
            long total = 0;
            while (reader.Read())
            {
                if (!counts(reader.GetString(0)) || countsHour?.Invoke(DateTime.ParseExact(reader.GetString(1),
                        "yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)) == false)
                    continue;
                if (reader.IsDBNull(2))
                    return null;
                total += reader.GetInt64(2);
            }
            return total;
        });
    }

    public List<TrafficStatEntry> GetDailyStats(string? processName, int days = 30)
    {
        return Read<List<TrafficStatEntry>>([], cmd =>
        {
            var since = DayKey(_utcNow().AddDays(-days));

            if (processName is not null)
            {
                cmd.CommandText = $"""
                    SELECT MIN(process_name) as process_name, date_utc as period, {SumColumns}
                    FROM traffic_daily
                    WHERE process_name = @name COLLATE APP_NAME AND date_utc >= @since
                    GROUP BY date_utc
                    ORDER BY date_utc;
                    """;
                cmd.Parameters.AddWithValue("@name", processName);
            }
            else
            {
                cmd.CommandText = $"""
                    SELECT 'ALL' as process_name, date_utc as period, {PcSumColumns}
                    FROM traffic_daily
                    WHERE date_utc >= @since
                    GROUP BY date_utc
                    ORDER BY date_utc;
                    """;
            }
            cmd.Parameters.AddWithValue("@since", since);

            return ExecuteStatQuery(cmd);
        });
    }

    public List<ProcessTotalEntry> GetTopProcesses(int days = 7, int limit = 20)
    {
        return Read<List<ProcessTotalEntry>>([], cmd =>
        {
            if (days == 1)
            {
                // Keep 24h top-apps aligned with GetHourlyStats (last 24 UTC hours, not 2 calendar days).
                var sinceHour = HourKey(_utcNow().AddHours(-24));
                cmd.CommandText = $"""
                    SELECT MIN(process_name) as process_name, {SumColumns}
                    FROM traffic_hourly
                    WHERE hour_utc >= @since
                    GROUP BY process_name COLLATE APP_NAME
                    ORDER BY SUM(bytes_received) + SUM(bytes_sent) DESC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@since", sinceHour);
            }
            else
            {
                var since = DayKey(_utcNow().AddDays(-days));
                cmd.CommandText = $"""
                    SELECT MIN(process_name) as process_name, {SumColumns}
                    FROM traffic_daily
                    WHERE date_utc >= @since
                    GROUP BY process_name COLLATE APP_NAME
                    ORDER BY SUM(bytes_received) + SUM(bytes_sent) DESC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@since", since);
            }
            cmd.Parameters.AddWithValue("@limit", limit);

            var results = new List<ProcessTotalEntry>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new ProcessTotalEntry
                {
                    ProcessName = reader.GetString(0),
                    TotalBytesReceived = reader.GetInt64(1),
                    TotalBytesSent = reader.GetInt64(2),
                    InternetBytesReceived = NullableInt64(reader, 3),
                    InternetBytesSent = NullableInt64(reader, 4),
                    LocalBytesReceived = NullableInt64(reader, 5),
                    LocalBytesSent = NullableInt64(reader, 6)
                });
            }
            return results;
        });
    }

    /// <summary>
    /// Removes the hours and the days that started longer ago than <paramref name="keep"/> says.
    /// The hour and the day the limit falls in stay whole.
    /// </summary>
    public void PurgeOlderThan(HistoryRetention keep)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return;
            var now = _utcNow();
            var hourCutoff = HourKey(now.AddDays(-keep.HourlyDays));

            using var transaction = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM traffic_hourly WHERE hour_utc < @hourCutoff";
                cmd.Parameters.AddWithValue("@hourCutoff", hourCutoff);
                cmd.ExecuteNonQuery();

                if (keep.DailyDays != HistoryRetention.Keep)
                {
                    using var cmd2 = _connection.CreateCommand();
                    cmd2.Transaction = transaction;
                    cmd2.CommandText = """
                        DELETE FROM traffic_daily WHERE date_utc < @dateCutoff;
                        DELETE FROM line_speed_daily WHERE date_utc < @dateCutoff;
                        """;
                    cmd2.Parameters.AddWithValue("@dateCutoff", DayKey(now.AddDays(-keep.DailyDays)));
                    cmd2.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }

            using var checkpoint = _connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
    }

    private static List<TrafficStatEntry> ExecuteStatQuery(SqliteCommand cmd)
    {
        var results = new List<TrafficStatEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new TrafficStatEntry
            {
                ProcessName = reader.GetString(0),
                Period = reader.GetString(1),
                BytesReceived = reader.GetInt64(2),
                BytesSent = reader.GetInt64(3),
                InternetBytesReceived = NullableInt64(reader, 4),
                InternetBytesSent = NullableInt64(reader, 5),
                LocalBytesReceived = NullableInt64(reader, 6),
                LocalBytesSent = NullableInt64(reader, 7)
            });
        }
        return results;
    }

    public void Dispose()
    {
        // Under both locks, so a write or a history read still running finishes before the connections go.
        lock (_dbLock)
        lock (_readLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _reader?.Dispose();
            // Out of the pool, so closing it closes traffic.db for real, which checkpoints the WAL.
            SqliteConnection.ClearPool(_connection);
            _connection.Dispose();
        }
    }
}

/// <summary>
/// How a total splits. All four are null when none of it is split, because an older version
/// counted it. When some of it is, they cover that part, and the rest of the total is in none.
/// </summary>
public abstract class TrafficSplit
{
    public long? InternetBytesReceived { get; set; }
    public long? InternetBytesSent { get; set; }
    public long? LocalBytesReceived { get; set; }
    public long? LocalBytesSent { get; set; }
}

public class TrafficStatEntry : TrafficSplit
{
    public string ProcessName { get; set; } = string.Empty;
    public string Period { get; set; } = string.Empty;
    public long BytesReceived { get; set; }
    public long BytesSent { get; set; }
}

public class ProcessTotalEntry : TrafficSplit
{
    public string ProcessName { get; set; } = string.Empty;
    public long TotalBytesReceived { get; set; }
    public long TotalBytesSent { get; set; }
}
