namespace OpenNetLimit.Core.Models;

public class TrafficSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<ProcessTrafficInfo> Processes { get; init; } = [];
    public long TotalDownloadBytesPerSecond { get; init; }
    public long TotalUploadBytesPerSecond { get; init; }

    /// <summary>
    /// The part of <see cref="TotalDownloadBytesPerSecond"/> that came over the internet. The rest
    /// came from the local network or from another program on this PC. Null from a service older
    /// than the split.
    /// </summary>
    public long? InternetDownloadBytesPerSecond { get; init; }

    /// <summary><see cref="InternetDownloadBytesPerSecond"/> for uploads.</summary>
    public long? InternetUploadBytesPerSecond { get; init; }
}
