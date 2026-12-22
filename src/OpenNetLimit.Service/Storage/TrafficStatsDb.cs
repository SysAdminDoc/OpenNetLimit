using Microsoft.Data.Sqlite;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

public sealed class TrafficStatsDb : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _dbLock = new();
    private bool _disposed;
    private const string NameCollation = "APP_NAME";

    public TrafficStatsDb(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (dir is not null)
            Directory.CreateDirectory(dir);

        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();
        // Windows names apps case-insensitively, so "Steam" and "steam" are one app. The
        // collation lives on the connection only; the file stays readable by any sqlite tool.
        _connection.CreateCollation(NameCollation, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        InitializeSchema();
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
            CREATE INDEX IF NOT EXISTS idx_hourly_hour ON traffic_hourly(hour_utc);
            CREATE INDEX IF NOT EXISTS idx_daily_date ON traffic_daily(date_utc);
            """;
        cmd.ExecuteNonQuery();

        using var walCmd = _connection.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        walCmd.ExecuteNonQuery();
    }

    public void RecordUsage(TrafficUsageDelta usage)
    {
        var utcNow = DateTime.UtcNow;
        var hourKey = utcNow.ToString("yyyy-MM-ddTHH");
        var dateKey = utcNow.ToString("yyyy-MM-dd");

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
                    INSERT INTO traffic_hourly (process_name, hour_utc, bytes_received, bytes_sent)
                    VALUES (@name, @hour, @recv, @sent)
                    ON CONFLICT(process_name, hour_utc) DO UPDATE SET
                        bytes_received = bytes_received + @recv,
                        bytes_sent = bytes_sent + @sent;
                    """;
                var hName = hourlyCmd.Parameters.Add("@name", SqliteType.Text);
                var hHour = hourlyCmd.Parameters.Add("@hour", SqliteType.Text);
                var hRecv = hourlyCmd.Parameters.Add("@recv", SqliteType.Integer);
                var hSent = hourlyCmd.Parameters.Add("@sent", SqliteType.Integer);
                hHour.Value = hourKey;

                using var dailyCmd = _connection.CreateCommand();
                dailyCmd.Transaction = transaction;
                dailyCmd.CommandText = """
                    INSERT INTO traffic_daily (process_name, date_utc, bytes_received, bytes_sent)
                    VALUES (@name, @date, @recv, @sent)
                    ON CONFLICT(process_name, date_utc) DO UPDATE SET
                        bytes_received = bytes_received + @recv,
                        bytes_sent = bytes_sent + @sent;
                    """;
                var dName = dailyCmd.Parameters.Add("@name", SqliteType.Text);
                var dDate = dailyCmd.Parameters.Add("@date", SqliteType.Text);
                var dRecv = dailyCmd.Parameters.Add("@recv", SqliteType.Integer);
                var dSent = dailyCmd.Parameters.Add("@sent", SqliteType.Integer);
                dDate.Value = dateKey;

                foreach (var proc in usage.Processes)
                {
                    if (proc.BytesReceived == 0 && proc.BytesSent == 0)
                        continue;

                    hName.Value = proc.ProcessName;
                    hRecv.Value = proc.BytesReceived;
                    hSent.Value = proc.BytesSent;
                    hourlyCmd.ExecuteNonQuery();

                    dName.Value = proc.ProcessName;
                    dRecv.Value = proc.BytesReceived;
                    dSent.Value = proc.BytesSent;
                    dailyCmd.ExecuteNonQuery();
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

    public List<TrafficStatEntry> GetHourlyStats(string? processName, int hours = 24)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return [];
            var since = DateTime.UtcNow.AddHours(-hours).ToString("yyyy-MM-ddTHH");
            using var cmd = _connection.CreateCommand();

            if (processName is not null)
            {
                cmd.CommandText = """
                    SELECT MIN(process_name) as process_name, hour_utc,
                        SUM(bytes_received) as bytes_received,
                        SUM(bytes_sent) as bytes_sent
                    FROM traffic_hourly
                    WHERE process_name = @name COLLATE APP_NAME AND hour_utc >= @since
                    GROUP BY hour_utc
                    ORDER BY hour_utc;
                    """;
                cmd.Parameters.AddWithValue("@name", processName);
            }
            else
            {
                cmd.CommandText = """
                    SELECT 'ALL' as process_name, hour_utc,
                        SUM(bytes_received) as bytes_received,
                        SUM(bytes_sent) as bytes_sent
                    FROM traffic_hourly
                    WHERE hour_utc >= @since
                    GROUP BY hour_utc
                    ORDER BY hour_utc;
                    """;
            }
            cmd.Parameters.AddWithValue("@since", since);

            return ExecuteStatQuery(cmd);
        }
    }

    public List<TrafficStatEntry> GetDailyStats(string? processName, int days = 30)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return [];
            var since = DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-dd");
            using var cmd = _connection.CreateCommand();

            if (processName is not null)
            {
                cmd.CommandText = """
                    SELECT MIN(process_name) as process_name, date_utc as period,
                        SUM(bytes_received) as bytes_received,
                        SUM(bytes_sent) as bytes_sent
                    FROM traffic_daily
                    WHERE process_name = @name COLLATE APP_NAME AND date_utc >= @since
                    GROUP BY date_utc
                    ORDER BY date_utc;
                    """;
                cmd.Parameters.AddWithValue("@name", processName);
            }
            else
            {
                cmd.CommandText = """
                    SELECT 'ALL' as process_name, date_utc as period,
                        SUM(bytes_received) as bytes_received,
                        SUM(bytes_sent) as bytes_sent
                    FROM traffic_daily
                    WHERE date_utc >= @since
                    GROUP BY date_utc
                    ORDER BY date_utc;
                    """;
            }
            cmd.Parameters.AddWithValue("@since", since);

            return ExecuteStatQuery(cmd);
        }
    }

    public List<ProcessTotalEntry> GetTopProcesses(int days = 7, int limit = 20)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return [];
            using var cmd = _connection.CreateCommand();
            if (days == 1)
            {
                // Keep 24h top-apps aligned with GetHourlyStats (last 24 UTC hours, not 2 calendar days).
                var sinceHour = DateTime.UtcNow.AddHours(-24).ToString("yyyy-MM-dd'T'HH");
                cmd.CommandText = """
                    SELECT MIN(process_name) as process_name,
                        SUM(bytes_received) as total_received,
                        SUM(bytes_sent) as total_sent
                    FROM traffic_hourly
                    WHERE hour_utc >= @since
                    GROUP BY process_name COLLATE APP_NAME
                    ORDER BY (total_received + total_sent) DESC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@since", sinceHour);
            }
            else
            {
                var since = DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-dd");
                cmd.CommandText = """
                    SELECT MIN(process_name) as process_name,
                        SUM(bytes_received) as total_received,
                        SUM(bytes_sent) as total_sent
                    FROM traffic_daily
                    WHERE date_utc >= @since
                    GROUP BY process_name COLLATE APP_NAME
                    ORDER BY (total_received + total_sent) DESC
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
                    TotalBytesSent = reader.GetInt64(2)
                });
            }
            return results;
        }
    }

    public void PurgeOlderThan(int days = 90)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return;
            var cutoff = DateTime.UtcNow.AddDays(-days);
            var hourCutoff = cutoff.ToString("yyyy-MM-ddTHH");
            var dateCutoff = cutoff.ToString("yyyy-MM-dd");

            using var transaction = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM traffic_hourly WHERE hour_utc < @hourCutoff";
                cmd.Parameters.AddWithValue("@hourCutoff", hourCutoff);
                cmd.ExecuteNonQuery();

                using var cmd2 = _connection.CreateCommand();
                cmd2.Transaction = transaction;
                cmd2.CommandText = "DELETE FROM traffic_daily WHERE date_utc < @dateCutoff";
                cmd2.Parameters.AddWithValue("@dateCutoff", dateCutoff);
                cmd2.ExecuteNonQuery();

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
                BytesSent = reader.GetInt64(3)
            });
        }
        return results;
    }

    public void Dispose()
    {
        // Under the lock, so a history read still running finishes before the connection goes.
        lock (_dbLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            // Out of the pool, so closing it closes traffic.db for real, which checkpoints the WAL.
            SqliteConnection.ClearPool(_connection);
            _connection.Dispose();
        }
    }
}

public class TrafficStatEntry
{
    public string ProcessName { get; set; } = string.Empty;
    public string Period { get; set; } = string.Empty;
    public long BytesReceived { get; set; }
    public long BytesSent { get; set; }
}

public class ProcessTotalEntry
{
    public string ProcessName { get; set; } = string.Empty;
    public long TotalBytesReceived { get; set; }
    public long TotalBytesSent { get; set; }
}
