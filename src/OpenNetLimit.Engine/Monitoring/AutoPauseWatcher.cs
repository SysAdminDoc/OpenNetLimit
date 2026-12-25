using System.ComponentModel;
using System.Diagnostics;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Monitoring;

public enum AutoPauseDecision
{
    None,
    Pause,
    UpdateTrigger,
    Resume
}

public readonly record struct AutoPauseEvaluation(AutoPauseDecision Decision, string? TriggerProcess);

/// <summary>
/// Watches running processes against the user's anti-cheat auto-pause watchlist and decides when
/// the service should automatically pause WinDivert interception or resume after exit.
/// </summary>
public sealed class AutoPauseWatcher
{
    private readonly Func<IReadOnlyCollection<string>> _enumerateProcesses;
    private readonly object _configLock = new();
    private AutoPauseConfig _config = new();

    public AutoPauseWatcher(Func<IReadOnlyCollection<string>>? enumerateProcesses = null)
    {
        _enumerateProcesses = enumerateProcesses ?? EnumerateRunningProcessNames;
    }

    public AutoPauseConfig GetConfig()
    {
        lock (_configLock)
        {
            return new AutoPauseConfig
            {
                Enabled = _config.Enabled,
                Processes = [.. _config.Processes]
            };
        }
    }

    public AutoPauseConfig SetConfig(AutoPauseConfig config)
    {
        var normalized = config.Normalized();
        lock (_configLock)
        {
            _config = normalized;
            return new AutoPauseConfig
            {
                Enabled = _config.Enabled,
                Processes = [.. _config.Processes]
            };
        }
    }

    /// <summary>
    /// Returns the first watchlisted process name currently running (in watchlist order), or null
    /// when auto-pause is disabled, the list is empty, or no listed process is running.
    /// </summary>
    public string? FindActiveTrigger()
    {
        List<string> watched;
        lock (_configLock)
        {
            if (!_config.Enabled || _config.Processes.Count == 0)
                return null;
            watched = [.. _config.Processes];
        }

        var runningSet = GetRunningPrograms();
        foreach (var candidate in watched)
        {
            if (runningSet.Contains(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>The names of the running programs, without .exe and matched whatever their case.</summary>
    public IReadOnlySet<string> GetRunningPrograms()
    {
        var running = _enumerateProcesses();
        return running is HashSet<string> hs && ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase)
            ? hs
            : new HashSet<string>(running, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Evaluates whether the packet engine should auto-pause, update its trigger label, or auto-resume.
    /// Manual pauses and Stay-paused are never overridden.
    /// </summary>
    public AutoPauseEvaluation Evaluate(bool isPaused, bool isAutoPaused, bool isStayPaused, string? currentTrigger)
    {
        var trigger = FindActiveTrigger();
        if (trigger is not null)
        {
            if (!isPaused)
                return new AutoPauseEvaluation(AutoPauseDecision.Pause, trigger);
            if (isAutoPaused && !string.Equals(trigger, currentTrigger, StringComparison.OrdinalIgnoreCase))
                return new AutoPauseEvaluation(AutoPauseDecision.UpdateTrigger, trigger);
            return new AutoPauseEvaluation(AutoPauseDecision.None, null);
        }

        if (isAutoPaused && isPaused && !isStayPaused)
            return new AutoPauseEvaluation(AutoPauseDecision.Resume, null);

        return new AutoPauseEvaluation(AutoPauseDecision.None, null);
    }

    internal static IReadOnlyCollection<string> EnumerateRunningProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException)
        {
            return names;
        }

        foreach (var proc in processes)
        {
            using (proc)
            {
                try
                {
                    var name = AutoPauseConfig.NormalizeSingleName(proc.ProcessName);
                    if (name is not null)
                        names.Add(name);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                }
            }
        }
        return names;
    }
}
