using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using OpenNetLimit.Core.Diagnostics;

namespace OpenNetLimit.UI.Services;

/// <summary>How Windows starts the service, as <c>sc qc</c> reports it.</summary>
public enum ServiceStartType { Automatic, Manual, Disabled }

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

    /// <param name="setAutomatic">
    /// Sets it to start with Windows first, in the same administrator prompt. Setup sets
    /// <c>start= auto</c>, so that's what it goes back to.
    /// </param>
    internal static ProcessStartInfo BuildStartInfo(bool setAutomatic = false)
    {
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        var name = ServiceStatusTracker.ServiceName;
        if (!setAutomatic)
        {
            var startInfo = UiPreferences.BuildElevationStartInfo(sc, ["start", name])!;
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
            return startInfo;
        }
        // cmd runs the start only when the change worked, and exits with the error of whichever
        // failed. Its own quoting, so the line is written out rather than escaped for a program.
        var both = UiPreferences.BuildElevationStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))!;
        both.Arguments = $"/c \"\"{sc}\" config {name} start= auto && \"{sc}\" start {name}\"";
        both.WindowStyle = ProcessWindowStyle.Hidden;
        return both;
    }

    /// <summary>Sets the running service to start with Windows, as administrator, and leaves it running.</summary>
    internal static ProcessStartInfo BuildStartWithWindowsInfo()
    {
        var startInfo = UiPreferences.BuildElevationStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"),
            ["config", ServiceStatusTracker.ServiceName, "start=", "auto"])!;
        startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        return startInfo;
    }

    /// <summary>
    /// How Windows starts the service, read from the registry instead of running <c>sc qc</c>, so the
    /// once-a-minute check while connected starts no process.
    /// </summary>
    internal static ServiceStartType? ReadRegisteredStartType() =>
        StartTypeFor(ServiceStartValue.Read(ServiceStatusTracker.ServiceName));

    /// <summary>The start type a registry Start value stands for, or null for any other value or none.</summary>
    internal static ServiceStartType? StartTypeFor(int? startValue) => startValue switch
    {
        ServiceStartValue.Automatic => ServiceStartType.Automatic,
        ServiceStartValue.Manual => ServiceStartType.Manual,
        ServiceStartValue.Disabled => ServiceStartType.Disabled,
        _ => null
    };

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

    /// <summary>How Windows starts the service, or null when it doesn't say, as when it isn't installed.</summary>
    internal static async Task<ServiceStartType?> ReadStartTypeAsync()
    {
        try
        {
            return StartTypeIn(await new DiagnoseSources().QueryServiceConfig(ServiceStatusTracker.ServiceName, CancellationToken.None));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the start type from what <c>sc qc</c> prints, the number after the service's type:
    /// 2 is with Windows, delayed or not, 3 by hand and 4 not at all. The words follow Windows' language.
    /// </summary>
    internal static ServiceStartType? StartTypeIn(string configOutput)
    {
        var numbers = Regex.Matches(configOutput, @":\s*(\d+)\b").Select(match => match.Groups[1].Value).ToList();
        return numbers.Count < 2 ? null : numbers[1] switch
        {
            "2" => ServiceStartType.Automatic,
            "3" => ServiceStartType.Manual,
            "4" => ServiceStartType.Disabled,
            _ => null
        };
    }

    /// <summary>Reads the numbers <c>sc query</c> prints: the type, the state, then the exit code. The words around them follow Windows' language.</summary>
    internal static int? StopCodeIn(string queryOutput)
    {
        const string stopped = "1";
        var numbers = Regex.Matches(queryOutput, @":\s*(\d+)\b").Select(match => match.Groups[1].Value).ToList();
        return numbers.Count >= 3 && numbers[1] == stopped && int.TryParse(numbers[2], out var code) ? code : null;
    }
}
