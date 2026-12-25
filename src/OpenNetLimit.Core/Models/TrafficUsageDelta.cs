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

/// <param name="LocalBytesReceived">The part of <paramref name="BytesReceived"/> that came from the local network.</param>
/// <param name="LocalBytesSent">The part of <paramref name="BytesSent"/> that went to the local network.</param>
/// <param name="RepeatedBytesReceived">
/// The part of <paramref name="BytesReceived"/> that counts for the PC elsewhere
/// (<see cref="ProcessTrafficInfo.RepeatedBytesReceived"/>). None of it is in the local part.
/// </param>
/// <param name="RepeatedBytesSent"><paramref name="RepeatedBytesReceived"/> for uploads.</param>
public sealed record ProcessUsageDelta(
    uint ProcessId,
    string ProcessName,
    long BytesReceived,
    long BytesSent,
    long LocalBytesReceived = 0,
    long LocalBytesSent = 0,
    long RepeatedBytesReceived = 0,
    long RepeatedBytesSent = 0);
