using System.ComponentModel;
using System.IO;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// What making a diagnostics file said, for the status bar, the parts it left out, and what to
/// check on this PC (the cautions <c>onl diagnose</c> prints too, here in the language picked).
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

        IReadOnlyList<string> warnings = [.. result.Warnings.Select(DiagnoseWarningText.For)];
        var saved = warnings.Count == 0
            ? LocalizationManager.Format("Diagnose_Saved", result.OutputPath)
            : LocalizationManager.Format("Diagnose_SavedWithWarnings", result.OutputPath, LocalizationManager.JoinSentences(warnings));
        IReadOnlyList<string> cautions = [.. result.Cautions.Select(DiagnoseCautionText.For)];
        if (cautions.Count > 0)
            saved = LocalizationManager.JoinSentences([saved, LocalizationManager.Format("Diagnose_Cautions", LocalizationManager.JoinSentences(cautions))]);
        try
        {
            showFile(result.OutputPath);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new DiagnosticsOutcome($"{saved} {LocalizationManager.Format("Diagnose_CantShow", ex.Message)}",
                IsError: true, warnings, cautions);
        }
        return new DiagnosticsOutcome(saved, IsError: false, warnings, cautions);
    }
}

/// <summary>
/// Says a part the diagnostics bundle left out in the language picked. Core hands over what kind it
/// is, what couldn't be read and what Windows or the service said, and keeps its English for
/// <c>onl diagnose</c>.
/// </summary>
internal static class DiagnoseWarningText
{
    public static string For(DiagnoseWarning warning)
    {
        var key = "DiagnoseWarning_" + warning.Kind;
        var text = LocalizationManager.Text(key);
        // One the app has no words for is said in the English it came with.
        if (text == key)
            return warning.Text;
        // A kind that names what couldn't be read has it first, then what went wrong, which stays as it came.
        object[] values = warning.Subject is { } subject
            ? [subject, warning.Detail ?? string.Empty]
            : [warning.Detail ?? string.Empty];
        return LocalizationManager.Format(key, values);
    }
}

/// <summary>
/// Says a caution from the diagnostics bundle in the language picked. Core hands over what kind it is
/// and its values, and keeps its English for <c>onl diagnose</c>.
/// </summary>
internal static class DiagnoseCautionText
{
    public static string For(DiagnoseCaution caution) => caution switch
    {
        { Kind: DiagnoseCautionKind.TrafficShaper, Shaper: { } shaper, TurnOffKey: { } key } when TurnOff(key) is { } turnOff =>
            LocalizationManager.Format("Caution_TrafficShaper", shaper, turnOff),
        { Kind: DiagnoseCautionKind.ReadableVirusTotalKey, Variable: { } variable } =>
            LocalizationManager.Format(caution.KeySaved ? "Caution_VirusTotalKeyReadableSaved" : "Caution_VirusTotalKeyReadable", variable),
        // One the app has no words for is said in the English it came with.
        _ => caution.Text
    };

    private static string? TurnOff(string key)
    {
        var name = "Caution_TurnOff_" + key;
        var text = LocalizationManager.Text(name);
        return text == name ? null : text;
    }
}
