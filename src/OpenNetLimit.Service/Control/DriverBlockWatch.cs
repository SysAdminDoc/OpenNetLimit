using OpenNetLimit.Core;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Service.Control;

/// <summary>
/// Looks for the warning Windows logs when its driver policy would block OpenNetLimit's driver. The
/// Windows Driver Policy only watches at first, so the driver loads and limits hold, and its count
/// towards blocking starts over. Looks a moment after each engine start, which is when Windows
/// judges the driver, and once a day.
/// </summary>
internal sealed class DriverBlockWatch
{
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger;
    private readonly Func<CancellationToken, Task<IReadOnlyList<DriverBlockEvent>>> _readEvents;
    private readonly Func<string> _driverFile;
    private readonly SemaphoreSlim _engineStarted = new(0, 1);
    private long _warnedAtTicks;

    /// <summary>How long Windows gets to write its events after the driver loads.</summary>
    internal TimeSpan EventDelay { get; init; } = TimeSpan.FromSeconds(5);

    internal TimeSpan Interval { get; init; } = TimeSpan.FromDays(1);

    public DriverBlockWatch(ILogger logger, Func<CancellationToken, Task<IReadOnlyList<DriverBlockEvent>>>? readEvents = null,
        Func<string>? driverFile = null)
    {
        _logger = logger;
        _readEvents = readEvents ?? (ct => DriverBlockEvents.ReadAsync(DriverBlockEvents.PlannedBlockWindow, ReadLimit, ct));
        _driverFile = driverFile ?? (() => Path.Combine(WinDivertInterceptor.DriverFolder(), WinDivertDriverFile.Name));
    }

    /// <summary>
    /// When Windows last logged that it would block the driver (UTC), or null when it hasn't.
    /// Kept for as long as the service runs. Windows logs it when the driver loads, so on a PC
    /// that stays on, a later look can find nothing though the policy hasn't changed.
    /// </summary>
    public DateTime? WarnedAt =>
        Interlocked.Read(ref _warnedAtTicks) is > 0 and var ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;

    /// <summary>The engine started, so the driver may have just loaded.</summary>
    public void EngineStarted()
    {
        try
        {
            _engineStarted.Release();
        }
        catch (SemaphoreFullException)
        {
            // A look is already due.
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _engineStarted.WaitAsync(Interval, ct).ConfigureAwait(false);
                await Task.Delay(EventDelay, ct).ConfigureAwait(false);
                await CheckAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var events = await _readEvents(ct).ConfigureAwait(false);
            if (events.Count == 0 || DriverBlockEvents.PlannedBlock(DriverBlockEvents.Match(events, _driverFile())) is not { } warned)
                return;
            if (Interlocked.Exchange(ref _warnedAtTicks, warned.Ticks) == 0)
                _logger.LogWarning("{Warning}", DriverBlockEvents.PlannedBlockText);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Some PCs have that log turned off. The engine runs either way, and the next look tries again.
            _logger.LogInformation("Couldn't read Windows' Code Integrity log, so a planned block of the driver wouldn't show: {Reason}", ex.Message);
        }
    }
}
