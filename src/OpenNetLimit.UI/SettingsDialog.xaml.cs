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

    /// <summary>The theme picked, which takes effect on Save.</summary>
    public AppTheme ResultTheme { get; private set; } = ThemeManager.CurrentTheme;

    /// <summary>The language picked, which takes effect on Save.</summary>
    public string ResultCultureCode { get; private set; } = LocalizationManager.CurrentCultureCode;

    /// <summary>Whether to check for new versions from now on, or null when that's as it was or can't be changed here.</summary>
    public bool? ResultUpdatesEnabled { get; private set; }

    /// <summary>Whether the REST API is to be on from now on, or null when that's as it was or can't be changed here.</summary>
    public bool? ResultRestApiOn { get; private set; }

    private static readonly int[] HourlyChoices = [30, 60, 90, 180, 365];
    private static readonly int[] DailyChoices = [90, 180, 365, 730, HistoryRetention.Keep];

    private readonly bool _canEditAutoPause;
    private readonly HistoryRetention? _editedHistory;
    private readonly MeteredNetworks? _editedMetered;
    private readonly NetworkState? _network;
    private readonly Func<string, Task<string?>>? _backUp;
    private readonly bool _updatesEnabled;

    /// <summary>Whether the service said its REST API is on, or null when it didn't say.</summary>
    private readonly bool? _restApiOn;
    private readonly bool _canChangeUpdates;

    /// <param name="meteredNetworks">The networks set as metered, or null when the service doesn't say.</param>
    /// <param name="backUp">Saves the setup to a file and gives null, or why it couldn't. Null without the service.</param>
    /// <param name="canChangeUpdates">False when the organization's policy decides whether new versions are checked for.</param>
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
        bool canRestore = false,
        bool updatesEnabled = false,
        bool canChangeUpdates = false,
        bool canChangeRestApi = false)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 40);

        ResultPreferences = preferences;
        ResultStartMinimized = startMinimized;
        _canEditAutoPause = canEditAutoPause;

        ThemeCombo.ItemsSource = new[] { new ThemeChoice(AppTheme.Dark), new ThemeChoice(AppTheme.Light) };
        ThemeCombo.SelectedItem = new ThemeChoice(ThemeManager.CurrentTheme);
        LanguageCombo.ItemsSource = LocalizationManager.SupportedCultureCodes.Select(code => new LanguageChoice(code)).ToList();
        LanguageCombo.SelectedItem = new LanguageChoice(LocalizationManager.CurrentCultureCode);

        _updatesEnabled = updatesEnabled;
        _canChangeUpdates = canChangeUpdates;
        UpdatesCheck.IsChecked = updatesEnabled;
        UpdatesCheck.IsEnabled = canChangeUpdates;
        if (!canChangeUpdates)
            UpdatesCheck.ToolTip = UpdatesHintText.Text = LocalizationManager.Text("Settings_UpdatesManaged");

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
        AddMeteredButton.IsEnabled = _editedMetered is not null && NetworkPicker.Choices(_network).Length > 0;
        AddMeteredButton.ToolTip = AddMeteredButton.IsEnabled
            ? LocalizationManager.JoinList(NetworkPicker.Choices(_network))
            : LocalizationManager.Text(_editedMetered is null ? "Settings_AutoPauseReadOnly" : "RuleEditor_AddNetworkDisabledHint");
        if (_editedMetered is null)
            MeteredHintText.Text = LocalizationManager.Text("Settings_AutoPauseReadOnly");

        _backUp = backUp;
        BackupButton.IsEnabled = backUp is not null;
        BackupButton.ToolTip = backUp is null ? LocalizationManager.Text("Rules_NoService") : null;
        RestoreButton.IsEnabled = canRestore;
        RestoreButton.ToolTip = canRestore ? null : LocalizationManager.Text("Settings_AutoPauseReadOnly");

        PopulateIntegrationStatus(diagnostics);

        // A service too old to say has no switch to set.
        _restApiOn = diagnostics?.RestApiOn;
        RestApiCheck.IsChecked = _restApiOn == true;
        RestApiCheck.IsEnabled = canChangeRestApi && _restApiOn is not null && diagnostics is { RestApiOffByEnvironment: false };
        if (diagnostics is { RestApiOffByEnvironment: true })
            RestApiHintText.Text = LocalizationManager.Text("Settings_RestApiOffByEnvironment");
        else if (!canChangeRestApi)
            RestApiCheck.ToolTip = LocalizationManager.Text("Settings_AutoPauseReadOnly");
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

    /// <summary>Adds the network the PC's traffic goes out on, as the service last read it, to the list.</summary>
    private void OnAddMetered(object sender, RoutedEventArgs e) => NetworkPicker.Add(AddMeteredButton, _network, MeteredNetworksBox);

    internal MeteredNetworks? PickedMeteredNetworks()
    {
        var typed = new MeteredNetworks { Names = [.. RuleDraft.NetworkLines(MeteredNetworksBox.Text)] };
        return _editedMetered is null || typed.Names.SequenceEqual(_editedMetered.Names) ? null : typed;
    }

    internal sealed record TextSizeChoice(int Percent)
    {
        public override string ToString() => $"{Percent}%";
    }

    internal sealed record ThemeChoice(AppTheme Theme)
    {
        public override string ToString() => LocalizationManager.Text(Theme == AppTheme.Dark ? "Theme_Dark" : "Theme_Light");
    }

    /// <summary>A language, named in itself so anyone can find their own.</summary>
    internal sealed record LanguageChoice(string Code)
    {
        public override string ToString() => LocalizationManager.LanguageName(Code);
    }

    // The section cards, in the order the list names them.
    private FrameworkElement[] Sections =>
    [
        DisplaySection, BehaviorSection, UpdatesSection, AutoPauseSection,
        MeteredSection, HistorySection, BackupSection, IntegrationsSection
    ];

    // Whether scrolling moves the pick in the list. A pick scrolls the cards, and the last ones
    // can't reach the top, so that scroll mustn't move the pick back.
    private bool _pickFollowsScroll;
    private bool _pickingFromScroll;

    private void OnSectionPicked(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_pickingFromScroll || SectionList.SelectedIndex is not (>= 0 and var index) || !IsLoaded)
            return;
        _pickFollowsScroll = false;
        var top = Sections[index].TransformToVisual(SectionScroll).Transform(new System.Windows.Point()).Y;
        SectionScroll.ScrollToVerticalOffset(SectionScroll.VerticalOffset + top - 16);
    }

    private void OnSectionsScrolledByHand(object sender, RoutedEventArgs e) => _pickFollowsScroll = true;

    private void OnSectionsScrolled(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (!_pickFollowsScroll || e.VerticalChange == 0)
            return;
        var sections = Sections;
        int shown = 0;
        if (SectionScroll.VerticalOffset >= SectionScroll.ScrollableHeight - 1)
            shown = sections.Length - 1;
        else
        {
            for (int i = 0; i < sections.Length; i++)
            {
                if (sections[i].TransformToVisual(SectionScroll).Transform(new System.Windows.Point()).Y <= 24)
                    shown = i;
            }
        }
        _pickingFromScroll = true;
        SectionList.SelectedIndex = shown;
        _pickingFromScroll = false;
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
        if (TakeResults())
            DialogResult = true;
    }

    /// <summary>Reads what's picked into the results, or shows what's wrong and gives false.</summary>
    internal bool TakeResults()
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
            return false;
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
        if (ThemeCombo.SelectedItem is ThemeChoice theme)
            ResultTheme = theme.Theme;
        if (LanguageCombo.SelectedItem is LanguageChoice language)
            ResultCultureCode = language.Code;
        ResultUpdatesEnabled = _canChangeUpdates && UpdatesCheck.IsChecked == true != _updatesEnabled
            ? UpdatesCheck.IsChecked == true
            : null;
        ResultRestApiOn = RestApiCheck.IsEnabled && _restApiOn is { } wasOn && RestApiCheck.IsChecked == true != wasOn
            ? RestApiCheck.IsChecked == true
            : null;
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
        return true;
    }
}
