using OpenNetLimit.Core;

namespace OpenNetLimit.CLI;

/// <summary>What <c>onl pc-limit check</c> says as it goes, and what it found.</summary>
internal static class RoundTripText
{
    public static string Of(RoundTripStep step, long? quietMs) => step switch
    {
        RoundTripStep.WaitingForQuiet => "Something is downloading. Stop it, and the check goes on by itself.",
        RoundTripStep.MeasuringQuiet => "Measuring with the line quiet. This takes about 10 seconds.",
        RoundTripStep.WaitingForDownload => $"{quietMs} ms with the line quiet. Now start a big download, and the check goes on by itself.",
        _ => "Measuring during your download. This takes about 10 seconds."
    };

    public static string Of(RoundTripReport report) => report.Outcome switch
    {
        RoundTripOutcome.Done =>
            $"Round trip: {report.QuietMs} ms with the line quiet, {report.DownloadMs} ms during your download at {ByteFormatting.FormatRate(report.DownloadBytesPerSecond)}.",
        RoundTripOutcome.NoAnswer =>
            $"Error: {RoundTripCheck.Server} didn't answer. The network or a firewall may block pings.",
        RoundTripOutcome.NeverQuiet =>
            "Error: downloads kept running, so there was no quiet moment to measure. Stop them and try again.",
        _ => $"Error: no big download ran, so there's only the {report.QuietMs} ms with the line quiet to go by."
    };
}
