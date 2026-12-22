using System.Globalization;
using System.Windows;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI;

public partial class PowerWatchDialog : Window
{
    private readonly string _processName;

    public TransferPowerWatchConfig? ResultConfig { get; private set; }

    public PowerWatchDialog(string processName, TransferPowerWatchConfig? existing = null)
    {
        InitializeComponent();
        MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 40);
        _processName = processName.Trim();
        ProcessSubtitle.Text = LocalizationManager.Format("PowerWatch_DialogSubtitle", _processName);
        if (existing is not null)
            StartButton.Content = LocalizationManager.Text("Action_Save");

        EditorChoices.Fill(ActionCombo,
            (PowerWatchAction.Sleep, "PowerWatch_ActionSleep"),
            (PowerWatchAction.Hibernate, "PowerWatch_ActionHibernate"),
            (PowerWatchAction.Shutdown, "PowerWatch_ActionShutdown"));

        EditorChoices.Select(ActionCombo, existing?.Action ?? PowerWatchAction.Sleep);
        long initialKbps = existing is not null
            ? Math.Max(1, existing.ThresholdBytesPerSecond / RuleDraft.BytesPerKilobyte)
            : TransferPowerWatchConfig.DefaultThresholdKbps;
        int initialMinutes = existing is not null
            ? Math.Max(1, (int)Math.Round(existing.QuietDuration.TotalMinutes))
            : TransferPowerWatchConfig.DefaultQuietMinutes;

        ThresholdBox.Text = initialKbps.ToString(CultureInfo.InvariantCulture);
        QuietMinutesBox.Text = initialMinutes.ToString(CultureInfo.InvariantCulture);
        ThresholdBox.TextChanged += (_, _) => ErrorText.Visibility = Visibility.Collapsed;
        QuietMinutesBox.TextChanged += (_, _) => ErrorText.Visibility = Visibility.Collapsed;

        Loaded += (_, _) => ActionCombo.Focus();
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (!long.TryParse(ThresholdBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var kbps))
        {
            ShowError(LocalizationManager.Text("PowerWatch_BadThreshold"));
            ThresholdBox.Focus();
            ThresholdBox.SelectAll();
            return;
        }
        if (!int.TryParse(QuietMinutesBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            ShowError(LocalizationManager.Text("PowerWatch_BadMinutes"));
            QuietMinutesBox.Focus();
            QuietMinutesBox.SelectAll();
            return;
        }
        if (!TransferPowerWatchConfig.TryValidate(kbps, minutes, out var errorKey))
        {
            ShowError(LocalizationManager.Text(errorKey!));
            var offending = errorKey == "PowerWatch_BadMinutes" ? QuietMinutesBox : ThresholdBox;
            offending.Focus();
            offending.SelectAll();
            return;
        }

        var action = EditorChoices.Selected(ActionCombo, PowerWatchAction.Sleep);
        ResultConfig = new TransferPowerWatchConfig(
            _processName,
            action,
            kbps * RuleDraft.BytesPerKilobyte,
            TimeSpan.FromMinutes(minutes));
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
