using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>What one row of the app list shows from a poll: a program with all of its processes, or one process.</summary>
/// <param name="Path">Where the program runs from when the row is for all of its processes, null when it's for this process alone.</param>
/// <param name="Total">The process, or the program's processes added up under the one seen first.</param>
/// <param name="Processes">The processes in the row, the one seen first at the front.</param>
internal sealed record AppTraffic(string? Path, ProcessTrafficInfo Total, IReadOnlyList<ProcessTrafficInfo> Processes)
{
    /// <summary>
    /// Puts a poll's processes into rows by the path they run from. A process stays on its own when
    /// a limit on it is its own too: when a rule gives each process of the program the whole limit,
    /// for a program that runs other apps, and for a svchost.
    /// </summary>
    public static List<AppTraffic> Of(IReadOnlyList<ProcessTrafficInfo> processes)
    {
        // One process says it for the program: an idle one has no limit to go by yet.
        var apart = processes.Where(p => p.HasOwnLimit && p.ProcessPath is not null).Select(p => p.ProcessPath!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var programs = new Dictionary<string, List<ProcessTrafficInfo>>(StringComparer.OrdinalIgnoreCase);
        var apps = new List<AppTraffic>(processes.Count);
        foreach (var process in processes)
        {
            if (process.ProcessPath is not { Length: > 0 } path || apart.Contains(path) || process.IsProtected
                || BandwidthRule.IsServiceHost(process.ProcessName, path) || HostPrograms.Contains(process.ProcessName, path))
            {
                apps.Add(new AppTraffic(null, process, [process]));
                continue;
            }
            if (!programs.TryGetValue(path, out var together))
                programs[path] = together = [];
            together.Add(process);
        }
        foreach (var (path, together) in programs)
        {
            together.Sort((a, b) => a.FirstSeenAt != b.FirstSeenAt
                ? a.FirstSeenAt.CompareTo(b.FirstSeenAt)
                : a.ProcessId.CompareTo(b.ProcessId));
            apps.Add(new AppTraffic(path, together.Count == 1 ? together[0] : Sum(together), together));
        }
        return apps;
    }

    private static ProcessTrafficInfo Sum(List<ProcessTrafficInfo> processes) => new()
    {
        ProcessId = processes[0].ProcessId,
        ProcessName = processes[0].ProcessName,
        ProcessPath = processes[0].ProcessPath,
        FirstSeenAt = processes[0].FirstSeenAt,
        LastActivityAt = processes.Max(p => p.LastActivityAt),
        CurrentDownloadBytesPerSecond = processes.Sum(p => p.CurrentDownloadBytesPerSecond),
        CurrentUploadBytesPerSecond = processes.Sum(p => p.CurrentUploadBytesPerSecond),
        TotalBytesReceived = processes.Sum(p => p.TotalBytesReceived),
        TotalBytesSent = processes.Sum(p => p.TotalBytesSent),
        // They share one limit, but a process with nothing open when the rule was made hasn't got it yet.
        DownloadLimitBytesPerSecond = processes.Min(p => p.DownloadLimitBytesPerSecond),
        UploadLimitBytesPerSecond = processes.Min(p => p.UploadLimitBytesPerSecond),
        // Each one that shares the limit already says what they all move together.
        DownloadOverLimitBytesPerSecond = processes.Max(p => p.DownloadOverLimitBytesPerSecond),
        UploadOverLimitBytesPerSecond = processes.Max(p => p.UploadOverLimitBytesPerSecond),
        TrafficPriority = processes.Select(p => p.TrafficPriority).FirstOrDefault(p => p != TrafficPriority.Normal),
        IsBlocked = processes.Any(p => p.IsBlocked),
        StartedBy = processes.Select(p => p.StartedBy).FirstOrDefault(p => p is not null),
        Services = processes.Any(p => p.Services is not null)
            ? processes.SelectMany(p => p.Services ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : null
    };
}
