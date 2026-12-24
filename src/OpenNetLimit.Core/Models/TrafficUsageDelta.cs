namespace OpenNetLimit.Core.Models;

/// <summary>
/// Raw byte deltas transferred since the previous <c>TakeUsage()</c> call, used to persist
/// hourly/daily traffic history without overloading per-second rate fields.
/// </summary>
public sealed class TrafficUsageDelta
{
    /// <summary>When the deltas were read, in UTC. The history counts them in that hour and day.</summary>
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<ProcessUsageDelta> Processes { get; init; } = [];
    public long TotalBytesReceived { get; init; }
    public long TotalBytesSent { get; init; }
}

public sealed record ProcessUsageDelta(
    uint ProcessId,
    string ProcessName,
    long BytesReceived,
    long BytesSent);
