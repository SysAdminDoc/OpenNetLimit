using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using OpenNetLimit.Core.Diagnostics;

namespace OpenNetLimit.UI.Services;

/// <summary>How one thing the setup needs stands: there, missing, or not known.</summary>
internal enum CheckMark
{
    Ok,
    Missing,
    Unknown
}

/// <summary>What the service can be asked to do from the setup: nothing, start, or install.</summary>
internal enum ServiceFix
{
    None,
    Start,
    Install
}

/// <summary>One line of the setup's checklist: its mark, what it says, and what a button beside it does.</summary>
internal sealed record CheckLine(CheckMark Mark, string Text, ServiceFix Fix = ServiceFix.None);

/// <summary>
/// The setup's live look at what OpenNetLimit needs: administrator rights in this window, and the
/// service installed and running. The ZIP carries Install-Service.ps1 beside the app, so there the
/// setup can install the service too.
/// </summary>
internal static class SetupCheck
{
    /// <summary>The script that installs the service from the ZIP, null when the app didn't come with one.</summary>
    internal static string? InstallScript
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Install-Service.ps1");
            return File.Exists(path) ? path : null;
        }
    }

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static CheckLine Admin(bool isAdministrator) => isAdministrator
        ? new CheckLine(CheckMark.Ok, LocalizationManager.Text("Setup_CheckAdminYes"))
        : new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckAdminNo"));

    /// <param name="running">Whether Windows says the service is running, null when it didn't say.</param>
    internal static CheckLine Service(ServiceInstallState install, bool? running, bool canInstall) => install switch
    {
        ServiceInstallState.NotInstalled when canInstall =>
            new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckServiceMissing"), ServiceFix.Install),
        ServiceInstallState.NotInstalled =>
            new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckServiceMissingSetup")),
        ServiceInstallState.Installed when running == true =>
            new CheckLine(CheckMark.Ok, LocalizationManager.Text("Setup_CheckServiceRunning")),
        ServiceInstallState.Installed when running == false =>
            new CheckLine(CheckMark.Missing, LocalizationManager.Text("Setup_CheckServiceStopped"), ServiceFix.Start),
        _ => new CheckLine(CheckMark.Unknown, LocalizationManager.Text("Setup_CheckServiceUnknown"))
    };

    /// <summary>Reads whether the service runs, null when Windows doesn't say.</summary>
    internal static async Task<bool?> IsServiceRunningAsync()
    {
        try
        {
            return RunningIn(await new DiagnoseSources().QueryService(ServiceStatusTracker.ServiceName, CancellationToken.None));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Reads the state <c>sc query</c> prints, its second number, which is 4 while running. The words follow Windows' language.</summary>
    internal static bool? RunningIn(string queryOutput)
    {
        var numbers = Regex.Matches(queryOutput, @":\s*(\d+)\b").Select(match => match.Groups[1].Value).ToList();
        return numbers.Count >= 2 ? numbers[1] == "4" : null;
    }

    /// <summary>Runs Install-Service.ps1 as administrator, hidden. Null when it can't be started.</summary>
    internal static ProcessStartInfo? BuildInstallStartInfo(string script)
    {
        var startInfo = UiPreferences.BuildElevationStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script]);
        if (startInfo is not null)
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        return startInfo;
    }
}
