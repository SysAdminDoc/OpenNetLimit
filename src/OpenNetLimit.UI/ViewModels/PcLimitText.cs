using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>How the whole-PC limit reads on the Realtime tab.</summary>
internal static class PcLimitText
{
    /// <summary>The rates it caps, or "Off".</summary>
    public static string Rates(WholePcLimit limit)
    {
        if (limit.IsOff)
            return LocalizationManager.Text("PcLimit_Off");
        var parts = new List<string>(2);
        if (limit.DownloadBytesPerSecond > 0)
            parts.Add($"↓ {ProcessViewModel.FormatBytes(limit.DownloadBytesPerSecond)}");
        if (limit.UploadBytesPerSecond > 0)
            parts.Add($"↑ {ProcessViewModel.FormatBytes(limit.UploadBytesPerSecond)}");
        return string.Join("  ", parts);
    }

    /// <summary>Which traffic it counts, how many of the apps in the list are left out of it, and whether it follows the line.</summary>
    public static string Scope(WholePcLimit limit, int leftOut = 0)
    {
        if (limit.IsOff)
            return LocalizationManager.Text("PcLimit_OffHint");
        var scope = leftOut > 0
            ? LocalizationManager.Format(limit.IncludeLan ? "PcLimit_WithLanLeftOut" : "PcLimit_InternetOnlyLeftOut", leftOut)
            : LocalizationManager.Text(limit.IncludeLan ? "PcLimit_WithLan" : "PcLimit_InternetOnly");
        return limit.FollowLine ? LocalizationManager.Format("PcLimit_Following", scope) : scope;
    }

    /// <summary>A rate in the dialog's KB/s. Anything above 0 shows as at least 1.</summary>
    public static long Kilobytes(long bytesPerSecond) =>
        InputUnits(bytesPerSecond, RateDisplayUnit.BytesPerSecond);

    /// <summary>A rate in the dialog's active input unit (KB/s or Kbps). Anything above 0 shows as at least 1.</summary>
    public static long InputUnits(long bytesPerSecond, RateDisplayUnit unit)
    {
        var unitBytes = DisplayUnits.InputUnitBytes(unit);
        return bytesPerSecond <= 0 ? 0 : Math.Max(1, bytesPerSecond / unitBytes);
    }

    /// <summary>
    /// The change to send once the dialog closes with OK. Null is a box left alone, which the
    /// service keeps as it is when the change arrives, exactly: OK on a rate set in bytes
    /// elsewhere (1,000,000 B/s shows as 976 KB/s) doesn't round it down or start its bucket
    /// over, and a change made from the CLI while the dialog was open isn't undone, even one the
    /// app hasn't read yet. A box typed in is what it says, even when that's the number it showed.
    /// </summary>
    public static WholePcLimitChange FromDialog(long? downloadBytes, long? uploadBytes, bool? includeLan,
        bool? followLine = null) => new()
    {
        DownloadBytesPerSecond = downloadBytes,
        UploadBytesPerSecond = uploadBytes,
        IncludeLan = includeLan,
        FollowLine = followLine
    };
}
