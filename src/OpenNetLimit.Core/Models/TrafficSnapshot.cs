namespace OpenNetLimit.Core.Models;

public class TrafficSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<ProcessTrafficInfo> Processes { get; init; } = [];
    public long TotalDownloadBytesPerSecond { get; init; }
    public long TotalUploadBytesPerSecond { get; init; }

    /// <summary>The part of the download speed the whole-PC limit counts as internet traffic.</summary>
    public long InternetDownloadBytesPerSecond { get; init; }
}
