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
        LocalizationManager.CultureChanged += OnCultureChanged;
        DisplayUnits.UnitChanged += OnDisplayUnitChanged;
        UpdateLimitColumnHeader();
        if (!MarketingCapture.IsEnabled)
            InitializeTrayIcon();
        StateChanged += OnStateChanged;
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

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip { ShowItemToolTips = true };
        _trayMenu = menu;
        _showTrayItem = new Forms.ToolStripMenuItem(LocalizationManager.Text("Tray_Show"), null, (_, _) => RestoreFromTray());
        menu.Items.Add(_showTrayItem);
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
                if (_viewModel.HasPowerWatch && !ConfirmPowerWatchExit())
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
            ProfileCombo.SelectedItem = _viewModel.ActiveProfile;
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
        foreach (var profile in _viewModel.Profiles)
        {
            var profileName = profile;
            var item = new Forms.ToolStripMenuItem(profileName.Replace("&", "&&", StringComparison.Ordinal))
            {
                Checked = string.Equals(profileName, _viewModel.ActiveProfile, StringComparison.OrdinalIgnoreCase),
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

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            if (_trayIcon is not null)
                _trayIcon.Visible = true;
        }
    }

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
            PromptAskModeClose);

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
        else if (!_forceClose && _viewModel.HasPowerWatch && !ConfirmPowerWatchExit())
        {
            e.Cancel = true;
        }
    }

    private bool ConfirmPowerWatchExit()
    {
        var message = LocalizationManager.Text("PowerWatch_CloseWarningMessage");
        var title = LocalizationManager.Text("PowerWatch_CloseWarningTitle");
        var result = IsVisible
            ? System.Windows.MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : System.Windows.MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    private WindowCloseAction PromptAskModeClose()
    {
        var result = System.Windows.MessageBox.Show(
            this,
            LocalizationManager.Text("Ask_CloseWarningMessage"),
            LocalizationManager.Text("Ask_CloseWarningTitle"),
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);
        return result switch
        {
            MessageBoxResult.Yes => WindowCloseAction.HideToTray,
            MessageBoxResult.No => WindowCloseAction.Close,
            _ => WindowCloseAction.Cancel
        };
    }

    private bool ConfirmAskModeTrayExit()
    {
        var message = LocalizationManager.Text("Ask_ExitWarningMessage");
        var title = LocalizationManager.Text("Ask_CloseWarningTitle");
        var result = IsVisible
            ? System.Windows.MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : System.Windows.MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    private async void OnTogglePause(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsPaused)
            await _viewModel.ResumeAsync();
        else
            await _viewModel.PauseAsync(stayPaused: false);
    }

    private void OnRestartAsAdmin(object sender, RoutedEventArgs e)
    {
        var startInfo = UiPreferences.BuildElevationStartInfo(Environment.ProcessPath);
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
            System.Windows.MessageBox.Show(
                this,
                LocalizationManager.Format("Elevate_Failed", ex.Message),
                "OpenNetLimit",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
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
        LocalizationManager.CultureChanged -= OnCultureChanged;
        DisplayUnits.UnitChanged -= OnDisplayUnitChanged;
        _askWindow?.Close();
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

    private async void OnSetLimit(object sender, RoutedEventArgs e)
    {
        var selected = ProcessGrid.SelectedItems.OfType<ProcessViewModel>().ToList();
        if (selected.Count > 1)
        {
            // One limit for all of them, named together in the dialog.
            var many = new SetLimitDialog
            {
                ProcessName = string.Join(", ", selected.Select(row => row.DisplayName).Distinct(StringComparer.CurrentCultureIgnoreCase)),
                Owner = this
            };
            if (many.ShowDialog() == true)
                await _viewModel.LimitSelectedAsync(many.DownloadBytesPerSecond, many.UploadBytesPerSecond,
                    setActiveUntil: true, activeUntil: many.ComputeActiveUntil());
            return;
        }
        if (ProcessGrid.SelectedItem is not ProcessViewModel process) return;

        // Rules reach a svchost only through a service in it, so its limit goes on one of those.
        var dialog = ProcessRowText.IsServiceHost(process.ProcessName) && process.Services is { Count: > 0 } services
            ? SetLimitDialog.ForServices(process.ProcessName, services)
            : new SetLimitDialog { ProcessName = process.ProcessName };
        dialog.Owner = this;

        if (dialog.ShowDialog() == true)
        {
            await _viewModel.SetLimitAsync(process.ProcessName, dialog.DownloadBytesPerSecond, dialog.UploadBytesPerSecond, dialog.ServiceName, process.ProcessPath,
                setActiveUntil: true, activeUntil: dialog.ComputeActiveUntil());
        }
    }

    private async void OnSetPcLimit(object sender, RoutedEventArgs e)
    {
        var dialog = SetLimitDialog.ForWholePc(_viewModel.PcLimit);
        dialog.Owner = this;
        if (dialog.ShowDialog() != true)
            return;
        // Only what was typed in. The service keeps the rest as it is when the change arrives.
        await _viewModel.ChangePcLimitAsync(PcLimitText.FromDialog(
            dialog.DownloadEdited ? dialog.DownloadUnits : null,
            dialog.UploadEdited ? dialog.UploadUnits : null,
            dialog.IncludeLanChanged ? dialog.IncludeLan : null,
            dialog.RateUnit));
    }

    private async void OnRemoveLimit(object sender, RoutedEventArgs e) => await _viewModel.RemoveSelectedLimitsAsync();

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

    private void OnToggleTheme(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleTheme();
    }

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleLanguage();
    }

    private void OnToggleUpdates(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleUpdates();
    }

    private async void OnMakeDiagnostics(object sender, RoutedEventArgs e) => await _viewModel.MakeDiagnosticsFileAsync();

    private async void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProfileCombo || MarketingCapture.IsEnabled)
            return;
        if (ProfileCombo.SelectedItem is not string selected
            || string.Equals(selected, _viewModel.ActiveProfile, StringComparison.OrdinalIgnoreCase))
            return;

        var error = await _viewModel.SwitchProfileAsync(selected);
        if (error is not null)
        {
            OnProfilesChanged();
            System.Windows.MessageBox.Show(this, error, LocalizationManager.Text("Profile_SwitchTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnAddProfile(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanManageProfiles)
            return;

        var name = PromptForProfileName();
        if (string.IsNullOrWhiteSpace(name))
            return;

        var error = await _viewModel.CreateProfileAsync(name);
        if (error is not null)
        {
            System.Windows.MessageBox.Show(this, error, LocalizationManager.Text("Profile_AddTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Switch straight to the newly created profile so the user can configure or test it immediately.
        var switchError = await _viewModel.SwitchProfileAsync(name);
        if (switchError is not null)
        {
            System.Windows.MessageBox.Show(this, switchError, LocalizationManager.Text("Profile_SwitchTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanDeleteActiveProfile)
            return;

        var target = _viewModel.ActiveProfile;
        var confirm = System.Windows.MessageBox.Show(
            this,
            LocalizationManager.Format("Profile_DeleteConfirm", target),
            LocalizationManager.Text("Profile_DeleteTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        var error = await _viewModel.DeleteProfileAsync(target);
        if (error is not null)
        {
            System.Windows.MessageBox.Show(this, error, LocalizationManager.Text("Profile_DeleteTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string? PromptForProfileName()
    {
        var input = new System.Windows.Controls.TextBox
        {
            Margin = new Thickness(0, 8, 0, 6),
            MinWidth = 260,
            MaxLength = ProfilesState.MaxProfileNameLength
        };
        System.Windows.Automation.AutomationProperties.SetName(input, LocalizationManager.Text("Profile_AddTitle"));

        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(
            errorText, System.Windows.Automation.AutomationLiveSetting.Assertive);

        var cancelButton = new System.Windows.Controls.Button
        {
            Content = LocalizationManager.Text("Action_Cancel"),
            MinWidth = 90,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var okButton = new System.Windows.Controls.Button
        {
            Content = LocalizationManager.Text("Action_Save"),
            Style = (Style)FindResource("PrimaryButton"),
            MinWidth = 96,
            IsDefault = true
        };
        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0)
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);

        var body = new StackPanel { Margin = new Thickness(18) };
        body.Children.Add(new TextBlock
        {
            Text = LocalizationManager.Text("Profile_AddPrompt"),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(input);
        body.Children.Add(errorText);
        body.Children.Add(buttons);

        var dialog = new Window
        {
            Title = LocalizationManager.Text("Profile_AddTitle"),
            Icon = Icon,
            Owner = this,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Content = body
        };
        dialog.SetResourceReference(BackgroundProperty, "WindowBackgroundBrush");
        LocalizationManager.ApplyFlowDirection(dialog);
        input.TextChanged += (_, _) => errorText.Visibility = Visibility.Collapsed;
        okButton.Click += (_, _) =>
        {
            if (!ProfilesState.TryNormalizeName(input.Text, out _, out var err))
            {
                errorText.Text = err ?? LocalizationManager.Text("Profile_AddPrompt");
                errorText.Visibility = Visibility.Visible;
                input.Focus();
                input.SelectAll();
                return;
            }
            dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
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

            var dialog = new SettingsDialog(currentPrefs, currentStartup, _viewModel.EngineDiagnostics, autoPause, canEditAutoPause)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
                return;

            UiPreferences.Save(dialog.ResultPreferences);
            DisplayUnits.SetUseBitsPerSecond(dialog.ResultPreferences.UseBitsPerSecond);
            if (dialog.ResultStartMinimized != currentStartup && !StartupRegistration.SetEnabled(dialog.ResultStartMinimized))
            {
                System.Windows.MessageBox.Show(this, LocalizationManager.Text("Settings_StartupWriteFailed"),
                    LocalizationManager.Text("Settings_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            UpdateTrayPreferenceItems();

            if (dialog.ResultAutoPauseConfig is { } updatedAutoPause && autoPause is not null
                && (updatedAutoPause.Enabled != autoPause.Enabled
                    || !updatedAutoPause.Processes.SequenceEqual(autoPause.Processes, StringComparer.OrdinalIgnoreCase)))
            {
                var error = await _viewModel.SaveAutoPauseConfigAsync(updatedAutoPause);
                if (error is not null)
                    System.Windows.MessageBox.Show(this, error, LocalizationManager.Text("Settings_Title"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
            }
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

    private async void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection changes in the grids and combo boxes inside the tabs bubble up here too.
        if (e.Source is not System.Windows.Controls.TabControl)
            return;
        _viewModel.IsConnectionLogActive = ConnectionLogTab.IsSelected;
        if (HistoryTab.IsSelected && !MarketingCapture.IsEnabled)
            await _viewModel.HistoryViewModel.LoadDataAsync();
        else if (RulesTab.IsSelected && !MarketingCapture.IsEnabled)
            await _viewModel.RulesViewModel.RefreshAsync();
        else if (ConnectionLogTab.IsSelected && !MarketingCapture.IsEnabled)
            await _viewModel.ConnectionLogViewModel.LoadAsync();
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
            _viewModel.CurrentNetwork, _viewModel.Profiles.ToList())
        {
            Owner = this
        }.ShowDialog();
    }

    private async void OnToggleRule(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedRule && Rules.SelectedRule is { } row)
            await Rules.SetEnabledAsync(row, !row.Rule.Enabled);
    }

    private async void OnDeleteRule(object sender, RoutedEventArgs e)
    {
        if (Rules.CanChangeSelectedRule && Rules.SelectedRule is { } row)
            await Rules.DeleteRuleAsync(row);
    }

    private async void OnUndoRules(object sender, RoutedEventArgs e) => await Rules.UndoAsync();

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
