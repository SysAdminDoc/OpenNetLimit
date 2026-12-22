using System.Globalization;

namespace OpenNetLimit.Core;

public enum RateDisplayUnit
{
    BytesPerSecond,
    BitsPerSecond
}

/// <summary>
/// Shared human-readable byte-rate and byte-volume formatters used across the engine, service, and UI.
/// </summary>
public static class ByteFormatting
{
    public static string FormatRate(long bytesPerSecond) =>
        FormatRate(bytesPerSecond, RateDisplayUnit.BytesPerSecond);

    public static string FormatRate(long bytesPerSecond, RateDisplayUnit unit)
    {
        if (unit == RateDisplayUnit.BitsPerSecond)
        {
            if (bytesPerSecond <= 0)
                return "0 bps";
            double bits = bytesPerSecond * 8.0;
            return bits switch
            {
                < 1_000.0 => string.Create(CultureInfo.InvariantCulture, $"{bits:F0} bps"),
                < 1_000_000.0 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000.0:F1} Kbps"),
                < 1_000_000_000.0 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000.0:F1} Mbps"),
                _ => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000_000.0:F2} Gbps")
            };
        }

        if (bytesPerSecond <= 0)
            return "0 B/s";
        return bytesPerSecond switch
        {
            < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond} B/s"),
            < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond / 1024.0:F1} KB/s"),
            < 1024 * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond / (1024.0 * 1024):F1} MB/s"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond / (1024.0 * 1024 * 1024):F2} GB/s")
        };
    }

    public static string FormatRateAxis(double bytesPerSecond, RateDisplayUnit unit)
    {
        double clamped = Math.Max(0.0, bytesPerSecond);
        if (unit == RateDisplayUnit.BitsPerSecond)
        {
            double bits = clamped * 8.0;
            if (bits >= 1_000_000_000.0)
                return string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000_000.0:F1} Gbps");
            if (bits >= 1_000_000.0)
                return string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000.0:F0} Mbps");
            if (bits >= 1_000.0)
                return string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000.0:F0} Kbps");
            return string.Create(CultureInfo.InvariantCulture, $"{bits:F0} bps");
        }

        if (clamped >= 1024.0 * 1024.0 * 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / (1024.0 * 1024.0 * 1024.0):F1} GB/s");
        if (clamped >= 1024.0 * 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / (1024.0 * 1024.0):F0} MB/s");
        if (clamped >= 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / 1024.0:F0} KB/s");
        return string.Create(CultureInfo.InvariantCulture, $"{clamped:F0} B/s");
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB"),
        < 1024 * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):F1} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):F2} GB")
    };
}
