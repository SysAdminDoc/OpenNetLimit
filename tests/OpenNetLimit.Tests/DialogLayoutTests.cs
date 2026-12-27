using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>What the dialogs show and hide, on the real windows. They read English text, so they share that collection.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class DialogLayoutTests
{
    private static RuleEditorDialog Editor(BandwidthRule? rule) => new(rule, _ => Task.FromResult<string?>(null));

    private static Expander[] SectionsOf(RuleEditorDialog dialog) =>
        [dialog.WhenExpander, dialog.NetworksExpander, dialog.QuotaExpander, dialog.ConnectionFiltersExpander, dialog.OrganizeExpander];

    [Fact]
    public void ANewRule_OpensWithEverySectionClosed_AndEachSaysWhatItsSetTo() => InEnglish(() =>
    {
        var sections = SectionsOf(Editor(null));

        Assert.All(sections, section => Assert.False(section.IsExpanded));
        Assert.Equal(["Always", "Any network", "None", "Every connection", "Not set"], sections.Select(s => (string)s.Tag));
        // A screen reader gets the same words the closed heading shows.
        Assert.All(sections, section => Assert.Equal(section.Tag, AutomationProperties.GetHelpText(section)));
    });

    [Fact]
    public void AnExistingRule_OpensTheSectionsItUses_AndOnlyThose() => InEnglish(() =>
    {
        var dialog = Editor(new BandwidthRule
        {
            ProcessName = "steam",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1024,
            DnsDomainFilter = "*.example.com",
            Quota = new QuotaConfig { Period = QuotaPeriod.Daily, LimitBytes = 5120L * 1024 * 1024 }
        });

        Assert.True(dialog.QuotaExpander.IsExpanded);
        Assert.True(dialog.ConnectionFiltersExpander.IsExpanded);
        Assert.False(dialog.WhenExpander.IsExpanded);
        Assert.False(dialog.NetworksExpander.IsExpanded);
        Assert.Equal("5 GiB per day", dialog.QuotaExpander.Tag);
        Assert.Equal("*.example.com", dialog.ConnectionFiltersExpander.Tag);
    });

    [Fact]
    public void ASectionsHeading_FollowsWhatsTyped() => InEnglish(() =>
    {
        var dialog = Editor(null);
        dialog.StartBox.Text = "09:00";
        dialog.EndBox.Text = "17:00";
        dialog.RemotePortBox.Text = "443";

        Assert.Equal("09:00 to 17:00", dialog.WhenExpander.Tag);
        Assert.Equal("port 443", dialog.ConnectionFiltersExpander.Tag);
        dialog.RemotePortBox.Text = "80, 443, 8000-8100";
        Assert.Equal("ports 80, 443, 8000-8100", dialog.ConnectionFiltersExpander.Tag);
        dialog.RemotePortBox.Text = "443";

        dialog.StartBox.Text = dialog.EndBox.Text = string.Empty;
        Assert.Equal("Always", dialog.WhenExpander.Tag);
    });

    [Fact]
    public void SavingWithAMistakeInAClosedSection_OpensIt() => InEnglish(() =>
    {
        var dialog = Editor(null);
        dialog.ProgramBox.Text = "steam";
        dialog.QuotaCheck.IsChecked = true;
        dialog.QuotaBox.Text = "0";
        dialog.QuotaExpander.IsExpanded = false;

        dialog.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal(Visibility.Visible, dialog.ErrorText.Visibility);
        Assert.True(dialog.QuotaExpander.IsExpanded);
        Assert.False(dialog.WhenExpander.IsExpanded);
    });

    [Theory]
    [InlineData(RuleAction.Limit, Visibility.Visible, Visibility.Visible)]
    [InlineData(RuleAction.Allow, Visibility.Collapsed, Visibility.Visible)]
    [InlineData(RuleAction.Block, Visibility.Collapsed, Visibility.Collapsed)]
    public void TheEditor_ShowsOnlyWhatTheActionUses(RuleAction action, Visibility speed, Visibility priority) => InEnglish(() =>
    {
        var dialog = Editor(null);
        EditorChoices.Select(dialog.ActionCombo, action);

        Assert.Equal(speed, dialog.SpeedPanel.Visibility);
        Assert.Equal(priority, dialog.PriorityPanel.Visibility);
    });

    [Fact]
    public void TheResetDay_ShowsForAMonthlyCapOnly_AndExplainsADaySomeMonthsLack() => InEnglish(() =>
    {
        var dialog = Editor(new BandwidthRule
        {
            ProcessName = "steam",
            Quota = new QuotaConfig { Period = QuotaPeriod.Monthly, LimitBytes = 5120L * 1024 * 1024, ResetDay = 28 }
        });
        Assert.Equal(Visibility.Visible, dialog.ResetDayRow.Visibility);
        Assert.Equal("28", ((ComboBoxItem)dialog.ResetDayCombo.SelectedItem).Content);
        Assert.Equal(Visibility.Collapsed, dialog.ShortMonthText.Visibility);
        Assert.Equal("5 GiB per month, resets on day 28", dialog.QuotaExpander.Tag);

        dialog.ResetDayCombo.SelectedIndex = 28;
        Assert.Equal(Visibility.Visible, dialog.ShortMonthText.Visibility);
        Assert.Equal("5 GiB per month, resets on day 29", dialog.QuotaExpander.Tag);

        EditorChoices.Select(dialog.PeriodCombo, QuotaPeriod.Weekly);
        Assert.Equal(Visibility.Collapsed, dialog.ResetDayRow.Visibility);
        Assert.Equal("5 GiB per week", dialog.QuotaExpander.Tag);

        // The 1st is what everyone expects, so the heading doesn't mention it.
        EditorChoices.Select(dialog.PeriodCombo, QuotaPeriod.Monthly);
        dialog.ResetDayCombo.SelectedIndex = 0;
        Assert.Equal("5 GiB per month", dialog.QuotaExpander.Tag);
    });

    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    [InlineData("ko")]
    public void TheResetDayRow_FitsTheForm(string language) => InLanguage(language, () =>
    {
        var dialog = Editor(new BandwidthRule
        {
            ProcessName = "steam",
            Quota = new QuotaConfig { Period = QuotaPeriod.Monthly, LimitBytes = 5120L * 1024 * 1024, ResetDay = 31 }
        });
        LayOut(dialog);

        var right = dialog.ShortMonthText.TranslatePoint(new Point(dialog.ShortMonthText.ActualWidth, 0), dialog.ResetDayRow).X;
        Assert.True(dialog.ShortMonthText.ActualWidth > 50, "The row wasn't laid out.");
        Assert.True(right <= dialog.ResetDayRow.ActualWidth + 0.5, $"The text ends at {right} in a row {dialog.ResetDayRow.ActualWidth} wide.");
    });

    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    [InlineData("ko")]
    public void TheLineAboutMissingPrograms_ShowsOnlyWhenThereAreSome_AndFitsTheNarrowestWindow(string language) => InLanguage(language, () =>
    {
        var gone = true;
        var rules = new RulesViewModel(command => Task.FromResult<string?>(command == "RULES" ? """[{"processPath":"C:\\Old\\chat.exe"}]""" : "[]"))
        {
            CanEdit = true, IsProgramGone = _ => gone
        };
        var window = new MainWindow();
        try
        {
            window.MissingProgramsRow.DataContext = rules;
            Refresh();
            Assert.Equal(Visibility.Visible, window.MissingProgramsRow.Visibility);
            Assert.Contains("1", window.MissingProgramsText.Text);
            Assert.True(window.RemoveMissingButton.IsEnabled);
            window.MissingProgramsRow.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.InRange(window.MissingProgramsRow.DesiredSize.Width, 100, window.MinWidth - 60);

            // The rows say it too, in a column that only gets so wide. A cell keeps 10 free on each side.
            foreach (var state in new[] { "Rules_Off", "Rules_Expired" })
            {
                var cell = new TextBlock
                {
                    Text = LocalizationManager.Format("Rules_StateProgramMissing", LocalizationManager.Text(state)),
                    Style = (Style)Application.Current.FindResource(typeof(TextBlock))
                };
                cell.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.InRange(cell.DesiredSize.Width, 40, window.RuleStateColumn.MaxWidth - 20);
            }

            gone = false;
            Refresh();
            Assert.Equal(Visibility.Collapsed, window.MissingProgramsRow.Visibility);
        }
        finally
        {
            window.RequestForceClose();
            window.Close();
        }

        void Refresh()
        {
            // It looks on the disk on another thread and comes back to this one, so this one keeps going.
            var running = new System.Windows.Threading.DispatcherFrame();
            rules.RefreshAsync().ContinueWith(_ => running.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
            System.Windows.Threading.Dispatcher.PushFrame(running);
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    });

    [Fact]
    public void ALimitOnAService_NamesTheOnePicked() => InEnglish(() =>
    {
        var dialog = SetLimitDialog.ForServices("svchost", ["BITS", "DoSvc"]);
        Assert.Equal(Visibility.Visible, dialog.ServiceRow.Visibility);
        Assert.Equal("How fast the BITS service can go.", dialog.ProcessLabel);

        dialog.ServiceCombo.SelectedIndex = 1;
        Assert.Equal("How fast the DoSvc service can go.", dialog.ProcessLabel);

        var only = SetLimitDialog.ForServices("svchost", ["BITS"]);
        Assert.Equal(Visibility.Collapsed, only.ServiceRow.Visibility);
        Assert.Equal("How fast the BITS service can go.", only.ProcessLabel);
    });

    [Fact]
    public void SetLimit_OpensWithTheLimitTheAppHas_AndKeepsWhatWasntChanged() => InEnglish(() =>
    {
        // It opened at 0 and 0, so changing only the download took the upload limit and the end time off.
        var until = DateTime.UtcNow.AddHours(3);
        var dialog = SetLimitDialog.ForApp("steam", new BandwidthRule
        {
            ProcessName = "steam", DownloadBytesPerSecond = 1500, UploadBytesPerSecond = 300 * 1024, ActiveUntil = until
        });
        Assert.Equal("2", dialog.DownloadBox.Text);
        Assert.Equal("300", dialog.UploadBox.Text);
        Assert.Equal(RuleDurationPreset.KeepExisting, dialog.DurationPreset);
        Assert.False(dialog.DownloadEdited);
        Assert.Equal(LocalizationManager.Text("Limit_ChangeTitle"), dialog.HeaderTitle.Text);

        dialog.UploadBox.Text = "400";
        Assert.True(dialog.ReadRates());

        Assert.Equal(1500, dialog.DownloadBytesPerSecond);
        Assert.Equal(400 * 1024, dialog.UploadBytesPerSecond);
        Assert.Equal(until, dialog.ComputeActiveUntil());
    });

    /// <summary>The box was too narrow for the date, so "Keep current (until 12/23/2026 1:35 AM)" lost its end.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    [InlineData("ko")]
    public void SetLimit_ShowsTheWholeDateALimitEnds(string language) => InLanguage(language, () =>
    {
        var format = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US"); // the longest of the common short dates
            var dialog = SetLimitDialog.ForApp("steam", new BandwidthRule
            {
                ProcessName = "steam", DownloadBytesPerSecond = 1500,
                ActiveUntil = new DateTime(2026, 12, 28, 22, 58, 0, DateTimeKind.Local).ToUniversalTime()
            });
            LayOut(dialog);
            var box = dialog.DurationCombo;
            var shown = box.ActualWidth;

            box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            Assert.Contains("10:58", ((ComboBoxItem)box.SelectedItem).Content.ToString());
            Assert.True(shown > 200, $"The box wasn't laid out: {shown}.");
            Assert.True(box.DesiredSize.Width <= shown + 0.5, $"The box is {shown} wide and needs {box.DesiredSize.Width}.");
        }
        finally
        {
            CultureInfo.CurrentCulture = format;
        }
    });

    [Fact]
    public void SetLimit_OnAnAppWithNone_StartsAtZero() => InEnglish(() =>
    {
        var dialog = SetLimitDialog.ForApp("steam", null);

        Assert.Equal("0", dialog.DownloadBox.Text);
        Assert.Equal("0", dialog.UploadBox.Text);
        Assert.Equal(RuleDurationPreset.Forever, dialog.DurationPreset);
        Assert.Null(dialog.ComputeActiveUntil());
        Assert.NotEqual(LocalizationManager.Text("Limit_ChangeTitle"), dialog.HeaderTitle.Text);
    });

    [Fact]
    public void SetLimit_PickingAnotherService_ShowsItsLimit_UnlessSomethingWasTyped() => InEnglish(() =>
    {
        var dialog = SetLimitDialog.ForServices("svchost", ["BITS", "DoSvc"], service => new BandwidthRule
        {
            ServiceName = service, DownloadBytesPerSecond = service == "BITS" ? 100 * 1024 : 200 * 1024
        });
        Assert.Equal("100", dialog.DownloadBox.Text);

        dialog.ServiceCombo.SelectedIndex = 1;
        Assert.Equal("200", dialog.DownloadBox.Text);

        dialog.DownloadBox.Text = "50";
        dialog.ServiceCombo.SelectedIndex = 0;
        Assert.Equal("50", dialog.DownloadBox.Text);
    });

    [Fact]
    public void SetLimit_PickingAnotherServiceAfterTypingOneSpeed_TakesTheRestFromThatService() => InEnglish(() =>
    {
        // The upload box kept the first service's limit, which OK then put on the second.
        var until = DateTime.UtcNow.AddHours(3);
        var dialog = SetLimitDialog.ForServices("svchost", ["BITS", "DoSvc"], service => service == "BITS"
            ? new BandwidthRule { ServiceName = service, DownloadBytesPerSecond = 1500, UploadBytesPerSecond = 100 * 1024, ActiveUntil = until }
            : new BandwidthRule { ServiceName = service, DownloadBytesPerSecond = 1500, UploadBytesPerSecond = 700 });

        dialog.DownloadBox.Text = "50";
        dialog.ServiceCombo.SelectedIndex = 1;

        Assert.True(dialog.ReadRates());
        Assert.Equal(50 * 1024, dialog.DownloadBytesPerSecond);
        Assert.Equal(700, dialog.UploadBytesPerSecond);
        Assert.Null(dialog.ComputeActiveUntil());

        // How long is kept once it's been picked.
        EditorChoices.Select(dialog.DurationCombo, RuleDurationPreset.Hours4);
        dialog.ServiceCombo.SelectedIndex = 0;
        Assert.Equal(RuleDurationPreset.Hours4, dialog.DurationPreset);
        Assert.Equal("100", dialog.UploadBox.Text);
        Assert.Equal("50", dialog.DownloadBox.Text);
    });

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public void TheSetupWizard_NeverHoldsUpAPowerWatchBeingHandedOver(bool firstRun, bool minimized, bool powerWatch, bool opens)
    {
        var watch = powerWatch
            ? new PowerWatchHandOver(new TransferPowerWatchConfig("steam", PowerWatchAction.Sleep, 1024, TimeSpan.FromMinutes(5)), Armed: true)
            : null;

        Assert.Equal(opens, App.OpensWizard(firstRun, minimized, watch));
    }

    [Fact]
    public void TheAskPrompt_WhenTheNextAppTakesTheAnsweredOnesPlace_WaitsBeforeItCanBeAnswered() => InEnglish(() =>
    {
        using var vm = new MainViewModel { IsAdmin = true };
        var first = Prompt("first");
        var second = Prompt("second");
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        ShowPrompts(vm, first, second);
        var window = new AskPromptWindow(vm);
        Assert.True(window.AllowButton.IsEnabled);

        // The second click of a double-click on Allow landed on the next app.
        ShowPrompts(vm, second);
        Assert.Contains("second", window.TitleText.Text);
        Assert.False(window.AllowButton.IsEnabled);
        Assert.False(window.BlockButton.IsEnabled);

        window.Settled();
        Assert.True(window.AllowButton.IsEnabled);

        // Next is the user's own click, so that one can be answered right away.
        ShowPrompts(vm, second, first);
        window.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Contains("first", window.TitleText.Text);
        Assert.True(window.AllowButton.IsEnabled);
        window.Close();
    });

    [Fact]
    public void TheAskPrompt_StartsOnTheDurationPickedLast() => InEnglish(() =>
    {
        using var vm = new MainViewModel { IsAdmin = true };
        vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
        ShowPrompts(vm, Prompt("first"));
        var window = new AskPromptWindow(vm);
        EditorChoices.Select(window.DurationCombo, RuleDurationPreset.Hours1);
        window.AllowButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        window.Close();
        try
        {
            // A new window reads it back from the settings file, as one after a restart does.
            var next = new AskPromptWindow(vm);
            Assert.Equal(RuleDurationPreset.Hours1, EditorChoices.Selected(next.DurationCombo, RuleDurationPreset.Forever));
            next.Close();
        }
        finally
        {
            UiPreferences.Save(new UiPreferencesData());
        }
    });

    [Fact]
    public void TheAskPrompt_OffersASignedProgramsTempFolder_WithTheBoxUnchecked() => InEnglish(() =>
    {
        using var vm = new MainViewModel { IsAdmin = true };
        var prompt = Prompt("updater");
        prompt.VerifiedPublisher = "Contoso VPN";
        prompt.SuggestedWildcardPath = @"C:\Windows\Temp\*\updater.exe";
        ShowPrompts(vm, prompt);
        var window = new AskPromptWindow(vm);

        Assert.Equal(Visibility.Visible, window.WildcardPanel.Visibility);
        Assert.Equal(@"Do this for this program signed by Contoso VPN from any folder in this temp folder (C:\Windows\Temp\*\updater.exe)",
            window.WildcardPathText.Text);
        Assert.False(window.WildcardPathCheck.IsChecked);

        // It stays that way when the same prompt comes in again.
        prompt.HeldPackets++;
        ShowPrompts(vm, prompt);
        Assert.False(window.WildcardPathCheck.IsChecked);
        window.Close();
    });

    private static AskPrompt Prompt(string name) => new()
    {
        ProcessName = name, Protocol = "Tcp", RemoteAddress = "93.184.216.34", RemotePort = 443,
        HeldPackets = 1, FirstAttemptAt = DateTime.UtcNow
    };

    private static void ShowPrompts(MainViewModel vm, params AskPrompt[] prompts) =>
        vm.AskMode.ApplyStatusReply(JsonSerializer.Serialize(new AskStatus { Enabled = true, Pending = [.. prompts] },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

    [Theory]
    [InlineData(1, Visibility.Collapsed)]
    [InlineData(2, Visibility.Visible)]
    public void TheAskPrompt_CountsAppsOnlyWhenMoreThanOneWaits(int waiting, Visibility pager) => InEnglish(() =>
    {
        using var vm = new MainViewModel();
        var status = new AskStatus
        {
            Enabled = true,
            Pending = [.. Enumerable.Range(0, waiting).Select(i => new AskPrompt
            {
                ProcessName = $"app{i}", Protocol = "Tcp", RemoteAddress = "93.184.216.34", RemotePort = 443,
                HeldPackets = 1, FirstAttemptAt = DateTime.UtcNow
            })]
        };
        vm.AskMode.ApplyStatusReply(JsonSerializer.Serialize(status, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        Assert.Equal(pager, new AskPromptWindow(vm).Pager.Visibility);
    });

    [Fact]
    public void TheSpeedWindow_StaysOnTopWithoutTakingFocus_FollowsTheUnits_AndOpensWhereItWasLeft() => InEnglish(() =>
    {
        using var vm = new MainViewModel { IsAdmin = true };
        vm.ApplySpeeds(new TrafficSnapshot { TotalDownloadBytesPerSecond = 2_500_000, TotalUploadBytesPerSecond = 125_000 });
        var window = new SpeedWindow(vm);
        try
        {
            Assert.True(window.Topmost);
            Assert.False(window.ShowActivated);
            Assert.False(window.ShowInTaskbar);

            DisplayUnits.SetUseBitsPerSecond(true);
            RunWhatsWaiting();
            Assert.Equal("20.0 Mbps", window.DownloadText.Text);
            Assert.Equal("1.0 Mbps", window.UploadText.Text);

            // Dragged somewhere, it opens there again.
            var areas = WindowFit.WorkAreas(window);
            var area = areas.Count > 0 ? areas[0] : SmallScreen;
            window.Left = area.Left + 40;
            window.Top = area.Top + 30;
            window.RememberPlace();
            var next = new SpeedWindow(vm);
            Assert.Equal((area.Left + 40, area.Top + 30), (next.Left, next.Top));
            next.Close();

            // Closed with its own button, it stays closed at the next start.
            UiPreferences.Save(UiPreferences.Load() with { SpeedWindowOpen = true });
            window.CloseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(UiPreferences.Load().SpeedWindowOpen);
        }
        finally
        {
            DisplayUnits.SetUseBitsPerSecond(false);
            UiPreferences.Save(new UiPreferencesData());
        }

        // When the screen it was left on is gone, it goes to the main screen's bottom right corner.
        Assert.Equal(new Point(1280 - 184 - SpeedWindow.EdgeGap, 690 - 60 - SpeedWindow.EdgeGap),
            SpeedWindow.Place(2000, 100, new Size(184, 60), [SmallScreen]));
    });

    /// <summary>In Spanish the three buttons were wider than the window, which cut the first one's edge off.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    [InlineData("ko")]
    public void TheExitQuestion_HasRoomForAllItsButtons(string language) => InLanguage(language, () =>
    {
        foreach (var dialog in new[] { ChoiceDialog.ForAskMode(), ChoiceDialog.ForPowerWatch() })
        {
            LayOut(dialog);
            var buttons = (FrameworkElement)dialog.CancelButton.Parent;
            var footer = (Border)buttons.Parent;

            Assert.True(dialog.TrayButton.ActualWidth > 50, "The buttons weren't laid out.");
            var left = dialog.CancelButton.TranslatePoint(default, footer).X;
            Assert.True(left >= footer.Padding.Left - 0.5, $"The first button starts at {left}, outside the {footer.Padding.Left} padding.");
        }
    });

    [Fact]
    public void TheWizardsLastPage_HasNothingToSkip_AndEscapeStillFinishes() => InEnglish(() =>
    {
        var wizard = new SetupWizard();
        Assert.Equal(Visibility.Visible, wizard.BtnSkip.Visibility);
        Assert.False(wizard.BtnNext.IsCancel);

        wizard.BtnNext.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        wizard.BtnNext.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(Visibility.Hidden, wizard.BtnSkip.Visibility);
        Assert.True(wizard.BtnNext.IsCancel);

        wizard.BtnBack.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(Visibility.Visible, wizard.BtnSkip.Visibility);
        Assert.False(wizard.BtnNext.IsCancel);
    });

    /// <summary>The smallest screen the app is made for, a 1920x1080 one at 150%, without its taskbar.</summary>
    private static readonly Rect SmallScreen = new(0, 0, 1280, 690);

    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    [InlineData("ko")]
    public void AtEveryTextSize_NoWindowCutsItsTextOff(string language) => InLanguage(language, () =>
    {
        var cut = new List<string>();
        try
        {
            foreach (int percent in TextScale.Choices)
            {
                TextScale.Set(percent);
                foreach (var dialog in EveryDialog())
                {
                    string name = $"{dialog.GetType().Name} at {percent}%";
                    var content = (FrameworkElement)dialog.Content;
                    Assert.Equal(TextScale.Factor, Assert.IsType<ScaleTransform>(content.LayoutTransform).ScaleY);
                    for (int page = 0; page < ((dialog as SetupWizard)?.Pages.Items.Count ?? 1); page++)
                    {
                        if (page > 0)
                            ((SetupWizard)dialog).BtnNext.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        WindowFit.Apply(dialog, SmallScreen);
                        LayOutOnTheSmallScreen(dialog);
                        cut.AddRange(CutOff(content).Select(text => $"{name}, page {page + 1}: {text}"));
                    }
                    dialog.Close();
                }
                cut.AddRange(CutOffInTheMainWindow().Select(text => $"MainWindow at {percent}%, {text}"));
            }
        }
        finally
        {
            TextScale.Set(100);
        }
        Assert.True(cut.Count == 0, string.Join(Environment.NewLine, cut));
    });

    private static IEnumerable<Window> EveryDialog()
    {
        yield return Editor(new BandwidthRule
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = 1024,
            DnsDomainFilter = "*.example.com",
            Quota = new QuotaConfig { Period = QuotaPeriod.Monthly, LimitBytes = 5120L * 1024 * 1024, ResetDay = 31 }
        });
        yield return SetLimitDialog.ForApp("steam", null);
        yield return SetLimitDialog.ForServices("svchost", ["BITS", "DoSvc"]);
        yield return SetLimitDialog.ForWindowsDownloads(null);
        yield return new SettingsDialog(new UiPreferencesData(), startMinimized: false, diagnostics: null);
        yield return new AlertEditorDialog(null, _ => Task.FromResult<string?>(null));
        yield return new PowerWatchDialog("steam");
        yield return new ProfileNameDialog();
        yield return ChoiceDialog.ForAskMode();
        yield return ChoiceDialog.ForPowerWatch();
        yield return new SetupWizard();
        using var vm = new MainViewModel { IsAdmin = true };
        ShowPrompts(vm, Prompt("first"), Prompt("second"));
        yield return new AskPromptWindow(vm);
        yield return new SpeedWindow(vm);
    }

    private static List<string> CutOffInTheMainWindow()
    {
        var window = new MainWindow();
        try
        {
            WindowFit.Apply(window, SmallScreen);
            Assert.True(window.Width <= SmallScreen.Width && window.Height <= SmallScreen.Height, $"It opens at {window.Width}x{window.Height}.");
            var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
            viewModel.IsAdmin = true;
            viewModel.Processes.Add(new ProcessViewModel { ProcessId = 7, ProcessName = "steam" });
            var cut = CutOffInEveryTab(window, "");
            // With the service out of reach every list says so over two lines, the tallest an empty
            // one gets. Left to itself the window only gets here once its first connection gives up.
            viewModel.OnDisconnected();
            cut.AddRange(CutOffInEveryTab(window, " with no service"));
            return cut;
        }
        finally
        {
            window.RequestForceClose();
            window.Close();
        }
    }

    private static List<string> CutOffInEveryTab(MainWindow window, string state)
    {
        var cut = new List<string>();
        foreach (TabItem tab in window.MainTabs.Items)
        {
            tab.IsSelected = true;
            RunWhatsWaiting();
            LayOutOnTheSmallScreen(window);
            // A list shares its width out among the columns after its first layout.
            RunWhatsWaiting();
            window.PageScroll.UpdateLayout();
            Assert.True(((FrameworkElement)tab.Content).ActualHeight > 100, "The tab wasn't laid out.");
            cut.AddRange(CutOff(window.PageScroll).Select(text => $"{tab.Header}{state}: {text}"));
        }
        return cut;
    }

    private static void RunWhatsWaiting() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

    private static void LayOutOnTheSmallScreen(Window window)
    {
        var content = (FrameworkElement)window.Content;
        double width = window.Width - 16, room = (double.IsNaN(window.Height) ? SmallScreen.Height : window.Height) - 39;
        content.Measure(new Size(width, room));
        content.Arrange(new Rect(0, 0, width, double.IsNaN(window.Height) ? Math.Min(room, content.DesiredSize.Height) : room));
        content.UpdateLayout();
    }

    /// <summary>The texts that show with a part missing: wider or taller than what holds them. What can be scrolled to counts as showing.</summary>
    private static IEnumerable<string> CutOff(FrameworkElement content)
    {
        foreach (var text in TextsIn(content))
        {
            for (DependencyObject? holder = text; holder is not null; holder = VisualTreeHelper.GetParent(holder))
            {
                if (holder is ScrollContentPresenter || holder is not FrameworkElement element || LayoutInformation.GetLayoutClip(element) is not { } clip)
                    continue;
                var shown = clip.Bounds;
                shown.Inflate(0.5, 0.5);
                var needs = text.TransformToAncestor(element) is { } place && !ReferenceEquals(text, element)
                    ? place.TransformBounds(new Rect(text.RenderSize))
                    : new Rect(text.RenderSize);
                if (shown.Contains(needs))
                    continue;
                yield return $"\"{text.Text}\" needs {needs} and {element.GetType().Name} {element.Name} shows {clip.Bounds}";
                break;
            }
        }
    }

    private static IEnumerable<TextBlock> TextsIn(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not UIElement { Visibility: Visibility.Visible } child)
                continue;
            if (child is TextBlock { Text.Length: > 0 } text)
                yield return text;
            foreach (var inside in TextsIn(child))
                yield return inside;
        }
    }

    /// <summary>Lays the window out at the width it opens with, without showing it.</summary>
    private static void LayOut(Window dialog)
    {
        const double frame = 16;
        var content = (FrameworkElement)dialog.Content;
        content.Measure(new Size(dialog.Width - frame, double.PositiveInfinity));
        content.Arrange(new Rect(0, 0, dialog.Width - frame, content.DesiredSize.Height));
    }

    private static void InEnglish(Action body) => InLanguage("en", body);

    internal static void InLanguage(string language, Action body)
    {
        var original = LocalizationManager.CurrentCultureCode;
        try
        {
            LocalizationManager.SetCulture(language, save: false);
            WpfApp.Run(body);
        }
        finally
        {
            LocalizationManager.SetCulture(original, save: false);
        }
    }
}
