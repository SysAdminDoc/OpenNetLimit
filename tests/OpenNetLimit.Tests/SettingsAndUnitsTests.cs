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
    public void TheSetupCheck_SaysHowEachNeedStands_AndOffersTheFixThatApplies()
    {
        static (CheckMark, ServiceFix) Of(CheckLine line) => (line.Mark, line.Fix);

        Assert.Equal(CheckMark.Ok, SetupCheck.Admin(true).Mark);
        Assert.Equal(CheckMark.Missing, SetupCheck.Admin(false).Mark);
        Assert.Equal((CheckMark.Ok, ServiceFix.None), Of(SetupCheck.Service(ServiceInstallState.Installed, true, canInstall: true)));
        Assert.Equal((CheckMark.Missing, ServiceFix.Start), Of(SetupCheck.Service(ServiceInstallState.Installed, false, canInstall: true)));
        Assert.Equal((CheckMark.Missing, ServiceFix.Install), Of(SetupCheck.Service(ServiceInstallState.NotInstalled, null, canInstall: true)));
        Assert.Equal((CheckMark.Unknown, ServiceFix.None), Of(SetupCheck.Service(ServiceInstallState.Installed, null, canInstall: true)));

        // Installed by the setup there's no script to run, so it says how to install instead.
        var noScript = SetupCheck.Service(ServiceInstallState.NotInstalled, null, canInstall: false);
        Assert.Equal(ServiceFix.None, noScript.Fix);
        Assert.Equal(LocalizationManager.Text("Setup_CheckServiceMissingSetup"), noScript.Text);

        Assert.True(SetupCheck.RunningIn("SERVICE_NAME: OpenNetLimit\n        TYPE               : 10  WIN32_OWN_PROCESS\n        STATE              : 4  RUNNING\n"));
        Assert.False(SetupCheck.RunningIn("        TYPE               : 10  WIN32_OWN_PROCESS\n        STATE              : 1  STOPPED\n        WIN32_EXIT_CODE    : 0  (0x0)\n"));
        Assert.Null(SetupCheck.RunningIn("[SC] OpenService FAILED 1060"));
    }

    [Fact]
    public void ByteFormatting_FormatRateAxis_HandlesBytesAndBits()
    {
        Assert.Equal("1 MB/s", ByteFormatting.FormatRateAxis(1024 * 1024, RateDisplayUnit.BytesPerSecond));
        Assert.Equal("8 Mbps", ByteFormatting.FormatRateAxis(1_000_000, RateDisplayUnit.BitsPerSecond));
        Assert.Equal("0 bps", ByteFormatting.FormatRateAxis(-50, RateDisplayUnit.BitsPerSecond));
    }

    [Theory]
    [InlineData(null, 100, 100)]
    [InlineData(null, 137, 130)]
    [InlineData(null, 225, 150)]
    [InlineData(115, 225, 115)]
    public void TheTextSize_StartsFromWindows_UntilOneIsPicked(int? picked, int windows, int expected) =>
        Assert.Equal(expected, TextScale.For(new UiPreferencesData { TextSizePercent = picked }, () => windows));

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

    [Theory]
    [InlineData(0, "1 KB/s")]
    [InlineData(2.5 * 1024, "1 KB/s")]
    [InlineData(700.0 * 1024, "1 MB/s")]
    [InlineData(20.1 * 1024 * 1024, "10 MB/s")]
    [InlineData(118.0 * 1024 * 1024, "50 MB/s")]
    public void TheLiveChart_StepsInRoundNumbers(double tallest, string step) =>
        Assert.Equal(step, ByteFormatting.FormatRateAxis(
            TrafficChartViewModel.RateStep(tallest, RateDisplayUnit.BytesPerSecond), RateDisplayUnit.BytesPerSecond));

    [Theory]
    [InlineData(0, "1 Kbps")]
    [InlineData(1_250_000, "5 Mbps")]
    [InlineData(12_000_000, "50 Mbps")]
    public void TheLiveChart_StepsInRoundNumbersOfBitsToo(double tallest, string step) =>
        Assert.Equal(step, ByteFormatting.FormatRateAxis(
            TrafficChartViewModel.RateStep(tallest, RateDisplayUnit.BitsPerSecond), RateDisplayUnit.BitsPerSecond));

    [Fact]
    public void TheLiveChart_SaysWhatItsForUntilTheFirstSample() => WpfApp.Run(() =>
    {
        var chart = new TrafficChartViewModel();
        var told = 0;
        chart.PropertyChanged += (_, e) => told += e.PropertyName == nameof(chart.IsEmpty) ? 1 : 0;
        Assert.True(chart.IsEmpty);

        chart.AddSample(0, 0);
        chart.AddSample(1024, 0);

        Assert.False(chart.IsEmpty);
        Assert.Equal(1, told);
    });

    [Fact]
    public void TheLiveChart_IsAMinuteWideFromTheFirstSample() => WpfApp.Run(() =>
    {
        var chart = new TrafficChartViewModel();
        var axis = chart.ChartXAxes[0];

        chart.AddSample(1024, 512);
        Assert.Equal((-59d, 0d), (axis.MinLimit, axis.MaxLimit));

        for (int i = 0; i < 100; i++)
            chart.AddSample(1024, 512);
        Assert.Equal((0d, 59d), (axis.MinLimit, axis.MaxLimit));
        Assert.Equal(1024, chart.ChartYAxes[0].MinStep);
        Assert.Equal(1024, chart.ChartYAxes[0].MaxLimit);
    });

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
                ApiKeyConfigured = true
            };

            var (vt, geo, apiKey) = SettingsDialog.FormatIntegrationStatus(diag);
            Assert.Equal(LocalizationManager.Text("Settings_StatusConfigured"), vt);
            Assert.Contains("FreeIPAPI", geo);
            Assert.Equal(LocalizationManager.Text("Settings_StatusConfigured"), apiKey);

            // A database that wouldn't load isn't the same as GeoIP turned off.
            diag.GeoIpEnabled = false;
            diag.GeoIpSource = "Offline (MMDB error)";
            Assert.Equal(LocalizationManager.Text("Settings_GeoIpFailed"), SettingsDialog.FormatIntegrationStatus(diag).GeoIp);
            diag.GeoIpSource = null;
            Assert.Equal(LocalizationManager.Text("Settings_StatusDisabled"), SettingsDialog.FormatIntegrationStatus(diag).GeoIp);
            diag.GeoIpEnabled = true;
            diag.GeoIpSource = "FreeIPAPI";

            var (vtOff, geoOff, apiKeyOff) = SettingsDialog.FormatIntegrationStatus(null);
            var unavailable = LocalizationManager.Text("Settings_StatusUnavailable");
            Assert.Equal(unavailable, vtOff);
            Assert.Equal(unavailable, geoOff);
            Assert.Equal(unavailable, apiKeyOff);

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

    [Theory]
    [InlineData(true, true, false, "Settings_VirusTotalKeySaved")]
    [InlineData(true, true, true, "Settings_VirusTotalKeySaved")]
    [InlineData(false, true, false, "Settings_VirusTotalKeySavedOff")]
    [InlineData(true, false, true, "Settings_VirusTotalKeyInEnvironment")]
    // With lookups turned off it's still there for every account to read.
    [InlineData(false, false, true, "Settings_VirusTotalKeyInEnvironment")]
    [InlineData(false, false, false, "Settings_VirusTotalNoKey")]
    // A service from before keys could be saved.
    [InlineData(true, false, false, "Settings_StatusConfigured")]
    public void SettingsDialog_SaysWhetherAVirusTotalKeyIsSaved(bool configured, bool saved, bool inEnvironment, string expected)
    {
        var (vt, _, _) = SettingsDialog.FormatIntegrationStatus(new DiagnosticInfo
        {
            VirusTotalConfigured = configured,
            VirusTotalKeySaved = saved,
            VirusTotalKeyInEnvironment = inEnvironment
        });

        Assert.Equal(LocalizationManager.Text(expected), vt);
        Assert.NotEqual(expected, vt);
    }

    [Fact]
    public void Settings_ListsHowLongHistoryCanBeKept_AndPicksWhatsSet()
    {
        WpfApp.Run(() =>
        {
            // 45 and 400 were set with onl and aren't among the usual choices.
            var dialog = new SettingsDialog(new UiPreferencesData(), false, new DiagnosticInfo { Running = true },
                history: new HistoryRetentionStatus { HourlyDays = 45, DailyDays = 400 }, canEditHistory: true);
            try
            {
                string Days(int days) => LocalizationManager.Format("Settings_RetentionDays", days);
                Assert.Equal([Days(30), Days(45), Days(60), Days(90), Days(180), Days(365)], Shown(dialog.HourlyKeptCombo));
                Assert.Equal([Days(90), Days(180), Days(365), Days(400), Days(730), LocalizationManager.Text("Settings_HistoryAlways")],
                    Shown(dialog.DailyKeptCombo));
                Assert.Equal(Days(45), dialog.HourlyKeptCombo.SelectedItem.ToString());
                Assert.Equal(Days(400), dialog.DailyKeptCombo.SelectedItem.ToString());
                Assert.True(dialog.HourlyKeptCombo.IsEnabled && dialog.DailyKeptCombo.IsEnabled);
                Assert.Equal(LocalizationManager.Text("Settings_HistoryHint"), dialog.HistoryHintText.Text);
            }
            finally
            {
                dialog.Close();
            }

            // Without the rights to change it, it still shows what's set. Without a service it says it isn't known, not a blank box.
            var readOnly = new SettingsDialog(new UiPreferencesData(), false, new DiagnosticInfo { Running = true }, history: new HistoryRetentionStatus());
            var offline = new SettingsDialog(new UiPreferencesData(), false, null, canEditHistory: true);
            try
            {
                Assert.Equal(new SettingsDialog.HistoryChoice(90), readOnly.DailyKeptCombo.SelectedItem);
                Assert.False(readOnly.HourlyKeptCombo.IsEnabled || readOnly.DailyKeptCombo.IsEnabled);
                Assert.Equal(LocalizationManager.Text("Settings_AutoPauseReadOnly"), readOnly.HistoryHintText.Text);
                Assert.Equal(LocalizationManager.Text("Settings_HistoryUnknown"), offline.DailyKeptCombo.SelectedItem);
                Assert.Single(offline.DailyKeptCombo.Items);
                Assert.False(offline.DailyKeptCombo.IsEnabled);
                Assert.Null(offline.PickedHistoryChange());
            }
            finally
            {
                readOnly.Close();
                offline.Close();
            }
        });

        static IEnumerable<string?> Shown(System.Windows.Controls.ComboBox combo) => combo.Items.Cast<object>().Select(item => item.ToString());
    }

    [Theory]
    [InlineData(90, 90, null, null)]
    [InlineData(30, 90, 30, null)]
    [InlineData(90, 0, null, 0)]
    public void Settings_SendsOnlyTheHistoryTimeThatWasChanged(int hourly, int daily, int? sentHourly, int? sentDaily)
    {
        WpfApp.Run(() =>
        {
            var dialog = new SettingsDialog(new UiPreferencesData(), false, new DiagnosticInfo { Running = true },
                history: new HistoryRetentionStatus(), canEditHistory: true);
            dialog.HourlyKeptCombo.SelectedItem = new SettingsDialog.HistoryChoice(hourly);
            dialog.DailyKeptCombo.SelectedItem = new SettingsDialog.HistoryChoice(daily);

            var change = dialog.PickedHistoryChange();
            dialog.Close();

            Assert.Equal((sentHourly, sentDaily), (change?.HourlyDays, change?.DailyDays));
            Assert.Equal(sentHourly is null && sentDaily is null, change is null);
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
    public void TheEditors_NameWhatTheirMainButtonDoes()
    {
        WpfApp.Run(() =>
        {
            var added = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null));
            var edited = new RuleEditorDialog(new BandwidthRule { Name = "steam", ProcessName = "steam" }, _ => Task.FromResult<string?>(null));
            var newAlert = new AlertEditorDialog(null, _ => Task.FromResult<string?>(null));
            try
            {
                Assert.Equal(LocalizationManager.Text("Rules_Add"), added.SaveButton.Content);
                Assert.Equal(LocalizationManager.Text("Action_Save"), edited.SaveButton.Content);
                Assert.Equal(LocalizationManager.Text("Alerts_Add"), newAlert.SaveButton.Content);
            }
            finally
            {
                added.Close();
                edited.Close();
                newAlert.Close();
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

    [Theory]
    [InlineData("ProcessGrid")]
    [InlineData("RulesGrid")]
    [InlineData("AlertsGrid")]
    public void RightClickMenu_InReadOnlyMode_OffersToRestartAsAdministrator(string gridName)
    {
        WpfApp.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                var grid = Assert.IsType<DataGrid>(window.FindName(gridName));
                var menu = Assert.IsType<ContextMenu>(grid.ContextMenu);
                // An open menu takes its DataContext from the list it was opened on. This one never opens.
                menu.DataContext = gridName == "ProcessGrid" ? viewModel : viewModel.RulesViewModel;

                viewModel.IsAdmin = false;
                RunPendingBindings();
                var restart = Assert.IsType<MenuItem>(menu.Items[0]);
                Assert.Equal(LocalizationManager.Text("Action_RestartAsAdmin"), restart.Header);
                Assert.Equal(Visibility.Visible, restart.Visibility);
                Assert.True(restart.IsEnabled);
                Assert.Equal(Visibility.Visible, Assert.IsType<Separator>(menu.Items[1]).Visibility);
                Assert.False(Assert.IsType<MenuItem>(menu.Items[2]).IsEnabled);

                viewModel.IsAdmin = true;
                RunPendingBindings();
                Assert.Equal(Visibility.Collapsed, restart.Visibility);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Separator>(menu.Items[1]).Visibility);
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });

        static void RunPendingBindings() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            () => { }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    [Fact]
    public void BitsPerSecondMode_ConvertsSpeedInputsAndPreservesUntouchedByteValues()
    {
        // RuleDraft: 1 Kbps = 125 bytes/s; untouched byte-exact limits survive round-trip.
        var existingRule = new BandwidthRule
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = 1024 * 1024, // 1 MiB/s -> 8389 Kbps rounded up
            UploadBytesPerSecond = 125_000,       // 1000 Kbps exact
            Quota = new QuotaConfig
            {
                LimitBytes = 500 * RuleDraft.BytesPerMegabyte,
                OnExceeded = QuotaAction.Throttle,
                ThrottleBytesPerSecond = 10 * 1024
            }
        };
        var draft = RuleDraft.From(existingRule, RateDisplayUnit.BitsPerSecond);
        Assert.Equal("8389", draft.DownloadKbps);
        Assert.Equal("1000", draft.UploadKbps);
        Assert.Equal("82", draft.ThrottleKbps);

        var untouched = draft.Build(existingRule);
        Assert.Null(untouched.ErrorKey);
        Assert.Equal(1024 * 1024, untouched.Rule!.DownloadBytesPerSecond);
        Assert.Equal(10 * 1024, untouched.Rule.Quota!.ThrottleBytesPerSecond);

        draft.DownloadKbps = "8000"; // 8 Mbps = 1,000,000 B/s
        draft.ThrottleKbps = "0";
        var badThrottle = draft.Build(existingRule);
        Assert.Equal("RuleEditor_NeedThrottleBits", badThrottle.ErrorKey);

        draft.ThrottleKbps = "400"; // 50,000 B/s
        var edited = draft.Build(existingRule);
        Assert.Null(edited.ErrorKey);
        Assert.Equal(1_000_000, edited.Rule!.DownloadBytesPerSecond);
        Assert.Equal(50_000, edited.Rule.Quota!.ThrottleBytesPerSecond);

        // AlertDraft
        var alert = new BandwidthAlertRule { ThresholdBytesPerSecond = 1_000_000, CooldownSeconds = 300 };
        var alertDraft = AlertDraft.From(alert, RateDisplayUnit.BitsPerSecond);
        Assert.Equal("8000", alertDraft.ThresholdKbps);
        alertDraft.ThresholdKbps = "0";
        Assert.Equal("AlertEditor_NeedThresholdBits", alertDraft.Build(alert).ErrorKey);
        alertDraft.ThresholdKbps = "2000";
        Assert.Equal(250_000, alertDraft.Build(alert).Alert!.ThresholdBytesPerSecond);

        // AskPromptText & PcLimitText
        var id = Guid.NewGuid();
        Assert.Equal("Inline_BadNumberBits", AskPromptText.LimitAnswer(id, "nope", "", null, RateDisplayUnit.BitsPerSecond).ErrorKey);
        var (askAnswer, askErr) = AskPromptText.LimitAnswer(id, "1600", "400", null, RateDisplayUnit.BitsPerSecond);
        Assert.Null(askErr);
        Assert.Equal(200_000, askAnswer!.DownloadBytesPerSecond);
        Assert.Equal(50_000, askAnswer.UploadBytesPerSecond);

        Assert.Equal(8000, PcLimitText.InputUnits(1_000_000, RateDisplayUnit.BitsPerSecond));

        // TransferPowerWatchConfig validation in Kbps
        Assert.True(TransferPowerWatchConfig.TryValidate(TransferPowerWatchConfig.MaxThresholdKilobits, 5, RateDisplayUnit.BitsPerSecond, out _));
        Assert.False(TransferPowerWatchConfig.TryValidate(TransferPowerWatchConfig.MaxThresholdKilobits + 1, 5, RateDisplayUnit.BitsPerSecond, out var pwErr));
        Assert.Equal("PowerWatch_BadThresholdBits", pwErr);

        // Regression checks from diff review:
        // 1. New quota with "82" Kbps stores exact 82 * 125 = 10,250 B/s (not 10,240 B/s default);
        //    existing quota-less rule opened in BitsPerSecond defaults ThrottleKbps to "80".
        var noQuotaRule = new BandwidthRule { ProcessName = "app", DownloadBytesPerSecond = 125_000 };
        var fromNoQuota = RuleDraft.From(noQuotaRule, RateDisplayUnit.BitsPerSecond);
        Assert.Equal("80", fromNoQuota.ThrottleKbps);
        fromNoQuota.HasQuota = true;
        fromNoQuota.QuotaAmount = "100";
        fromNoQuota.QuotaAction = QuotaAction.Throttle;
        fromNoQuota.ThrottleKbps = "82";
        Assert.Equal(82 * 125L, fromNoQuota.Build(noQuotaRule).Rule!.Quota!.ThrottleBytesPerSecond);

        // 2. Near-long.MaxValue byte limit set in BitsPerSecond doesn't overflow UnitsValue in BytesPerSecond
        //    and preserves originalBytes when untouched.
        long nearMaxBytes = (long.MaxValue / DisplayUnits.BytesPerKilobit) * DisplayUnits.BytesPerKilobit;
        var displayedKb = RuleDraft.Units(nearMaxBytes, RuleDraft.BytesPerKilobyte);
        Assert.False(displayedKb.StartsWith('-'));
        Assert.True(RuleDraft.TryBytes(displayedKb, RuleDraft.BytesPerKilobyte, nearMaxBytes, out var preserved));
        Assert.Equal(nearMaxBytes, preserved);
    }

    [Fact]
    public void BitsPerSecondMode_UpdatesDialogUnitLabelsAndInlineControlsLive()
    {
        WpfApp.Run(() =>
        {
            var previous = DisplayUnits.RateUnit;
            try
            {
                DisplayUnits.SetUnit(RateDisplayUnit.BitsPerSecond);

                var row = new ProcessViewModel { ProcessId = 9, ProcessName = "chrome" };
                row.ShowLimits(250_000, 62_500);
                Assert.Equal("2000", row.DownloadLimitText);
                Assert.Equal("500", row.UploadLimitText);
                Assert.Equal(LocalizationManager.Text("Inline_LimitHintBits"), row.LimitHint);
                Assert.Equal(LocalizationManager.Text("Inline_DownloadAutomationBits"), row.DownloadLimitAutomationName);

                // Switching back respects active user edits.
                row.IsEditingLimit = true;
                row.DownloadLimitText = "999";
                DisplayUnits.SetUnit(RateDisplayUnit.BytesPerSecond);
                row.RefreshRateDisplays();
                Assert.Equal("999", row.DownloadLimitText);

                row.IsEditingLimit = false;
                row.RefreshRateDisplays();
                Assert.Equal(RuleDraft.Units(250_000, RuleDraft.BytesPerKilobyte), row.DownloadLimitText);
                Assert.Equal(LocalizationManager.Text("Inline_LimitHint"), row.LimitHint);

                DisplayUnits.SetUnit(RateDisplayUnit.BitsPerSecond);

                var main = new MainWindow();
                try
                {
                    var limitCol = Assert.IsType<System.Windows.Controls.DataGridTemplateColumn>(main.FindName("LimitColumn"));
                    Assert.Equal(LocalizationManager.Text("Column_LimitKilobits"), limitCol.Header);
                    DisplayUnits.SetUnit(RateDisplayUnit.BytesPerSecond);
                    Assert.Equal(LocalizationManager.Text("Column_LimitKbps"), limitCol.Header);
                    DisplayUnits.SetUnit(RateDisplayUnit.BitsPerSecond);
                    Assert.Equal(LocalizationManager.Text("Column_LimitKilobits"), limitCol.Header);
                }
                finally
                {
                    main.RequestForceClose();
                    main.Close();
                }

                var setLimit = new SetLimitDialog { ProcessName = "steam" };
                try
                {
                    Assert.Equal("Kbps", setLimit.DownloadUnitText.Text);
                    Assert.Equal("Kbps", setLimit.UploadUnitText.Text);
                }
                finally { setLimit.Close(); }

                var pcLimit = SetLimitDialog.ForWholePc(new WholePcLimit { DownloadBytesPerSecond = 1_000_000, UploadBytesPerSecond = 125_000 });
                try
                {
                    Assert.Equal("8000", pcLimit.DownloadBox.Text);
                    Assert.Equal("1000", pcLimit.UploadBox.Text);
                    Assert.Equal("Kbps", pcLimit.DownloadUnitText.Text);
                    pcLimit.DownloadBox.Text = "9000";
                    Assert.True(pcLimit.ReadRates());
                    Assert.Equal(1_125_000, pcLimit.DownloadBytesPerSecond);
                    Assert.Equal(125_000, pcLimit.UploadBytesPerSecond);
                }
                finally { pcLimit.Close(); }

                var ruleDlg = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null));
                try
                {
                    Assert.Equal("Kbps", ruleDlg.DownloadUnitText.Text);
                    Assert.Equal("Kbps", ruleDlg.UploadUnitText.Text);
                    Assert.Equal("Kbps", ruleDlg.ThrottleUnitText.Text);
                    Assert.Equal("80", ruleDlg.ThrottleBox.Text);
                }
                finally { ruleDlg.Close(); }

                var alertDlg = new AlertEditorDialog(null, _ => Task.FromResult<string?>(null));
                try
                {
                    Assert.Equal("Kbps", alertDlg.ThresholdUnitText.Text);
                    Assert.Equal("8000", alertDlg.ThresholdBox.Text);
                }
                finally { alertDlg.Close(); }

                var powerDlg = new PowerWatchDialog("steam");
                try
                {
                    Assert.Equal("Kbps", powerDlg.ThresholdUnitText.Text);
                    Assert.Equal("512", powerDlg.ThresholdBox.Text);
                }
                finally { powerDlg.Close(); }

                // Existing max-KB/s watch (1,073,741,824 B/s -> 8,589,935 Kbps ceiling) can be edited without
                // rejecting the untouched threshold.
                var maxExisting = new TransferPowerWatchConfig(
                    "steam",
                    PowerWatchAction.Sleep,
                    TransferPowerWatchConfig.MaxThresholdKbps * DisplayUnits.BytesPerKilobyte,
                    TimeSpan.FromMinutes(3));
                var editMaxPower = new PowerWatchDialog("steam", maxExisting);
                try
                {
                    Assert.Equal("8589935", editMaxPower.ThresholdBox.Text);
                    editMaxPower.QuietMinutesBox.Text = "5";
                    Assert.True(editMaxPower.TryBuildConfig(out var savedCfg, out var errKey, out _));
                    Assert.Null(errKey);
                    Assert.Equal(maxExisting.ThresholdBytesPerSecond, savedCfg!.ThresholdBytesPerSecond);
                    Assert.Equal(TimeSpan.FromMinutes(5), savedCfg.QuietDuration);

                    editMaxPower.ThresholdBox.Text = "8589936";
                    Assert.False(editMaxPower.TryBuildConfig(out _, out var overErr, out _));
                    Assert.Equal("PowerWatch_BadThresholdBits", overErr);
                }
                finally { editMaxPower.Close(); }
            }
            finally
            {
                DisplayUnits.SetUnit(previous);
            }
        });
    }

    [Fact]
    public void SecondaryDialogs_PropagateRtlAndLtrFlowDirectionFromUiCulture()
    {
        WpfApp.Run(() =>
        {
            var previousCulture = Thread.CurrentThread.CurrentUICulture;
            try
            {
                foreach (var (cultureName, expected) in new[]
                {
                    ("ar-SA", FlowDirection.RightToLeft),
                    ("en-US", FlowDirection.LeftToRight)
                })
                {
                    Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultureName);
                    Assert.Equal(expected, LocalizationManager.CurrentFlowDirection);

                    var settings = new SettingsDialog(new UiPreferencesData(), false, null);
                    Assert.Equal(expected, settings.FlowDirection);
                    settings.Close();

                    var rule = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null));
                    Assert.Equal(expected, rule.FlowDirection);
                    rule.Close();

                    var alert = new AlertEditorDialog(null, _ => Task.FromResult<string?>(null));
                    Assert.Equal(expected, alert.FlowDirection);
                    alert.Close();

                    var power = new PowerWatchDialog("steam");
                    Assert.Equal(expected, power.FlowDirection);
                    power.Close();

                    var limit = new SetLimitDialog { ProcessName = "steam" };
                    Assert.Equal(expected, limit.FlowDirection);
                    limit.Close();

                    var wizard = new SetupWizard();
                    Assert.Equal(expected, wizard.FlowDirection);
                    wizard.Close();

                    using var vm = new MainViewModel();
                    vm.AskMode.ApplyMarketingFixture(MarketingFixtures.SampleAskPrompts);
                    var ask = new AskPromptWindow(vm);
                    Assert.Equal(expected, ask.FlowDirection);
                    ask.Close();
                }
            }
            finally
            {
                Thread.CurrentThread.CurrentUICulture = previousCulture;
            }
        });
    }

    [Fact]
    public void Restore_RefusesAFileOverTheServicesLimit_BeforeReadingIt() => WpfApp.RunAndWait(async () =>
    {
        var folder = Path.Combine(Path.GetTempPath(), "onl-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // Zeros: read, it would fail as JSON and say so instead.
            var big = Path.Combine(folder, "big.json");
            using (var stream = File.Create(big))
                stream.SetLength(IpcProtocol.MaxElevatedRequestLength + 1);
            var small = Path.Combine(folder, "small.json");
            File.WriteAllText(small, """{"version":1}""");
            using var viewModel = new MainViewModel();

            await viewModel.RestoreSetupAsync(big);
            var refused = viewModel.Notice.Text;
            await viewModel.RestoreSetupAsync(small);
            var sent = viewModel.Notice.Text;
            viewModel.Notice.Clear();

            Assert.Equal(LocalizationManager.Format("Setup_RestoreTooBig", "big.json",
                ByteFormatting.FormatBytes(IpcProtocol.MaxElevatedRequestLength)), refused);
            // No service in a test, so the one under the limit gets as far as sending it.
            Assert.Equal(LocalizationManager.Text("Engine_ConnectionLost"), sent);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    });
}
