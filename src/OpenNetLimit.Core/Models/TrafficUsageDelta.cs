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

    /// <summary>
    /// How fast the internet line ran over the interval, on average. 0 when that says nothing about
    /// the line: too short an interval, or the whole-PC limit was holding it.
    /// </summary>
    public long LineDownloadBytesPerSecond { get; init; }

    /// <inheritdoc cref="LineDownloadBytesPerSecond"/>
    public long LineUploadBytesPerSecond { get; init; }
}

public sealed record ProcessUsageDelta(
    uint ProcessId,
    string ProcessName,
    long BytesReceived,
    long BytesSent);
