using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

public interface IRateLimiter
{
    bool TryConsume(uint processId, int byteCount, bool isUpload);
    TimeSpan GetDelay(uint processId, int byteCount, bool isUpload);

    /// <summary>
    /// Charges a packet to the process's limit and gives how long it has to wait before it goes
    /// out. False means it would wait longer than <paramref name="maxDelay"/>: it was not charged
    /// and should be dropped. A process without a limit always gets true and no delay, a blocked
    /// one always gets false.
    /// </summary>
    bool TryReserve(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay);

    /// <summary>
    /// Like the other overload, and with <paramref name="wholePc"/> also charges the whole-PC
    /// limit. The packet waits for whichever limit needs longer. When either would make it wait
    /// past <paramref name="maxDelay"/>, neither is charged. <paramref name="headerBytes"/> is what
    /// the packet takes on the line besides its data, which only the whole-PC limit counts.
    /// </summary>
    bool TryReserve(uint processId, int byteCount, bool isUpload, bool wholePc, TimeSpan maxDelay, out TimeSpan delay,
        int headerBytes = 0);

    /// <summary>
    /// Charges only the whole-PC limit, for traffic no app limit applies to. False means it would
    /// wait longer than <paramref name="maxDelay"/>: nothing was charged and it should be dropped.
    /// With no whole-PC limit that way it's always true and no delay.
    /// </summary>
    bool TryReserveWholePc(int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay) =>
        TryReserveWholePc(0, byteCount, isUpload, maxDelay, out delay);

    /// <summary>
    /// Like the other overload, charged to <paramref name="processId"/>'s share of the whole-PC
    /// limit: apps that fill it split it by their <see cref="TrafficPriority"/>.
    /// </summary>
    bool TryReserveWholePc(uint processId, int byteCount, bool isUpload, TimeSpan maxDelay, out TimeSpan delay);

    /// <summary>
    /// Charges the whole-PC limit for a packet that goes out right away whatever the limit has left,
    /// a bare ACK, so the packets after it wait a little longer. These can use up to three quarters
    /// of the limit. Past that they aren't charged, or a fast download's ACKs would leave a slow
    /// upload limit no room for any data.
    /// </summary>
    void ChargeWholePc(int byteCount, bool isUpload) { }

    /// <summary>
    /// How the process shares the whole-PC limit. It lasts until <see cref="RemoveLimit"/>, and a
    /// <see cref="Block"/> or a change of rates keeps it.
    /// </summary>
    void SetPriority(uint processId, TrafficPriority priority);

    /// <summary>Normal unless <see cref="SetPriority"/> said otherwise.</summary>
    TrafficPriority PriorityOf(uint processId);

    /// <summary>Leaves the process out of the whole-PC limit, for as long as <see cref="SetPriority"/> lasts.</summary>
    void SetSkipsPcLimit(uint processId, bool skips) { }

    /// <summary>Whether <see cref="SetSkipsPcLimit"/> left the process out of the whole-PC limit.</summary>
    bool SkipsPcLimit(uint processId) => false;

    /// <summary>The limit on the whole PC's traffic, or null when there's none.</summary>
    WholePcLimit? PcLimit { get; }

    /// <summary>Sets the whole-PC limit. Null, or 0 both ways, turns it off.</summary>
    void SetPcLimit(WholePcLimit? limit);

    /// <summary>The rates a process is limited to, 0 for a direction without a limit.</summary>
    bool TryGetLimit(uint processId, out long downloadBytesPerSecond, out long uploadBytesPerSecond);
    void SetLimit(uint processId, long downloadBytesPerSecond, long uploadBytesPerSecond);

    /// <summary>
    /// Like the other overload, and processes given the same <paramref name="sharedBy"/> get the
    /// rates once between them. Null gives the process the limit to itself.
    /// </summary>
    void SetLimit(uint processId, long downloadBytesPerSecond, long uploadBytesPerSecond, string? sharedBy) =>
        SetLimit(processId, downloadBytesPerSecond, uploadBytesPerSecond);

    /// <summary>
    /// The app a process belongs to. The processes of an app take one share of the whole-PC limit
    /// between them; a process with none (null) takes a share of its own.
    /// </summary>
    void SetApp(uint processId, string? app) { }

    /// <summary>
    /// The number a process's share goes by: one all of its app's processes have, or its own ID.
    /// An app's number is never a process ID.
    /// </summary>
    long ShareOf(uint processId) => processId;

    /// <summary>
    /// Drops all of the process's traffic until <see cref="SetLimit"/> or
    /// <see cref="RemoveLimit"/> replaces the block. A used-up quota with the Block action sets it.
    /// </summary>
    void Block(uint processId);
    bool IsBlocked(uint processId);
    void RemoveLimit(uint processId);
    void RemoveAll();
    bool HasLimit(uint processId);

    /// <summary>Whether the process has a download or upload rate cap (excluding priority-only entries).</summary>
    bool HasRateLimit(uint processId) =>
        TryGetLimit(processId, out var dl, out var ul) && (dl > 0 || ul > 0);

    /// <summary>Whether the process was given a limit with nothing to share it by, so it has the limit to itself.</summary>
    bool HasOwnLimit(uint processId) => false;

    /// <summary>
    /// Replaces the set of active connection-filtered rule rate limits. Rules whose rates did not
    /// change keep their existing buckets; rules absent from <paramref name="activeLimits"/> are removed.
    /// </summary>
    void SyncRuleLimits(IReadOnlyDictionary<Guid, (long Download, long Upload)> activeLimits) { }

    /// <summary>Sets or updates a per-rule rate limit for a connection-filtered Limit rule.</summary>
    void SetRuleLimit(Guid ruleId, long downloadBytesPerSecond, long uploadBytesPerSecond) { }

    /// <summary>Whether a connection-filtered rule has an active cap in the given direction.</summary>
    bool HasRuleRateLimit(Guid ruleId, bool isUpload) => false;

    /// <summary>Sets or clears a process's used-up quota throttle (applies even under connection-filtered rules).</summary>
    void SetQuotaThrottle(uint processId, long bytesPerSecond) { }

    /// <summary>
    /// Like the other overload, and processes given the same <paramref name="sharedBy"/> get the
    /// rate once between them. Null gives the process the throttle to itself.
    /// </summary>
    void SetQuotaThrottle(uint processId, long bytesPerSecond, string? sharedBy) =>
        SetQuotaThrottle(processId, bytesPerSecond);

    /// <summary>Whether the process has an active used-up quota throttle.</summary>
    bool HasQuotaThrottle(uint processId) => false;

    /// <summary>
    /// Charges a packet to a connection-filtered rule's own token bucket (when <paramref name="ruleId"/>
    /// is non-empty), any active quota throttle on <paramref name="processId"/>, and optionally the
    /// whole-PC limit. Returns false if the process is blocked or any limit would exceed
    /// <paramref name="maxDelay"/>, leaving all buckets uncharged. <paramref name="headerBytes"/>
    /// count toward the whole-PC limit alone.
    /// </summary>
    bool TryReserveRule(Guid ruleId, uint processId, int byteCount, bool isUpload, bool wholePc,
        TimeSpan maxDelay, out TimeSpan delay, int headerBytes = 0)
    {
        delay = TimeSpan.Zero;
        if (IsBlocked(processId))
            return false;
        return wholePc
            ? TryReserveWholePc(processId, byteCount + headerBytes, isUpload, maxDelay, out delay)
            : true;
    }
}
