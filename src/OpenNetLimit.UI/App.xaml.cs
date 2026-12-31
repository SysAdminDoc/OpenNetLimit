using System.Diagnostics;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI;

public partial class App : System.Windows.Application
{
    private SingleInstance? _singleInstance;

    /// <summary>The main window is up. An error before that is a failed start, not one to carry on from.</summary>
    private bool _started;

    /// <summary>A launch as administrator asked this window, which isn't elevated, to close.</summary>
    private bool _exitRequested;

    /// <summary>The last exception written to the crash log, so the same one isn't written twice.</summary>
    private Exception? _lastLogged;

    /// <summary>Errors already shown, so one that repeats (on every poll, say) is shown once.</summary>
    private readonly HashSet<string> _shownErrors = [];

    private void OnStartup(object sender, StartupEventArgs e)
    {
        HookExceptionHandlers();

        // Setup runs this as the user who started it, so the entry goes into their registry and not
        // the one of the account it runs elevated as.
        if (e.Args.Any(arg => arg.Equals(StartupRegistration.RegisterOption, StringComparison.OrdinalIgnoreCase)))
        {
            Shutdown(StartupRegistration.SetEnabled(true) ? 0 : 1);
            return;
        }

        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) =>
            {
                if (s is Window w)
                {
                    LocalizationManager.ApplyFlowDirection(w);
                    ThemeManager.ApplyWindowTitleBar(w);
                }
            }));

        LocalizationManager.CultureChanged += ApplyFlowDirectionToOpenWindows;
        ThemeManager.FollowHighContrast();

        if (!MarketingCapture.IsEnabled && !TryAcquireSingleInstance())
        {
            Shutdown(0);
            return;
        }

        if (MarketingCapture.IsEnabled)
            System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        else if (SettingsCarry.FromArguments(e.Args) is { } carry)
        {
            // Restarted as administrator: before any setting is read.
            carry.CopyInto(UiPaths.SettingsDirectory);
            if (carry.OtherUser(WindowsIdentity.GetCurrent().User) is { } user)
                StartupRegistration.UseRunKeyOf(user);
        }

        LocalizationManager.ApplySavedCulture();
        if (MarketingCapture.IsEnabled)
        {
            DisplayUnits.SetUseBitsPerSecond(false);
            ThemeManager.ApplyTheme(MarketingCapture.IsLightTheme ? AppTheme.Light : AppTheme.Dark);
        }
        else
        {
            var preferences = UiPreferences.Load();
            DisplayUnits.SetUseBitsPerSecond(preferences.UseBitsPerSecond);
            TextScale.Set(TextScale.For(preferences));
            ThemeManager.ApplySavedTheme();
        }

        if (MarketingCapture.IsEnabled)
        {
            switch (MarketingCapture.BaseView)
            {
                case "setup":
                    new SetupWizard().Show();
                    return;
                case "limit":
                    // The name as the app list shows it, which is what the live dialog gets.
                    new SetLimitDialog { ProcessName = "steam" }.Show();
                    return;
                case "settings":
                    new SettingsDialog(
                        new UiPreferencesData { CloseToTray = true, UseBitsPerSecond = false },
                        startMinimized: true,
                        diagnostics: MarketingFixtures.DiagnosticsFixture,
                        autoPauseConfig: MarketingFixtures.AutoPauseFixture,
                        canEditAutoPause: true,
                        history: MarketingFixtures.HistoryRetentionFixture,
                        canEditHistory: true,
                        meteredNetworks: MarketingFixtures.MeteredNetworksFixture,
                        canEditMetered: true,
                        backUp: _ => Task.FromResult<string?>(null),
                        canRestore: true).Show();
                    return;
                case "rule-editor":
                    new RuleEditorDialog(
                        MarketingFixtures.SampleRuleFixture,
                        _ => Task.FromResult<string?>(null),
                        MarketingFixtures.NetworkStateFixture,
                        ["Default", "Gaming", "Work"]).Show();
                    return;
                case "alert-editor":
                    new AlertEditorDialog(
                        MarketingFixtures.SampleAlertFixture,
                        _ => Task.FromResult<string?>(null)).Show();
                    return;
                case "power-watch":
                    new PowerWatchDialog("steam", MarketingFixtures.SamplePowerWatchFixture).Show();
                    return;
                case "ask-prompt":
                {
                    var vm = new MainViewModel();
                    vm.AskMode.ApplyMarketingFixture(MarketingFixtures.SampleAskPrompts);
                    var promptWindow = new AskPromptWindow(vm)
                    {
                        WindowStartupLocation = WindowStartupLocation.CenterScreen,
                        Topmost = false
                    };
                    promptWindow.Closed += (_, _) => vm.Dispose();
                    promptWindow.Show();
                    return;
                }
            }
        }

        bool startMinimized = !MarketingCapture.IsEnabled && UiPreferences.HasMinimizedArg(e.Args);

        var powerWatch = PowerWatchHandOver.FromArguments(e.Args);

        if (!MarketingCapture.IsEnabled && OpensWizard(SetupWizard.IsFirstRun, startMinimized, powerWatch))
        {
            // The wizard is the only window while it's open. Under the default
            // OnLastWindowClose mode, closing it (Finish, Skip or X) shut the app down
            // before the main window ever appeared.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var wizard = new SetupWizard();
            wizard.ShowDialog();
            // A launch as administrator took over while the wizard was open, which closed it.
            if (_exitRequested)
                return;
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        if (powerWatch is not null)
            mainWindow.TakeOverPowerWatch(powerWatch);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        if (!startMinimized)
            mainWindow.Show();
        mainWindow.ReopenSpeedWindow();
        _started = true;
    }

    /// <summary>
    /// Whether the setup wizard comes first. Not with a power watch to take over: restarting as
    /// another administrator is a first run for that account, and the watch would stand still, with
    /// the old window already gone, until someone closed the wizard. It opens next time instead.
    /// </summary>
    internal static bool OpensWizard(bool isFirstRun, bool startMinimized, PowerWatchHandOver? powerWatch) =>
        isFirstRun && !startMinimized && powerWatch is null;

    private void HookExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex && !ReferenceEquals(ex, _lastLogged))
                CrashLog.Write("Unhandled UI exception", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashLog.Write("Unobserved UI task exception", args.Exception);
            args.SetObserved();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _lastLogged = e.Exception;
        var logPath = CrashLog.Write("Unhandled UI dispatcher exception", e.Exception);
        if (MarketingCapture.IsEnabled)
            return;

        ShowError(e.Exception, logPath, _started ? "Crash_Message" : "Crash_Startup");
        // Before the main window is up there's nothing to carry on with, and a process with no
        // window would keep holding the single-instance mutex, so every later launch would only
        // signal it. Letting the error end the process frees it.
        e.Handled = _started;
    }

    private void ShowError(Exception exception, string? logPath, string messageKey)
    {
        if (!_shownErrors.Add(exception.GetType().FullName + ": " + exception.Message))
            return;
        var text = LocalizationManager.Format(messageKey, exception.Message);
        if (logPath is not null)
            text += Environment.NewLine + Environment.NewLine + LocalizationManager.Format("Crash_Details", logPath);
        try
        {
            System.Windows.MessageBox.Show(text, "OpenNetLimit", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (InvalidOperationException ex)
        {
            // The dispatcher is shutting down and can't show a window any more.
            Trace.TraceError($"Couldn't show the error: {ex.Message}");
        }
    }

    private bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstance = SingleInstance.TryAcquire(
                IsElevated(),
                activate: () => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ActivateFromTray()),
                exit: () => Dispatcher.BeginInvoke(() =>
                {
                    _exitRequested = true;
                    (MainWindow as MainWindow)?.RequestForceClose();
                    Shutdown();
                }));
            return _singleInstance is not null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or WaitHandleCannotBeOpenedException)
        {
            Trace.TraceWarning($"Single-instance guard unavailable: {ex.Message}");
            return true;
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel)
            (MainWindow as MainWindow)?.RequestForceClose();
    }

    private void ApplyFlowDirectionToOpenWindows()
    {
        var flow = LocalizationManager.CurrentFlowDirection;
        var appliedCulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture;
        if (Dispatcher.CheckAccess())
        {
            foreach (Window window in Windows)
                window.FlowDirection = flow;
        }
        else
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (appliedCulture is not null)
                    Thread.CurrentThread.CurrentUICulture = appliedCulture;
                foreach (Window window in Windows)
                    window.FlowDirection = flow;
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LocalizationManager.CultureChanged -= ApplyFlowDirectionToOpenWindows;
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }
}
