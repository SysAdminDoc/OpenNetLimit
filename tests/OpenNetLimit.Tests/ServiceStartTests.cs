using System.ComponentModel;
using System.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The strip's Start service button. Nothing here starts a program or asks for administrator rights.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class ServiceStartTests
{
    private const string StoppedByACrash = """
        SERVICE_NAME: OpenNetLimit
                TYPE               : 10  WIN32_OWN_PROCESS
                STATE              : 1  STOPPED
                WIN32_EXIT_CODE    : 1067  (0x42b)
                SERVICE_EXIT_CODE  : 0  (0x0)
                CHECKPOINT         : 0x0
                WAIT_HINT          : 0x0
        """;

    [Fact]
    public void StartService_IsOfferedForAStoppedService_AndSaysWhatWindowsAnswered() => WpfApp.Run(() =>
    {
        using var viewModel = new MainViewModel();
        ProcessStartInfo? ran = null;
        int? exitCode = 1058;
        viewModel.ReadServiceStopCode = () => Task.FromResult<int?>(null);
        viewModel.RunElevated = startInfo =>
        {
            ran = startInfo;
            Assert.False(viewModel.CanStartService);
            return Task.FromResult(exitCode);
        };
        string? Start()
        {
            Assert.True(viewModel.StartServiceAsync().IsCompletedSuccessfully);
            return viewModel.Notice.Text;
        }

        viewModel.StatusTracker.ConnectFailed(ServiceInstallState.NotInstalled, null);
        Assert.False(viewModel.OffersServiceStart);
        Assert.Contains("Install-Service.ps1", viewModel.StatusDetail);
        viewModel.StatusTracker.ConnectFailed(ServiceInstallState.Installed, null);
        Assert.True(viewModel.OffersServiceStart);

        // Windows refused to start it.
        Assert.EndsWith(new Win32Exception(1058).Message, Start());
        Assert.True(viewModel.Notice.IsError);
        Assert.Equal(("runas", ProcessWindowStyle.Hidden), (ran!.Verb, ran.WindowStyle));
        Assert.EndsWith("sc.exe", ran.FileName);
        Assert.Equal(["start", "OpenNetLimit"], ran.ArgumentList);
        Assert.True(viewModel.CanStartService);

        // It started, and stopped again.
        exitCode = 0;
        viewModel.ReadServiceStopCode = () => Task.FromResult(ServiceStart.StopCodeIn(StoppedByACrash));
        Assert.EndsWith(new Win32Exception(1067).Message, Start());

        // The administrator prompt was declined.
        exitCode = null;
        Assert.Null(Start());

        // It answers.
        exitCode = 0;
        viewModel.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        Assert.Equal(LocalizationManager.Text("ServiceStart_Done"), Start());
        Assert.False(viewModel.Notice.IsError);
        viewModel.Notice.Clear();
    });
}
