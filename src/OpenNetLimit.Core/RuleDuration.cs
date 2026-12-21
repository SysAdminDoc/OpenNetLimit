using System.Globalization;

namespace OpenNetLimit.Core;

/// <summary>
/// Parses human-readable temporary rule durations (such as "15m", "1h", "4h", "1h30m", "2d")
/// and comma-separated ISO country codes shared by the UI and CLI.
/// </summary>
public static class RuleDuration
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(365);

    /// <summary>
    /// Parses a positive duration made of one or more &lt;number&gt;&lt;unit&gt; segments
    /// (s = seconds, m = minutes, h = hours, d = days), up to 365 days.
    /// </summary>
    public static bool TryParse(string? text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var span = text.AsSpan().Trim();
        int i = 0;
        long totalSeconds = 0;
        bool sawAny = false;

        while (i < span.Length)
        {
            int numStart = i;
            while (i < span.Length && char.IsAsciiDigit(span[i]))
                i++;
            if (i == numStart || i >= span.Length)
                return false;

            if (!long.TryParse(span[numStart..i], NumberStyles.None, CultureInfo.InvariantCulture, out long value))
                return false;

            char unit = char.ToLowerInvariant(span[i++]);
            long multiplier = unit switch
            {
                's' => 1,
                'm' => 60,
                'h' => 3600,
                'd' => 86400,
                _ => 0
            };
            if (multiplier == 0)
                return false;

            if (value > (long)MaxDuration.TotalSeconds / multiplier)
                return false;

            long addSeconds = value * multiplier;
            if (totalSeconds > (long)MaxDuration.TotalSeconds - addSeconds)
                return false;

            totalSeconds += addSeconds;
            sawAny = true;
        }

        if (!sawAny || totalSeconds <= 0)
            return false;

        duration = TimeSpan.FromSeconds(totalSeconds);
        return true;
    }

    public static DateTime ActiveUntilFrom(TimeSpan duration, DateTime? utcNow = null)
    {
        var now = utcNow is { } t
            ? (t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc))
            : DateTime.UtcNow;
        return now.Add(duration);
    }

    /// <summary>
    /// Parses comma- or space-separated 2-letter ASCII ISO country codes into a distinct uppercase array.
    /// Empty or whitespace returns true with <paramref name="codes"/> set to null.
    /// </summary>
    public static bool TryParseCountryCodes(string? text, out string[]? codes)
    {
        codes = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var parts = text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return true;

        var list = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part.Length != 2 || !char.IsAsciiLetter(part[0]) || !char.IsAsciiLetter(part[1]))
                return false;
            var upper = part.ToUpperInvariant();
            if (!list.Contains(upper, StringComparer.Ordinal))
                list.Add(upper);
        }
        codes = list.ToArray();
        return true;
    }
}
