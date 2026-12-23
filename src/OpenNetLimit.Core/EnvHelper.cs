using System.Globalization;

namespace OpenNetLimit.Core;

public static class EnvHelper
{
    public static bool IsEnabled(string? value) =>
        value is not null
        && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A cache duration in hours, from a quarter hour to a week. Half an hour can be written 0.5 or
    /// 0,5 on any PC: read in the PC's own format, 0.5 was 5 hours where the dot groups thousands.
    /// </summary>
    public static TimeSpan CacheHours(string? value, double fallback) => TimeSpan.FromHours(
        double.TryParse(value?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) && !double.IsNaN(hours)
            ? Math.Clamp(hours, 0.25, 168)
            : fallback);
}
