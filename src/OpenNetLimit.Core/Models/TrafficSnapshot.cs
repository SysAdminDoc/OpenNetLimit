namespace OpenNetLimit.Core.Models;

public class TrafficSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<ProcessTrafficInfo> Processes { get; init; } = [];

    /// <summary>
    /// The speed of the whole PC. What goes through a VPN counts once, so with one up this is less
    /// than <see cref="Processes"/> add up to.
    /// </summary>
    public long TotalDownloadBytesPerSecond { get; init; }

    /// <inheritdoc cref="TotalDownloadBytesPerSecond"/>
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
