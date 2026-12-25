using System.Windows;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The strip that says Windows is going to block the driver.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class DriverWarningTests
{
    private const string Fine = """{"running":true,"driverBlockWarnedAt":null}""";
    private const string Warned = """{"running":true,"driverBlockWarnedAt":"2026-12-20T08:00:00Z"}""";

    private static void Report(MainViewModel viewModel, string status) =>
        viewModel.ApplyEngineStatus(ServiceStatusTracker.ParseDiagnostics(status), announceUnload: false);

    [Fact]
    public void TheWarning_FollowsTheStatus_AndLeavesTheRowToAnEngineThatIsDown() => WpfApp.Run(() =>
    {
        using var viewModel = new MainViewModel();
        var shown = new List<bool>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.HasDriverWarning))
                shown.Add(viewModel.HasDriverWarning);
        };

        Report(viewModel, Fine);
        Assert.False(viewModel.HasDriverWarning);
        Assert.Null(viewModel.DriverWarning);

        Report(viewModel, Warned);
        Assert.Equal(LocalizationManager.Text("DriverWarning_Text"), viewModel.DriverWarning);

        viewModel.StatusDetail = "The driver couldn't be loaded.";
        Assert.False(viewModel.HasDriverWarning);
        viewModel.StatusDetail = null;
        Assert.True(viewModel.HasDriverWarning);

        Report(viewModel, Fine);
        Assert.False(viewModel.HasDriverWarning);
        Assert.Equal([true, false, true, false], shown);
    });

    [Theory]
    [InlineData("en", "Windows plans to block the driver", "What to do")]
    [InlineData("es", "Windows tiene previsto bloquear el controlador", "Qué hacer")]
    [InlineData("zh-Hans", "Windows 计划阻止", "该怎么办")]
    public void TheStrip_ShowsOnlyWithAWarning_AndLeavesTheChartItsRoom(string language, string text, string button) =>
        DialogLayoutTests.InLanguage(language, () =>
        {
            // The size it opens at, not the one it fits to this PC's screen.
            var window = new MainWindow { Width = 1120, Height = 860 };
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                Report(viewModel, Fine);
                LayOut(window);
                Assert.Equal(Visibility.Collapsed, window.DriverWarningBanner.Visibility);

                Report(viewModel, Warned);
                LayOut(window);
                Assert.Equal(Visibility.Visible, window.DriverWarningBanner.Visibility);
                Assert.StartsWith(text, viewModel.DriverWarning);
                Assert.Equal(button, window.DriverWarningHelp.Content);
                Assert.True(window.ChartCard.Visibility == Visibility.Visible,
                    $"The strip is {window.DriverWarningBanner.ActualHeight} tall and leaves the tabs {window.MainTabs.ActualHeight}, too little for the chart.");
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });

    [Theory]
    [InlineData("en", "Ask mode is on: metered connection")]
    [InlineData("es", "Modo de pregunta activado: conexión de uso medido")]
    [InlineData("zh-Hans", "询问模式已开启：当前连接按流量计费")]
    public void TheStatusBar_SaysWhyAskModeCameOnByItself(string language, string text) =>
        DialogLayoutTests.InLanguage(language, () =>
        {
            var window = new MainWindow { Width = 980, Height = 860 };
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                viewModel.AskMode.ApplyStatusReply("""{"enabled":true,"askWhenMetered":true,"onForMetered":false,"pending":[]}""");
                LayOut(window);
                double tabs = window.MainTabs.ActualHeight;
                Assert.True(window.AskWhenMeteredCheck.IsChecked);
                Assert.False(viewModel.HasAskOnReason);
                Assert.Equal(Visibility.Collapsed, window.AskOnReasonText.Visibility);

                viewModel.AskMode.ApplyStatusReply("""{"enabled":true,"askWhenMetered":true,"onForMetered":true,"pending":[]}""");
                LayOut(window);
                Assert.Equal(text, window.AskOnReasonText.Text);
                Assert.Equal(Visibility.Visible, window.AskOnReasonText.Visibility);
                // The buttons beside it may take one more line on the narrowest window, not a column of them.
                Assert.True(tabs - window.MainTabs.ActualHeight <= 40,
                    $"The tabs went from {tabs} to {window.MainTabs.ActualHeight} tall.");
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });

    /// <summary>Lays the window out at the size it opens with, less its frame, without showing it.</summary>
    private static void LayOut(MainWindow window)
    {
        var size = new Size(window.Width - 16, window.Height - 39);
        var content = (FrameworkElement)window.Content;
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();
    }
}
