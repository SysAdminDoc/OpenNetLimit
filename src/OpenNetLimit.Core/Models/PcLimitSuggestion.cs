namespace OpenNetLimit.Core.Models;

/// <summary>
/// A whole-PC limit that sits a little under the line's real speed, from the highest speed in the
/// traffic history. 0 in a direction means no speed was recorded that way yet.
/// </summary>
public sealed record PcLimitSuggestion
{
    /// <summary>How much of the highest speed to offer. A limit at the full speed leaves the queue with the router, which is what makes calls stutter.</summary>
    public const int Percent = 90;

    public long HighestDownloadBytesPerSecond { get; init; }
    public long HighestUploadBytesPerSecond { get; init; }

    public long DownloadBytesPerSecond => HighestDownloadBytesPerSecond * Percent / 100;
    public long UploadBytesPerSecond => HighestUploadBytesPerSecond * Percent / 100;
}
