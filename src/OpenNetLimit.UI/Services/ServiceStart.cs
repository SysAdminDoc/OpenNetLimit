using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using OpenNetLimit.Core.Diagnostics;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Starts the stopped service through Windows' service controller, as administrator. What the
/// controller prints can't be read across the prompt, but its exit code is the Windows error it
/// prints, so the text comes from that.
/// </summary>
internal static class ServiceStart
{
    /// <summary>The service was running already, so all that's left is for it to answer.</summary>
    internal const int AlreadyRunning = 1056;

    /// <summary>How long a started service gets to answer.</summary>
    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    internal static ProcessStartInfo BuildStartInfo()
    {
        var startInfo = UiPreferences.BuildElevationStartInfo(
            Path.Combine(Environment.SystemDirectory, "sc.exe"), ["start", ServiceStatusTracker.ServiceName])!;
        startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        return startInfo;
    }

    /// <summary>Runs it to the end and returns its exit code, or null when the administrator prompt was declined.</summary>
    internal static async Task<int?> RunAsync(ProcessStartInfo startInfo)
    {
        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("sc.exe didn't start.");
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (UiPreferences.IsUacCancelled(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// The Windows error the service stopped with, 0 when it gave none. Null while it isn't stopped,
    /// or when Windows doesn't say.
    /// </summary>
    internal static async Task<int?> ReadStopCodeAsync()
    {
        try
        {
            return StopCodeIn(await new DiagnoseSources().QueryService(ServiceStatusTracker.ServiceName, CancellationToken.None));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Reads the numbers <c>sc query</c> prints: the type, the state, then the exit code. The words around them follow Windows' language.</summary>
    internal static int? StopCodeIn(string queryOutput)
    {
        const string stopped = "1";
        var numbers = Regex.Matches(queryOutput, @":\s*(\d+)\b").Select(match => match.Groups[1].Value).ToList();
        return numbers.Count >= 3 && numbers[1] == stopped && int.TryParse(numbers[2], out var code) ? code : null;
    }
}
