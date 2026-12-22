using System.Windows;
using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The main window is designed at 1120x860 with a 980x680 minimum. A 1920x1080 screen at 150%
/// leaves about 1280x690 once the taskbar is off it (issue #8), so the window opened taller than
/// the screen with its title bar out of reach, and the app list had room for one or two apps.
/// </summary>
public class WindowFitTests
{
    private const double Width = 1120, Height = 860, MinWidth = 980, MinHeight = 680;

    [Fact]
    public void Fit_OnA1080pScreenAt150Percent_KeepsTheWindowOnTheScreen()
    {
        var fitted = WindowFit.Fit(Width, Height, MinWidth, MinHeight, new Rect(0, 0, 1280, 690));

        Assert.Equal(new WindowFit.Fitted(1120, 690, 980, 680), fitted);
    }

    [Fact]
    public void Fit_OnAScreenShorterThanTheMinimum_LowersTheMinimumToo()
    {
        // 1366x768 at 125%: about 1093x582 once the taskbar is off it.
        var fitted = WindowFit.Fit(Width, Height, MinWidth, MinHeight, new Rect(0, 0, 1093, 582));

        Assert.Equal(new WindowFit.Fitted(1093, 582, 980, 582), fitted);
    }

    [Fact]
    public void Fit_OnANarrowScreen_LowersTheWidthAndItsMinimum()
    {
        var fitted = WindowFit.Fit(Width, Height, MinWidth, MinHeight, new Rect(0, 0, 900, 1000));

        Assert.Equal(new WindowFit.Fitted(900, 860, 900, 680), fitted);
    }

    [Fact]
    public void Fit_OnAScreenWithRoom_KeepsTheDesignedSize()
    {
        var fitted = WindowFit.Fit(Width, Height, MinWidth, MinHeight, new Rect(-1920, 0, 2560, 1400));

        Assert.Equal(new WindowFit.Fitted(Width, Height, MinWidth, MinHeight), fitted);
    }

    [Fact]
    public void Fit_WhenTheWorkAreaCouldntBeRead_ChangesNothing()
    {
        var fitted = WindowFit.Fit(Width, Height, MinWidth, MinHeight, Rect.Empty);

        Assert.Equal(new WindowFit.Fitted(Width, Height, MinWidth, MinHeight), fitted);
    }

    [Fact]
    public void ShowsChart_AtTheDesignedSize_KeepsTheChart()
    {
        // The Real-time tab of a 1120x860 window is about 610 tall with the service running.
        Assert.True(WindowFit.ShowsChart(610));
    }

    [Fact]
    public void ShowsChart_WithAWarningAboveTheTabs_StillKeepsTheChart()
    {
        // A strip like "the service isn't installed" leaves the designed window's tab about 576 tall.
        Assert.True(WindowFit.ShowsChart(576));
    }

    [Fact]
    public void ShowsChart_OnA1080pScreenAt150Percent_GivesItsRoomToTheAppList()
    {
        // Fitted to 690, the tab is about 400 tall. With the chart in it, the list showed one or two apps.
        Assert.False(WindowFit.ShowsChart(400));
    }
}
