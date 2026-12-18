namespace OpenNetLimit.Core;

/// <summary>
/// Shared human-readable byte-rate and byte-volume formatters used across the engine, service, and UI.
/// </summary>
public static class ByteFormatting
{
    public static string FormatRate(long bytesPerSecond) => bytesPerSecond switch
    {
        < 1024 => $"{bytesPerSecond} B/s",
        < 1024 * 1024 => $"{bytesPerSecond / 1024.0:F1} KB/s",
        < 1024 * 1024 * 1024 => $"{bytesPerSecond / (1024.0 * 1024):F1} MB/s",
        _ => $"{bytesPerSecond / (1024.0 * 1024 * 1024):F2} GB/s"
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
    };
}
