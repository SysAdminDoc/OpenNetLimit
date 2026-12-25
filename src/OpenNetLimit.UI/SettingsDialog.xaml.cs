using System.Globalization;
using System.Windows;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI;

public partial class SettingsDialog : Window
{
    public UiPreferencesData ResultPreferences { get; private set; }
    public bool ResultStartMinimized { get; private set; }
    public AutoPauseConfig? ResultAutoPauseConfig { get; private set; }

    /// <summary>What was picked for how long history is kept, or null when it's as it was.</summary>
    public HistoryRetentionChange? ResultHistoryChange { get; private set; }

    /// <summary>The networks to count as metered from now on, or null when the list is as it was.</summary>
    public MeteredNetworks? ResultMeteredNetworks { get; private set; }

    /// <summary>The backup picked to put in place of the setup, which closes the window. Null when none was.</summary>
    public string? RestorePath { get; private set; }

    private static readonly int[] HourlyChoices = [30, 60, 90, 180, 365];
    private static readonly int[] DailyChoices = [90, 180, 365, 730, HistoryRetention.Keep];

    private readonly bool _canEditAutoPause;
    private readonly HistoryRetention? _editedHistory;
    private readonly MeteredNetworks? _editedMetered;
    private readonly NetworkState? _network;
    private readonly Func<string, Task<string?>>? _backUp;

    /// <param name="meteredNetworks">The networks set as metered, or null when the service doesn't say.</param>
    /// <param name="backUp">Saves the setup to a file and gives null, or why it couldn't. Null without the service.</param>
    public SettingsDialog(
        UiPreferencesData preferences,
        bool startMinimized,
        DiagnosticInfo? diagnostics,
        AutoPauseConfig? autoPauseConfig = null,
        bool canEditAutoPause = false,
        HistoryRetentionStatus? history = null,
        bool canEditHistory = false,
        MeteredNetworks? meteredNetworks = null,
        bool canEditMetered = false,
        Func<string, Task<string?>>? backUp = null,
        bool canRestore = false)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 40);

        ResultPreferences = preferences;
        ResultStartMinimized = startMinimized;
        _canEditAutoPause = canEditAutoPause;

        BytesPerSecondRadio.IsChecked = !preferences.UseBitsPerSecond;
        BitsPerSecondRadio.IsChecked = preferences.UseBitsPerSecond;
        TextSizeCombo.ItemsSource = TextScale.Choices.Select(percent => new TextSizeChoice(percent)).ToList();
        TextSizeCombo.SelectedItem = new TextSizeChoice(TextScale.Percent);
        CloseToTrayCheck.IsChecked = preferences.CloseToTray;
        StartMinimizedCheck.IsChecked = startMinimized;
        SpeedWindowCheck.IsChecked = preferences.SpeedWindowOpen;

        var autoPause = autoPauseConfig ?? new AutoPauseConfig();
        // Unknown claims nothing, the way the history and metered lists stay empty, so it isn't shown as on.
        AutoPauseEnabledCheck.IsChecked = autoPauseConfig?.Enabled == true;
        AutoPauseProcessesBox.Text = AutoPauseConfig.FormatProcessList(autoPause.Processes);
        AutoPauseEnabledCheck.IsEnabled = canEditAutoPause;
        AutoPauseProcessesBox.IsEnabled = canEditAutoPause;
        if (canEditAutoPause)
        {
            AutoPauseEnabledCheck.ToolTip = LocalizationManager.Text("Settings_AutoPauseHint");
        }
        else
        {
            var readOnly = LocalizationManager.Text("Settings_AutoPauseReadOnly");
            AutoPauseHintText.Text = readOnly;
            AutoPauseEnabledCheck.ToolTip = readOnly;
            AutoPauseProcessesBox.ToolTip = readOnly;
        }

        FillHistoryChoices(HourlyKeptCombo, HourlyChoices, history?.HourlyDays);
        FillHistoryChoices(DailyKeptCombo, DailyChoices, history?.DailyDays);
        if (canEditHistory)
            _editedHistory = history?.Retention;
        HourlyKeptCombo.IsEnabled = DailyKeptCombo.IsEnabled = _editedHistory is not null;
        if (_editedHistory is null)
            HistoryHintText.Text = LocalizationManager.Text("Settings_AutoPauseReadOnly");

        MeteredNetworksBox.Text = string.Join(Environment.NewLine, meteredNetworks?.Names ?? []);
        if (canEditMetered)
            _editedMetered = meteredNetworks;
        _network = diagnostics?.Network;
        MeteredNetworksBox.IsEnabled = _editedMetered is not null;
        AddMeteredButton.IsEnabled = _editedMetered is not null && _network is { NetworkNames.Length: > 0 };
        AddMeteredButton.ToolTip = AddMeteredButton.IsEnabled
            ? LocalizationManager.JoinList(_network!.NetworkNames)
            : LocalizationManager.Text(_editedMetered is null ? "Settings_AutoPauseReadOnly" : "RuleEditor_AddNetworkDisabledHint");
        if (_editedMetered is null)
            MeteredHintText.Text = LocalizationManager.Text("Settings_AutoPauseReadOnly");

        _backUp = backUp;
        BackupButton.IsEnabled = backUp is not null;
        BackupButton.ToolTip = backUp is null ? LocalizationManager.Text("Rules_NoService") : null;
        RestoreButton.IsEnabled = canRestore;
        RestoreButton.ToolTip = canRestore ? null : LocalizationManager.Text("Settings_AutoPauseReadOnly");

        PopulateIntegrationStatus(diagnostics);
    }

    private async void OnBackUp(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationManager.Text("Settings_SectionBackup"),
            Filter = LocalizationManager.Text("Settings_BackupFilter"),
            FileName = $"opennetlimit-setup-{DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.json",
            DefaultExt = ".json",
            AddExtension = true
        };
        if (_backUp is null || dialog.ShowDialog(this) != true)
            return;
        BackupHintText.Text = await _backUp(dialog.FileName) ?? LocalizationManager.Format("Settings_BackedUp", dialog.FileName);
        Announce.Now(BackupHintText);
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationManager.Text("Settings_SectionBackup"),
            Filter = LocalizationManager.Text("Settings_BackupFilter"),
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;
        RestorePath = dialog.FileName;
        Close();
    }

    /// <summary>Adds the networks the PC is on, as the service last read them, to the list.</summary>
    private void OnAddMetered(object sender, RoutedEventArgs e)
    {
        if (_network is not null)
            MeteredNetworksBox.Text = RuleDraft.AddNetworks(MeteredNetworksBox.Text, _network.NetworkNames);
    }

    internal MeteredNetworks? PickedMeteredNetworks()
    {
        var typed = new MeteredNetworks { Names = [.. RuleDraft.NetworkLines(MeteredNetworksBox.Text)] };
        return _editedMetered is null || typed.Names.SequenceEqual(_editedMetered.Names) ? null : typed;
    }

    internal sealed record TextSizeChoice(int Percent)
    {
        public override string ToString() => $"{Percent}%";
    }

    /// <summary>How long one kind of history can be kept, worded for a list.</summary>
    internal sealed record HistoryChoice(int Days)
    {
        public override string ToString() => Days == HistoryRetention.Keep
            ? LocalizationManager.Text("Settings_HistoryAlways")
            : LocalizationManager.Format("Settings_RetentionDays", Days);
    }

    /// <summary>
    /// Lists the choices and picks what's set, which `onl` can have made a number that isn't one
    /// of them. Empty when what's set isn't known.
    /// </summary>
    private static void FillHistoryChoices(System.Windows.Controls.ComboBox combo, int[] choices, int? kept)
    {
        if (kept is not { } days)
        {
            // An empty box reads as broken; say the service didn't tell us.
            combo.ItemsSource = new[] { LocalizationManager.Text("Settings_HistoryUnknown") };
            combo.SelectedIndex = 0;
            return;
        }
        combo.ItemsSource = choices.Append(days).Distinct()
            .OrderBy(choice => choice == HistoryRetention.Keep ? int.MaxValue : choice)
            .Select(choice => new HistoryChoice(choice)).ToList();
        combo.SelectedItem = new HistoryChoice(days);
    }

    internal HistoryRetentionChange? PickedHistoryChange()
    {
        if (_editedHistory is not { } shown || HourlyKeptCombo.SelectedItem is not HistoryChoice hourly || DailyKeptCombo.SelectedItem is not HistoryChoice daily)
            return null;
        var change = HistoryRetentionChange.Between(shown, new HistoryRetention { HourlyDays = hourly.Days, DailyDays = daily.Days });
        return change.IsEmpty ? null : change;
    }

    internal static (string VirusTotal, string GeoIp, string ApiKey) FormatIntegrationStatus(
        DiagnosticInfo? diagnostics)
    {
        if (diagnostics is null)
        {
            var unavailable = LocalizationManager.Text("Settings_StatusUnavailable");
            return (unavailable, unavailable, unavailable);
        }

        var configured = LocalizationManager.Text("Settings_StatusConfigured");
        var notConfigured = LocalizationManager.Text("Settings_StatusNotConfigured");
        var enabled = LocalizationManager.Text("Settings_StatusEnabled");
        var disabled = LocalizationManager.Text("Settings_StatusDisabled");

        var vt = diagnostics switch
        {
            { VirusTotalKeySaved: true, VirusTotalConfigured: true } => LocalizationManager.Text("Settings_VirusTotalKeySaved"),
            { VirusTotalKeySaved: true } => LocalizationManager.Text("Settings_VirusTotalKeySavedOff"),
            { VirusTotalKeyInEnvironment: true } => LocalizationManager.Text("Settings_VirusTotalKeyInEnvironment"),
            // A service from before keys could be saved says only that there's one.
            { VirusTotalConfigured: true } => configured,
            _ => LocalizationManager.Text("Settings_VirusTotalNoKey")
        };
        var geo = diagnostics.GeoIpEnabled
            ? (string.IsNullOrWhiteSpace(diagnostics.GeoIpSource) ? enabled : $"{enabled} ({diagnostics.GeoIpSource})")
            // Only a database that was set up and wouldn't load still names a source.
            : string.IsNullOrWhiteSpace(diagnostics.GeoIpSource) ? disabled : LocalizationManager.Text("Settings_GeoIpFailed");
        var apiKey = diagnostics.ApiKeyConfigured ? configured : notConfigured;

        return (vt, geo, apiKey);
    }

    private void PopulateIntegrationStatus(DiagnosticInfo? diagnostics)
    {
        var (vt, geo, apiKey) = FormatIntegrationStatus(diagnostics);
        VirusTotalStatusText.Text = vt;
        GeoIpStatusText.Text = geo;
        ApiKeyStatusText.Text = apiKey;
    }

    private void OnAutoPauseProcessesChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (ErrorText.Visibility != Visibility.Visible || AutoPauseConfig.InvalidNames(AutoPauseProcessesBox.Text).Count > 0)
            return;
        ErrorText.Visibility = Visibility.Collapsed;
        AutoPauseProcessesBox.ClearValue(BorderBrushProperty);
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        // A name that can't be a program used to vanish from the list on Save, and its game
        // started with the driver still loaded.
        if (_canEditAutoPause && AutoPauseConfig.InvalidNames(AutoPauseProcessesBox.Text) is [var invalid, ..])
        {
            ErrorText.Text = LocalizationManager.Format("Settings_AutoPauseBadName", invalid);
            ErrorText.Visibility = Visibility.Visible;
            Announce.Now(ErrorText);
            AutoPauseProcessesBox.SetResourceReference(BorderBrushProperty, "DangerBrush");
            AutoPauseProcessesBox.Focus();
            int at = AutoPauseProcessesBox.Text.IndexOf(invalid, StringComparison.Ordinal);
            if (at >= 0)
                AutoPauseProcessesBox.Select(at, invalid.Length);
            return;
        }
        ResultPreferences = ResultPreferences with
        {
            CloseToTray = CloseToTrayCheck.IsChecked == true,
            UseBitsPerSecond = BitsPerSecondRadio.IsChecked == true,
            SpeedWindowOpen = SpeedWindowCheck.IsChecked == true,
            // Left alone, it goes on following Windows.
            TextSizePercent = TextSizeCombo.SelectedItem is TextSizeChoice size && size.Percent != TextScale.Percent
                ? size.Percent
                : ResultPreferences.TextSizePercent
        };
        ResultStartMinimized = StartMinimizedCheck.IsChecked == true;
        if (_canEditAutoPause)
        {
            ResultAutoPauseConfig = new AutoPauseConfig
            {
                Enabled = AutoPauseEnabledCheck.IsChecked == true,
                Processes = AutoPauseConfig.ParseProcessList(AutoPauseProcessesBox.Text)
            };
        }
        ResultHistoryChange = PickedHistoryChange();
        ResultMeteredNetworks = PickedMeteredNetworks();
        DialogResult = true;
    }
}
