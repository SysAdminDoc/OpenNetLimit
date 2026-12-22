using System.Windows;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI;

/// <summary>
/// Asks before the app closes while it's in the middle of something. Its buttons say what they do,
/// and Enter goes to the one that loses nothing.
/// </summary>
public partial class ChoiceDialog : Window
{
    private ChoiceDialog(string questionKey, string messageKey, bool canHide)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        QuestionText.Text = LocalizationManager.Text(questionKey);
        MessageText.Text = LocalizationManager.Text(messageKey);
        TrayButton.Visibility = canHide ? Visibility.Visible : Visibility.Collapsed;
        var safest = canHide ? TrayButton : CancelButton;
        safest.IsDefault = true;
        Loaded += (_, _) => safest.Focus();
    }

    public WindowCloseAction Choice { get; private set; } = WindowCloseAction.Cancel;

    /// <summary>The window is closing while Ask mode is on.</summary>
    public static ChoiceDialog ForAskMode() => new("Ask_CloseWarningTitle", "Ask_CloseWarningMessage", canHide: true);

    /// <summary>Exit was picked in the tray menu, where hiding to the tray is no answer.</summary>
    public static ChoiceDialog ForAskModeFromTray() => new("Ask_CloseWarningTitle", "Ask_CloseWarningMessage", canHide: false);

    /// <summary>The window is closing while a transfer is being watched.</summary>
    public static ChoiceDialog ForPowerWatch() => new("PowerWatch_CloseWarningTitle", "PowerWatch_CloseWarningMessage", canHide: true);

    public static ChoiceDialog ForPowerWatchFromTray() => new("PowerWatch_CloseWarningTitle", "PowerWatch_CloseWarningMessage", canHide: false);

    /// <summary>Shows it over the owner, or in the middle of the screen while the owner is in the tray.</summary>
    public WindowCloseAction Ask(Window owner)
    {
        if (owner.IsVisible)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
        ShowDialog();
        return Choice;
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close(WindowCloseAction.Close);

    private void OnHideToTray(object sender, RoutedEventArgs e) => Close(WindowCloseAction.HideToTray);

    private void Close(WindowCloseAction choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}
