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

    private const int RequirementsPage = 1;
    private ServiceFix _serviceFix;
    private bool _fixing;

    /// <summary>Reads how this PC stands on each need and shows it, with a button when the service can be fixed from here.</summary>
    internal async Task CheckAsync()
    {
        ShowLine(AdminMark, AdminState, SetupCheck.Admin(SetupCheck.IsAdministrator()));
        var install = ServiceStatusTracker.DetectInstallState();
        bool? running = install == ServiceInstallState.Installed ? await SetupCheck.IsServiceRunningAsync() : null;
        var service = SetupCheck.Service(install, running, SetupCheck.InstallScript is not null);
        ShowLine(ServiceMark, ServiceState, service);
        _serviceFix = service.Fix;
        ServiceFixButton.Visibility = service.Fix == ServiceFix.None ? Visibility.Collapsed : Visibility.Visible;
        var fixKey = service.Fix == ServiceFix.Install ? "Setup_InstallService" : "Action_StartService";
        ServiceFixButton.SetBinding(ContentControl.ContentProperty, Localized(fixKey));
        ServiceFixButton.SetBinding(AutomationProperties.NameProperty, Localized(fixKey));
        ServiceFixButton.IsEnabled = !_fixing;
    }

    private static void ShowLine(TextBlock mark, TextBlock state, CheckLine line)
    {
        state.Text = line.Text;
        (mark.Text, var brush) = line.Mark switch
        {
            CheckMark.Ok => ("\uE73E", "SuccessBrush"),
            CheckMark.Missing => ("\uE7BA", "WarningBrush"),
            _ => ("\uE9CE", "MutedTextBrush")
        };
        mark.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    /// <summary>Starts or installs the service as administrator, then looks again until it runs or 30 seconds pass.</summary>
    private async void OnFixService(object sender, RoutedEventArgs e)
    {
        var fix = _serviceFix;
        var startInfo = fix switch
        {
            ServiceFix.Start => ServiceStart.BuildStartInfo(),
            ServiceFix.Install when SetupCheck.InstallScript is { } script => SetupCheck.BuildInstallStartInfo(script),
            _ => null
        };
        if (startInfo is null)
            return;
        _fixing = true;
        ServiceFixButton.IsEnabled = false;
        ServiceState.Text = LocalizationManager.Text("Setup_CheckWorking");
        try
        {
            var exitCode = await ServiceStart.RunAsync(startInfo);
            if (exitCode is not null and not (0 or ServiceStart.AlreadyRunning))
            {
                _fixing = false;
                await CheckAsync();
                // sc.exe exits with the Windows error, which says why. The install script only says it failed.
                ServiceState.Text = fix == ServiceFix.Start
                    ? LocalizationManager.Format("ServiceStart_Failed", new System.ComponentModel.Win32Exception(exitCode.Value).Message)
                    : LocalizationManager.Format("Setup_FixFailed", exitCode);
                return;
            }
            for (var waited = 0; waited < 30 && exitCode is not null; waited++)
            {
                if (ServiceStatusTracker.DetectInstallState() == ServiceInstallState.Installed
                    && await SetupCheck.IsServiceRunningAsync() == true)
                    break;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _fixing = false;
            await CheckAsync();
            ServiceState.Text = LocalizationManager.Format("Setup_FixFailed", ex.Message);
            return;
        }
        _fixing = false;
        await CheckAsync();
    }

    private void UpdateStepVisuals()
    {
        if (Pages.SelectedIndex == RequirementsPage)
            _ = CheckAsync();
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
