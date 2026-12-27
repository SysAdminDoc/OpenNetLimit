using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The line beside the tabs, and the two small dialogs. They need a dispatcher and the app's text.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class NoticeViewModelTests
{
    private static Task Nothing() => Task.CompletedTask;

    [Fact]
    public void OnlyANoticeWithNothingLeftToDo_LeavesByItself() => WpfApp.Run(() =>
    {
        var notice = new NoticeViewModel();

        notice.Show(new Notice("Saved"));
        Assert.True(notice.IsLeaving);

        notice.Show(new Notice("Couldn't save", IsError: true));
        Assert.False(notice.IsLeaving);

        notice.Show(new Notice("Deleted", ActionText: "Undo", Action: Nothing));
        Assert.False(notice.IsLeaving);

        notice.Show(new Notice("Working", Stays: true));
        Assert.False(notice.IsLeaving);
        notice.Dismiss();
    });

    private static readonly ServiceProblem RulesNotSaved =
        ServiceProblem.Of(ServiceProblemKinds.Change, @"C:\ProgramData\OpenNetLimit\rules.json", "The disk is full.");

    [Fact]
    public void AChangeThatCouldntBeSaved_StaysUntilALaterSaveWorks() => WpfApp.Run(() =>
    {
        using var vm = new MainViewModel();
        void Polled(ServiceProblem? problem) =>
            vm.ApplyEngineStatus(new DiagnosticInfo { Running = true, Problem = problem }, announceUnload: true);
        var notSaved = new Notice("Not saved", IsError: true, NotSaved: true);

        // The poll after the change can have been answered before it.
        vm.Notice.Show(notSaved);
        Polled(null);
        Assert.False(vm.Notice.IsLeaving);
        Polled(RulesNotSaved);
        Assert.Equal("Not saved", vm.Notice.Text);
        Polled(null);
        Assert.False(vm.Notice.IsVisible);

        // Undo is the only way back to a deleted rule, and another error isn't answered by a save.
        foreach (var other in new[] { notSaved with { ActionText = "Undo", Action = Nothing }, new Notice("No service", IsError: true) })
        {
            vm.Notice.Show(other);
            Polled(RulesNotSaved);
            Polled(null);
            Assert.Equal(other.Text, vm.Notice.Text);
        }
        vm.Notice.Clear();
    });

    [Fact]
    public void TheStatusStrip_KeepsTheNewestProblemUntilItsGone()
    {
        var tracker = new ServiceStatusTracker();
        var alertsNotSaved = RulesNotSaved with { File = "alerts.json" };
        string? Strip(DiagnosticInfo status)
        {
            tracker.StatusReceived(status);
            return tracker.Current.ResolveDetail();
        }

        Assert.Equal(ServiceProblemText.Of(RulesNotSaved), Strip(new DiagnosticInfo { Running = true, Problem = RulesNotSaved }));
        Assert.Contains(RulesNotSaved.File!, tracker.Current.ResolveDetail());
        Assert.Equal(ServiceProblemText.Of(alertsNotSaved), Strip(new DiagnosticInfo { Running = true, Problem = alertsNotSaved }));
        // What's wrong with the engine comes first, and the change still isn't saved.
        Assert.Equal($"Close wireguard.exe.{Environment.NewLine}{ServiceProblemText.Of(RulesNotSaved)}",
            Strip(new DiagnosticInfo { Running = false, EngineError = "Close wireguard.exe.", Problem = RulesNotSaved }));
        Assert.EndsWith(ServiceProblemText.Of(RulesNotSaved), Strip(new DiagnosticInfo { Paused = true, Problem = RulesNotSaved }));
        Assert.Null(Strip(new DiagnosticInfo { Running = true }));
    }

    [Fact]
    public void AServiceProblem_IsWordedInEveryLanguage()
    {
        var kinds = new[] { ServiceProblemKinds.Change, ServiceProblemKinds.QuotaUse, ServiceProblemKinds.History, ServiceProblemKinds.RoutedTraffic };
        var before = LocalizationManager.CurrentCultureCode;
        try
        {
            foreach (var language in new[] { "en", "es", "zh-Hans", "ko" })
            {
                LocalizationManager.SetCulture(language, save: false);
                var texts = kinds.Select(kind => ServiceProblemText.Of(ServiceProblem.Of(kind, "the-file", "the reason"))).ToList();
                Assert.Equal(kinds.Length, texts.Distinct().Count());
                Assert.All(texts, text => Assert.Contains("the reason", text));
                Assert.All(texts.SkipLast(1), text => Assert.Contains("the-file", text));
                // One a newer service sends reads in the service's words.
                Assert.Equal("Something new.", ServiceProblemText.Of(new ServiceProblem { Kind = "new", Message = "Something new." }));
            }
        }
        finally
        {
            LocalizationManager.SetCulture(before, save: false);
        }
    }

    [Fact]
    public async Task AnAskModeAnswerThatCouldntBeSaved_SaysSoInTheApp()
    {
        var reply = """{"enabled":true,"pending":[],"notSaved":{"kind":"change","file":"rules.json","reason":"The disk is full.","message":"m"}}""";
        var ask = new AskModeViewModel(_ => Task.FromResult<string?>(reply), () => true, () => null);
        var notices = new List<Notice>();
        ask.NoticeRaised += notices.Add;

        var error = await ask.AnswerAskAsync(new AskAnswer { Id = Guid.NewGuid(), Choice = AskChoice.Block });
        var turnedOn = await ask.SetAskModeAsync(true);

        // The prompt goes, since the program has its answer.
        Assert.Null(error);
        Assert.True(Assert.Single(notices).NotSaved);
        Assert.Contains("rules.json", notices[0].Text);
        Assert.False(turnedOn.IsError);
        Assert.True(Notice.ForChange(turnedOn.Message, turnedOn.LastWrite).NotSaved);
    }

    [Fact]
    public void ANoticeBeingRead_StaysUntilThePointerLeaves() => WpfApp.Run(() =>
    {
        var notice = new NoticeViewModel();
        notice.Show(new Notice("Saved"));

        notice.Hold();
        notice.TimeUp();
        Assert.True(notice.IsVisible);
        Assert.False(notice.IsLeaving);

        // One that arrives under the pointer waits as well.
        notice.Show(new Notice("Saved again"));
        Assert.False(notice.IsLeaving);

        notice.Release();
        Assert.True(notice.IsLeaving);
        notice.TimeUp();
        Assert.False(notice.IsVisible);
        Assert.Null(notice.Text);
    });

    [Fact]
    public void TheButton_TakesTheNoticeAwayBeforeTheOutcomePutsUpItsOwn() => WpfApp.RunAndWait(async () =>
    {
        var notice = new NoticeViewModel();
        notice.Show(new Notice("Deleted", ActionText: "Undo", Action: () =>
        {
            Assert.False(notice.IsVisible);
            notice.Show(new Notice("Put back"));
            return Task.CompletedTask;
        }));
        Assert.True(notice.HasAction);

        await notice.ActAsync();

        Assert.Equal("Put back", notice.Text);
        Assert.False(notice.HasAction);
        notice.Dismiss();
    });

    [Fact]
    public void ReconnectingDropsAnErrorButNotAnUndo() => WpfApp.Run(() =>
    {
        var notice = new NoticeViewModel();
        notice.Show(new Notice("Deleted", ActionText: "Undo", Action: Nothing));
        notice.DismissError();
        Assert.True(notice.IsVisible);

        notice.Show(new Notice("Not connected", IsError: true));
        notice.DismissError();
        Assert.False(notice.IsVisible);
    });

    [Fact]
    public void ADeletedRulesUndo_ComesBackOnceTheNoticeOverItIsGone() => WpfApp.Run(() =>
    {
        // Limiting an app from the list covered it for good, and the deleted rule couldn't be put back.
        var stands = true;
        var undo = new Notice("Deleted", ActionText: "Undo", Action: Nothing, StillStands: () => stands);
        var notice = new NoticeViewModel();
        notice.Show(undo);
        notice.Show(new Notice("Limited"));
        notice.Show(new Notice("Couldn't save", IsError: true));
        Assert.False(notice.HasAction);

        notice.Dismiss();
        Assert.Equal("Deleted", notice.Text);
        Assert.True(notice.HasAction);
        Assert.False(notice.IsLeaving);

        notice.Dismiss();
        Assert.False(notice.IsVisible);

        // Used already, or gone with the service.
        notice.Show(undo);
        notice.Show(new Notice("Limited"));
        stands = false;
        notice.TimeUp();
        Assert.False(notice.IsVisible);

        stands = true;
        notice.Show(undo);
        notice.Show(new Notice("Limited"));
        notice.Clear();
        Assert.False(notice.IsVisible);
    });

    [Fact]
    public void ADeletedRulesUndo_ComesBackAfterANoticeWithItsOwnButton() => WpfApp.RunAndWait(async () =>
    {
        // Deleting a profile, which offers Undo too, lost the deleted rule for good.
        var notice = new NoticeViewModel();
        var rule = new Notice("Rule deleted", ActionText: "Undo", Action: Nothing, StillStands: () => true);
        var profile = new Notice("Profile deleted", ActionText: "Undo", Action: Nothing);
        notice.Show(rule);
        notice.Show(profile);
        notice.Dismiss();
        Assert.Equal("Rule deleted", notice.Text);

        notice.Show(profile);
        await notice.ActAsync();
        Assert.Equal("Rule deleted", notice.Text);

        // Only the last deleted rule can be put back.
        notice.Show(rule with { Text = "Another rule deleted" });
        notice.Dismiss();
        Assert.False(notice.IsVisible);
    });

    [Fact]
    public void TheTooltip_HasTheLongerVersionWhenThereIsOne() => WpfApp.Run(() =>
    {
        var notice = new NoticeViewModel();
        notice.Show(new Notice("Exported history.csv", Detail: @"C:\Users\Alex\Documents\history.csv", Stays: true));
        Assert.Equal(@"C:\Users\Alex\Documents\history.csv", notice.Detail);

        notice.Show(new Notice("Saved", Stays: true));
        Assert.Equal("Saved", notice.Detail);
    });

    [Theory]
    [InlineData("", "Profile_NameEmpty")]
    [InlineData("   ", "Profile_NameEmpty")]
    [InlineData("Work\nlaptop", "Profile_NameBad")]
    public void AProfileNameThatCantBeUsed_SaysWhatsWrongWithIt(string name, string key) =>
        Assert.Equal(LocalizationManager.Text(key), ProfileNameDialog.Problem(name, []));

    [Fact]
    public void AProfileNameThatsTaken_IsNamedInTheError()
    {
        Assert.Equal(LocalizationManager.Format("Profile_NameTaken", "gaming"), ProfileNameDialog.Problem(" gaming ", ["Gaming"]));
        Assert.Null(ProfileNameDialog.Problem("Travel", ["Gaming"]));
    }

    [Fact]
    public void TheProfileNameBox_TakesNoMoreThanAProfileNameHolds() => WpfApp.Run(() =>
    {
        var dialog = new ProfileNameDialog();
        Assert.Equal(ProfilesState.MaxProfileNameLength, Assert.IsType<TextBox>(dialog.FindName("NameBox")).MaxLength);
        dialog.Close();
    });

    /// <summary>
    /// Text that isn't in the window's automation tree is never announced. A tab bar shows a screen reader only
    /// its tabs, so this fails for a notice drawn in the tab bar's template.
    /// </summary>
    [Fact]
    public void TheNotice_IsWhereAScreenReaderCanFindIt() => WpfApp.Run(() =>
    {
        var window = new MainWindow();
        try
        {
            var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
            viewModel.Notice.Show(new Notice("Limited steam.exe"));
            var root = Assert.IsType<FrameworkElement>(window.Content, exactMatch: false);
            root.Measure(new Size(1280, 800));
            root.Arrange(new Rect(0, 0, 1280, 800));
            root.UpdateLayout();

            Assert.Contains("Limited steam.exe", NamesUnder(new FrameworkElementAutomationPeer(root)));
        }
        finally
        {
            window.RequestForceClose();
            window.Close();
        }
    });

    private static IEnumerable<string> NamesUnder(AutomationPeer peer) =>
        (peer.GetChildren() ?? []).SelectMany(child => NamesUnder(child).Prepend(child.GetName()));

    [Fact]
    public void ClosingWarnings_PutEnterOnTheAnswerThatLosesNothing() => WpfApp.Run(() =>
    {
        foreach (var (dialog, canHide) in new[]
        {
            (ChoiceDialog.ForAskMode(), true),
            (ChoiceDialog.ForPowerWatch(), true),
            (ChoiceDialog.ForAskModeFromTray(), false),
            (ChoiceDialog.ForPowerWatchFromTray(), false)
        })
        {
            var tray = Assert.IsType<Button>(dialog.FindName("TrayButton"));
            var cancel = Assert.IsType<Button>(dialog.FindName("CancelButton"));
            Assert.Equal(canHide ? Visibility.Visible : Visibility.Collapsed, tray.Visibility);
            Assert.Equal(canHide, tray.IsDefault);
            Assert.Equal(!canHide, cancel.IsDefault);
            Assert.True(cancel.IsCancel);
            // Closing it with the X is the same as Cancel.
            Assert.Equal(WindowCloseAction.Cancel, dialog.Choice);
            dialog.Close();
        }
    });
}
