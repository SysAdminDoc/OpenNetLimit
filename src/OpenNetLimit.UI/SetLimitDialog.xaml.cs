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
    public long DownloadUnits { get; private set; }
    public long UploadUnits { get; private set; }
    public long DownloadKBps => DownloadUnits;
    public long UploadKBps => UploadUnits;
    public long DownloadBytesPerSecond => DownloadUnits * DisplayUnits.InputUnitBytes(_rateUnit);
    public long UploadBytesPerSecond => UploadUnits * DisplayUnits.InputUnitBytes(_rateUnit);
    public RuleDurationPreset DurationPreset => EditorChoices.Selected(DurationCombo, RuleDurationPreset.Forever);
    public DateTime? ComputeActiveUntil(DateTime? utcNow = null) =>
        RuleDurationPresets.ResolveActiveUntil(DurationPreset, existingActiveUntil: null, utcNow);

    /// <summary>The whole-PC limit should count the local network too.</summary>
    public bool IncludeLan => IncludeLanBox.IsChecked == true;

    // Whether each box was typed in once the dialog showed its values. Retyping the number it
    // showed still counts: 1 over a 500 B/s limit's "1" means 1 KB/s.
    private bool _trackEdits;
    private bool _shownIncludeLan;

    /// <summary>The download box was typed in.</summary>
    public bool DownloadEdited { get; private set; }

    /// <summary>The upload box was typed in.</summary>
    public bool UploadEdited { get; private set; }

    /// <summary>The local network box ended up different from how it showed.</summary>
    public bool IncludeLanChanged => IncludeLan != _shownIncludeLan;

    /// <summary>The dialog for the limit every app shares, filled in with the one in effect.</summary>
    public static SetLimitDialog ForWholePc(WholePcLimit current)
    {
        var dialog = new SetLimitDialog { _label = LocalizationManager.Text("PcLimit_Subtitle") };
        dialog.Title = dialog.HeaderTitle.Text = LocalizationManager.Text("PcLimit_Title");
        dialog.ZeroHintText.Text = LocalizationManager.Text("PcLimit_ZeroHint");
        dialog.DownloadBox.Text = PcLimitText.InputUnits(current.DownloadBytesPerSecond, dialog.RateUnit).ToString(CultureInfo.InvariantCulture);
        dialog.UploadBox.Text = PcLimitText.InputUnits(current.UploadBytesPerSecond, dialog.RateUnit).ToString(CultureInfo.InvariantCulture);
        dialog.IncludeLanBox.IsChecked = current.IncludeLan;
        dialog.IncludeLanBox.Visibility = Visibility.Visible;
        dialog.DurationLabel.Visibility = Visibility.Collapsed;
        dialog.DurationCombo.Visibility = Visibility.Collapsed;
        dialog.DurationRow.Visibility = Visibility.Collapsed;
        dialog._shownIncludeLan = current.IncludeLan;
        dialog._trackEdits = true;
        return dialog;
    }

    private IReadOnlyList<string>? _services;

    /// <summary>The service the limit goes on, or null when it goes on the program.</summary>
    public string? ServiceName => _services is null ? null : ServiceCombo.SelectedItem as string ?? _services[0];

    /// <summary>
    /// The dialog for a svchost: the limit goes on one of the <paramref name="services"/> it
    /// runs, picked from a list when there's more than one, and the services sharing the
    /// process are named since the limit slows them too.
    /// </summary>
    public static SetLimitDialog ForServices(string processName, IReadOnlyList<string> services)
    {
        if (services.Count == 0)
            throw new ArgumentException("A svchost with no known services can't take a service limit.", nameof(services));
        var dialog = new SetLimitDialog
        {
            _processName = processName,
            _services = services
        };
        dialog.ServiceCombo.ItemsSource = services;
        dialog.ServiceRow.Visibility = services.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        dialog.ServiceCombo.SelectedIndex = 0;
        dialog.ShowSharedNote();
        return dialog;
    }

    private void OnServiceChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => ShowSharedNote();

    private void ShowSharedNote()
    {
        var note = _services is null || ServiceName is not { } service ? null : ProcessRowText.SharedNote(service, _services);
        SharedNoteText.Text = note ?? string.Empty;
        SharedNoteText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        OnPropertyChanged(nameof(ProcessLabel));
    }

    /// <summary>A whole number of input units (KB/s or Kbps), 0 or more, that still fits once converted to bytes/s.</summary>
    internal static bool TryParseRate(string text, RateDisplayUnit unit, out long value)
    {
        var unitBytes = DisplayUnits.InputUnitBytes(unit);
        return long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value <= long.MaxValue / unitBytes;
    }

    /// <summary>A whole number of KB/s, 0 or more, that still fits once it's turned into bytes.</summary>
    internal static bool TryParseKBps(string text, out long kilobytes) =>
        TryParseRate(text, RateDisplayUnit.BytesPerSecond, out kilobytes);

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
        EditorChoices.Fill(DurationCombo,
            (RuleDurationPreset.Forever, "Duration_Forever"),
            (RuleDurationPreset.Minutes15, "Duration_15m"),
            (RuleDurationPreset.Hours1, "Duration_1h"),
            (RuleDurationPreset.Hours4, "Duration_4h"),
            (RuleDurationPreset.Hours24, "Duration_24h"));
        DurationCombo.SelectedIndex = 0;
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

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (TryParseRate(DownloadBox.Text, _rateUnit, out var down) && TryParseRate(UploadBox.Text, _rateUnit, out var up))
        {
            DownloadUnits = down;
            UploadUnits = up;
            DialogResult = true;
        }
        else
        {
            // Show inline error instead of a blocking MessageBox
            ErrorText.Text = LocalizationManager.Text("SetLimit_InvalidMessage");
            ErrorText.Visibility = Visibility.Visible;
            Announce.Now(ErrorText);

            bool downValid = TryParseRate(DownloadBox.Text, _rateUnit, out _);
            bool upValid = TryParseRate(UploadBox.Text, _rateUnit, out _);
            if (!downValid)
                DownloadBox.SetResourceReference(WpfControl.BorderBrushProperty, "DangerBrush");
            if (!upValid)
                UploadBox.SetResourceReference(WpfControl.BorderBrushProperty, "DangerBrush");
            WpfTextBox invalidBox = !downValid ? DownloadBox : UploadBox;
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
