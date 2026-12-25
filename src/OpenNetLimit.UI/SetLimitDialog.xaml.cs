using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using WpfControl = System.Windows.Controls.Control;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace OpenNetLimit.UI;

public partial class SetLimitDialog : Window, INotifyPropertyChanged
{
    private string _processName = string.Empty;

    public string ProcessName
    {
        get => _processName;
        set
        {
            if (_processName == value) return;
            _processName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProcessLabel));
        }
    }

    private string? _label;

    /// <summary>What the limit is on, as the header puts it.</summary>
    public string ProcessLabel => _label ?? (ServiceName is { } service
        ? LocalizationManager.Format("SetLimit_ServiceLabel", service)
        : LocalizationManager.Format("SetLimit_ProcessLabel", ProcessName));

    private readonly RateDisplayUnit _rateUnit;

    public RateDisplayUnit RateUnit => _rateUnit;

    /// <summary>The speed in the box. A number left as it was shown means the exact rate it stood for.</summary>
    public long DownloadBytesPerSecond { get; private set; }

    /// <inheritdoc cref="DownloadBytesPerSecond"/>
    public long UploadBytesPerSecond { get; private set; }

    public RuleDurationPreset DurationPreset => EditorChoices.Selected(DurationCombo, RuleDurationPreset.Forever);
    public DateTime? ComputeActiveUntil(DateTime? utcNow = null) =>
        RuleDurationPresets.ResolveActiveUntil(DurationPreset, _shownUntil, utcNow);

    // The limit the dialog opened with, 0 and null for none.
    private long _shownDownload;
    private long _shownUpload;
    private DateTime? _shownUntil;
    private RuleDurationPreset _shownDuration;

    /// <summary>Rounded up, as the app list and the rule editor show it.</summary>
    private long UnitsShown(long bytes) => RuleDraft.UnitsValue(bytes, DisplayUnits.InputUnitBytes(_rateUnit));

    /// <summary>The whole-PC limit should count the local network too.</summary>
    public bool IncludeLan => IncludeLanBox.IsChecked == true;

    /// <summary>The whole-PC limit should follow the line, which takes pings.</summary>
    public bool FollowLine => FollowLineBox.IsChecked == true;

    // Whether each box was typed in once the dialog showed its values. Retyping the number it
    // showed still counts: 1 over a 500 B/s limit's "1" means 1 KB/s.
    private bool _trackEdits;
    private bool _shownIncludeLan;
    private bool _shownFollowLine;

    /// <summary>The download box was typed in.</summary>
    public bool DownloadEdited { get; private set; }

    /// <summary>The upload box was typed in.</summary>
    public bool UploadEdited { get; private set; }

    /// <summary>The local network box ended up different from how it showed.</summary>
    public bool IncludeLanChanged => IncludeLan != _shownIncludeLan;

    /// <summary>The follow box ended up different from how it showed.</summary>
    public bool FollowLineChanged => FollowLine != _shownFollowLine;

    private WholePcLimit _sharedPcLimit = WholePcLimit.Off;
    private WholePcLimit? _profilePcLimit;
    private string? _profile;

    /// <summary>The whole-PC limit is for the one profile the dialog was opened with, not for every profile without its own.</summary>
    public bool IsForProfile => ProfileBox.IsChecked == true;

    /// <summary>The dialog for the limit every app shares, filled in with the one in effect.</summary>
    /// <param name="help">Offers a limit from the history and the round trip check. Without it neither button shows.</param>
    /// <param name="profile">The active profile, which can have a limit of its own. Null leaves out the choice.</param>
    /// <param name="own">The limit it has now, or null when it goes by <paramref name="current"/>.</param>
    public static SetLimitDialog ForWholePc(WholePcLimit current, PcLimitHelp? help = null, string? profile = null, WholePcLimit? own = null)
    {
        var dialog = new SetLimitDialog { _sharedPcLimit = current, _profilePcLimit = own, _profile = profile };
        dialog.Title = dialog.HeaderTitle.Text = LocalizationManager.Text("PcLimit_Title");
        dialog.ZeroHintText.Text = LocalizationManager.Text("PcLimit_ZeroHint");
        dialog.IncludeLanBox.Visibility = Visibility.Visible;
        dialog.DurationLabel.Visibility = Visibility.Collapsed;
        dialog.DurationCombo.Visibility = Visibility.Collapsed;
        dialog.DurationRow.Visibility = Visibility.Collapsed;
        dialog.FollowLineHint.Text = LocalizationManager.Format("PcLimit_FollowLineHint", RoundTripCheck.Server);
        dialog.FollowLinePanel.Visibility = Visibility.Visible;
        dialog._help = help;
        dialog.HelpPanel.Visibility = help is null ? Visibility.Collapsed : Visibility.Visible;
        dialog.HelpText.Text = LocalizationManager.Format("PcLimit_CheckHint", RoundTripCheck.Server);
        dialog.ProfileBox.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
        dialog.ProfileBox.Content = LocalizationManager.Format("PcLimit_OnlyProfile", profile ?? string.Empty);
        dialog.ProfileBox.IsChecked = own is not null;
        dialog.ShowPcLimit();
        return dialog;
    }

    private void OnProfileBoxChanged(object sender, RoutedEventArgs e)
    {
        if (_trackEdits)
            ShowPcLimit();
    }

    /// <summary>
    /// Fills in the limit the profile box picks and says which one it is. What was typed already
    /// is meant for the one picked after it, so that stays.
    /// </summary>
    private void ShowPcLimit()
    {
        var limit = IsForProfile ? _profilePcLimit ?? _sharedPcLimit : _sharedPcLimit;
        bool lanPicked = _trackEdits && IncludeLanChanged;
        bool followPicked = _trackEdits && FollowLineChanged;
        _trackEdits = false;
        if (!DownloadEdited)
            DownloadBox.Text = PcLimitText.InputUnits(limit.DownloadBytesPerSecond, _rateUnit).ToString(CultureInfo.InvariantCulture);
        if (!UploadEdited)
            UploadBox.Text = PcLimitText.InputUnits(limit.UploadBytesPerSecond, _rateUnit).ToString(CultureInfo.InvariantCulture);
        if (!lanPicked)
            IncludeLanBox.IsChecked = limit.IncludeLan;
        _shownIncludeLan = limit.IncludeLan;
        if (!followPicked)
            FollowLineBox.IsChecked = limit.FollowLine;
        _shownFollowLine = limit.FollowLine;
        _label = IsForProfile ? LocalizationManager.Format("PcLimit_ProfileSubtitle", _profile!)
            : LocalizationManager.Text(_profile is null ? "PcLimit_Subtitle" : "PcLimit_SharedSubtitle");
        OnPropertyChanged(nameof(ProcessLabel));
        _trackEdits = true;
    }

    private bool _needsASpeed;

    /// <summary>The dialog for everything Windows downloads with, filled in with the limit it has now. One of the speeds has to be above 0.</summary>
    public static SetLimitDialog ForWindowsDownloads(BandwidthRule? current)
    {
        var dialog = new SetLimitDialog { _label = LocalizationManager.Text("Quiet_Subtitle"), _needsASpeed = true };
        dialog.Title = dialog.HeaderTitle.Text = LocalizationManager.Text("Quiet_Button");
        dialog.DurationRow.Visibility = Visibility.Collapsed;
        dialog.StartFrom(current);
        return dialog;
    }

    private PcLimitHelp? _help;
    private CancellationTokenSource? _check;

    private async void OnSuggest(object sender, RoutedEventArgs e) => await SuggestAsync();

    /// <summary>Fills in 90% of the highest speed in the history. A direction with no speed yet keeps what's in its box.</summary>
    internal async Task SuggestAsync()
    {
        SuggestButton.IsEnabled = false;
        var suggestion = await _help!.Suggest();
        SuggestButton.IsEnabled = true;
        if (suggestion is { DownloadBytesPerSecond: > 0 })
            DownloadBox.Text = PcLimitText.InputUnits(suggestion.DownloadBytesPerSecond, _rateUnit).ToString(CultureInfo.InvariantCulture);
        if (suggestion is { UploadBytesPerSecond: > 0 })
            UploadBox.Text = PcLimitText.InputUnits(suggestion.UploadBytesPerSecond, _rateUnit).ToString(CultureInfo.InvariantCulture);
        ShowHelp(PcLimitHelp.TextOf(suggestion));
    }

    private async void OnCheckRoundTrip(object sender, RoutedEventArgs e) => await CheckRoundTripAsync();

    /// <summary>Runs the round trip check, or stops the one that's running. Closing the dialog stops it too.</summary>
    internal async Task CheckRoundTripAsync()
    {
        if (_check is not null)
        {
            _check.Cancel();
            return;
        }
        using var check = _check = new CancellationTokenSource();
        CheckButton.Content = LocalizationManager.Text("PcLimit_CheckStop");
        try
        {
            var report = await _help!.Check().RunAsync((step, quiet) => ShowHelp(PcLimitHelp.TextOf(step, quiet)), check.Token);
            ShowHelp(PcLimitHelp.TextOf(report));
        }
        catch (OperationCanceledException)
        {
            ShowHelp(LocalizationManager.Format("PcLimit_CheckHint", RoundTripCheck.Server));
        }
        finally
        {
            _check = null;
            CheckButton.Content = LocalizationManager.Text("PcLimit_Check");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _check?.Cancel();
        base.OnClosed(e);
    }

    private void ShowHelp(string text)
    {
        HelpText.Text = text;
        Announce.Now(HelpText);
    }

    /// <summary>The dialog for a program, filled in with the limit it has now.</summary>
    public static SetLimitDialog ForApp(string processName, BandwidthRule? current)
    {
        var dialog = new SetLimitDialog { ProcessName = processName };
        dialog.StartFrom(current);
        if (AppLimitActions.RateOf(current, RuleDirection.Download) > 0 || AppLimitActions.RateOf(current, RuleDirection.Upload) > 0)
            dialog.Title = dialog.HeaderTitle.Text = LocalizationManager.Text("Limit_ChangeTitle");
        return dialog;
    }

    /// <summary>
    /// Fills in the limit that's there. At 0 for both, changing only the download would take the
    /// upload limit off, and picking Set limit would clear an end time nobody touched. What was typed or
    /// picked already is meant for the service picked after it, so that stays.
    /// </summary>
    private void StartFrom(BandwidthRule? current)
    {
        var duration = DurationPreset;
        bool durationPicked = _trackEdits && duration != _shownDuration;
        _trackEdits = false;
        _shownDownload = DownloadEdited ? 0 : AppLimitActions.RateOf(current, RuleDirection.Download);
        _shownUpload = UploadEdited ? 0 : AppLimitActions.RateOf(current, RuleDirection.Upload);
        _shownUntil = current?.ActiveUntil;
        if (!DownloadEdited)
            DownloadBox.Text = UnitsShown(_shownDownload).ToString(CultureInfo.InvariantCulture);
        if (!UploadEdited)
            UploadBox.Text = UnitsShown(_shownUpload).ToString(CultureInfo.InvariantCulture);
        EditorChoices.FillDurations(DurationCombo, _shownUntil);
        _shownDuration = DurationPreset;
        if (durationPicked)
            EditorChoices.Select(DurationCombo, duration);
        _trackEdits = true;
    }

    private Func<string?, BandwidthRule?>? _current;
    private IReadOnlyList<string>? _services;

    /// <summary>The service the limit goes on, or null when it goes on the program.</summary>
    public string? ServiceName => _services is null ? null : ServiceCombo.SelectedItem as string ?? _services[0];

    /// <summary>
    /// The dialog for a svchost: the limit goes on one of the <paramref name="services"/> it
    /// runs, picked from a list when there's more than one, and the services sharing the
    /// process are named since the limit slows them too.
    /// </summary>
    /// <param name="current">The limit a service has now, to fill in when it's picked.</param>
    public static SetLimitDialog ForServices(string processName, IReadOnlyList<string> services,
        Func<string?, BandwidthRule?>? current = null)
    {
        if (services.Count == 0)
            throw new ArgumentException("A svchost with no known services can't take a service limit.", nameof(services));
        var dialog = new SetLimitDialog
        {
            _processName = processName,
            _services = services,
            _current = current
        };
        dialog.ServiceCombo.ItemsSource = services;
        dialog.ServiceRow.Visibility = services.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        dialog.ServiceCombo.SelectedIndex = 0;
        dialog.StartFrom(current?.Invoke(dialog.ServiceName));
        dialog.ShowSharedNote();
        return dialog;
    }

    private void OnServiceChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_trackEdits)
            StartFrom(_current?.Invoke(ServiceName));
        ShowSharedNote();
    }

    private void ShowSharedNote()
    {
        var note = _services is null || ServiceName is not { } service ? null : ProcessRowText.SharedNote(service, _services);
        SharedNoteText.Text = note ?? string.Empty;
        SharedNoteText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        OnPropertyChanged(nameof(ProcessLabel));
    }

    /// <summary>A speed of 0 or more, in bytes a second. An empty box isn't one here.</summary>
    internal static bool TryParseRate(string text, RateDisplayUnit unit, out long bytesPerSecond, long shown = 0)
    {
        bytesPerSecond = 0;
        return !string.IsNullOrWhiteSpace(text) && RuleDraft.TrySpeed(text, unit, shown, out bytesPerSecond);
    }

    /// <summary>A speed of 0 or more, with a bare number in KB/s.</summary>
    internal static bool TryParseKBps(string text, out long bytesPerSecond) =>
        TryParseRate(text, RateDisplayUnit.BytesPerSecond, out bytesPerSecond);

    public SetLimitDialog()
    {
        _rateUnit = DisplayUnits.RateUnit;
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        MaxHeight = Math.Max(380, SystemParameters.WorkArea.Height - 40);
        DataContext = this;
        var unitLabel = DisplayUnits.InputUnitLabel(_rateUnit);
        DownloadUnitText.Text = unitLabel;
        UploadUnitText.Text = unitLabel;
        bool useBits = _rateUnit == RateDisplayUnit.BitsPerSecond;
        AutomationProperties.SetName(DownloadBox, LocalizationManager.Text(useBits ? "SetLimit_DownloadAutomationBits" : "SetLimit_DownloadAutomation"));
        AutomationProperties.SetName(UploadBox, LocalizationManager.Text(useBits ? "SetLimit_UploadAutomationBits" : "SetLimit_UploadAutomation"));
        EditorChoices.FillDurations(DurationCombo);
        if (MarketingCapture.IsEnabled)
        {
            DownloadBox.Text = "8192";
            UploadBox.Text = "1024";
        }
        Loaded += (_, _) =>
        {
            DownloadBox.Focus();
            DownloadBox.SelectAll();
        };
    }

    private void OnInputChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (sender is not WpfTextBox box) return;
        if (_trackEdits && ReferenceEquals(box, DownloadBox))
            DownloadEdited = true;
        else if (_trackEdits && ReferenceEquals(box, UploadBox))
            UploadEdited = true;
        // The boxes get their first text while the window is still being put together.
        if (UploadOtherText is not null)
        {
            EditorChoices.ShowOtherUnit(DownloadBox, DownloadUnitText, DownloadOtherText, _rateUnit);
            EditorChoices.ShowOtherUnit(UploadBox, UploadUnitText, UploadOtherText, _rateUnit);
        }

        if (TryParseRate(box.Text, _rateUnit, out _))
        {
            box.ClearValue(WpfControl.BorderBrushProperty);
            if (DownloadBox is not null && UploadBox is not null && ErrorText is not null
                && TryParseRate(DownloadBox.Text, _rateUnit, out _) && TryParseRate(UploadBox.Text, _rateUnit, out _))
                ErrorText.Visibility = Visibility.Collapsed;
        }
        else
        {
            box.SetResourceReference(WpfControl.BorderBrushProperty, "DangerBrush");
        }
    }

    /// <summary>Takes the speeds from the boxes. False, with nothing taken, when one of them isn't a speed.</summary>
    internal bool ReadRates()
    {
        if (!TryParseRate(DownloadBox.Text, _rateUnit, out var down, _shownDownload)
            || !TryParseRate(UploadBox.Text, _rateUnit, out var up, _shownUpload))
            return false;
        if (_needsASpeed && down == 0 && up == 0)
            return false;
        DownloadBytesPerSecond = down;
        UploadBytesPerSecond = up;
        return true;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (ReadRates())
        {
            DialogResult = true;
        }
        else
        {
            // Show inline error instead of a blocking MessageBox
            bool downValid = TryParseRate(DownloadBox.Text, _rateUnit, out _);
            bool upValid = TryParseRate(UploadBox.Text, _rateUnit, out _);
            ErrorText.Text = LocalizationManager.Text(downValid && upValid ? "Quiet_NeedsSpeed" : "SetLimit_InvalidMessage");
            ErrorText.Visibility = Visibility.Visible;
            Announce.Now(ErrorText);

            if (!downValid)
                DownloadBox.SetResourceReference(WpfControl.BorderBrushProperty, "DangerBrush");
            if (!upValid)
                UploadBox.SetResourceReference(WpfControl.BorderBrushProperty, "DangerBrush");
            WpfTextBox invalidBox = !downValid || upValid ? DownloadBox : UploadBox;
            invalidBox.Focus();
            invalidBox.SelectAll();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
