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

    /// <summary>Which traffic it counts.</summary>
    public static string Scope(WholePcLimit limit) => LocalizationManager.Text(
        limit.IsOff ? "PcLimit_OffHint"
        : limit.IncludeLan ? "PcLimit_WithLan"
        : "PcLimit_InternetOnly");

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
    public static WholePcLimitChange FromDialog(long? downloadKBps, long? uploadKBps, bool? includeLan) =>
        FromDialog(downloadKBps, uploadKBps, includeLan, RateDisplayUnit.BytesPerSecond);

    public static WholePcLimitChange FromDialog(long? downloadUnits, long? uploadUnits, bool? includeLan, RateDisplayUnit unit)
    {
        var unitBytes = DisplayUnits.InputUnitBytes(unit);
        return new WholePcLimitChange
        {
            DownloadBytesPerSecond = downloadUnits * unitBytes,
            UploadBytesPerSecond = uploadUnits * unitBytes,
            IncludeLan = includeLan
        };
    }
}
