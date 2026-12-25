using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// What the tray icon says with the window closed, and the notices it raises once. These resolve
/// text, so they can't run while another test switches the language.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class TrayStatusTests
{
    private static readonly DiagnosticInfo Running = new() { Running = true };
    private static readonly DiagnosticInfo Paused = new() { Running = false, Paused = true };
    private static readonly DiagnosticInfo Failed = new() { Running = false, EngineError = "WinDivert driver blocked by Windows." };

    private static ProcessTrafficInfo App(string name, long? downLimit = null, bool blocked = false, string[]? services = null) => new()
    {
        ProcessId = 1,
        ProcessName = name,
        DownloadLimitBytesPerSecond = downLimit,
        IsBlocked = blocked,
        Services = services
    };

    [Fact]
    public void Tooltip_SaysTheSpeedsAndHowManyLimitsHold_OrThatTheEngineIsPausedOrStopped()
    {
        const long down = 2_200_000, up = 300_000;
        string downText = ProcessViewModel.FormatBytes(down), upText = ProcessViewModel.FormatBytes(up);
        Assert.Equal(LocalizationManager.Format("Tray_TooltipLimits", downText, upText, 3), TrayStatus.Tooltip(true, Running, 3, down, up));
        Assert.Equal(LocalizationManager.Format("Tray_TooltipOneLimit", downText, upText), TrayStatus.Tooltip(true, Running, 1, down, up));
        Assert.Equal(LocalizationManager.Format("Tray_TooltipNoLimits", downText, upText), TrayStatus.Tooltip(true, Running, 0, down, up));
        Assert.Equal(LocalizationManager.Text("Tray_TooltipPaused"), TrayStatus.Tooltip(true, Paused, 3, down, up));
        Assert.Equal(LocalizationManager.Text("Tray_TooltipStopped"), TrayStatus.Tooltip(true, Failed, 3, down, up));
        Assert.Equal(LocalizationManager.Text("Tray_TooltipNotConnected"), TrayStatus.Tooltip(false, null, 3, down, up));
        foreach (var part in new[] { downText, upText, "3" })
            Assert.Contains(part, TrayStatus.Tooltip(true, Running, 3, down, up));
    }

    [Fact]
    public void Tooltip_FitsWhatWindowsShows()
    {
        foreach (var culture in LocalizationManager.SupportedCultureCodes)
        {
            var original = LocalizationManager.CurrentCultureCode;
            try
            {
                LocalizationManager.SetCulture(culture, save: false);
                // 999.99 GB/s each way, or 8,589.85 Gbps.
                const long most = 1_073_731_086_581;
                foreach (var text in new[]
                {
                    TrayStatus.Tooltip(true, Running, 1000, most, most), TrayStatus.Tooltip(true, Running, 0, most, most),
                    TrayStatus.Tooltip(true, Failed, 0),
                    TrayStatus.Tooltip(false, null, 0), TrayStatus.Tooltip(true, Paused, 0)
                })
                    Assert.True(text.Length <= TrayStatus.MaxTooltipLength, $"{culture}: {text}");
            }
            finally
            {
                LocalizationManager.SetCulture(original, save: false);
            }
        }
    }

    [Fact]
    public void LimitsInForce_CountEachAppOnce_AndTheWholePcLimit()
    {
        var processes = new[]
        {
            App("chrome", downLimit: 1024), App("chrome", downLimit: 1024), App("steam", blocked: true),
            App("Teams"), App("svchost", downLimit: 512, services: ["BITS"]), App("svchost", downLimit: 512, services: ["DoSvc"])
        };

        Assert.Equal(4, TrayStatus.LimitsInForce(processes, WholePcLimit.Off));
        Assert.Equal(5, TrayStatus.LimitsInForce(processes, new WholePcLimit { DownloadBytesPerSecond = 1024 }));
        Assert.Equal(0, TrayStatus.LimitsInForce([App("Teams")], WholePcLimit.Off));
    }

    [Fact]
    public void AnEngineThatStops_RaisesOneNotice_UntilItRunsAgain()
    {
        var tray = new TrayStatus();

        Assert.Null(tray.EngineReported(Running));
        var notice = tray.EngineReported(Failed);
        Assert.NotNull(notice);
        Assert.True(notice.IsWarning);
        Assert.Equal(Failed.EngineError, notice.ResolveBody());
        Assert.Null(tray.EngineReported(Failed));
        Assert.Null(tray.EngineReported(Failed));

        Assert.Null(tray.EngineReported(Running));
        Assert.NotNull(tray.EngineReported(Failed));
    }

    [Fact]
    public void AnEngineStillStarting_IsntAStop()
    {
        var tray = new TrayStatus();
        var starting = new DiagnosticInfo { Running = false };

        // The service answers before its engine is up, with no reason, since nothing went wrong.
        Assert.Null(tray.EngineReported(starting));
        Assert.Null(tray.EngineReported(starting));
        Assert.Null(tray.EngineReported(Running));
        Assert.NotNull(tray.EngineReported(Failed));
    }

    [Fact]
    public void AnEngineThatFailedToStart_RaisesOneNotice()
    {
        var tray = new TrayStatus();

        Assert.Equal(Failed.EngineError, tray.EngineReported(Failed)?.ResolveBody());
        Assert.Null(tray.EngineReported(Failed));
    }

    [Fact]
    public void APause_IsntAFailure()
    {
        var tray = new TrayStatus();

        Assert.Null(tray.EngineReported(Paused));
        Assert.Null(tray.EngineReported(Running));
    }

    [Fact]
    public void AFailureAPauseOrResumeAnswerAlreadyShowed_IsntAnnouncedAgain()
    {
        var tray = new TrayStatus();

        // The resume's own notice said it failed. The next poll sees the same failure.
        Assert.Null(tray.EngineReported(Failed, announce: false));
        Assert.Null(tray.EngineReported(Failed));
    }

    private static string Quotas(params (Guid Id, string Name, bool UsedUp, QuotaAction Action)[] quotas) =>
        "[" + string.Join(",", quotas.Select(q =>
            $$"""{"ruleId":"{{q.Id}}","processName":"{{q.Name}}","limitBytes":100,"usedBytes":100,"isExceeded":{{(q.UsedUp ? "true" : "false")}},"action":{{(int)q.Action}}}""")) + "]";

    [Fact]
    public void ADataCapUsedUp_RaisesOneNotice()
    {
        var tray = new TrayStatus();
        var steam = Guid.NewGuid();
        var chrome = Guid.NewGuid();

        Assert.Empty(tray.QuotasReported(Quotas((steam, "steam", false, QuotaAction.Block), (chrome, "chrome", false, QuotaAction.Throttle))));
        var notices = tray.QuotasReported(Quotas((steam, "steam", true, QuotaAction.Block), (chrome, "chrome", false, QuotaAction.Throttle)));

        var notice = Assert.Single(notices);
        Assert.True(notice.IsWarning);
        Assert.Equal(LocalizationManager.Text("Tray_QuotaUsedUp_Title"), notice.ResolveTitle());
        Assert.Equal(LocalizationManager.Format("Tray_QuotaBlocked_Body", "steam"), notice.ResolveBody());
        Assert.Empty(tray.QuotasReported(Quotas((steam, "steam", true, QuotaAction.Block), (chrome, "chrome", false, QuotaAction.Throttle))));

        var throttled = Assert.Single(tray.QuotasReported(Quotas((steam, "steam", true, QuotaAction.Block), (chrome, "chrome", true, QuotaAction.Throttle))));
        Assert.Equal(LocalizationManager.Format("Tray_QuotaThrottled_Body", "chrome"), throttled.ResolveBody());
    }

    [Fact]
    public void CapsUsedUpBeforeTheAppOpened_ArentAnnounced_ButOneThatResetsAndRunsOutAgainIs()
    {
        var tray = new TrayStatus();
        var steam = Guid.NewGuid();

        Assert.Empty(tray.QuotasReported(Quotas((steam, "steam", true, QuotaAction.WarnOnly))));
        Assert.Empty(tray.QuotasReported(Quotas((steam, "steam", false, QuotaAction.WarnOnly))));

        var notice = Assert.Single(tray.QuotasReported(Quotas((steam, "steam", true, QuotaAction.WarnOnly))));
        Assert.Equal(LocalizationManager.Format("Tray_QuotaWarned_Body", "steam"), notice.ResolveBody());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"error":"not now"}""")]
    [InlineData("not json")]
    public void AReplyThatIsntAQuotaList_ChangesNothing(string? reply)
    {
        var tray = new TrayStatus();
        var steam = Guid.NewGuid();

        Assert.Empty(tray.QuotasReported(reply));
        // Still the first list it reads, so a cap already used up isn't news.
        Assert.Empty(tray.QuotasReported(Quotas((steam, "steam", true, QuotaAction.Block))));
    }
}
