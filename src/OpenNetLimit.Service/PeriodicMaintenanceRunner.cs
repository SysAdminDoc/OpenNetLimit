using System.Globalization;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service;

/// <summary>
/// Runs the service's periodic maintenance loops using <see cref="PeriodicTimer"/> (stats recording
/// and purging, stale-flow purging, quota checks and resets, schedule boundary reconciliation,
/// bandwidth alert updates, and the look for a planned driver block) with serialized SQLite shutdown
/// flushing and non-overlapping execution.
/// </summary>
internal sealed class PeriodicMaintenanceRunner
{
    private static readonly TimeSpan QuotaTimerTick = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StatsInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupInitialDelay = TimeSpan.FromHours(1);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan CleanupCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>The least time between a change that keeps less history and the cleanup that acts on it, so it can be undone.</summary>
    internal static readonly TimeSpan CleanupGrace = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan FlowPurgeInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QuotaResetInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AlertInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AutoPauseInterval = TimeSpan.FromSeconds(2);

    private readonly ITrafficMonitor _trafficMonitor;
    private readonly IFlowTracker _flowTracker;
    private readonly BandwidthAlertTracker _alertTracker;
    private readonly ControlPlaneState _controlPlane;
    private readonly string _statsDbPath;
    private readonly Func<QuotaTracker?> _getQuotaTracker;
    private readonly Func<RuleReconciler?> _getReconciler;
    private readonly Action<bool> _saveQuotas;
    private readonly DriverBlockWatch _driverBlockWatch;
    private readonly Func<CancellationToken, Task>? _evaluateAutoPause;
    private readonly ILogger _logger;

    private readonly object _statsDbLock = new();
    private TrafficStatsDb? _statsDb;
    // These four are only touched under _statsDbLock.
    private bool _keepsHistory;
    private readonly UnsavedHistory _unsaved;
    private DateTime? _historyFailingSince;
    private bool _historyDropLogged;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _tickMs;
    // Its own lock for the three below: _statsDbLock is held through a write, which can wait for
    // seconds, and a status read asks for these.
    private readonly object _cleanupLock = new();
    private HistoryRetention _retention = HistoryRetention.Default;
    private long? _nextCleanupMs;
    private DateTime? _lastCleanupAt;
    private CancellationTokenSource? _cts;
    private readonly List<Task> _loops = [];

    public PeriodicMaintenanceRunner(
        ITrafficMonitor trafficMonitor,
        IFlowTracker flowTracker,
        BandwidthAlertTracker alertTracker,
        ControlPlaneState controlPlane,
        string statsDbPath,
        Func<QuotaTracker?> getQuotaTracker,
        Func<RuleReconciler?> getReconciler,
        Action<bool> saveQuotas,
        DriverBlockWatch driverBlockWatch,
        ILogger logger,
        Func<CancellationToken, Task>? evaluateAutoPause = null,
        UnsavedHistory? unsaved = null,
        Func<DateTime>? utcNow = null,
        Func<long>? tickMs = null)
    {
        _trafficMonitor = trafficMonitor;
        _flowTracker = flowTracker;
        _alertTracker = alertTracker;
        _controlPlane = controlPlane;
        _statsDbPath = statsDbPath;
        _getQuotaTracker = getQuotaTracker;
        _getReconciler = getReconciler;
        _saveQuotas = saveQuotas;
        _driverBlockWatch = driverBlockWatch;
        _evaluateAutoPause = evaluateAutoPause;
        _logger = logger;
        _unsaved = unsaved ?? new UnsavedHistory();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _tickMs = tickMs ?? (() => Environment.TickCount64);
    }

    /// <summary>Writes intervals to the history. Tests make it fail.</summary>
    internal Action<TrafficStatsDb, IReadOnlyList<TrafficUsageDelta>> WriteUsage { get; set; } =
        (db, intervals) => db.RecordUsage(intervals);

    public void Start()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        lock (_statsDbLock)
        {
            _keepsHistory = true;
            try
            {
                OpenHistory();
            }
            catch (Exception ex)
            {
                HistoryFailed(ex, _utcNow());
            }
        }

        _loops.Add(RunPeriodicAsync(StatsInterval, RecordStats, _logger, ct));
        _loops.Add(RunPeriodicAsync(CleanupCheckInterval, RemoveOldHistoryIfDue, _logger, ct));
        _loops.Add(RunPeriodicAsync(FlowPurgeInterval, PurgeStaleFlows, _logger, ct));
        _loops.Add(RunPeriodicAsync(QuotaTimerTick, UpdateQuotasIfDue, _logger, ct));
        _loops.Add(RunScheduleLoopAsync(ct));
        _loops.Add(RunPeriodicAsync(QuotaResetInterval, CheckQuotaResets, _logger, ct));
        _loops.Add(RunPeriodicAsync(AlertInterval, UpdateAlerts, _logger, ct));
        _loops.Add(_driverBlockWatch.RunAsync(ct));
        if (_evaluateAutoPause is not null)
            _loops.Add(RunPeriodicAsyncTask(AutoPauseInterval, _evaluateAutoPause, _logger, ct));
    }

    public async Task StopAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            try
            {
                await Task.WhenAll(_loops);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // Logged, not thrown: the stop still has the engine to stop and the state to save.
                _logger.LogWarning(ex, "A maintenance loop ended with an error");
            }
            _loops.Clear();
            _cts.Dispose();
            _cts = null;
        }
    }

    /// <summary>Flushes final traffic deltas after the interceptor has stopped and closes traffic.db.</summary>
    public void FlushAndDisposeStatsDb()
    {
        RecordStats();
        lock (_statsDbLock)
        {
            if (_unsaved.Rows > 0)
                _logger.LogWarning("The service is stopping with {Rows} rows of traffic history it couldn't save, from {First:u} on",
                    _unsaved.Rows, _unsaved.ByHour().First().Timestamp);
            _keepsHistory = false;
            _controlPlane.StatsProvider = null;
            _statsDb?.Dispose();
            _statsDb = null;
        }
        lock (_cleanupLock)
            _nextCleanupMs = null;
    }

    internal static TimeSpan UntilNextMinute(DateTime now)
    {
        var thisMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Kind);
        return thisMinute.AddMinutes(1) - now + TimeSpan.FromMilliseconds(250);
    }

    internal static async Task RunPeriodicAsync(TimeSpan period, Action action, ILogger logger, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                RunOnce(action, logger, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task RunPeriodicAsyncTask(TimeSpan period, Func<CancellationToken, Task> action, ILogger logger, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            await RunOnceAsync(action, logger, ct).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await RunOnceAsync(action, logger, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task RunOnceAsync(Func<CancellationToken, Task> action, ILogger logger, CancellationToken ct)
    {
        try
        {
            await action(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            try
            {
                logger.LogError(ex, "A periodic async maintenance task failed; it runs again at the next tick");
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// One tick of a loop. A throw that got past the action's own handling skips this tick only:
    /// it used to end the loop for the rest of the session, quota checks included, unseen until the stop.
    /// </summary>
    private static void RunOnce(Action action, ILogger logger, CancellationToken ct)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            try
            {
                logger.LogError(ex, "A periodic maintenance task failed; it runs again at the next tick");
            }
            catch
            {
                // Best-effort: the throw that got here may have come from logging itself.
            }
        }
    }

    private async Task RunScheduleLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = UntilNextMinute(DateTime.Now);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                RunOnce(OnScheduleTick, _logger, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void UpdateQuotasIfDue()
    {
        try
        {
            if (_getQuotaTracker()?.UpdateIfDue() == true)
            {
                _getReconciler()?.ReconcileIfChanged();
                _saveQuotas(true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Quota update failed");
        }
    }

    private void OnScheduleTick()
    {
        try
        {
            if (_getReconciler()?.ReconcileIfChanged() == true)
                _logger.LogInformation("Rules reapplied: a schedule or quota changed which rules are in force");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scheduled rule reconciliation failed");
        }
    }

    private void CheckQuotaResets()
    {
        try
        {
            int reset = _getQuotaTracker()?.ResetEndedPeriods() ?? 0;
            if (reset == 0)
                return;
            _logger.LogInformation("{Count} quotas started over: their day, week or month ended", reset);
            _getReconciler()?.Reconcile();
            _saveQuotas(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check quota resets");
        }
    }

    private void UpdateAlerts()
    {
        try
        {
            _alertTracker.Update();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bandwidth alert update failed");
        }
    }

    private void PurgeStaleFlows()
    {
        try
        {
            _flowTracker.PurgeStale(TimeSpan.FromMinutes(5));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to purge stale flows");
        }
    }

    /// <summary>Opens traffic.db, or throws and leaves the history off until <see cref="RecordStats"/> tries again.</summary>
    private void OpenHistory()
    {
        // SQLite reads the files beside the database as part of it.
        foreach (var suffix in new[] { "", "-wal", "-journal" })
            _controlPlane.RefuseUntrusted(_statsDbPath + suffix);
        _statsDb = new TrafficStatsDb(_statsDbPath, _utcNow);
        _controlPlane.StatsProvider = _statsDb;
        lock (_cleanupLock)
            _nextCleanupMs = _tickMs() + (long)CleanupInitialDelay.TotalMilliseconds;
        _logger.LogInformation("Traffic statistics database initialized at {Path}", _statsDbPath);
    }

    /// <summary>
    /// Writes what moved since the last call to the history, opening it first when it wouldn't open
    /// before. Taking it clears the counters, so an interval that can't be written is kept and goes
    /// in with the next write that works.
    /// </summary>
    internal void RecordStats()
    {
        lock (_statsDbLock)
        {
            if (!_keepsHistory)
                return;
            TrafficUsageDelta usage;
            try
            {
                usage = _trafficMonitor.TakeUsage();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read what moved since the last history write");
                return;
            }
            // With nothing to write it works on a database that can't be written too, so only a
            // write that carried something says the history is saved again.
            bool carriesSomething = _unsaved.Rows > 0 || usage.Processes.Any(app => app.BytesReceived != 0 || app.BytesSent != 0);
            bool wasClosed = _statsDb is null;
            try
            {
                if (_statsDb is null)
                    OpenHistory();
                WriteUsage(_statsDb!, [.. _unsaved.ByHour(), usage]);
            }
            catch (Exception ex)
            {
                _unsaved.Add(usage);
                HistoryFailed(ex, usage.Timestamp);
                return;
            }
            // First thing after the write: anything that threw in between would send it all again.
            _unsaved.Clear();
            if (carriesSomething || wasClosed)
            {
                OnHistorySaved();
                _controlPlane.SaveProblems.Saved("history");
            }
        }
    }

    /// <summary>
    /// What the programs <paramref name="rule"/> could cover used since midnight on
    /// <paramref name="day"/> in the rule's own hours, or null when the history can't say. It goes
    /// by name, so it can count more than the rule does.
    /// </summary>
    internal long? UsedSince(BandwidthRule rule, DateOnly day)
    {
        lock (_statsDbLock)
        {
            // What's been counted since the last write belongs in it too.
            RecordStats();
            try
            {
                // The history is hourly, so an hour counts when the rule's hours have it on at its middle.
                return _statsDb?.GetUsageSince(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime(),
                    rule.CouldCoverName, rule.TrafficScope,
                    rule.Schedule is { } schedule ? hour => schedule.IsActiveAt(hour.AddMinutes(30)) : null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read the traffic history for a quota's new reset day; it keeps all it had counted");
                return null;
            }
        }
    }

    /// <summary>
    /// The history wouldn't open or take a write. Logged when it starts failing and when the oldest
    /// hours start to go, not at every try.
    /// </summary>
    private void HistoryFailed(Exception ex, DateTime at)
    {
        _controlPlane.SaveProblems.Failed("history", ServiceProblem.Of(ServiceProblemKinds.History, _statsDbPath, ex.Message));
        bool isNew = _historyFailingSince is null;
        var since = _historyFailingSince ??= at;
        _controlPlane.HistoryProblem = (_statsDb is null
            ? $"The traffic history is off, because {_statsDbPath} wouldn't open: {ex.Message.TrimEnd('.')}. The service keeps trying, and what moved since {Utc(since)} is kept in memory until it opens."
            : $"The traffic history hasn't been saved since {Utc(since)}: {ex.Message.TrimEnd('.')}. What moved since then is kept in memory until a write works.")
            + MissingHours();
        if (isNew)
            _logger.LogWarning(ex, "Couldn't save the traffic history; it's kept in memory and tried again every {Seconds} seconds",
                StatsInterval.TotalSeconds);
        if (_unsaved.DroppedHours is { } dropped && !_historyDropLogged)
        {
            _historyDropLogged = true;
            _logger.LogWarning("No room for more unsaved traffic history, so the oldest hours are lost, from {First} on", Utc(dropped.First));
        }
    }

    private void OnHistorySaved()
    {
        if (_historyFailingSince is not { } since)
            return;
        _historyFailingSince = null;
        _historyDropLogged = false;
        _controlPlane.HistoryProblem = MissingHours() is { Length: > 0 } missing ? missing.TrimStart() : null;
        _logger.LogInformation("The traffic history is saved again, with what moved since {Since}", Utc(since));
    }

    /// <summary>The hours the history will never have, as a sentence to put after another. Empty when there are none.</summary>
    private string MissingHours() => _unsaved.DroppedHours is not { } dropped
        ? string.Empty
        : $" Some traffic from {Utc(dropped.First)} to {Utc(dropped.Last.AddHours(1))} is missing from the history: it couldn't be saved for so long that there was no more room to keep it.";

    private static string Utc(DateTime time) => time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>How long history is kept now, and when what's older goes.</summary>
    public HistoryRetentionStatus RetentionStatus
    {
        get
        {
            lock (_cleanupLock)
            {
                return new HistoryRetentionStatus
                {
                    HourlyDays = _retention.HourlyDays,
                    DailyDays = _retention.DailyDays,
                    NextCleanupAt = _nextCleanupMs is { } next ? _utcNow().AddMilliseconds(Math.Max(0, next - _tickMs())) : null,
                    LastCleanupAt = _lastCleanupAt
                };
            }
        }
    }

    /// <summary>
    /// Sets how long history is kept from now on. Nothing goes until the next cleanup, which is at
    /// least <see cref="CleanupGrace"/> away after a change that keeps less.
    /// </summary>
    public void SetRetention(HistoryRetention keep)
    {
        lock (_cleanupLock)
        {
            if (_nextCleanupMs is { } next && (keep.ShortensHourly(_retention) || keep.ShortensDaily(_retention)))
                _nextCleanupMs = Math.Max(next, _tickMs() + (long)CleanupGrace.TotalMilliseconds);
            _retention = keep;
        }
    }

    /// <summary>Removes the history that's older than it's kept: an hour after the start, then once a day.</summary>
    internal void RemoveOldHistoryIfDue()
    {
        HistoryRetention keep;
        DateTime? lastCleanup;
        lock (_cleanupLock)
        {
            var now = _tickMs();
            if (_nextCleanupMs is not { } next || now < next)
                return;
            _nextCleanupMs = now + (long)CleanupInterval.TotalMilliseconds;
            keep = _retention;
            // Said before the first row goes, so an Undo that comes in now isn't told it was in time.
            lastCleanup = _lastCleanupAt;
            _lastCleanupAt = _utcNow();
        }
        lock (_statsDbLock)
        {
            try
            {
                _statsDb?.PurgeOlderThan(keep);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove old traffic history");
                lock (_cleanupLock)
                    _lastCleanupAt = lastCleanup;
            }
        }
    }
}
