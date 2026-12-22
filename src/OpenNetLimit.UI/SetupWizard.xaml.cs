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
        ApplyStepHighlight(StepOne, Pages.SelectedIndex == 0);
        ApplyStepHighlight(StepTwo, Pages.SelectedIndex == 1);
        ApplyStepHighlight(StepThree, Pages.SelectedIndex == 2);
    }

    private static void ApplyStepHighlight(Border step, bool active)
    {
        if (active)
            step.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        else
            step.Background = System.Windows.Media.Brushes.Transparent;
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
