using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>What helps someone pick a whole-PC limit in its dialog. Nothing here runs until its button is clicked.</summary>
/// <param name="Suggest">The limit the traffic history suggests, or null when the service doesn't answer.</param>
/// <param name="Check">The round trip check, made anew for each run.</param>
public sealed record PcLimitHelp(Func<Task<PcLimitSuggestion?>> Suggest, Func<RoundTripCheck> Check)
{
    public static string TextOf(PcLimitSuggestion? suggestion) =>
        suggestion is null ? LocalizationManager.Text("PcLimit_SuggestUnavailable")
        : suggestion.HighestDownloadBytesPerSecond <= 0 && suggestion.HighestUploadBytesPerSecond <= 0
            ? LocalizationManager.Text("PcLimit_SuggestNone")
        : LocalizationManager.Format("PcLimit_Suggested", PcLimitText.Rates(new WholePcLimit
        {
            DownloadBytesPerSecond = suggestion.HighestDownloadBytesPerSecond,
            UploadBytesPerSecond = suggestion.HighestUploadBytesPerSecond
        }));

    public static string TextOf(RoundTripStep step, long? quietMs) => step switch
    {
        RoundTripStep.WaitingForQuiet => LocalizationManager.Text("PcLimit_CheckWaitQuiet"),
        RoundTripStep.MeasuringQuiet => LocalizationManager.Text("PcLimit_CheckQuiet"),
        RoundTripStep.WaitingForDownload => LocalizationManager.Format("PcLimit_CheckWaitDownload", quietMs ?? 0),
        _ => LocalizationManager.Text("PcLimit_CheckDownload")
    };

    public static string TextOf(RoundTripReport report) => report.Outcome switch
    {
        RoundTripOutcome.Done => LocalizationManager.Format("PcLimit_CheckDone", report.QuietMs ?? 0, report.DownloadMs ?? 0,
            ProcessViewModel.FormatBytes(report.DownloadBytesPerSecond)),
        RoundTripOutcome.NoAnswer => LocalizationManager.Format("PcLimit_CheckNoAnswer", RoundTripCheck.Server),
        RoundTripOutcome.NeverQuiet => LocalizationManager.Text("PcLimit_CheckNeverQuiet"),
        _ => LocalizationManager.Format("PcLimit_CheckNoDownload", report.QuietMs ?? 0)
    };
}
