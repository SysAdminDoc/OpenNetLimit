using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Forms = System.Windows.Forms;

namespace OpenNetLimit.UI;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ContextMenuStrip? _trayMenu;
    private System.Drawing.Icon? _trayIconImage;
    private Forms.ToolStripMenuItem? _showTrayItem;
    private Forms.ToolStripMenuItem? _exitTrayItem;
    private Forms.ToolStripMenuItem? _pauseTrayItem;
    private Forms.ToolStripMenuItem? _stayPausedTrayItem;
    private Forms.ToolStripMenuItem? _profilesTrayItem;
    private Forms.ToolStripMenuItem? _closeToTrayItem;
    private Forms.ToolStripMenuItem? _startMinimizedItem;
    private Forms.ToolStripMenuItem? _speedWindowItem;
    private SpeedWindow? _speedWindow;
    private bool _forceClose;
    private bool _confirmingTrayExit;
    private bool _syncingProfileCombo;
    private bool _openingSettings;

    public MainWindow()
    {
        ApplyFlowDirection();
        InitializeComponent();
        // Captures keep the designed size so screenshots match from PC to PC.
        if (!MarketingCapture.IsEnabled)
            WindowFit.Apply(this, WindowFit.WorkAreaUnderCursor(this));
        DataContext = _viewModel;
        if (MarketingCapture.IsEnabled)
        {
            if (MarketingCapture.BaseView == "history")
                HistoryTab.IsSelected = true;
            else if (MarketingCapture.BaseView == "rules")
                RulesTab.IsSelected = true;
            else if (MarketingCapture.BaseView == "connection-log")
                ConnectionLogTab.IsSelected = true;
        }
        _viewModel.BandwidthAlertRaised += OnBandwidthAlertRaised;
        _viewModel.TrayNoticeRaised += OnTrayNotice;
        _viewModel.EngineStateChanged += UpdateTrayPauseState;
        _viewModel.ProfilesChanged += OnProfilesChanged;
        _viewModel.AskPromptsArrived += OnAskPromptsArrived;
        _viewModel.PowerWatchRestoreRequested += OnPowerWatchRestoreRequested;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.ServiceConnected += ReloadOpenTab;
        _viewModel.RulesViewModel.PropertyChanged += OnRulesPropertyChanged;
        ShowUsedRuleColumns();
        LocalizationManager.CultureChanged += OnCultureChanged;
        DisplayUnits.UnitChanged += OnDisplayUnitChanged;
        UpdateLimitColumnHeader();
        if (!MarketingCapture.IsEnabled)
            InitializeTrayIcon();
        StateChanged += OnStateChanged;
        // The Rules tab's publisher check is for someone looking at it, not a window in the tray.
        IsVisibleChanged += (_, _) => _viewModel.IsRulesTabActive = IsVisible && RulesTab.IsSelected;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    // Issue #8: on a short window the chart steps aside so the app list keeps room for its rows.
    private void OnRealtimeSizeChanged(object sender, System.Windows.SizeChangedEventArgs e)
    {
        if (!e.HeightChanged)
            return;
        bool showChart = WindowFit.ShowsChart(e.NewSize.Height);
        ChartCard.Visibility = showChart ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        ChartRow.Height = showChart
            ? new System.Windows.GridLength(1, System.Windows.GridUnitType.Star)
            : new System.Windows.GridLength(0);
        AppListRow.MinHeight = showChart ? WindowFit.AppListMinHeight : 0;
    }

    private void OnPageSizeChanged(object sender, System.Windows.SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < WindowFit.PageMinWidth;
        bool low = e.NewSize.Height < WindowFit.PageMinHeight;
        PageScroll.HorizontalScrollBarVisibility = narrow ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled;
        PageScroll.VerticalScrollBarVisibility = low ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled;
        Page.Width = narrow ? WindowFit.PageMinWidth : double.NaN;
        Page.Height = low ? WindowFit.PageMinHeight : double.NaN;
    }

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip { ShowItemToolTips = true };
        _trayMenu = menu;
        _showTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_Show"), null, (_, _) => RestoreFromTray());
        menu.Items.Add(_showTrayItem);
        _speedWindowItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_SpeedWindow"), null,
            (_, _) => ShowSpeedWindow(_speedWindow is null));
        menu.Items.Add(_speedWindowItem);
        menu.Items.Add("-");
        _pauseTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_Pause"), null, async (_, _) =>
        {
            if (_viewModel.IsPaused)
                await _viewModel.ResumeAsync();
            else
                await _viewModel.PauseAsync(stayPaused: false);
        });
        menu.Items.Add(_pauseTrayItem);
        _stayPausedTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_StayPaused"), null,
            async (_, _) => await _viewModel.PauseAsync(!_viewModel.StayPaused));
        menu.Items.Add(_stayPausedTrayItem);
        _profilesTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_Profile"));
        menu.Items.Add(_profilesTrayItem);
        menu.Items.Add("-");
        _closeToTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_CloseToTray"), null, (_, _) =>
        {
            var current = UiPreferences.Load();
            UiPreferences.Save(current with { CloseToTray = !current.CloseToTray });
            UpdateTrayPreferenceItems();
        });
        menu.Items.Add(_closeToTrayItem);
        _startMinimizedItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_StartMinimized"), null, (_, _) =>
        {
            if (!StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled()))
            {
                _trayIcon?.ShowBalloonTip(4000, LocalizationManager.Text("Settings_Title"),
                    LocalizationManager.Text("Settings_StartupWriteFailed"), Forms.ToolTipIcon.Warning);
            }
            UpdateTrayPreferenceItems();
        });
        menu.Items.Add(_startMinimizedItem);
        menu.Items.Add("-");
        // Connection and admin state aren't observable, so the items are brought up to date as the menu opens.
        menu.Opening += (_, _) =>
        {
            UpdateTrayPauseState();
            UpdateTrayProfileMenu();
            UpdateTrayPreferenceItems();
        };
        _exitTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_Exit"), null, (_, _) =>
        {
            if (_confirmingTrayExit)
                return;
            _confirmingTrayExit = true;
            try
            {
                if (!UiPreferences.ShouldProceedWithTrayExit(_viewModel.AskModeEnabled, ConfirmAskModeTrayExit))
                    return;
                if (_viewModel.HasPowerWatch && ChoiceDialog.ForPowerWatchFromTray().Ask(this) != WindowCloseAction.Close)
                    return;
            }
            finally
            {
                _confirmingTrayExit = false;
            }
            _forceClose = true;
            DisposeTrayResources();
            System.Windows.Application.Current?.Shutdown();
        });
        menu.Items.Add(_exitTrayItem);

        var executablePath = Environment.ProcessPath;
        _trayIconImage = executablePath is not null
            ? System.Drawing.Icon.ExtractAssociatedIcon(executablePath)
            : null;

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "OpenNetLimit",
            Icon = _trayIconImage ?? SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        UpdateTrayPauseState();
        UpdateTrayProfileMenu();
        UpdateTrayPreferenceItems();
    }

    private void OnProfilesChanged()
    {
        if (!Dispatcher.CheckAccess())
            return;
        _syncingProfileCombo = true;
        try
        {
            ProfileCombo.SelectedItem = _viewModel.SelectedProfileChoice;
        }
        finally
        {
            _syncingProfileCombo = false;
        }
        UpdateTrayProfileMenu();
    }

    private void UpdateTrayProfileMenu()
    {
        if (_profilesTrayItem is null)
            return;

        _profilesTrayItem.Text = LocalizationManager.Text("Tray_Profile");
        var previousItems = new Forms.ToolStripItem[_profilesTrayItem.DropDownItems.Count];
        _profilesTrayItem.DropDownItems.CopyTo(previousItems, 0);
        _profilesTrayItem.DropDownItems.Clear();
        foreach (var oldItem in previousItems)
            oldItem.Dispose();
        bool canManage = _viewModel.CanManageProfiles;
        var hint = _viewModel.ProfileHint;
        foreach (var profile in _viewModel.ProfileChoices)
        {
            var profileName = profile;
            var text = profileName == ProfileText.Automatic
                ? ProfileText.AutomaticName(_viewModel.ActiveProfile)
                : ProfileText.NameOf(profileName);
            var item = new Forms.ToolStripMenuItem(text.Replace("&", "&&", StringComparison.Ordinal))
            {
                Checked = string.Equals(profileName, _viewModel.SelectedProfileChoice, StringComparison.OrdinalIgnoreCase),
                Enabled = canManage,
                ToolTipText = hint
            };
            item.Click += async (_, _) =>
            {
                var err = await _viewModel.SwitchProfileAsync(profileName);
                if (err is not null)
                {
                    _trayIcon?.ShowBalloonTip(4000, LocalizationManager.Text("Profile_SwitchTitle"), err, Forms.ToolTipIcon.Warning);
                }
            };
            _profilesTrayItem.DropDownItems.Add(item);
        }
    }

    private void UpdateTrayPreferenceItems()
    {
        if (_closeToTrayItem is not null)
        {
            _closeToTrayItem.Text = LocalizationManager.Text("Tray_CloseToTray");
            _closeToTrayItem.Checked = UiPreferences.Load().CloseToTray;
        }
        if (_startMinimizedItem is not null)
        {
            _startMinimizedItem.Text = LocalizationManager.Text("Tray_StartMinimized");
            _startMinimizedItem.Checked = StartupRegistration.IsEnabled();
        }
        if (_speedWindowItem is not null)
        {
            _speedWindowItem.Text = LocalizationManager.Text("Tray_SpeedWindow");
            _speedWindowItem.Checked = _speedWindow is not null;
        }
    }

    /// <summary>Opens the speed window when it was open as the app last closed.</summary>
    internal void ReopenSpeedWindow()
    {
        if (UiPreferences.Load().SpeedWindowOpen)
            OpenSpeedWindow();
    }

    /// <summary>Opens or closes the small window with the speeds, and remembers which for the next start.</summary>
    private void ShowSpeedWindow(bool open)
    {
        UiPreferences.Save(UiPreferences.Load() with { SpeedWindowOpen = open });
        if (open)
            OpenSpeedWindow();
        else
            _speedWindow?.Close();
        UpdateTrayPreferenceItems();
    }

    private void OpenSpeedWindow()
    {
        if (_speedWindow is not null || MarketingCapture.IsEnabled)
            return;
        _speedWindow = new SpeedWindow(_viewModel);
        _speedWindow.Closed += (_, _) =>
        {
            _speedWindow = null;
            UpdateTrayPreferenceItems();
        };
        // It doesn't take the keyboard from the program in front, here or as the speeds change.
        _speedWindow.Show();
    }

    private void UpdateTrayPauseState()
    {
        if (_trayIcon is null || _pauseTrayItem is null || _stayPausedTrayItem is null)
            return;

        var paused = _viewModel.IsPaused;
        var canControl = _viewModel.CanControlEngine;
        var hint = _viewModel.IsAdmin ? null : LocalizationManager.Text("Menu_AdminRequired");

        _pauseTrayItem.Text = LocalizationManager.Text(paused ? "Tray_Resume" : "Tray_Pause");
        _pauseTrayItem.Enabled = canControl;
        _pauseTrayItem.ToolTipText = hint;
        _stayPausedTrayItem.Text = LocalizationManager.Text("Tray_StayPaused");
        _stayPausedTrayItem.Checked = _viewModel.StayPaused;
        _stayPausedTrayItem.Enabled = canControl && paused;
        _stayPausedTrayItem.ToolTipText = hint;
        UpdateTrayTooltip();
    }

    private void UpdateTrayTooltip()
    {
        if (_trayIcon is not null)
            _trayIcon.Text = TrayNotice.Fit(_viewModel.TrayTooltip, TrayStatus.MaxTooltipLength);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TrayTooltip))
            UpdateTrayTooltip();
    }

    private void OnTrayNotice(TrayNotice notice) =>
        _trayIcon?.ShowBalloonTip(
            5000,
            notice.ResolveTitle(),
            notice.ResolveBody(),
            notice.IsWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    /// <summary>How the window was before it was minimized, which is how it comes back from the tray.</summary>
    private WindowState _stateBeforeTray = WindowState.Normal;

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            if (_trayIcon is not null)
                _trayIcon.Visible = true;
        }
        else
        {
            _stateBeforeTray = WindowState;
        }
    }

    internal void TakeOverPowerWatch(PowerWatchHandOver watch) => _viewModel.TakeOverPowerWatch(watch);

    internal void RequestForceClose() => _forceClose = true;

    internal void ActivateFromTray() => RestoreFromTray();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (MarketingCapture.IsEnabled)
            return;

        var decision = UiPreferences.DecideWindowClose(
            _forceClose,
            UiPreferences.Load().CloseToTray,
            _viewModel.AskModeEnabled,
            () => ChoiceDialog.ForAskMode().Ask(this));
        if (decision == WindowCloseAction.Close && !_forceClose && _viewModel.HasPowerWatch)
            decision = ChoiceDialog.ForPowerWatch().Ask(this);

        if (decision == WindowCloseAction.HideToTray)
        {
            e.Cancel = true;
            Hide();
            if (_trayIcon is not null)
                _trayIcon.Visible = true;
        }
        else if (decision == WindowCloseAction.Cancel)
        {
            e.Cancel = true;
        }
    }

    private bool ConfirmAskModeTrayExit() => ChoiceDialog.ForAskModeFromTray().Ask(this) == WindowCloseAction.Close;

    private async void OnTogglePause(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsPaused)
            await _viewModel.ResumeAsync();
        else
            OpenMenuUnder(PauseResumeButton);
    }

    private async void OnPauseFor15Minutes(object sender, RoutedEventArgs e) => await _viewModel.PauseForAsync(15);

    private async void OnPauseForOneHour(object sender, RoutedEventArgs e) => await _viewModel.PauseForAsync(60);

    private async void OnPauseUntilResumed(object sender, RoutedEventArgs e) => await _viewModel.PauseAsync(stayPaused: false);

    private void OnRestartAsAdmin(object sender, RoutedEventArgs e)
    {
        var startInfo = UiPreferences.BuildElevationStartInfo(Environment.ProcessPath,
            [.. _viewModel.PowerWatchToHandOver?.ToArguments() ?? [],
             .. SettingsCarry.ArgumentsFor(UiPaths.SettingsDirectory, System.Security.Principal.WindowsIdentity.GetCurrent().User)]);
        if (startInfo is null)
            return;
        try
        {
            System.Diagnostics.Process.Start(startInfo);
        }
        catch (Win32Exception ex) when (UiPreferences.IsUacCancelled(ex))
        {
            // User declined the UAC prompt — stay open in Read-only mode.
        }
        catch (Exception ex)
        {
            _viewModel.ShowError(LocalizationManager.Format("Elevate_Failed", ex.Message));
        }
    }

    private async void OnStartService(object sender, RoutedEventArgs e) => await _viewModel.StartServiceAsync();
    private async void OnSetStartWithWindows(object sender, RoutedEventArgs e) => await _viewModel.SetStartWithWindowsAsync();

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _stateBeforeTray;
        Activate();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.BandwidthAlertRaised -= OnBandwidthAlertRaised;
        _viewModel.TrayNoticeRaised -= OnTrayNotice;
        _viewModel.EngineStateChanged -= UpdateTrayPauseState;
        _viewModel.ProfilesChanged -= OnProfilesChanged;
        _viewModel.AskPromptsArrived -= OnAskPromptsArrived;
        _viewModel.PowerWatchRestoreRequested -= OnPowerWatchRestoreRequested;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.ServiceConnected -= ReloadOpenTab;
        _viewModel.RulesViewModel.PropertyChanged -= OnRulesPropertyChanged;
        LocalizationManager.CultureChanged -= OnCultureChanged;
        DisplayUnits.UnitChanged -= OnDisplayUnitChanged;
        _askWindow?.Close();
        // Left open, it opens again next time.
        _speedWindow?.Close();
        DisposeTrayResources();
        _viewModel.Dispose();
    }

    private void DisposeTrayResources()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.ContextMenuStrip = null;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        if (_trayMenu is not null)
        {
            _trayMenu.Dispose();
            _trayMenu = null;
        }
        _trayIconImage?.Dispose();
        _trayIconImage = null;
    }

    private void OnBandwidthAlertRaised(OpenNetLimit.Core.Models.BandwidthAlertEvent alert)
    {
        _trayIcon?.ShowBalloonTip(
            5000,
            LocalizationManager.Text("Alert_BalloonTitle"),
            TrayNotice.Fit(alert.Message, TrayNotice.MaxBodyLength),
            Forms.ToolTipIcon.Warning);
    }

    /// <summary>
    /// The app list keeps an order of its own, fastest first until a heading is clicked. A click
    /// changes that order rather than sorting the view, which would rebuild every row.
    /// </summary>
    private void OnAppListSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (string.IsNullOrEmpty(e.Column.SortMemberPath))
            return;
        var direction = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        foreach (var column in ProcessGrid.Columns)
            column.SortDirection = null;
        e.Column.SortDirection = direction;
        _viewModel.SortAppsBy(e.Column.SortMemberPath, direction);
    }

    /// <summary>The grid drops a heading's arrow when it's loaded again, so the order's column gets it back.</summary>
    private void OnAppListLoaded(object sender, RoutedEventArgs e)
    {
        foreach (var column in ProcessGrid.Columns)
            column.SortDirection = column.SortMemberPath == _viewModel.AppOrderColumn ? _viewModel.AppOrderDirection : null;
    }

    /// <summary>
    /// The least width at which the process ID gets a column. Below it the room goes to the app's
    /// name, which has the ID in its tooltip.
    /// </summary>
    private const double PidColumnMinWidth = 980;

    private void OnAppListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            PidColumn.Visibility = e.NewSize.Width >= PidColumnMinWidth ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAppListPointerEntered(object sender, System.Windows.Input.MouseEventArgs e) =>
        _viewModel.IsPointerOnAppList = true;

    private void OnAppListPointerLeft(object sender, System.Windows.Input.MouseEventArgs e) =>
        _viewModel.IsPointerOnAppList = false;

    private void OnAppSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _viewModel.SelectedProcesses = ProcessGrid.SelectedItems.OfType<ProcessViewModel>().ToList();

    private async void OnPresetLimit(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LimitPreset preset })
            await _viewModel.LimitSelectedAsync(preset.BytesPerSecond, preset.BytesPerSecond);
    }

    private async void OnBlockSelected(object sender, RoutedEventArgs e) => await _viewModel.BlockSelectedAsync();

    private void OnConfigurePowerWatch(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanStartPowerWatch || _viewModel.SelectedProcess is not { } row)
            return;

        _viewModel.IsEditingPowerWatch = true;
        try
        {
            var existing = _viewModel.PowerWatchConfig is { } cfg
                && cfg.ProcessName.Equals(row.ProcessName, StringComparison.OrdinalIgnoreCase)
                    ? cfg
                    : null;
            var dialog = new PowerWatchDialog(row.ProcessName, existing) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.ResultConfig is { } result)
                _viewModel.UpdatePowerWatch(result);
        }
        finally
        {
            _viewModel.IsEditingPowerWatch = false;
        }
    }

    private void OnEditPowerWatch(object sender, RoutedEventArgs e)
    {
        if (_viewModel.PowerWatchConfig is not { } current)
            return;

        _viewModel.IsEditingPowerWatch = true;
        try
        {
            var dialog = new PowerWatchDialog(current.ProcessName, current) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.ResultConfig is { } result)
                _viewModel.UpdatePowerWatch(result);
        }
        finally
        {
            _viewModel.IsEditingPowerWatch = false;
        }
    }

    private void OnCancelPowerWatch(object sender, RoutedEventArgs e) => _viewModel.CancelPowerWatch();

    private void OnPowerWatchRestoreRequested(PowerWatchAction action, string processName, TimeSpan remaining)
    {
        if (MarketingCapture.IsEnabled)
            return;
        RestoreFromTray();
        _trayIcon?.ShowBalloonTip(
            5000,
            LocalizationManager.Text("PowerWatch_FinalWarningTitle"),
            LocalizationManager.Format("PowerWatch_FinalWarningBody",
                processName,
                TransferPowerWatch.ActionDisplayName(action),
                TransferPowerWatch.FormatCountdown(remaining)),
            Forms.ToolTipIcon.Warning);
    }

    /// <summary>The app's limit is being read for the dialog, so a second click doesn't open another.</summary>
    private bool _openingLimit;

    private async void OnSetLimit(object sender, RoutedEventArgs e)
    {
        // The apps picked now. One that exits while the dialog is open still gets its limit.
        var selected = ProcessGrid.SelectedItems.OfType<ProcessViewModel>().ToList();
        if (selected.Count > 1)
        {
            // One limit for all of them, named together in the dialog.
            var many = new SetLimitDialog
            {
                ProcessName = LocalizationManager.JoinList(selected.Select(row => row.ShownName).Distinct(StringComparer.CurrentCultureIgnoreCase)),
                Owner = this
            };
            if (many.ShowDialog() == true)
                await _viewModel.LimitSelectedAsync(many.DownloadBytesPerSecond, many.UploadBytesPerSecond,
                    setActiveUntil: true, activeUntil: many.ComputeActiveUntil(), rows: selected);
            return;
        }
        if (ProcessGrid.SelectedItem is not ProcessViewModel process || _openingLimit) return;

        // What the limit is now, so changing one number doesn't clear the other or its end time.
        Func<string?, Core.Models.BandwidthRule?>? current;
        _openingLimit = true;
        try
        {
            current = await _viewModel.ReadLimitsAsync(process);
        }
        finally
        {
            _openingLimit = false;
        }
        if (current is null)
            return;
        // Rules reach a svchost only through a service in it, so its limit goes on one of those.
        var dialog = ProcessRowText.IsServiceHost(process.ProcessName) && process.Services is { Count: > 0 } services
            ? SetLimitDialog.ForServices(process.ProcessName, services, current)
            : SetLimitDialog.ForApp(process.ProcessName, current(null));
        dialog.Owner = this;

        if (dialog.ShowDialog() == true)
        {
            await _viewModel.SetLimitAsync(process.ProcessName, dialog.DownloadBytesPerSecond, dialog.UploadBytesPerSecond, dialog.ServiceName, process.ProcessPath,
                setActiveUntil: true, activeUntil: dialog.ComputeActiveUntil());
        }
    }

    private async void OnSetPcLimit(object sender, RoutedEventArgs e)
    {
        // Kept from here on, since the profile can switch by itself while the window is open.
        var shared = _viewModel.SharedPcLimit;
        var profile = _viewModel.ActiveProfile;
        var own = _viewModel.ProfilePcLimit;
        var dialog = SetLimitDialog.ForWholePc(shared, _viewModel.PcLimitHelp, _viewModel.Profiles.Count > 1 || own is not null ? profile : null, own);
        dialog.Owner = this;
        if (dialog.ShowDialog() != true)
            return;
        // Only what was typed in. The service keeps the rest as it is when the change arrives.
        var change = PcLimitText.FromDialog(
            dialog.DownloadEdited ? dialog.DownloadBytesPerSecond : null,
            dialog.UploadEdited ? dialog.UploadBytesPerSecond : null,
            dialog.IncludeLanChanged ? dialog.IncludeLan : null,
            dialog.FollowLineChanged ? dialog.FollowLine : null);
        if (dialog.IsForProfile)
        {
            if (own is null || !change.IsEmpty)
                await _viewModel.SetProfilePcLimitAsync(profile, change.ApplyTo(own ?? shared));
        }
        else if (own is null || await _viewModel.SetProfilePcLimitAsync(profile, null))
            await _viewModel.ChangePcLimitAsync(change);
    }

    private async void OnRemoveLimit(object sender, RoutedEventArgs e) => await _viewModel.RemoveSelectedLimitsAsync();

    private async void OnLeaveOutOfPcLimit(object sender, RoutedEventArgs e) =>
        await _viewModel.LeaveSelectedOutOfPcLimitAsync(!_viewModel.SelectionSkipsPcLimit);

    private void OnPinToTop(object sender, RoutedEventArgs e) => _viewModel.PinSelected(!_viewModel.SelectionIsPinned);

    private async void OnCloseConnection(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ConnectionRow connection })
            await _viewModel.CloseConnectionAsync(connection);
    }

    private async void OnToggleBlock(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProcessViewModel row })
            await _viewModel.ToggleBlockAsync(row);
    }

    private void OnLimitBoxFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProcessViewModel row })
            row.IsEditingLimit = true;
    }

    /// <summary>Leaving the limit boxes puts what was typed in place. Going from one to the other doesn't.</summary>
    private async void OnLimitBoxLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProcessViewModel row })
            return;
        if (e.NewFocus is FrameworkElement { DataContext: var next } && ReferenceEquals(next, row) && e.NewFocus is System.Windows.Controls.TextBox)
            return;
        row.IsEditingLimit = false;
        await _viewModel.CommitInlineLimitAsync(row);
    }

    private async void OnLimitBoxKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProcessViewModel row })
            return;
        if (e.Key == Key.Enter)
        {
            // The grid would move to the next row.
            e.Handled = true;
            await _viewModel.CommitInlineLimitAsync(row);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            row.RevertLimitText();
        }
    }

    private void OnPriorityListOpened(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProcessViewModel row })
            row.IsPickingPriority = true;
    }

    /// <summary>
    /// The priority goes to the service once the list closes or the box loses the keyboard, not on
    /// every step the arrow keys take through the choices.
    /// </summary>
    private void OnPriorityListClosed(object? sender, EventArgs e)
    {
        if (sender is not System.Windows.Controls.ComboBox box)
            return;
        if (box.DataContext is ProcessViewModel row)
            row.IsPickingPriority = false;
        CommitPriority(box);
    }

    private void OnPriorityListLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Opening the list moves the keyboard into it, which isn't leaving.
        if (sender is System.Windows.Controls.ComboBox { IsDropDownOpen: false } box)
            CommitPriority(box);
    }

    private static void CommitPriority(System.Windows.Controls.ComboBox box) =>
        box.GetBindingExpression(System.Windows.Controls.Primitives.Selector.SelectedValueProperty)?.UpdateSource();

    // A click checks the box but keeps its binding, so it shows what the service has once that answers.
    private async void OnToggleAskMode(object sender, RoutedEventArgs e) =>
        await _viewModel.SetAskModeAsync(AskModeCheck.IsChecked == true);

    private async void OnToggleAskWhenMetered(object sender, RoutedEventArgs e) =>
        await _viewModel.SetAskWhenMeteredAsync(AskWhenMeteredCheck.IsChecked == true);

    private AskPromptWindow? _askWindow;

    private void OnShowAskPrompts(object sender, RoutedEventArgs e) => ShowAskPrompts(activate: true);

    private void OnAskPromptsArrived() => ShowAskPrompts(activate: false);

    /// <summary>
    /// Opens the Ask mode prompt, or brings it up again. A program that starts waiting doesn't take
    /// the keyboard from what the user is doing; the button on the card does.
    /// </summary>
    private void ShowAskPrompts(bool activate)
    {
        if (!_viewModel.HasAskPending || MarketingCapture.IsEnabled)
            return;
        if (_askWindow is null)
        {
            _askWindow = new AskPromptWindow(_viewModel);
            _askWindow.Closed += (_, _) => _askWindow = null;
        }
        if (!_askWindow.IsVisible)
            _askWindow.Show();
        if (activate)
            _askWindow.Activate();
    }

    /// <summary>Opens a button's own menu under it, as a click rather than only a right-click.</summary>
    private static void OpenMenuUnder(FrameworkElement button)
    {
        if (button.ContextMenu is not { } menu)
            return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnOpenRulesMore(object sender, RoutedEventArgs e) => OpenMenuUnder(RulesMoreButton);

    private void OnOpenProfileMenu(object sender, RoutedEventArgs e) => OpenMenuUnder(ProfileMenuButton);

    private async void OnMakeDiagnostics(object sender, RoutedEventArgs e) => await _viewModel.MakeDiagnosticsFileAsync();

    private async void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProfileCombo || MarketingCapture.IsEnabled)
            return;
        if (ProfileCombo.SelectedItem is not string selected
            || string.Equals(selected, _viewModel.SelectedProfileChoice, StringComparison.OrdinalIgnoreCase))
            return;

        await _viewModel.PickProfileAsync(selected);
        // When the switch failed the box goes back to the profile that's still active.
        OnProfilesChanged();
    }

    private async void OnAddProfile(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanManageProfiles)
            return;

        var dialog = new ProfileNameDialog { Owner = this, Taken = [.. _viewModel.Profiles, ProfileText.NameOf(ProfilesState.DefaultProfileName)] };
        if (dialog.ShowDialog() == true)
            await _viewModel.AddProfileAsync(dialog.ProfileName);
    }

    private async void OnEditProfileTriggers(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanManageProfiles || _viewModel.ProfileDetails.Count == 0)
            return;

        var dialog = new ProfileTriggersDialog(_viewModel.ProfileDetails, _viewModel.ActiveProfile,
            _viewModel.WantsAutomaticProfile, _viewModel.CurrentNetwork) { Owner = this };
        if (dialog.ShowDialog() == true)
            await _viewModel.SaveProfileTriggersAsync(dialog.Changed, dialog.Automatic);
    }

    private async void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CanDeleteActiveProfile)
            await _viewModel.DeleteActiveProfileAsync();
    }

    private async void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        if (_openingSettings)
            return;
        _openingSettings = true;
        SettingsButton.IsEnabled = false;
        try
        {
            var currentPrefs = UiPreferences.Load();
            var currentStartup = StartupRegistration.IsEnabled();
            var autoPause = !MarketingCapture.IsEnabled && _viewModel.EngineDiagnostics is not null
                ? await _viewModel.GetAutoPauseConfigAsync()
                : null;
            bool canEditAutoPause = !MarketingCapture.IsEnabled
                && _viewModel.IsAdmin
                && _viewModel.EngineDiagnostics is { ChangesRefused: null }
                && autoPause is not null;
            var history = !MarketingCapture.IsEnabled && _viewModel.EngineDiagnostics is not null
                ? await _viewModel.HistorySettings.ReadAsync()
                : null;
            bool canEditHistory = _viewModel.IsAdmin && _viewModel.EngineDiagnostics is { ChangesRefused: null };
            var metered = !MarketingCapture.IsEnabled && _viewModel.EngineDiagnostics is not null
                ? await _viewModel.GetMeteredNetworksAsync()
                : null;

            var dialog = new SettingsDialog(currentPrefs, currentStartup, _viewModel.EngineDiagnostics, autoPause, canEditAutoPause,
                history, canEditHistory, metered, canEditMetered: canEditHistory,
                backUp: _viewModel.EngineDiagnostics is not null ? _viewModel.BackUpSetupAsync : null, canRestore: canEditHistory,
                updatesEnabled: _viewModel.UpdatesEnabled, canChangeUpdates: _viewModel.CanToggleUpdates,
                canChangeRestApi: canEditHistory)
            {
                Owner = this
            };
            bool saved = dialog.ShowDialog() == true;
            if (dialog.RestorePath is { } backup)
                await _viewModel.RestoreSetupAsync(backup);
            if (!saved)
                return;

            // Only what the dialog has a choice for. The Ask window and the app list save theirs on their own.
            UiPreferences.Save(UiPreferences.Load() with
            {
                CloseToTray = dialog.ResultPreferences.CloseToTray,
                UseBitsPerSecond = dialog.ResultPreferences.UseBitsPerSecond,
                TextSizePercent = dialog.ResultPreferences.TextSizePercent
            });
            DisplayUnits.SetUseBitsPerSecond(dialog.ResultPreferences.UseBitsPerSecond);
            if (dialog.ResultPreferences.TextSizePercent is not null)
                TextScale.Set(TextScale.For(dialog.ResultPreferences));
            if (dialog.ResultPreferences.SpeedWindowOpen != (_speedWindow is not null))
                ShowSpeedWindow(dialog.ResultPreferences.SpeedWindowOpen);
            if (dialog.ResultStartMinimized != currentStartup && !StartupRegistration.SetEnabled(dialog.ResultStartMinimized))
            {
                _viewModel.ShowError(LocalizationManager.Text("Settings_StartupWriteFailed"));
            }
            UpdateTrayPreferenceItems();
            if (dialog.ResultTheme != ThemeManager.CurrentTheme)
                ThemeManager.ApplyTheme(dialog.ResultTheme);
            if (dialog.ResultCultureCode != LocalizationManager.CurrentCultureCode)
                LocalizationManager.SetCulture(dialog.ResultCultureCode);
            if (dialog.ResultUpdatesEnabled is { } checkForUpdates)
                _viewModel.SetUpdatesEnabled(checkForUpdates);

            if (dialog.ResultHistoryChange is { } historyChange)
                await _viewModel.HistorySettings.SaveAsync(historyChange);

            if (dialog.ResultAutoPauseConfig is { } updatedAutoPause && autoPause is not null
                && (updatedAutoPause.Enabled != autoPause.Enabled
                    || !updatedAutoPause.Processes.SequenceEqual(autoPause.Processes, StringComparer.OrdinalIgnoreCase)))
            {
                var error = await _viewModel.SaveAutoPauseConfigAsync(updatedAutoPause);
                if (error is not null)
                    _viewModel.ShowError(error);
            }

            if (dialog.ResultMeteredNetworks is { } updatedMetered)
                await _viewModel.SaveMeteredNetworksAsync(updatedMetered);

            if (dialog.ResultRestApiOn is { } restApiOn)
                await _viewModel.SetRestApiAsync(restApiOn);
        }
        finally
        {
            SettingsButton.IsEnabled = true;
            _openingSettings = false;
        }
    }

    private void OnSearchBoxKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && sender is System.Windows.Controls.TextBox box && box.Text.Length > 0)
        {
            box.Clear();
            e.Handled = true;
        }
    }

    private void OnRulesGridKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.RulesViewModel.CanChangeSelectedRule)
        {
            e.Handled = true;
            OnEditRule(sender, e);
        }
        else if (e.Key == Key.Delete && _viewModel.RulesViewModel.CanChangeSelectedRule)
        {
            e.Handled = true;
            OnDeleteRule(sender, e);
        }
    }

    private void OnAlertsGridKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.RulesViewModel.CanChangeSelectedAlert)
        {
            e.Handled = true;
            OnEditAlert(sender, e);
        }
        else if (e.Key == Key.Delete && _viewModel.RulesViewModel.CanChangeSelectedAlert)
        {
            e.Handled = true;
            OnDeleteAlert(sender, e);
        }
    }

    private void OnOpenReleasePage(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenReleasePage();
    }

    private async void OnInstallUpdate(object sender, RoutedEventArgs e) => await _viewModel.InstallUpdateAsync();

    private void OnOpenDriverGuide(object sender, RoutedEventArgs e) => _viewModel.OpenDriverGuide();

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection changes in the grids and combo boxes inside the tabs bubble up here too.
        if (e.Source is not System.Windows.Controls.TabControl)
            return;
        _viewModel.IsConnectionLogActive = ConnectionLogTab.IsSelected;
        _viewModel.IsRulesTabActive = IsVisible && RulesTab.IsSelected;
        ReloadOpenTab();
    }

    /// <summary>Fills the tab that's open, when it's picked and again when the service comes back.</summary>
    private async void ReloadOpenTab()
    {
        if (MarketingCapture.IsEnabled)
            return;
        if (HistoryTab.IsSelected)
            await _viewModel.HistoryViewModel.LoadDataAsync();
        else if (RulesTab.IsSelected)
            await _viewModel.RulesViewModel.RefreshAsync();
        else if (ConnectionLogTab.IsSelected)
            await _viewModel.ConnectionLogViewModel.LoadAsync();
    }

    private void OnRulesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RulesViewModel.UsedColumns))
            ShowUsedRuleColumns();
    }

    /// <summary>Columns no rule fills in stay out, which leaves the ones in use room for their text.</summary>
    private void ShowUsedRuleColumns()
    {
        var used = _viewModel.RulesViewModel.UsedColumns;
        static Visibility Shown(bool isUsed) => isUsed ? Visibility.Visible : Visibility.Collapsed;
        RuleNameColumn.Visibility = Shown(used.Name);
        RuleNetworkColumn.Visibility = Shown(used.Network);
        RuleGroupColumn.Visibility = Shown(used.Group);
        RuleProfileColumn.Visibility = Shown(used.Profile);
        RuleQuotaColumn.Visibility = Shown(used.Quota);
        RuleNoteColumn.Visibility = Shown(used.Note);
    }

    private async void OnNoticeAction(object sender, RoutedEventArgs e)
    {
        KeepKeyboardOnTabs((DependencyObject)sender);
        await _viewModel.Notice.ActAsync();
    }

    private void OnDismissNotice(object sender, RoutedEventArgs e)
    {
        KeepKeyboardOnTabs((DependencyObject)sender);
        _viewModel.Notice.Dismiss();
    }

    /// <summary>The notice is about to go, so a keyboard on it moves to the open tab's header instead of nowhere.</summary>
    private void KeepKeyboardOnTabs(DependencyObject button)
    {
        if (button is UIElement { IsKeyboardFocused: true })
            (MainTabs.SelectedItem as TabItem)?.Focus();
    }

    /// <summary>The notice starts where the tab headers end, however wide the language makes them.</summary>
    private void OnTabHeadersSized(object sender, SizeChangedEventArgs e) => NoticeInset.Width = e.NewSize.Width;

    private void OnNoticePointerEntered(object sender, System.Windows.Input.MouseEventArgs e) => HoldNotice((UIElement)sender);

    private void OnNoticePointerLeft(object sender, System.Windows.Input.MouseEventArgs e) => HoldNotice((UIElement)sender);

    private void OnNoticeFocusChanged(object sender, DependencyPropertyChangedEventArgs e) => HoldNotice((UIElement)sender);

    private void HoldNotice(UIElement card)
    {
        if (card.IsMouseOver || card.IsKeyboardFocusWithin)
            _viewModel.Notice.Hold();
        else
            _viewModel.Notice.Release();
    }

    private async void OnConnectionLogRefresh(object sender, RoutedEventArgs e)
    {
        if (!MarketingCapture.IsEnabled)
            await _viewModel.ConnectionLogViewModel.LoadAsync();
    }

    private void OnConnectionLogClear(object sender, RoutedEventArgs e) =>
        _viewModel.ConnectionLogViewModel.Clear();

    private void OnConnectionLogCopy(object sender, RoutedEventArgs e)
    {
        var selected = ConnectionLogGrid.SelectedItems.OfType<ConnectionLogRow>().ToList();
        var count = selected.Count > 0
            ? selected.Count
            : _viewModel.ConnectionLogViewModel.EntriesView.Cast<ConnectionLogRow>().Count();
        var text = _viewModel.ConnectionLogViewModel.BuildCopyText(selected);
        if (string.IsNullOrEmpty(text))
            return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            _viewModel.ConnectionLogViewModel.ReportCopied(count);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            _viewModel.ConnectionLogViewModel.ReportCopyFailed(ex.Message);
        }
    }

    private RulesViewModel Rules => _viewModel.RulesViewModel;

    private void OnAddRule(object sender, RoutedEventArgs e) => OpenRuleEditor(null);

    private void OnEditRule(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedRule && Rules.SelectedRule is { } row)
            OpenRuleEditor(row.Rule);
    }

    private void OnRuleDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a row edits it, not one on a header or the empty space below.
        if (e.OriginalSource is DependencyObject source && RulesGrid.ContainerFromElement(source) is DataGridRow)
            OnEditRule(sender, e);
    }

    private void OpenRuleEditor(OpenNetLimit.Core.Models.BandwidthRule? rule)
    {
        if (!Rules.CanEdit)
            return;
        new RuleEditorDialog(rule, edited => Rules.SaveRuleAsync(edited, isNew: rule is null),
            _viewModel.CurrentNetwork, _viewModel.Profiles.ToList(),
            countriesWork: _viewModel.EngineDiagnostics is not { GeoIpEnabled: false })
        {
            Owner = this
        }.ShowDialog();
    }

    private async void OnUpdatePublisher(object sender, RoutedEventArgs e) => await Rules.UpdatePublisherAsync();

    private async void OnToggleRule(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedRule && Rules.SelectedRule is { } row)
            await Rules.SetEnabledAsync(row, row.IsOff);
    }

    private async void OnDeleteRule(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedRule && Rules.SelectedRule is { } row)
            await Rules.DeleteRuleAsync(row);
    }

    private async void OnRemoveMissingRules(object sender, RoutedEventArgs e)
    {
        if (Rules.CanEdit)
            await Rules.RemoveMissingAsync();
    }

    private async void OnToggleRuleGroup(object sender, RoutedEventArgs e)
    {
        if (Rules.CanToggleGroup)
            await Rules.ToggleGroupAsync();
    }

    private async void OnLimitWindowsDownloads(object sender, RoutedEventArgs e)
    {
        if (!Rules.CanEdit)
            return;
        var dialog = SetLimitDialog.ForWindowsDownloads(Rules.WindowsDownloadsRule);
        dialog.Owner = this;
        if (dialog.ShowDialog() == true)
            await Rules.LimitWindowsDownloadsAsync(dialog.DownloadBytesPerSecond, dialog.UploadBytesPerSecond);
    }

    private async void OnRefreshRules(object sender, RoutedEventArgs e) => await Rules.RefreshAsync();

    private async void OnImportRules(object sender, RoutedEventArgs e)
    {
        if (!Rules.CanEdit)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationManager.Text("Rules_ImportTitle"),
            Filter = LocalizationManager.Text("Rules_FileFilter"),
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await Rules.ImportFromAsync(dialog.FileName);
    }

    private async void OnExportRules(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationManager.Text("Rules_ExportTitle"),
            Filter = LocalizationManager.Text("Rules_FileFilter"),
            FileName = "opennetlimit-rules.json",
            DefaultExt = ".json",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) == true)
            await Rules.ExportToAsync(dialog.FileName);
    }

    private void OnAddAlert(object sender, RoutedEventArgs e) => OpenAlertEditor(null);

    private void OnEditAlert(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedAlert && Rules.SelectedAlert is { } row)
            OpenAlertEditor(row.Alert);
    }

    private void OnAlertDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && AlertsGrid.ContainerFromElement(source) is DataGridRow)
            OnEditAlert(sender, e);
    }

    private void OpenAlertEditor(OpenNetLimit.Core.Models.BandwidthAlertRule? alert)
    {
        if (!Rules.CanEdit)
            return;
        new AlertEditorDialog(alert, edited => Rules.SaveAlertAsync(edited, isNew: alert is null)) { Owner = this }.ShowDialog();
    }

    private async void OnDeleteAlert(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedAlert && Rules.SelectedAlert is { } row)
            await Rules.DeleteAlertAsync(row);
    }

    private async void OnHistoryRefresh(object sender, RoutedEventArgs e)
    {
        await _viewModel.HistoryViewModel.LoadDataAsync();
    }

    private async void OnHistoryExport(object sender, RoutedEventArgs e)
    {
        var history = _viewModel.HistoryViewModel;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationManager.Text("History_ExportTitle"),
            Filter = LocalizationManager.Text("History_CsvFilter"),
            FileName = history.ExportFileName,
            DefaultExt = ".csv",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) == true)
            await history.ExportToAsync(dialog.FileName);
    }

    private void OnCultureChanged()
    {
        var flow = LocalizationManager.CurrentFlowDirection;
        var appliedCulture = CultureInfo.DefaultThreadCurrentUICulture;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyCultureOnUiThread(flow, appliedCulture));
            return;
        }
        ApplyCultureOnUiThread(flow, appliedCulture);
    }

    private void ApplyCultureOnUiThread(System.Windows.FlowDirection flow, CultureInfo? appliedCulture)
    {
        if (appliedCulture is not null)
            Thread.CurrentThread.CurrentUICulture = appliedCulture;
        if (_showTrayItem is not null)
            _showTrayItem.Text = LocalizationManager.Text("Tray_Show");
        if (_exitTrayItem is not null)
            _exitTrayItem.Text = LocalizationManager.Text("Tray_Exit");
        UpdateTrayPauseState();
        UpdateTrayProfileMenu();
        UpdateTrayPreferenceItems();
        UpdateLimitColumnHeader();
        FlowDirection = flow;
    }

    private void OnDisplayUnitChanged(OpenNetLimit.Core.RateDisplayUnit _)
    {
        if (Dispatcher.CheckAccess())
            UpdateLimitColumnHeader();
        else
            Dispatcher.BeginInvoke(UpdateLimitColumnHeader);
    }

    private void UpdateLimitColumnHeader()
    {
        if (LimitColumn is not null)
            LimitColumn.Header = LocalizationManager.Text(DisplayUnits.UseBitsPerSecond ? "Column_LimitKilobits" : "Column_LimitKbps");
    }

    private void ApplyFlowDirection() => LocalizationManager.ApplyFlowDirection(this);
}
