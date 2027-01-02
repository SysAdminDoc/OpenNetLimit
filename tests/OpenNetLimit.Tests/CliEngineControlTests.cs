using Cli = OpenNetLimit.CLI.Program;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class CliEngineControlTests
{
    private readonly StringWriter _error = new();

    [Theory]
    [InlineData("15m", 15)]
    [InlineData("1h", 60)]
    [InlineData("45", 45)]
    [InlineData("24h", 1440)]
    [InlineData("0", null)]
    [InlineData("25h", null)]
    [InlineData("1441", null)]
    [InlineData("-5", null)]
    [InlineData("soon", null)]
    public void PauseFor_TakesMinutesOrHoursUpToADay(string span, int? minutes)
    {
        Assert.Equal(minutes, Cli.PauseMinutes(span));
        if (minutes is { } m)
            Assert.Equal($$"""PAUSE {"stayPaused":false,"forMinutes":{{m}}}""",
                OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, $"/api/v1/engine/pause?stay=False&forMinutes={m}"));
    }

    [Fact]
    public void Paused_DriverUnloaded_ExitsZeroQuietly()
    {
        var code = Cli.PauseOutcome("""{"paused":true,"driverLoadedReason":null}""", _error);

        Assert.Equal(0, code);
        Assert.Empty(_error.ToString());
    }

    [Fact]
    public void Paused_DriverStillLoaded_ExitsTwoAndSaysWhy()
    {
        var code = Cli.PauseOutcome("""{"paused":true,"driverLoadedReason":"wireguard.exe has it open."}""", _error);

        Assert.Equal(2, code);
        Assert.Contains("wireguard.exe has it open.", _error.ToString());
    }

    [Fact]
    public void NotPaused_ExitsOneWithTheEngineError()
    {
        var code = Cli.PauseOutcome("""{"paused":false,"engineError":"Run as administrator."}""", _error);

        Assert.Equal(1, code);
        Assert.Contains("isn't paused. Run as administrator.", _error.ToString());
    }

    [Fact]
    public void StayPausedAskedButNotSaved_WarnsThatThePauseEndsOnRestart()
    {
        var code = Cli.PauseOutcome("""{"paused":true,"stayPaused":false}""", _error, stayRequested: true);

        Assert.Equal(0, code);
        Assert.Contains("ends when the service restarts", _error.ToString());
    }

    [Fact]
    public void StayPausedNotAskedButStillSaved_WarnsThatItStaysPaused()
    {
        var code = Cli.PauseOutcome("""{"paused":true,"stayPaused":true}""", _error, stayRequested: false);

        Assert.Equal(0, code);
        Assert.Contains("stays paused after a restart", _error.ToString());
    }

    [Fact]
    public void Resumed_ExitsZero()
    {
        Assert.Equal(0, Cli.ResumeOutcome("""{"running":true,"paused":false}""", _error));
    }

    [Fact]
    public void Resumed_ButStayPausedNotCleared_WarnsThatItComesUpPaused()
    {
        var code = Cli.ResumeOutcome("""{"running":true,"paused":false,"stayPaused":true}""", _error);

        Assert.Equal(0, code);
        Assert.Contains("comes up paused again after a restart", _error.ToString());
    }

    [Fact]
    public void ResumeFailed_ExitsOneWithTheEngineError()
    {
        var code = Cli.ResumeOutcome("""{"running":false,"engineError":"Close wireguard.exe."}""", _error);

        Assert.Equal(1, code);
        Assert.Contains("didn't start. Close wireguard.exe.", _error.ToString());
    }

    private const string NotSaved = """
        {"ok":true,"id":"6a0c0d0e-0000-0000-0000-000000000000","notSaved":{"kind":"change","file":"C:\\ProgramData\\OpenNetLimit\\rules.json",
         "reason":"Access to the path is denied.","message":"What you changed is in force but couldn't be saved to C:\\ProgramData\\OpenNetLimit\\rules.json, so a restart will lose it: Access to the path is denied."}}
        """;

    [Fact]
    public void AChangeThatCouldntBeSaved_ExitsTwoAndSaysWhy()
    {
        var code = Cli.ChangeOutcome(succeeded: true, NotSaved, _error);

        Assert.Equal(2, code);
        Assert.Equal(@"Warning: What you changed is in force but couldn't be saved to C:\ProgramData\OpenNetLimit\rules.json, "
            + "so a restart will lose it: Access to the path is denied.", _error.ToString().TrimEnd());
    }

    [Theory]
    [InlineData(true, """{"ok":true}""", 0)]
    [InlineData(true, "OK", 0)]
    [InlineData(false, """{"error":"rule not found"}""", 1)]
    public void AChangeThatWasSavedOrTurnedDown_ExitsAsItDid(bool succeeded, string body, int expected)
    {
        Assert.Equal(expected, Cli.ChangeOutcome(succeeded, body, _error));
        Assert.Empty(_error.ToString());
    }

    [Fact]
    public void Status_WhenWindowsPlansToBlockTheDriver_SaysWhatItMeans()
    {
        Cli.NotePlannedDriverBlock("""{"running":true,"driverBlockWarnedAt":"2026-12-20T08:00:00Z"}""", _error);

        Assert.StartsWith("Note: Windows recorded that its driver policy would block the WinDivert driver", _error.ToString());
        Assert.Contains("Limits keep working while it only records", _error.ToString());
        Assert.Contains("starts over each time it sees the driver load", _error.ToString());
        Assert.Contains("docs/enterprise-driver-deployment.md#", _error.ToString());
    }

    [Fact]
    public async Task Status_FromAServiceOnAnotherVersion_SaysSo_AndVersionNeedsNoService()
    {
        Cli.NoteOtherVersion("""{"serviceVersion":"1.4.1","running":true}""", "1.4.1", _error);
        Assert.Empty(_error.ToString());

        Cli.NoteOtherVersion("""{"serviceVersion":"1.3.1","running":true}""", "1.4.1", _error);
        Assert.StartsWith("Note: the service runs 1.3.1 and this onl is 1.4.1.", _error.ToString());
        Assert.Contains("`net stop OpenNetLimit`, then `net start OpenNetLimit`", _error.ToString());

        // A service too old to say its version, at another address, so the restart here wouldn't reach it.
        _error.GetStringBuilder().Clear();
        Cli.NoteOtherVersion("""{"running":true}""", "1.4.1", _error, thisPc: false);
        Assert.Equal("Note: the service runs an older version and this onl is 1.4.1.", _error.ToString().TrimEnd());
        // No service runs here, and a command onl doesn't know exits 1.
        Assert.Equal(0, await Cli.Main(["--version"]));
    }

    [Fact]
    public void Status_OnANetworkTheUserSetAsMetered_SaysTheUserSetIt()
    {
        Cli.NoteMeteredByUser("""{"network":{"metered":true,"networkNames":["Home WiFi"]}}""", _error);
        Cli.NoteMeteredByUser("""{"network":null}""", _error);
        Assert.Empty(_error.ToString());

        Cli.NoteMeteredByUser("""{"network":{"metered":true,"meteredByUser":"Home WiFi","networkNames":["Home WiFi"]}}""", _error);

        Assert.StartsWith("Note: 'Home WiFi' counts as metered because you set it.", _error.ToString());
    }

    [Theory]
    [InlineData(OpenNetLimit.Core.Diagnostics.ServiceStartValue.Automatic, null)]
    [InlineData(null, null)]
    [InlineData(OpenNetLimit.Core.Diagnostics.ServiceStartValue.Manual, "set to start only by hand")]
    [InlineData(OpenNetLimit.Core.Diagnostics.ServiceStartValue.Disabled, "turned off in Windows")]
    public void Status_WhenTheServiceWontStartWithWindows_SaysSo_AndHowToSetItBack(int? startValue, string? how)
    {
        Cli.NoteStartType(startValue, _error);

        if (how is null)
            Assert.Empty(_error.ToString());
        else
            Assert.Equal($"Note: the service is {how}, so it won't start with Windows and limits stop after a restart. "
                + "`sc.exe config OpenNetLimit start= auto` in an administrator prompt sets it back." + Environment.NewLine, _error.ToString());
    }

    [Fact]
    public void MeteredAdd_WithoutAName_TakesTheNetworkInUse_AndAsksWhichWhenThereAreSeveral()
    {
        const string withVpn = """{"network":{"metered":false,"networkNames":["Home WiFi","Work VPN"],"inUseNames":["Home WiFi"]}}""";
        const string twoInUse = """{"network":{"metered":false,"networkNames":["Home WiFi","Work VPN"],"inUseNames":["Home WiFi","Work VPN"]}}""";

        var added = Cli.MeteredNamesFromStatus(withVpn, add: true, _error);
        var removed = Cli.MeteredNamesFromStatus(withVpn, add: false, _error);
        // An older service names no network in use: the connected one, as before.
        var fromOlder = Cli.MeteredNamesFromStatus("""{"network":{"metered":false,"networkNames":["Home WiFi"]}}""", add: true, _error);
        Assert.Empty(_error.ToString());
        var ambiguous = Cli.MeteredNamesFromStatus(twoInUse, add: true, _error);

        Assert.Equal(new[] { "Home WiFi" }, added);
        Assert.Equal(new[] { "Home WiFi", "Work VPN" }, removed);
        Assert.Equal(new[] { "Home WiFi" }, fromOlder);
        Assert.Null(ambiguous);
        Assert.Contains("'Home WiFi', 'Work VPN'", _error.ToString());
        Assert.Contains("onl metered add \"Home WiFi\"", _error.ToString());
    }

    [Theory]
    [InlineData("""{"running":true,"driverBlockWarnedAt":null}""")]
    [InlineData("""{"running":false,"driverBlockWarnedAt":"2026-12-20T08:00:00Z"}""")]
    [InlineData("""{"running":true}""")]
    [InlineData("not json")]
    public void Status_WithoutAPlannedBlock_AddsNothing(string body)
    {
        Cli.NotePlannedDriverBlock(body, _error);

        Assert.Empty(_error.ToString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void AnswerThatIsNotAStatus_ExitsOne(string body)
    {
        Assert.Equal(1, Cli.PauseOutcome(body, _error));
        Assert.Equal(1, Cli.ResumeOutcome(body, _error));
    }
}
