using System.ComponentModel;
using System.Diagnostics;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// A program with WinDivert loaded, told apart from a later one by the same name (or a later one
/// given the same process ID) by when it started. <see cref="ProcessId"/> 0 means it's known by
/// name alone.
/// </summary>
public sealed record DriverHolder(int ProcessId, DateTime StartedAtUtc, string Name);

/// <summary>
/// Unloads the shared <c>WinDivert</c> driver for a pause. Kernel anti-cheats refuse to start a
/// game while a packet-interception driver is loaded, even one no program is using, and
/// WinDivert stays loaded after its last handle closes until something stops it.
/// </summary>
public sealed class DriverUnloader
{
    /// <summary>
    /// How long the stop is watched. With no other program holding the driver it unloads within
    /// milliseconds; with one, it stays StopPending until that program closes it.
    /// </summary>
    public static readonly TimeSpan UnloadLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IDriverService _service;
    private readonly Action<TimeSpan, CancellationToken> _sleep;
    private readonly Func<IReadOnlyList<DriverHolder>> _holders;
    private readonly Func<DriverHolder, bool> _isRunning;

    /// <param name="programsUsingWinDivert">Lists the programs holding the driver by name alone, for tests.</param>
    /// <param name="holders">Lists them with their process IDs and start times, for tests.</param>
    /// <param name="isRunning">Whether a program listed before is still the one running, for tests.</param>
    public DriverUnloader(IDriverService service, Action<TimeSpan, CancellationToken>? sleep = null,
        Func<IReadOnlyList<string>>? programsUsingWinDivert = null,
        Func<IReadOnlyList<DriverHolder>>? holders = null,
        Func<DriverHolder, bool>? isRunning = null)
    {
        _service = service;
        _sleep = sleep ?? DriverPreflight.Sleep;
        _holders = holders
            ?? (programsUsingWinDivert is { } names
                ? () => names().Select(name => new DriverHolder(0, default, name)).ToList()
                : HoldersOfWinDivert);
        _isRunning = isRunning ?? IsStillRunning;
    }

    /// <summary>
    /// Stops the driver, which must no longer be open in this program, and waits for it to unload.
    /// </summary>
    /// <returns>Null once it's unloaded, or why it's still loaded and what to do.</returns>
    public string? Unload(CancellationToken cancellationToken)
    {
        if (IsUnloaded(TryQueryState(out _)))
            return null;

        string? stopError = null;
        try
        {
            _service.Stop();
        }
        catch (Win32Exception ex)
        {
            stopError = $"{ex.Message} (Windows error {ex.NativeErrorCode})";
        }

        var waited = TimeSpan.Zero;
        var state = TryQueryState(out string? queryError);
        while (stopError is null && !IsUnloaded(state) && waited < UnloadLimit)
        {
            _sleep(PollInterval, cancellationToken);
            waited += PollInterval;
            state = TryQueryState(out queryError);
        }
        if (IsUnloaded(state))
            return null;

        string? problem = stopError is not null ? $"Windows didn't stop it: {stopError}"
            : queryError is not null ? $"Its state couldn't be read: {queryError}"
            : null;
        return StillLoaded(state, problem, NamesOf(SafeHolders()));
    }

    /// <summary>
    /// The other running programs with WinDivert loaded. A stop while one holds the driver stays
    /// pending, and every new open fails until that program closes it.
    /// </summary>
    public IReadOnlyList<DriverHolder> OtherHolders() => SafeHolders();

    /// <summary>Whether the driver is unloaded now. A stop left pending finishes on its own.</summary>
    public bool IsUnloaded() => IsUnloaded(TryQueryState(out _));

    /// <summary>Whether a stop is waiting for another program to close the driver. One state query.</summary>
    public bool IsStopPending() => TryQueryState(out _) == DriverServiceState.StopPending;

    /// <summary>Null when the driver is unloaded, or why it's loaded and what to do. Doesn't stop it.</summary>
    /// <param name="stopPending">Whether a stop is waiting for another program to close the driver.</param>
    public string? WhyLoaded(out bool stopPending) => WhyLoaded(out stopPending, out _);

    /// <summary>
    /// Null when the driver is unloaded, or why it's loaded and what to do, with the programs that
    /// reason names, so a later check can tell when they've all closed. Doesn't stop it.
    /// </summary>
    public string? WhyLoaded(out bool stopPending, out IReadOnlyList<DriverHolder> holders)
    {
        holders = [];
        var state = TryQueryState(out string? queryError);
        stopPending = state == DriverServiceState.StopPending;
        if (IsUnloaded(state))
            return null;
        holders = SafeHolders();
        return StillLoaded(state, queryError is null ? null : $"Its state couldn't be read: {queryError}",
            NamesOf(holders));
    }

    /// <summary>
    /// Whether <paramref name="holder"/> is still running: the same process ID, started at the same
    /// time. One known by name alone can't be told from a later one, so it counts as running.
    /// </summary>
    public bool IsRunning(DriverHolder holder) => _isRunning(holder);

    /// <summary>What to tell the user when the driver is still loaded after a stop.</summary>
    internal static string StillLoaded(DriverServiceState? state, string? problem, IReadOnlyList<string> programs)
    {
        string holders = programs.Count switch
        {
            0 => "",
            1 => $" {programs[0]} has WinDivert loaded.",
            _ => $" These programs have WinDivert loaded: {string.Join(", ", programs)}."
        };
        if (problem is not null)
            return $"The WinDivert driver may still be loaded. {problem}.{holders} Restart Windows to be sure it's unloaded.";
        string closeWhat = programs.Count switch
        {
            0 => "the other program using it (a VPN, packet capture or another limiter)",
            1 => programs[0],
            _ => "them"
        };
        return state == DriverServiceState.StopPending
            ? $"The WinDivert driver is still loaded because another program has it open.{holders} " +
              $"It unloads by itself once you close {closeWhat}, or restart Windows."
            : $"The WinDivert driver is still loaded.{holders} Close {closeWhat} and pause again, or restart Windows.";
    }

    /// <summary>Whether a process with these modules loaded WinDivert, so it may hold the driver open.</summary>
    internal static bool LoadsWinDivert(IEnumerable<string> modulePaths) =>
        modulePaths.Any(path => Path.GetFileName(path).Equals("WinDivert.dll", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnloaded(DriverServiceState? state) =>
        state is DriverServiceState.Stopped or DriverServiceState.NotInstalled;

    private DriverServiceState? TryQueryState(out string? error)
    {
        try
        {
            error = null;
            return _service.QueryState();
        }
        catch (Win32Exception ex)
        {
            error = $"{ex.Message} (Windows error {ex.NativeErrorCode})";
            return null;
        }
    }

    private IReadOnlyList<DriverHolder> SafeHolders()
    {
        try
        {
            return _holders();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Listing the programs that use WinDivert failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>The programs' file names for the message, each once.</summary>
    private static IReadOnlyList<string> NamesOf(IEnumerable<DriverHolder> holders) =>
        holders.Select(holder => holder.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Other running programs with WinDivert.dll loaded, by file name, then process ID.</summary>
    private static IReadOnlyList<DriverHolder> HoldersOfWinDivert()
    {
        int ownId = Environment.ProcessId;
        var holders = new List<DriverHolder>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == ownId)
                    continue;
                try
                {
                    var paths = new List<string>();
                    foreach (ProcessModule module in process.Modules)
                    {
                        using (module)
                            paths.Add(module.FileName);
                    }
                    if (LoadsWinDivert(paths))
                        holders.Add(new DriverHolder(process.Id, process.StartTime.ToUniversalTime(), process.ProcessName + ".exe"));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Protected and exited processes can't be read. They're left out of the list.
                }
            }
        }
        return holders
            .OrderBy(holder => holder.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(holder => holder.ProcessId)
            .ToList();
    }

    /// <summary>
    /// Whether the process <paramref name="holder"/> names is still the one that was listed: there's
    /// a process with that ID, and it started when that one did. Windows reuses process IDs, so the
    /// ID alone could name a program started since.
    /// </summary>
    internal static bool IsStillRunning(DriverHolder holder)
    {
        if (holder.ProcessId == 0)
            return true;
        try
        {
            using var process = Process.GetProcessById(holder.ProcessId);
            return process.StartTime.ToUniversalTime() == holder.StartedAtUtc;
        }
        catch (ArgumentException)
        {
            return false; // No process has that ID now.
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // It exited as it was read, or Windows won't say when it started. Taken as still
            // running, so a refusal isn't cleared on a guess. The next check reads it again.
            return true;
        }
    }
}
