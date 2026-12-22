using System.Globalization;
using System.Windows;
using OpenNetLimit.Core;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI;

public partial class PowerWatchDialog : Window
{
    private readonly string _processName;
    private readonly RateDisplayUnit _rateUnit;
    private readonly long? _existingThresholdBytes;
    private readonly long _initialThresholdUnits;

    public TransferPowerWatchConfig? ResultConfig { get; private set; }

    public PowerWatchDialog(string processName, TransferPowerWatchConfig? existing = null)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 40);
        _processName = processName.Trim();
        _rateUnit = DisplayUnits.RateUnit;
        _existingThresholdBytes = existing?.ThresholdBytesPerSecond;
        ThresholdUnitText.Text = DisplayUnits.InputUnitLabel(_rateUnit);
        ProcessSubtitle.Text = LocalizationManager.Format("PowerWatch_DialogSubtitle", _processName);
        if (existing is not null)
            StartButton.Content = LocalizationManager.Text("Action_Save");

        EditorChoices.Fill(ActionCombo,
            (PowerWatchAction.Sleep, "PowerWatch_ActionSleep"),
            (PowerWatchAction.Hibernate, "PowerWatch_ActionHibernate"),
            (PowerWatchAction.Shutdown, "PowerWatch_ActionShutdown"));

        EditorChoices.Select(ActionCombo, existing?.Action ?? PowerWatchAction.Sleep);
        var unitBytes = DisplayUnits.InputUnitBytes(_rateUnit);
        long initialUnits = existing is not null
            ? Math.Max(1, RuleDraft.UnitsValue(existing.ThresholdBytesPerSecond, unitBytes))
            : (_rateUnit == RateDisplayUnit.BitsPerSecond
                ? TransferPowerWatchConfig.DefaultThresholdKilobits
                : TransferPowerWatchConfig.DefaultThresholdKbps);
        _initialThresholdUnits = initialUnits;
        int initialMinutes = existing is not null
            ? Math.Max(1, (int)Math.Round(existing.QuietDuration.TotalMinutes))
            : TransferPowerWatchConfig.DefaultQuietMinutes;

        ThresholdBox.Text = initialUnits.ToString(CultureInfo.InvariantCulture);
        QuietMinutesBox.Text = initialMinutes.ToString(CultureInfo.InvariantCulture);
        ThresholdBox.TextChanged += (_, _) => ErrorText.Visibility = Visibility.Collapsed;
        QuietMinutesBox.TextChanged += (_, _) => ErrorText.Visibility = Visibility.Collapsed;

        Loaded += (_, _) => ActionCombo.Focus();
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (!TryBuildConfig(out var config, out var errorKey, out var focusMinutes))
        {
            ShowError(LocalizationManager.Text(errorKey!));
            var offending = focusMinutes ? QuietMinutesBox : ThresholdBox;
            offending.Focus();
            offending.SelectAll();
            return;
        }

        ResultConfig = config;
        DialogResult = true;
    }

    internal bool TryBuildConfig(out TransferPowerWatchConfig? config, out string? errorKey, out bool focusMinutes)
    {
        config = null;
        focusMinutes = false;
        if (!long.TryParse(ThresholdBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var units))
        {
            errorKey = _rateUnit == RateDisplayUnit.BitsPerSecond
                ? "PowerWatch_BadThresholdBits"
                : "PowerWatch_BadThreshold";
            return false;
        }
        if (!int.TryParse(QuietMinutesBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            errorKey = "PowerWatch_BadMinutes";
            focusMinutes = true;
            return false;
        }
        bool keepingExistingThreshold = _existingThresholdBytes is not null && units == _initialThresholdUnits;
        if (!TransferPowerWatchConfig.TryValidate(keepingExistingThreshold ? 1 : units, minutes, _rateUnit, out errorKey))
        {
            focusMinutes = errorKey == "PowerWatch_BadMinutes";
            return false;
        }

        var action = EditorChoices.Selected(ActionCombo, PowerWatchAction.Sleep);
        long thresholdBytes = keepingExistingThreshold
            ? _existingThresholdBytes!.Value
            : units * DisplayUnits.InputUnitBytes(_rateUnit);
        config = new TransferPowerWatchConfig(
            _processName,
            action,
            thresholdBytes,
            TimeSpan.FromMinutes(minutes));
        return true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        Announce.Now(ErrorText);
    }
}
