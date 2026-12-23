using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        Assert.Equal("5120 MB per day", dialog.QuotaExpander.Tag);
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

        dialog.UploadBox.Text = "400";
        Assert.True(dialog.ReadRates());

        Assert.Equal(1500, dialog.DownloadBytesPerSecond);
        Assert.Equal(400 * 1024, dialog.UploadBytesPerSecond);
        Assert.Equal(until, dialog.ComputeActiveUntil());
    });

    [Fact]
    public void SetLimit_OnAnAppWithNone_StartsAtZero() => InEnglish(() =>
    {
        var dialog = SetLimitDialog.ForApp("steam", null);

        Assert.Equal("0", dialog.DownloadBox.Text);
        Assert.Equal("0", dialog.UploadBox.Text);
        Assert.Equal(RuleDurationPreset.Forever, dialog.DurationPreset);
        Assert.Null(dialog.ComputeActiveUntil());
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

    private static void InEnglish(Action body)
    {
        var original = LocalizationManager.CurrentCultureCode;
        try
        {
            LocalizationManager.SetCulture("en", save: false);
            WpfApp.Run(body);
        }
        finally
        {
            LocalizationManager.SetCulture(original, save: false);
        }
    }
}
