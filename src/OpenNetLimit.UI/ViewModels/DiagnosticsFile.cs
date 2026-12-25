using System.ComponentModel;
using System.IO;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// What making a diagnostics file said, for the status bar, the parts it left out, and what to
/// check on this PC (the cautions <c>onl diagnose</c> prints too).
/// </summary>
internal sealed record DiagnosticsOutcome(string Message, bool IsError, IReadOnlyList<string> Warnings,
    IReadOnlyList<string>? Cautions = null);

/// <summary>
/// Makes the same diagnostics file as <c>onl diagnose</c>, for people who never open a terminal:
/// the service's state over the pipe, the driver and Windows details, redacted and zipped into
/// <see cref="DiagnoseBundle.DefaultFolder"/>. Then it shows the file in its folder. A part it
/// can't read is left out and named in the message, and the rest is still saved.
/// </summary>
/// <param name="send">Sends one pipe command to the service and returns the reply, or null.</param>
/// <param name="showFile">Shows the saved file in its folder.</param>
internal sealed class DiagnosticsFile(
    Func<string, Task<string?>> send,
    Action<string> showFile,
    string? folder = null,
    string? dataDir = null,
    DiagnoseSources? sources = null)
{
    public async Task<DiagnosticsOutcome> CreateAsync()
    {
        DiagnoseResult result;
        try
        {
            // The Windows details come from programs it starts and waits on, and the zip is written
            // as it goes, so it runs off the window's thread.
            result = await Task.Run(() => DiagnoseBundle.CreateInFolderAsync(send, folder: folder, dataDir: dataDir, sources: sources));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or System.Security.SecurityException)
        {
            return new DiagnosticsOutcome(LocalizationManager.Format("Diagnose_Failed", ex.Message), IsError: true, []);
        }

        var saved = result.Warnings.Count == 0
            ? LocalizationManager.Format("Diagnose_Saved", result.OutputPath)
            : LocalizationManager.Format("Diagnose_SavedWithWarnings", result.OutputPath, string.Join(" ", result.Warnings));
        if (result.Cautions.Count > 0)
            saved += " " + LocalizationManager.Format("Diagnose_Cautions", string.Join(" ", result.Cautions));
        try
        {
            showFile(result.OutputPath);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new DiagnosticsOutcome($"{saved} {LocalizationManager.Format("Diagnose_CantShow", ex.Message)}",
                IsError: true, result.Warnings, result.Cautions);
        }
        return new DiagnosticsOutcome(saved, IsError: false, result.Warnings, result.Cautions);
    }
}
