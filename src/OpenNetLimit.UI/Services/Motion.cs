using System.Windows;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// The app's animation lengths. "Animation effects" switched off in Windows turns them off here too.
/// Read once at startup, since templates keep the value they were built with.
/// </summary>
public static class Motion
{
    /// <summary>Hover and press feedback on buttons.</summary>
    public static Duration Quick { get; } = new(IsEnabled ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero);

    /// <summary>A notice sliding in or a panel appearing.</summary>
    public static Duration Enter { get; } = new(IsEnabled ? TimeSpan.FromMilliseconds(200) : TimeSpan.Zero);

    /// <summary>How far loading rows fade on each pulse. All the way up means they hold still.</summary>
    public static double PulseLow { get; } = IsEnabled ? 0.45 : 1;

    /// <summary>Charts divide by this, so "off" is one millisecond and not zero.</summary>
    public static TimeSpan ChartSpeed { get; } = TimeSpan.FromMilliseconds(IsEnabled ? 200 : 1);

    public static bool IsEnabled => SystemParameters.ClientAreaAnimation && !MarketingCapture.IsEnabled;
}
