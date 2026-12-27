using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI;

/// <summary>
/// Ask mode's prompt: one waiting program at a time, in the corner of the screen, on top but
/// without taking the keyboard from what the user is doing. Later closes it until another program
/// starts waiting or the "waiting" button on the Applications card is clicked.
/// </summary>
public partial class AskPromptWindow : Window
{
    private readonly MainViewModel _viewModel;
    private Guid? _shownId;
    private bool _answering;
    private bool _wildcardCheckboxTouched;

    /// <summary>
    /// Running while a program that took another's place by itself is too new to answer. The second
    /// click of a double-click, or a click meant for the one before, would otherwise decide for it.
    /// </summary>
    private readonly DispatcherTimer _settling = new()
    {
        Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime)
    };

    public AskPromptWindow(MainViewModel viewModel)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 40);
        _viewModel = viewModel;
        EditorChoices.FillDurations(DurationCombo);
        _viewModel.PropertyChanged += OnViewModelChanged;
        LocalizationManager.CultureChanged += OnCultureChanged;
        DisplayUnits.UnitChanged += OnDisplayUnitChanged;
        _settling.Tick += (_, _) => Settled();
        Closed += (_, _) =>
        {
            _settling.Stop();
            _viewModel.PropertyChanged -= OnViewModelChanged;
            LocalizationManager.CultureChanged -= OnCultureChanged;
            DisplayUnits.UnitChanged -= OnDisplayUnitChanged;
        };
        SizeChanged += (_, _) => PlaceInCorner();
        DownloadBox.TextChanged += (_, _) => ShowSpeedsInOtherUnit();
        UploadBox.TextChanged += (_, _) => ShowSpeedsInOtherUnit();
        Left = SystemParameters.WorkArea.Right - Width - 16;
        Top = SystemParameters.WorkArea.Bottom - 340;
        UpdateRateUnitUi();
        Refresh();
    }

    /// <summary>Bottom right of the screen's work area, clear of the taskbar.</summary>
    private void PlaceInCorner()
    {
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left + 8, area.Right - ActualWidth - 16);
        Top = Math.Max(area.Top + 8, area.Bottom - ActualHeight - 16);
    }

    private void OnCultureChanged()
    {
        var flow = LocalizationManager.CurrentFlowDirection;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyCultureOnUiThread(flow));
            return;
        }
        ApplyCultureOnUiThread(flow);
    }

    private void ApplyCultureOnUiThread(System.Windows.FlowDirection flow)
    {
        if (!IsLoaded)
            return;
        FlowDirection = flow;
        var selected = EditorChoices.Selected(DurationCombo, RuleDurationPreset.Forever);
        EditorChoices.FillDurations(DurationCombo);
        EditorChoices.Select(DurationCombo, selected);
        UpdateRateUnitUi();
        Refresh();
    }

    private void OnDisplayUnitChanged(RateDisplayUnit _)
    {
        if (Dispatcher.CheckAccess())
            UpdateRateUnitUi();
        else
            Dispatcher.BeginInvoke(UpdateRateUnitUi);
    }

    private void UpdateRateUnitUi()
    {
        var unit = DisplayUnits.RateUnit;
        RateUnitText.Text = DisplayUnits.InputUnitLabel(unit);
        bool useBits = unit == RateDisplayUnit.BitsPerSecond;
        AutomationProperties.SetName(DownloadBox, LocalizationManager.Text(useBits ? "Inline_DownloadAutomationBits" : "Inline_DownloadAutomation"));
        AutomationProperties.SetName(UploadBox, LocalizationManager.Text(useBits ? "Inline_UploadAutomationBits" : "Inline_UploadAutomation"));
        ShowSpeedsInOtherUnit();
    }

    private void ShowSpeedsInOtherUnit()
    {
        SpeedOtherText.Text = EditorChoices.InOtherUnit(DownloadBox, UploadBox, DisplayUnits.RateUnit);
        SpeedOtherText.Visibility = SpeedOtherText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private DateTime? SelectedActiveUntil() =>
        RuleDurationPresets.ResolveActiveUntil(
            EditorChoices.Selected(DurationCombo, RuleDurationPreset.Forever),
            existingActiveUntil: null);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.AskPending) or nameof(MainViewModel.IsAdmin))
            Refresh();
    }

    internal void Settled()
    {
        _settling.Stop();
        Refresh();
    }

    private AskPrompt? Shown => _viewModel.AskPending.FirstOrDefault(p => p.Id == _shownId);

    /// <summary>Shows the program on screen, or the oldest one waiting once that one's answered.</summary>
    private void Refresh(Guid? targetId = null)
    {
        var pending = _viewModel.AskPending;
        if (pending.Count == 0)
        {
            // The window only opens with something waiting, so this is the last one answered.
            if (IsLoaded)
                Close();
            return;
        }
        var desiredId = targetId ?? _shownId;
        var index = Math.Max(0, pending.ToList().FindIndex(p => p.Id == desiredId));
        var prompt = pending[index];
        // A temp folder's suggestion covers whatever the publisher runs there under this file name,
        // not only the next version of this one, so the box for it starts unchecked.
        bool tempFolder = VersionedPathWildcards.InTempFolder(prompt.SuggestedWildcardPath);
        if (prompt.Id != _shownId)
        {
            DownloadBox.Text = UploadBox.Text = string.Empty;
            EditorChoices.Select(DurationCombo,
                MarketingCapture.IsEnabled ? RuleDurationPreset.Forever : UiPreferences.Load().AskDuration);
            _wildcardCheckboxTouched = false;
            WildcardPathCheck.IsChecked = !tempFolder && !string.IsNullOrWhiteSpace(prompt.SuggestedWildcardPath)
                && !string.IsNullOrWhiteSpace(prompt.VerifiedPublisher);
            ShowError(null);
            _settling.Stop();
            // Moving with Previous and Next is the user's own doing, and so is opening the window.
            if (_shownId is not null && targetId is null)
                _settling.Start();
        }
        else if (!_wildcardCheckboxTouched && !tempFolder
            && !string.IsNullOrWhiteSpace(prompt.SuggestedWildcardPath)
            && !string.IsNullOrWhiteSpace(prompt.VerifiedPublisher))
        {
            WildcardPathCheck.IsChecked = true;
        }
        _shownId = prompt.Id;

        TitleText.Text = AskPromptText.Title(prompt);
        PathText.Text = prompt.ProcessPath ?? string.Empty;
        PathText.Visibility = string.IsNullOrEmpty(prompt.ProcessPath) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(prompt.SuggestedWildcardPath))
        {
            WildcardPanel.Visibility = Visibility.Visible;
            WildcardPathText.Text = tempFolder
                ? LocalizationManager.Format("Ask_TempFolder", prompt.VerifiedPublisher!, prompt.SuggestedWildcardPath)
                : LocalizationManager.Format("Ask_WildcardPath", prompt.SuggestedWildcardPath);
            PublisherHintText.Text = tempFolder
                ? LocalizationManager.Text("Ask_TempFolderHint")
                : !string.IsNullOrWhiteSpace(prompt.VerifiedPublisher)
                    ? LocalizationManager.Format("Ask_PublisherVerified", prompt.VerifiedPublisher)
                    : LocalizationManager.Text("Ask_PublisherUnsigned");
            AutomationProperties.SetName(WildcardPathCheck, tempFolder
                ? WildcardPathText.Text
                : LocalizationManager.Text("Ask_WildcardPathAutomation"));
        }
        else
        {
            WildcardPanel.Visibility = Visibility.Collapsed;
            WildcardPathText.Text = string.Empty;
            PublisherHintText.Text = string.Empty;
        }
        DestinationText.Text = AskPromptText.Destination(prompt);
        HeldText.Text = AskPromptText.Held(prompt);
        PositionText.Text = AskPromptText.Position(index, pending.Count);
        Pager.Visibility = pending.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        PreviousButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index < pending.Count - 1;

        bool canAnswer = _viewModel.IsAdmin && !_answering && !_settling.IsEnabled;
        AllowButton.IsEnabled = AllowOnceButton.IsEnabled = BlockButton.IsEnabled = LimitButton.IsEnabled = canAnswer;
        DownloadBox.IsEnabled = UploadBox.IsEnabled = DurationCombo.IsEnabled = WildcardPathCheck.IsEnabled = canAnswer;
        var disabledTip = _viewModel.IsAdmin ? null : LocalizationManager.Text("Ask_AdminRequired");
        AllowButton.ToolTip = disabledTip;
        BlockButton.ToolTip = disabledTip;
        LimitButton.ToolTip = disabledTip;
        AllowOnceButton.ToolTip = disabledTip ?? LocalizationManager.Text("Ask_AllowOnceHint");
        AdminNote.Visibility = _viewModel.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Move(int step)
    {
        var pending = _viewModel.AskPending.ToList();
        var index = pending.FindIndex(p => p.Id == _shownId) + step;
        if (index >= 0 && index < pending.Count)
            Refresh(pending[index].Id);
    }

    private void OnPrevious(object sender, RoutedEventArgs e) => Move(-1);

    private void OnNext(object sender, RoutedEventArgs e) => Move(1);

    private async void OnAllow(object sender, RoutedEventArgs e) => await AnswerAsync(AskChoice.Allow);

    private async void OnAllowOnce(object sender, RoutedEventArgs e) => await AnswerAsync(AskChoice.AllowOnce);

    private async void OnBlock(object sender, RoutedEventArgs e) => await AnswerAsync(AskChoice.Block);

    private async void OnAllowWithLimit(object sender, RoutedEventArgs e)
    {
        if (Shown is not { } prompt)
            return;
        var unit = DisplayUnits.RateUnit;
        var (answer, errorKey) = AskPromptText.LimitAnswer(prompt.Id, DownloadBox.Text, UploadBox.Text, SelectedActiveUntil(), unit);
        if (answer is null)
        {
            ShowError(LocalizationManager.Text(errorKey!));
            var target = InvalidLimitBox(DownloadBox.Text, UploadBox.Text, unit) == 1 ? UploadBox : DownloadBox;
            target.Focus();
            target.SelectAll();
            return;
        }
        ApplyWildcardSelection(prompt, answer);
        await SendAsync(answer);
    }

    /// <summary>Returns 1 when only UploadBox holds invalid text, else 0 (DownloadBox).</summary>
    internal static int InvalidLimitBox(string downloadText, string uploadText, RateDisplayUnit unit = RateDisplayUnit.BytesPerSecond)
    {
        bool downloadInvalid = !string.IsNullOrWhiteSpace(downloadText)
            && !SetLimitDialog.TryParseRate(downloadText, unit, out _);
        if (downloadInvalid)
            return 0;
        bool uploadInvalid = !string.IsNullOrWhiteSpace(uploadText)
            && !SetLimitDialog.TryParseRate(uploadText, unit, out _);
        return uploadInvalid ? 1 : 0;
    }

    private void OnLimitInputKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter && LimitButton.IsEnabled)
        {
            e.Handled = true;
            OnAllowWithLimit(sender, e);
        }
    }

    private Task AnswerAsync(AskChoice choice)
    {
        if (Shown is not { } prompt)
            return Task.CompletedTask;
        var answer = new AskAnswer
        {
            Id = prompt.Id,
            Choice = choice,
            ActiveUntil = choice == AskChoice.AllowOnce ? null : SelectedActiveUntil()
        };
        if (choice != AskChoice.AllowOnce)
            ApplyWildcardSelection(prompt, answer);
        return SendAsync(answer);
    }

    private void ApplyWildcardSelection(AskPrompt prompt, AskAnswer answer)
    {
        if (WildcardPanel.Visibility == Visibility.Visible && WildcardPathCheck.IsChecked == true
            && !string.IsNullOrWhiteSpace(prompt.SuggestedWildcardPath))
        {
            answer.UseWildcardPath = true;
            if (!string.IsNullOrWhiteSpace(prompt.VerifiedPublisher))
                answer.PublisherFilter = prompt.VerifiedPublisher;
        }
    }

    private async Task SendAsync(AskAnswer answer)
    {
        // Allow once has no duration, so it leaves the last one picked alone.
        if (answer.Choice != AskChoice.AllowOnce)
            UiPreferences.Save(UiPreferences.Load() with { AskDuration = EditorChoices.Selected(DurationCombo, RuleDurationPreset.Forever) });
        _answering = true;
        Refresh();
        string? error;
        try
        {
            error = await _viewModel.AnswerAskAsync(answer);
        }
        finally
        {
            _answering = false;
        }
        ShowError(error);
        // Answered, the next one waiting shows, or the window closes when none is.
        if (IsLoaded)
            Refresh();
    }

    private void ShowError(string? error)
    {
        ErrorText.Text = error ?? string.Empty;
        ErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        if (error is not null)
            Announce.Now(ErrorText);
    }

    private void OnWildcardCheckClicked(object sender, RoutedEventArgs e) => _wildcardCheckboxTouched = true;

    private void OnLater(object sender, RoutedEventArgs e) => Close();
}
