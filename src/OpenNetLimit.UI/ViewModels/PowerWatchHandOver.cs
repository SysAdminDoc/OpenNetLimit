using System.Globalization;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// A running power watch on its way to the copy of the app that "Restart as administrator"
/// starts, as command-line arguments. Without it the watch would end with the old window and the
/// PC would stay on all night.
/// </summary>
/// <param name="Armed">The transfer was already seen running, so quiet counts from the start.</param>
internal sealed record PowerWatchHandOver(TransferPowerWatchConfig Config, bool Armed)
{
    private const string Option = "--power-watch";

    /// <summary>The option and its value. The program's name comes last, since it can hold anything.</summary>
    public string[] ToArguments() =>
    [
        Option,
        string.Join('|',
            Config.Action.ToString(),
            Config.ThresholdBytesPerSecond.ToString(CultureInfo.InvariantCulture),
            ((long)Config.QuietDuration.TotalSeconds).ToString(CultureInfo.InvariantCulture),
            Armed ? "armed" : "waiting",
            Config.ProcessName)
    ];

    /// <summary>The watch in the arguments, or null when there's none or it doesn't read as one.</summary>
    public static PowerWatchHandOver? FromArguments(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (!args[i].Equals(Option, StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = args[i + 1].Split('|', 5);
            return parts.Length == 5
                && Enum.TryParse(parts[0], out PowerWatchAction action) && Enum.IsDefined(action)
                && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var threshold) && threshold > 0
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && seconds >= 60 && seconds <= TransferPowerWatchConfig.MaxQuietMinutes * 60
                && !string.IsNullOrWhiteSpace(parts[4])
                    ? new PowerWatchHandOver(
                        new TransferPowerWatchConfig(parts[4], action, threshold, TimeSpan.FromSeconds(seconds)),
                        parts[3] == "armed")
                    : null;
        }
        return null;
    }
}
