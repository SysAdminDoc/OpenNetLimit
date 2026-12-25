using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DataBinding = System.Windows.Data.Binding;
using DataBindingMode = System.Windows.Data.BindingMode;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI;

public partial class SetupWizard : Window
{
    private static readonly string MarkerPath = UiPaths.SettingsFile("setup-complete");

    public static bool IsFirstRun => !File.Exists(MarkerPath);

    public SetupWizard()
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        WindowFit.Apply(this, WindowFit.WorkAreaUnderCursor(this));
        UpdateStepVisuals();
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (Pages.SelectedIndex < Pages.Items.Count - 1)
        {
            Pages.SelectedIndex++;
            BtnBack.IsEnabled = true;
            if (Pages.SelectedIndex == Pages.Items.Count - 1)
                ShowNextAs("Action_Finish");
            UpdateStepVisuals();
        }
        else
        {
            MarkComplete();
            DialogResult = true;
        }
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (Pages.SelectedIndex > 0)
        {
            Pages.SelectedIndex--;
            ShowNextAs("Action_Next");
            BtnBack.IsEnabled = Pages.SelectedIndex > 0;
            UpdateStepVisuals();
        }
    }

    /// <summary>
    /// Labels the Next button Next or Finish, and names it the same for screen readers. Both follow
    /// the language picked, the way the button's label from the XAML does.
    /// </summary>
    private void ShowNextAs(string key)
    {
        BtnNext.SetBinding(ContentControl.ContentProperty, Localized(key));
        BtnNext.SetBinding(AutomationProperties.NameProperty, Localized(key));
    }

    private static DataBinding Localized(string key) =>
        new($"[{key}]") { Source = LocalizationManager.Instance, Mode = DataBindingMode.OneWay };

    private void UpdateStepVisuals()
    {
        ShowStep(0, StepOne, StepOneNumber, StepOneCheck, StepOneLabel);
        ShowStep(1, StepTwo, StepTwoNumber, StepTwoCheck, StepTwoLabel);
        ShowStep(2, StepThree, StepThreeNumber, StepThreeCheck, StepThreeLabel);
        // Nothing is left to skip on the last page. A hidden button doesn't answer Escape, so Finish does.
        var last = Pages.SelectedIndex == Pages.Items.Count - 1;
        BtnSkip.Visibility = last ? Visibility.Hidden : Visibility.Visible;
        BtnNext.IsCancel = last;
    }

    /// <summary>The step you're on is filled in and outlined, the ones behind you have a check, and the rest are muted.</summary>
    private void ShowStep(int index, Border step, TextBlock number, TextBlock check, TextBlock label)
    {
        var active = Pages.SelectedIndex == index;
        var done = Pages.SelectedIndex > index;
        // The outline is what shows in a Windows contrast theme, where a tint is the same as the window.
        if (active)
        {
            step.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            step.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        }
        else
        {
            step.Background = System.Windows.Media.Brushes.Transparent;
            step.BorderBrush = System.Windows.Media.Brushes.Transparent;
        }
        number.Visibility = done ? Visibility.Collapsed : Visibility.Visible;
        check.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
        number.SetResourceReference(TextBlock.ForegroundProperty, active ? "AccentBrush" : "MutedTextBrush");
        label.SetResourceReference(TextBlock.ForegroundProperty, active || done ? "TextBrush" : "MutedTextBrush");
    }

    private void OnSkip(object sender, RoutedEventArgs e)
    {
        MarkComplete();
        DialogResult = true;
    }

    private static void MarkComplete()
    {
        try
        {
            var dir = Path.GetDirectoryName(MarkerPath);
            if (dir is not null)
                Directory.CreateDirectory(dir);
            File.WriteAllText(MarkerPath, DateTime.UtcNow.ToString("O"));
        }
        catch
        {
            // Best-effort
        }
    }
}
