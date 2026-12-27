using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

public interface ITrafficMonitor
{
    /// <param name="namedAt">
    /// When <paramref name="processName"/> was read for the ID, when that was before now (a name
    /// read with the socket tables, say). The process may have exited since and left the ID to another.
    /// </param>
    /// <param name="namedAtTickMs">
    /// The same moment by <see cref="Environment.TickCount64"/>, when the caller read it. Setting
    /// the clock doesn't move the tick count, so the name is told old from new by it when it can be.
    /// </param>
    /// <param name="scope">
    /// The side of the network the bytes crossed (<see cref="PcLimitScope.ScopeOf"/>).
    /// <see cref="TrafficScope.All"/> is traffic that never left the PC: it shows in the speed and
    /// counts in no total, history or data cap.
    /// </param>
    /// <param name="repeated">
    /// The same bytes cross the network a second time, inside a VPN's tunnel or as its encrypted
    /// side, and count for the PC there. Here they count for the process alone.
    /// </param>
    void RecordBytes(uint processId, string processName, int byteCount, bool isUpload, string? processPath = null,
        DateTime? namedAt = null, long? namedAtTickMs = null, TrafficScope scope = TrafficScope.Internet,
        bool repeated = false);

    /// <summary>
    /// Counts bytes that crossed the internet line, headers and all, whichever program they belong
    /// to, for the highest speed seen. <paramref name="dataBytes"/> is the data among them, none
    /// for a bare acknowledgement.
    /// </summary>
    void RecordInternetBytes(int byteCount, int dataBytes, bool isUpload) { }

    /// <summary>All <see cref="RecordInternetBytes"/> counted since the service started.</summary>
    (long Received, long Sent) InternetBytesMoved => default;

    /// <summary>The data among <see cref="InternetBytesMoved"/>, without headers or bare acknowledgements.</summary>
    (long Received, long Sent) InternetDataMoved => default;

    ProcessTrafficInfo? GetProcessInfo(uint processId);
    IReadOnlyList<ProcessTrafficInfo> GetAllProcesses();

    /// <summary>
    /// What every process moved since the service started, for counting quotas. Unlike
    /// <see cref="GetAllProcesses"/> it keeps processes that exited, under their name, path and services.
    /// </summary>
    IReadOnlyList<ProcessTrafficInfo> GetUsageTotals() => GetAllProcesses();

    TrafficSnapshot TakeSnapshot();

    /// <summary>The raw byte deltas each process moved since the previous call, for the usage history.</summary>
    TrafficUsageDelta TakeUsage();

    /// <summary>The last 20 times a limit didn't hold since the service started, newest first.</summary>
    IReadOnlyList<LimitOverrun> GetLimitOverruns() => [];

    event Action<TrafficSnapshot>? OnSnapshot;
}
