using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

public enum PowerWatchAction
{
    Sleep,
    Hibernate,
    Shutdown
}

public enum PowerWatchPhase
{
    Inactive,
    WaitingForTraffic,
    Armed,
    CountingDown,
    Executed
}

public sealed record TransferPowerWatchConfig(
    string ProcessName,
    PowerWatchAction Action,
    long ThresholdBytesPerSecond,
    TimeSpan QuietDuration)
{
    public const long DefaultThresholdKbps = 64;
    public const long DefaultThresholdKilobits = 512;
    public const long MaxThresholdKbps = 1_048_576;
    public const long MaxThresholdKilobits = (MaxThresholdKbps * DisplayUnits.BytesPerKilobyte) / DisplayUnits.BytesPerKilobit;
    public const int DefaultQuietMinutes = 3;
    public const int MaxQuietMinutes = 240;

    public static bool TryValidate(long thresholdKbps, int quietMinutes, out string? errorKey) =>
        TryValidate(thresholdKbps, quietMinutes, RateDisplayUnit.BytesPerSecond, out errorKey);

    public static bool TryValidate(long thresholdUnits, int quietMinutes, RateDisplayUnit rateUnit, out string? errorKey)
    {
        long maxThreshold = rateUnit == RateDisplayUnit.BitsPerSecond ? MaxThresholdKilobits : MaxThresholdKbps;
        if (thresholdUnits < 1 || thresholdUnits > maxThreshold)
        {
            errorKey = rateUnit == RateDisplayUnit.BitsPerSecond ? "PowerWatch_BadThresholdBits" : "PowerWatch_BadThreshold";
            return false;
        }
        if (quietMinutes < 1 || quietMinutes > MaxQuietMinutes)
        {
            errorKey = "PowerWatch_BadMinutes";
            return false;
        }
        errorKey = null;
        return true;
    }
}

public readonly record struct PowerWatchTickResult(
    bool ShouldRestoreFromTray,
    bool ShouldExecuteAction,
    PowerWatchAction Action);

/// <summary>
/// One-shot state machine that watches a process's transfer rate and triggers Sleep, Hibernate,
/// or Shutdown once traffic has been active above the threshold and then stays quiet below it
/// for the configured duration.
/// </summary>
public sealed class TransferPowerWatch
{
    internal static readonly TimeSpan FinalWarningWindow = TimeSpan.FromSeconds(60);

    /// <summary>How long the main window's once-a-second checks may stop before the watch counts as having missed something.</summary>
    internal static readonly TimeSpan MaxCheckGap = TimeSpan.FromSeconds(30);

    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan? _maxGap;
    private DateTime? _lastTickUtc;
    private DateTime? _quietSinceUtc;
    private bool _restoredForFinalWarning;

    public TransferPowerWatchConfig? Config { get; private set; }
    public PowerWatchPhase Phase { get; private set; } = PowerWatchPhase.Inactive;
    public TimeSpan Remaining { get; private set; }
    public bool IsActive => Config is not null && Phase is PowerWatchPhase.WaitingForTraffic or PowerWatchPhase.Armed or PowerWatchPhase.CountingDown;
    public bool IsFinalWarning => Phase == PowerWatchPhase.CountingDown && Remaining <= FinalWarningWindow;

    /// <param name="maxGap">
    /// The longest time between two checks that still counts as quiet. After a longer one (the PC
    /// slept, or the watch was being edited) nobody saw whether the transfer went on, so that time
    /// is left out and the final warning runs in full again. Null counts every gap.
    /// </param>
    public TransferPowerWatch(Func<DateTime>? utcNow = null, TimeSpan? maxGap = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _maxGap = maxGap;
    }

    /// <summary>Takes a watch over from the copy of the app this one replaced, armed if it was there.</summary>
    public void TakeOver(TransferPowerWatchConfig config, bool armed)
    {
        Start(config);
        if (armed)
            Phase = PowerWatchPhase.Armed;
    }

    public void Start(TransferPowerWatchConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.ProcessName))
            throw new ArgumentException("Process name is required.", nameof(config));

        Config = config with { ProcessName = config.ProcessName.Trim() };
        Phase = PowerWatchPhase.WaitingForTraffic;
        _quietSinceUtc = null;
        _restoredForFinalWarning = false;
        Remaining = config.QuietDuration;
    }

    /// <summary>
    /// Updates watch parameters from the Edit dialog. Preserves the armed state when watching the
    /// same process, resetting any active quiet countdown so the new duration applies in full.
    /// </summary>
    public void Update(TransferPowerWatchConfig config)
    {
        bool keepArmed = Config is not null
            && Config.ProcessName.Equals(config.ProcessName.Trim(), StringComparison.OrdinalIgnoreCase)
            && Phase is PowerWatchPhase.Armed or PowerWatchPhase.CountingDown;

        Start(config);
        if (keepArmed)
            Phase = PowerWatchPhase.Armed;
    }

    public void Cancel()
    {
        Config = null;
        Phase = PowerWatchPhase.Inactive;
        _quietSinceUtc = null;
        _restoredForFinalWarning = false;
        Remaining = TimeSpan.Zero;
    }

    /// <summary>
    /// Suspends any active quiet countdown while the service can't see the traffic (it disconnected,
    /// or the engine is paused or stopped), since a transfer still running would look quiet.
    /// </summary>
    public void OnServiceDisconnected()
    {
        if (Phase == PowerWatchPhase.CountingDown)
        {
            Phase = PowerWatchPhase.Armed;
            _quietSinceUtc = null;
            _restoredForFinalWarning = false;
            Remaining = Config?.QuietDuration ?? TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Advances the watch using the latest snapshot of active processes. Processes matching
    /// <see cref="TransferPowerWatchConfig.ProcessName"/> are summed so multi-process downloaders
    /// stay armed while any worker is active. If the watched process exits after arming, its
    /// combined rate is 0 and the quiet countdown proceeds normally.
    /// </summary>
    public PowerWatchTickResult Tick(IReadOnlyList<ProcessTrafficInfo> processes)
    {
        if (Config is not { } cfg || !IsActive)
            return default;

        long combinedRate = 0;
        for (int i = 0; i < processes.Count; i++)
        {
            var proc = processes[i];
            if (proc.ProcessName.Equals(cfg.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                combinedRate += Math.Max(0, proc.CurrentDownloadBytesPerSecond)
                              + Math.Max(0, proc.CurrentUploadBytesPerSecond);
            }
        }

        return TickRate(combinedRate);
    }

    public PowerWatchTickResult TickRate(long combinedBytesPerSecond)
    {
        if (Config is not { } cfg || !IsActive)
            return default;

        var now = _utcNow();
        var gap = now - (_lastTickUtc ?? now);
        _lastTickUtc = now;
        if (combinedBytesPerSecond >= cfg.ThresholdBytesPerSecond)
        {
            Phase = PowerWatchPhase.Armed;
            _quietSinceUtc = null;
            _restoredForFinalWarning = false;
            Remaining = cfg.QuietDuration;
            return default;
        }

        // Never start counting down until active traffic has been observed at least once.
        if (Phase == PowerWatchPhase.WaitingForTraffic)
            return default;

        if (Phase == PowerWatchPhase.Armed)
        {
            Phase = PowerWatchPhase.CountingDown;
            _quietSinceUtc = now;
            Remaining = cfg.QuietDuration;
            return CheckFinalWarning(cfg);
        }

        // Phase == CountingDown
        if (gap > _maxGap)
        {
            var left = Remaining > FinalWarningWindow ? Remaining : FinalWarningWindow;
            if (left > cfg.QuietDuration)
                left = cfg.QuietDuration;
            _quietSinceUtc = now - (cfg.QuietDuration - left);
            _restoredForFinalWarning = false;
        }
        var elapsed = now - (_quietSinceUtc ?? now);
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;

        Remaining = cfg.QuietDuration > elapsed ? cfg.QuietDuration - elapsed : TimeSpan.Zero;
        if (Remaining <= TimeSpan.Zero)
        {
            var action = cfg.Action;
            Phase = PowerWatchPhase.Executed;
            _quietSinceUtc = null;
            _restoredForFinalWarning = false;
            return new PowerWatchTickResult(ShouldRestoreFromTray: false, ShouldExecuteAction: true, Action: action);
        }

        return CheckFinalWarning(cfg);
    }

    private PowerWatchTickResult CheckFinalWarning(TransferPowerWatchConfig cfg)
    {
        if (!_restoredForFinalWarning && Remaining <= FinalWarningWindow)
        {
            _restoredForFinalWarning = true;
            return new PowerWatchTickResult(ShouldRestoreFromTray: true, ShouldExecuteAction: false, Action: cfg.Action);
        }
        return default;
    }

    public string FormatBannerText()
    {
        if (Config is not { } cfg || !IsActive)
            return string.Empty;

        var actionName = ActionDisplayName(cfg.Action);
        var threshold = ProcessViewModel.FormatBytes(cfg.ThresholdBytesPerSecond);
        int quietMinutes = Math.Max(1, (int)Math.Round(cfg.QuietDuration.TotalMinutes));

        return Phase switch
        {
            PowerWatchPhase.WaitingForTraffic => LocalizationManager.Format(
                "PowerWatch_BannerWaiting", cfg.ProcessName, threshold, actionName),
            PowerWatchPhase.Armed => LocalizationManager.Format(
                "PowerWatch_BannerArmed", cfg.ProcessName, actionName, quietMinutes, threshold),
            PowerWatchPhase.CountingDown => LocalizationManager.Format(
                "PowerWatch_BannerCountdown", cfg.ProcessName, actionName, FormatCountdown(Remaining)),
            _ => string.Empty
        };
    }

    internal static string ActionDisplayName(PowerWatchAction action) => action switch
    {
        PowerWatchAction.Hibernate => LocalizationManager.Text("PowerWatch_ActionHibernate"),
        PowerWatchAction.Shutdown => LocalizationManager.Text("PowerWatch_ActionShutdown"),
        _ => LocalizationManager.Text("PowerWatch_ActionSleep")
    };

    internal static string FormatCountdown(TimeSpan remaining)
    {
        var clamped = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        int totalSeconds = (int)Math.Ceiling(clamped.TotalSeconds);
        int minutes = totalSeconds / 60;
        int seconds = totalSeconds % 60;
        return $"{minutes}:{seconds:00}";
    }

    /// <summary>Executes the requested Windows power action. Never called by unit tests.</summary>
    public static void ExecuteSystemPowerAction(PowerWatchAction action)
    {
        switch (action)
        {
            case PowerWatchAction.Sleep:
                if (!SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false))
                    throw new InvalidOperationException(LocalizationManager.Text("PowerWatch_SleepFailed"));
                break;
            case PowerWatchAction.Hibernate:
                if (!SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false))
                    throw new InvalidOperationException(LocalizationManager.Text("PowerWatch_HibernateFailed"));
                break;
            case PowerWatchAction.Shutdown:
                var shutdownPath = System.IO.Path.Combine(Environment.SystemDirectory, "shutdown.exe");
                using (var proc = Process.Start(new ProcessStartInfo(shutdownPath, "/s /t 0")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                }))
                {
                    if (proc is null)
                        throw new InvalidOperationException(LocalizationManager.Text("PowerWatch_ShutdownStartFailed"));
                    if (proc.WaitForExit(5000) && proc.ExitCode != 0)
                        throw new InvalidOperationException(LocalizationManager.Format("PowerWatch_ShutdownExitFailed", proc.ExitCode));
                }
                break;
        }
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool forceCritical,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);
}
