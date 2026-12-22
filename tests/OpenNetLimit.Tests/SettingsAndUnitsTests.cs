using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Service.Control;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class SettingsAndUnitsTests
{
    [Theory]
    [InlineData(0L, "0 B/s", "0 bps")]
    [InlineData(100L, "100 B/s", "800 bps")]
    [InlineData(125L, "125 B/s", "1.0 Kbps")]
    [InlineData(1024L, "1.0 KB/s", "8.2 Kbps")]
    [InlineData(125_000L, "122.1 KB/s", "1.0 Mbps")]
    [InlineData(1024L * 1024, "1.0 MB/s", "8.4 Mbps")]
    [InlineData(125_000_000L, "119.2 MB/s", "1.00 Gbps")]
    public void ByteFormatting_FormatsBytesAndBitsRates(long bytesPerSecond, string expectedBytes, string expectedBits)
    {
        Assert.Equal(expectedBytes, ByteFormatting.FormatRate(bytesPerSecond, RateDisplayUnit.BytesPerSecond));
        Assert.Equal(expectedBits, ByteFormatting.FormatRate(bytesPerSecond, RateDisplayUnit.BitsPerSecond));
    }

    [Fact]
    public void ByteFormatting_FormatRateAxis_HandlesBytesAndBits()
    {
        Assert.Equal("1 MB/s", ByteFormatting.FormatRateAxis(1024 * 1024, RateDisplayUnit.BytesPerSecond));
        Assert.Equal("8 Mbps", ByteFormatting.FormatRateAxis(1_000_000, RateDisplayUnit.BitsPerSecond));
        Assert.Equal("0 bps", ByteFormatting.FormatRateAxis(-50, RateDisplayUnit.BitsPerSecond));
    }

    [Fact]
    public void UiPreferences_PersistsUseBitsPerSecondAndCloseToTray()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-prefs-{Guid.NewGuid():N}.json");
        try
        {
            UiPreferences.Save(new UiPreferencesData { CloseToTray = true, UseBitsPerSecond = true }, path);
            var loaded = UiPreferences.Load(path);
            Assert.True(loaded.CloseToTray);
            Assert.True(loaded.UseBitsPerSecond);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void DisplayUnits_UpdatesProcessLimitsChartAxisPresetLabelsAndPcLimitText()
    {
        WpfApp.Run(() =>
        {
            var previous = DisplayUnits.RateUnit;
            try
            {
                DisplayUnits.SetUnit(RateDisplayUnit.BytesPerSecond);
                var chart = new TrafficChartViewModel();
                bool labelerNotified = false;
                ((INotifyPropertyChanged)chart.ChartYAxes[0]).PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(LiveChartsCore.SkiaSharpView.Axis.Labeler))
                        labelerNotified = true;
                };

                var oneMbPreset = LimitMenu.Presets.Single(p => p.BytesPerSecond == 1024 * 1024);
                Assert.Equal("1 MB/s", oneMbPreset.Label);

                DisplayUnits.SetUnit(RateDisplayUnit.BitsPerSecond);
                chart.RefreshAxisLabels();

                Assert.True(labelerNotified);
                Assert.Equal("8 Mbps", chart.ChartYAxes[0].Labeler(1_000_000));
                Assert.Equal("8.4 Mbps", oneMbPreset.Label);
                Assert.Equal("1.0 Mbps", ProcessViewModel.FormatBytes(125_000));

                var pcLimit = new WholePcLimit { DownloadBytesPerSecond = 125_000, UploadBytesPerSecond = 62_500, IncludeLan = false };
                var pcText = PcLimitText.Rates(pcLimit);
                Assert.Contains("1.0 Mbps", pcText);
                Assert.Contains("500.0 Kbps", pcText);

                var row = new ProcessViewModel
                {
                    ProcessId = 7,
                    ProcessName = "steam",
                    DownloadBytesPerSecond = 125_000,
                    UploadBytesPerSecond = 12_500
                };
                row.ShowLimits(250_000, 0);
                row.RefreshRateDisplays();

                Assert.Equal("1.0 Mbps", row.DownloadDisplay);
                Assert.Equal("100.0 Kbps", row.UploadDisplay);
                Assert.Contains("2.0 Mbps", row.LimitDisplay);
            }
            finally
            {
                DisplayUnits.SetUnit(previous);
            }
        });
    }

    [Fact]
    public void SettingsDialog_DisplaysIntegrationStatusWithoutSecrets_UsesValidResources_AndLocalizedButtons()
    {
        WpfApp.Run(() =>
        {
            var diag = new DiagnosticInfo
            {
                Running = true,
                VirusTotalConfigured = true,
                GeoIpEnabled = true,
                GeoIpSource = "FreeIPAPI",
                ApiKeyConfigured = true,
                StatsRetentionDays = 90
            };

            var (vt, geo, apiKey, retention) = SettingsDialog.FormatIntegrationStatus(diag);
            Assert.Equal(LocalizationManager.Text("Settings_StatusConfigured"), vt);
            Assert.Contains("FreeIPAPI", geo);
            Assert.Equal(LocalizationManager.Text("Settings_StatusConfigured"), apiKey);
            Assert.Contains("90", retention);

            var (vtOff, geoOff, apiKeyOff, retOff) = SettingsDialog.FormatIntegrationStatus(null);
            var unavailable = LocalizationManager.Text("Settings_StatusUnavailable");
            Assert.Equal(unavailable, vtOff);
            Assert.Equal(unavailable, geoOff);
            Assert.Equal(unavailable, apiKeyOff);
            Assert.Equal(unavailable, retOff);

            var dialog = new SettingsDialog(
                new UiPreferencesData { CloseToTray = true, UseBitsPerSecond = true },
                startMinimized: true,
                diagnostics: diag);
            try
            {
                Assert.True(dialog.BitsPerSecondRadio.IsChecked);
                Assert.False(dialog.BytesPerSecondRadio.IsChecked);
                Assert.True(dialog.CloseToTrayCheck.IsChecked);
                Assert.True(dialog.StartMinimizedCheck.IsChecked);
                Assert.Equal(vt, dialog.VirusTotalStatusText.Text);
                Assert.Equal(geo, dialog.GeoIpStatusText.Text);
                Assert.Equal(apiKey, dialog.ApiKeyStatusText.Text);
                Assert.Equal(retention, dialog.RetentionStatusText.Text);
                Assert.Equal(LocalizationManager.Text("Action_Cancel"), dialog.CancelButton.Content);
                Assert.Equal(LocalizationManager.Text("Action_Save"), dialog.SaveButton.Content);
                Assert.NotEqual("Dialog_Cancel", dialog.CancelButton.Content);
                Assert.NotEqual("Dialog_Ok", dialog.SaveButton.Content);
                Assert.Same(Application.Current.Resources["WindowBackgroundBrush"], dialog.Background);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void AllSecondaryDialogs_InitializeCleanlyInBothThemes()
    {
        WpfApp.Run(() =>
        {
            var previous = ThemeManager.CurrentTheme;
            try
            {
                foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
                {
                    ThemeManager.ApplyTheme(theme, save: false);

                    var limit = new SetLimitDialog { ProcessName = "steam" };
                    Assert.Equal("0", limit.DownloadBox.Text);
                    Assert.Equal("0", limit.UploadBox.Text);
                    limit.Close();

                    var wholePc = SetLimitDialog.ForWholePc(new WholePcLimit { DownloadBytesPerSecond = 1024 * 100 });
                    wholePc.Close();

                    var power = new PowerWatchDialog("steam");
                    power.Close();

                    var alert = new AlertEditorDialog(null, _ => Task.FromResult<string?>(null));
                    alert.Close();

                    var rule = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null));
                    rule.Close();

                    var wizard = new SetupWizard();
                    wizard.Close();
                }

                // Verify implicit ScrollViewer template exposes required PART_ScrollContentPresenter part.
                var sv = new System.Windows.Controls.ScrollViewer();
                sv.ApplyTemplate();
                Assert.NotNull(sv.Template.FindName("PART_ScrollContentPresenter", sv));

                // Verify AskPromptWindow focuses the offending limit input box accurately.
                Assert.Equal(0, AskPromptWindow.InvalidLimitBox("abc", "100"));
                Assert.Equal(1, AskPromptWindow.InvalidLimitBox("", "abc"));
                Assert.Equal(1, AskPromptWindow.InvalidLimitBox("100", "abc"));
                Assert.Equal(0, AskPromptWindow.InvalidLimitBox("0", "0"));
                Assert.Equal(0, AskPromptWindow.InvalidLimitBox("", ""));
            }
            finally
            {
                ThemeManager.ApplyTheme(previous, save: false);
            }
        });
    }

    [Fact]
    public void DiagnoseBundle_PreservesBooleanApiKeyConfigured_WhileRedactingStringApiKey()
    {
        var raw = """{"apiKeyConfigured":true,"apiKey":"super-secret-value","virusTotalConfigured":false}""";
        var redacted = DiagnoseBundle.RedactJson(raw, includeApps: false);

        Assert.Contains("\"apiKeyConfigured\": true", redacted);
        Assert.Contains("\"apiKey\": \"[REDACTED]\"", redacted);
        Assert.DoesNotContain("super-secret-value", redacted);
    }

    [Fact]
    public void ControlPlaneState_StampsIntegrationStatusOnDiagnostics()
    {
        var state = new ControlPlaneState
        {
            DiagnosticProvider = () => new DiagnosticInfo { Running = true },
            IntegrationStatusStamper = d =>
            {
                d.VirusTotalConfigured = true;
                d.GeoIpEnabled = true;
                d.GeoIpSource = "FreeIPAPI";
                d.ApiKeyConfigured = false;
                d.StatsRetentionDays = 90;
            }
        };

        var diag = state.GetDiagnostics();
        Assert.True(diag.Running);
        Assert.True(diag.VirusTotalConfigured);
        Assert.True(diag.GeoIpEnabled);
        Assert.Equal("FreeIPAPI", diag.GeoIpSource);
        Assert.False(diag.ApiKeyConfigured);
        Assert.Equal(90, diag.StatsRetentionDays);
    }

    [Fact]
    public void MainWindow_ExposesSettingsButton()
    {
        WpfApp.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var button = Assert.IsType<System.Windows.Controls.Button>(window.FindName("SettingsButton"));
                Assert.Equal(LocalizationManager.Text("Settings_Button"), button.Content);
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }
}
