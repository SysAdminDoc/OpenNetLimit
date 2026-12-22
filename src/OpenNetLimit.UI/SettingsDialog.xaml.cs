using System.Windows;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI;

public partial class SettingsDialog : Window
{
    public UiPreferencesData ResultPreferences { get; private set; }
    public bool ResultStartMinimized { get; private set; }
    public AutoPauseConfig? ResultAutoPauseConfig { get; private set; }
    private readonly bool _canEditAutoPause;

    public SettingsDialog(
        UiPreferencesData preferences,
        bool startMinimized,
        DiagnosticInfo? diagnostics,
        AutoPauseConfig? autoPauseConfig = null,
        bool canEditAutoPause = false)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 40);

        ResultPreferences = preferences;
        ResultStartMinimized = startMinimized;
        _canEditAutoPause = canEditAutoPause;

        BytesPerSecondRadio.IsChecked = !preferences.UseBitsPerSecond;
        BitsPerSecondRadio.IsChecked = preferences.UseBitsPerSecond;
        CloseToTrayCheck.IsChecked = preferences.CloseToTray;
        StartMinimizedCheck.IsChecked = startMinimized;

        var autoPause = autoPauseConfig ?? new AutoPauseConfig();
        AutoPauseEnabledCheck.IsChecked = autoPause.Enabled;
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

        PopulateIntegrationStatus(diagnostics);
    }

    internal static (string VirusTotal, string GeoIp, string ApiKey, string Retention) FormatIntegrationStatus(
        DiagnosticInfo? diagnostics)
    {
        if (diagnostics is null)
        {
            var unavailable = LocalizationManager.Text("Settings_StatusUnavailable");
            return (unavailable, unavailable, unavailable, unavailable);
        }

        var configured = LocalizationManager.Text("Settings_StatusConfigured");
        var notConfigured = LocalizationManager.Text("Settings_StatusNotConfigured");
        var enabled = LocalizationManager.Text("Settings_StatusEnabled");
        var disabled = LocalizationManager.Text("Settings_StatusDisabled");

        var vt = diagnostics.VirusTotalConfigured ? configured : notConfigured;
        var geo = diagnostics.GeoIpEnabled
            ? (string.IsNullOrWhiteSpace(diagnostics.GeoIpSource) ? enabled : $"{enabled} ({diagnostics.GeoIpSource})")
            : disabled;
        var apiKey = diagnostics.ApiKeyConfigured ? configured : notConfigured;
        var retention = diagnostics.StatsRetentionDays > 0
            ? LocalizationManager.Format("Settings_RetentionDays", diagnostics.StatsRetentionDays)
            : LocalizationManager.Text("Settings_StatusUnavailable");

        return (vt, geo, apiKey, retention);
    }

    private void PopulateIntegrationStatus(DiagnosticInfo? diagnostics)
    {
        var (vt, geo, apiKey, retention) = FormatIntegrationStatus(diagnostics);
        VirusTotalStatusText.Text = vt;
        GeoIpStatusText.Text = geo;
        ApiKeyStatusText.Text = apiKey;
        RetentionStatusText.Text = retention;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ResultPreferences = ResultPreferences with
        {
            CloseToTray = CloseToTrayCheck.IsChecked == true,
            UseBitsPerSecond = BitsPerSecondRadio.IsChecked == true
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
        DialogResult = true;
    }
}
