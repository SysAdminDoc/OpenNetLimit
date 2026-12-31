using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using OpenNetLimit.Core.Updates;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// What the Update button does: has <see cref="UpdateInstaller"/> download and check the setup, starts
/// it (it asks for administrator itself), and says how that went.
/// </summary>
/// <param name="start">Starts a program.</param>
internal sealed class UpdateInstall(UpdateInstaller installer, Action<ProcessStartInfo> start)
{
    public async Task<Notice> RunAsync(Version current, IProgress<int> progress, CancellationToken cancellationToken)
    {
        try
        {
            // It's written to disk and checked as it goes, so it runs off the window's thread.
            using var setup = await Task.Run(() => installer.DownloadAsync(current, progress, cancellationToken), cancellationToken);
            setup.Start(start);
            return new Notice(LocalizationManager.Format("Update_Started", setup.Version.ToString(3)));
        }
        catch (UpdateRefusedException ex)
        {
            return new Notice(ex.Problem switch
            {
                UpdateProblem.TurnedOff => LocalizationManager.Text("Update_TurnedOff"),
                UpdateProblem.NotNewer => LocalizationManager.Format("Update_NotNewer", ex.Found, current.ToString(3)),
                UpdateProblem.NoCheckedSetup => LocalizationManager.Format("Update_NoCheckedSetup", ex.Found),
                UpdateProblem.OtherAddress => LocalizationManager.Format("Update_OtherAddress", ex.Found),
                _ => LocalizationManager.Text("Update_Mismatch")
            }, IsError: true);
        }
        catch (Win32Exception ex) when (UiPreferences.IsUacCancelled(ex))
        {
            return new Notice(LocalizationManager.Text("Update_NotStarted"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
                                       or Win32Exception or InvalidOperationException)
        {
            return new Notice(LocalizationManager.Format("Update_Failed", ex.Message), IsError: true);
        }
    }
}
