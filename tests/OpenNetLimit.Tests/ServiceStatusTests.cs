using System.Globalization;
using System.Resources;
using System.Text.Json;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

public class ServiceStatusTests
{
    private static readonly JsonSerializerOptions ServiceJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static (ServiceStatusTracker Tracker, List<ServiceStatusView> Shown) NewTracker()
    {
        var tracker = new ServiceStatusTracker();
        var shown = new List<ServiceStatusView>();
        tracker.Changed += shown.Add;
        return (tracker, shown);
    }

    [Fact]
    public void ReconnectRetries_KeepTheFailureOnScreen()
    {
        var (tracker, shown) = NewTracker();

        for (var attempt = 0; attempt < 4; attempt++)
        {
            tracker.ConnectStarting();
            tracker.ConnectFailed(ServiceInstallState.Installed, "Service not running");
        }

        Assert.Equal(["Status_Connecting", "Status_ServiceNotRunning"], shown.Select(s => s.TextKey));
    }

    [Theory]
    [InlineData(ServiceInstallState.Installed)]
    [InlineData(ServiceInstallState.NotInstalled)]
    public void AnotherProgramOnTheServicesPipe_IsNamed_WithWhatToDo(ServiceInstallState install)
    {
        var (tracker, _) = NewTracker();
        var impostor = new NotTheServiceException("squatter", 4321);

        tracker.ConnectFailed(install, impostor.Message, impostor);

        Assert.Equal(ConnectionState.Error, tracker.Current.State);
        Assert.Equal("Status_NotTheService", tracker.Current.TextKey);
        Assert.Null(tracker.Current.Text);
        Assert.Contains("squatter", tracker.Current.ResolveDetail());
        Assert.Contains("4321", tracker.Current.ResolveDetail());
        Assert.DoesNotContain("{0}", tracker.Current.ResolveDetail());
    }

    [Fact]
    public void AnotherProgramOnTheServicesPipe_ThatWindowsWontName_StillGetsAReason()
    {
        var (tracker, _) = NewTracker();
        var impostor = new NotTheServiceException(null, null);

        tracker.ConnectFailed(ServiceInstallState.Installed, impostor.Message, impostor);

        Assert.StartsWith(LocalizationManager.Text("Status_NotTheService_Unnamed"), tracker.Current.ResolveDetail());
    }

    [Fact]
    public void EngineFailure_ShowsTheServicesReason()
    {
        var (tracker, _) = NewTracker();

        tracker.ConnectStarting();
        tracker.StatusReceived(new DiagnosticInfo { Running = false, EngineError = "WinDivert rejected the flags (Windows error 87)" });

        Assert.Equal(ConnectionState.Error, tracker.Current.State);
        Assert.Equal("Status_EngineFailed", tracker.Current.TextKey);
        Assert.Equal("WinDivert rejected the flags (Windows error 87)", tracker.Current.ResolveDetail());
    }

    [Fact]
    public void EngineDownWithoutReason_PointsAtTheErrorFile()
    {
        var (tracker, _) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo { Running = false });

        Assert.Equal("Status_EngineFailed", tracker.Current.TextKey);
        Assert.Equal("Status_EngineFailed_Detail", tracker.Current.DetailKey);
        Assert.Null(tracker.Current.Detail);
    }

    [Fact]
    public void PausedEngine_ShowsPausedInsteadOfFailed()
    {
        var (tracker, _) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo { Running = false, Paused = true });

        Assert.True(tracker.Current.Paused);
        Assert.Equal("Status_Paused", tracker.Current.TextKey);
        Assert.Equal("Status_Paused_Detail", tracker.Current.DetailKey);
        Assert.Null(tracker.Current.Detail);
    }

    [Fact]
    public void PausedWithTheDriverStillLoaded_SaysWhyUntilItUnloads()
    {
        var (tracker, shown) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo { Paused = true, DriverLoadedReason = "wireguard.exe has it open." });
        Assert.Equal("wireguard.exe has it open.", tracker.Current.ResolveDetail());

        tracker.StatusReceived(new DiagnosticInfo { Paused = true });
        Assert.Null(tracker.Current.Detail);

        tracker.StatusReceived(new DiagnosticInfo { Running = true });
        Assert.False(tracker.Current.Paused);
        Assert.Equal(["Status_Paused", "Status_Paused", "Status_Connected"], shown.Select(s => s.TextKey));
    }

    [Fact]
    public void PausedAfterAResumeThatDidNotStart_ShowsWhy()
    {
        var (tracker, _) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo
        {
            Paused = true,
            DriverLoadedReason = "wireguard.exe has it open.",
            EngineError = "It can't resume until the driver finishes unloading. wireguard.exe has it open."
        });

        Assert.True(tracker.Current.Paused);
        Assert.Equal("It can't resume until the driver finishes unloading. wireguard.exe has it open.",
            tracker.Current.ResolveDetail());
    }

    [Fact]
    public void PausedAfterAFailedResume_ShowsTheErrorAndWhatHoldsTheDriver()
    {
        var (tracker, _) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo
        {
            Paused = true,
            DriverLoadedReason = "wireguard.exe has it open.",
            EngineError = "WinDivert rejected the flags (Windows error 87)."
        });

        Assert.True(tracker.Current.Paused);
        Assert.Equal("WinDivert rejected the flags (Windows error 87). wireguard.exe has it open.",
            tracker.Current.ResolveDetail());
    }

    [Fact]
    public void RunningEngine_ShowsConnectedWithNoDetail()
    {
        var (tracker, _) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo { Running = true });

        Assert.Equal(ConnectionState.Connected, tracker.Current.State);
        Assert.Null(tracker.Current.ResolveDetail());
    }

    [Fact]
    public void EngineRecovering_ClearsTheError()
    {
        var (tracker, shown) = NewTracker();

        tracker.StatusReceived(new DiagnosticInfo { Running = false, EngineError = "x" });
        tracker.StatusReceived(new DiagnosticInfo { Running = false, EngineError = "x" });
        tracker.StatusReceived(new DiagnosticInfo { Running = true });

        Assert.Equal(["Status_EngineFailed", "Status_Connected"], shown.Select(s => s.TextKey));
    }

    [Fact]
    public void MissingService_SaysItIsNotInstalled()
    {
        var (tracker, _) = NewTracker();

        tracker.ConnectFailed(ServiceInstallState.NotInstalled, "Service not running");

        Assert.Equal("Status_ServiceNotInstalled", tracker.Current.TextKey);
        Assert.Equal("Status_ServiceNotInstalled_Detail", tracker.Current.DetailKey);
    }

    [Fact]
    public void ATimedPause_IsAskedFor_AndTheStatusLineSaysWhenItEnds()
    {
        Assert.Equal("""PAUSE {"stayPaused":false,"forMinutes":15}""", EnginePause.PauseCommand(stayPaused: false, 15));
        var (tracker, _) = NewTracker();
        var until = new DateTime(2026, 12, 27, 12, 15, 0, DateTimeKind.Utc);

        tracker.StatusReceived(new DiagnosticInfo { Paused = true, PausedUntil = until });

        Assert.Contains(until.ToLocalTime().ToString("t", CultureInfo.CurrentCulture), tracker.Current.ResolveText());
        tracker.StatusReceived(new DiagnosticInfo { Paused = true });
        Assert.Equal(LocalizationManager.Text("Status_Paused"), tracker.Current.ResolveText());
    }

    [Fact]
    public void PipeErrorWording_IsKept()
    {
        var (tracker, _) = NewTracker();

        tracker.ConnectFailed(ServiceInstallState.Installed, "Access to the path is denied.");

        Assert.Equal("Access to the path is denied.", tracker.Current.ResolveText());
    }

    [Fact]
    public void ParseDiagnostics_ReadsTheServicesStatusReply()
    {
        var json = JsonSerializer.Serialize(new DiagnosticInfo { Running = false, EngineError = "reason" }, ServiceJson);

        var parsed = ServiceStatusTracker.ParseDiagnostics(json);

        Assert.NotNull(parsed);
        Assert.False(parsed.Running);
        Assert.Equal("reason", parsed.EngineError);
    }

    [Theory]
    [InlineData("{\"error\":\"Unknown command\"}")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("")]
    public void ParseDiagnostics_IgnoresRepliesThatAreNotAStatus(string json)
    {
        Assert.Null(ServiceStatusTracker.ParseDiagnostics(json));
    }

    [Theory]
    [InlineData(false, true, "Menu_AdminRequired")]
    [InlineData(false, false, "Menu_AdminRequired")]
    [InlineData(true, false, "Menu_SelectAppFirst")]
    [InlineData(true, true, null)]
    public void LimitMenu_ExplainsWhyItIsDisabled(bool isAdmin, bool hasSelection, string? expected)
    {
        Assert.Equal(expected, LimitMenu.HintKey(isAdmin, hasSelection));
    }

    // The app turned edits on whenever it ran as administrator, so a change the service would
    // turn away looked possible until it was tried. Without admin rights it said to run as
    // administrator, which wouldn't have helped while the service refused changes anyway.
    [Theory]
    [InlineData(false, null, "Menu_AdminRequired")]
    [InlineData(false, "rules.json didn't load", "rules.json didn't load")]
    [InlineData(true, "rules.json didn't load", "rules.json didn't load")]
    [InlineData(true, null, null)]
    public void EditHint_SaysWhyNoChangeCanBeMade(bool isAdmin, string? changesRefused, string? expected)
    {
        var hint = LimitMenu.EditHint(isAdmin, changesRefused);

        Assert.Equal(expected == "Menu_AdminRequired" ? LocalizationManager.Text(expected) : expected, hint);
    }

    [Fact]
    public void ParseDiagnostics_ReadsWhyChangesAreRefused()
    {
        var status = ServiceStatusTracker.ParseDiagnostics("""{"running":true,"changesRefused":"rules.json didn't load"}""");

        Assert.Equal("rules.json didn't load", status?.ChangesRefused);
    }

    [Theory]
    [InlineData("Status_EngineFailed")]
    [InlineData("Status_EngineFailed_Detail")]
    [InlineData("Status_ServiceNotInstalled")]
    [InlineData("Status_ServiceNotInstalled_Detail")]
    [InlineData("Status_ServiceNotRunning_Detail")]
    [InlineData("Status_ServiceNotRunning_Manual")]
    [InlineData("Status_ServiceNotRunning_Disabled")]
    [InlineData("Menu_SelectAppFirst")]
    [InlineData("Status_Paused")]
    [InlineData("Status_Paused_Detail")]
    [InlineData("Tray_Pause")]
    [InlineData("Tray_Resume")]
    [InlineData("Tray_StayPaused")]
    [InlineData("Tray_TooltipPaused")]
    [InlineData("Pause_Failed_Title")]
    [InlineData("Pause_StillLoaded_Title")]
    [InlineData("Pause_Unloaded_Title")]
    [InlineData("Pause_Unloaded_Body")]
    [InlineData("Resume_Done_Title")]
    [InlineData("Resume_Done_Body")]
    [InlineData("Resume_Failed_Title")]
    [InlineData("Engine_NoAnswer")]
    [InlineData("Engine_NoReply_Title")]
    [InlineData("Engine_ConnectionLost")]
    [InlineData("Pause_StayNotSaved_Body")]
    [InlineData("Pause_StayNotCleared_Body")]
    [InlineData("Pause_CanResume_Body")]
    [InlineData("Resume_StayNotCleared_Body")]
    public void NewStatusStrings_ExistInEveryLanguage(string key)
    {
        var resources = new ResourceManager("OpenNetLimit.UI.Resources.Strings", typeof(LocalizationManager).Assembly);

        var english = resources.GetString(key, CultureInfo.InvariantCulture);
        var spanish = resources.GetString(key, CultureInfo.GetCultureInfo("es"));

        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(spanish));
        Assert.NotEqual(english, spanish);
    }
}
