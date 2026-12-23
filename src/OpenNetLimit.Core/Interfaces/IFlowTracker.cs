using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

public interface IFlowTracker
{
    /// <summary>Raised after a flow is registered, with the process it was registered to.</summary>
    event Action<uint, string, string?>? FlowRegistered;

    /// <param name="identifiedAt">
    /// When the process was last known to be the one named, if that was before now (a name read
    /// with the socket tables, say). It's what <see cref="ForgetProcess"/> goes by.
    /// </param>
    /// <param name="identifiedAtTickMs">
    /// The same moment by <see cref="Environment.TickCount64"/>, when the caller read it. Setting
    /// the clock doesn't move the tick count, so a forget that has one goes by it instead.
    /// </param>
    void RegisterFlow(FlowKey flowKey, uint processId, string processName, string? processPath,
        DateTime? identifiedAt = null, long? identifiedAtTickMs = null);
    void UnregisterFlow(FlowKey flowKey);
    uint? LookupProcessId(FlowKey flowKey);
    ConnectionInfo? LookupConnection(FlowKey flowKey);
    IReadOnlyList<ConnectionInfo> GetActiveConnections();
    IReadOnlyList<ConnectionInfo> GetConnectionsByProcess(uint processId);
    void PurgeStale(TimeSpan maxAge);

    /// <summary>
    /// Drops every flow, open or closed. For when the engine stops: nothing reports the end of a
    /// flow from then on, and one still going is found again by its socket after the next start.
    /// </summary>
    void Clear();

    /// <summary>
    /// Raised in <see cref="ForgetProcess"/> and <see cref="ForgetHeldProcess"/> before the flows
    /// go, with the process ID and the time the sweep goes by (null when everything of the ID
    /// goes), then the same time by the tick count when it has one, so whatever else could hand a
    /// late packet back to the process forgets it first, by the same cutoff.
    /// </summary>
    event Action<uint, DateTime?, long?>? ForgettingProcess;

    /// <summary>
    /// Drops the flows, open or closed, of a process that exited. Windows can give its ID to
    /// another process once it's let go, and a late packet on one of its flows would be
    /// credited to that process under the old one's name. When the ID may have gone to another
    /// process from <paramref name="identifiedBefore"/> on, only flows named before then go, and
    /// one named before then that's registered afterwards is turned away. Without it, nothing is
    /// known about who has the ID: every flow goes, and nothing new is left to turn a later one away.
    /// With <paramref name="identifiedBeforeTickMs"/>, the same cutoff by
    /// <see cref="Environment.TickCount64"/>, names that carry a tick count go by that instead, so
    /// the clock being set while the process ran can't spare an old name or drop a new one.
    /// </summary>
    void ForgetProcess(uint processId, DateTime? identifiedBefore = null, long? identifiedBeforeTickMs = null);

    /// <summary>
    /// Drops the flows of a process that exited while it was held, so no other process can have
    /// had its ID yet. Every flow of the ID goes, whenever it was named, and one named before now
    /// that's registered afterwards is turned away.
    /// </summary>
    void ForgetHeldProcess(uint processId);
}
