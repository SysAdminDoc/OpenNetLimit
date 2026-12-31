using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Updates;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

public class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly PipeClient _client = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _reconnectTimer;
    private readonly HashSet<Guid> _seenAlertIds = [];
    private bool _alertEventsInitialized;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly JsonSerializerOptions BackupFileOptions = new() { WriteIndented = true };

    public ObservableCollection<ProcessViewModel> Processes { get; } = [];
    public ICollectionView ProcessesView { get; }

    private readonly ProcessListOrder _order = new();

    /// <summary>The column the app list goes by, as its SortMemberPath names it, for the heading's arrow.</summary>
    public string AppOrderColumn => _order.Column;
    public ListSortDirection AppOrderDirection => _order.Direction;

    /// <summary>Whether the pointer is on the app list, where rows hold still so a click lands on the app meant.</summary>
    public bool IsPointerOnAppList { get; set; }

    /// <summary>
    /// Orders the app list by a column heading's click. It's put in order now, unless a row is being
    /// edited, and stays that way across polls and restarts until another heading is clicked.
    /// </summary>
    public void SortAppsBy(string column, ListSortDirection direction)
    {
        _order.SortBy(column, direction);
        UiPreferences.Save(UiPreferences.Load() with { AppSortColumn = column, AppSortDirection = direction });
        OrderAppsNow();
    }

    private void OrderAppsNow()
    {
        if (!ProcessListOrder.Holds(Processes, pointerOnList: false))
            _order.Apply(Processes);
    }

    // By the name in the list, which has a svchost's services in it, so pinning one doesn't pin them all.
    private readonly HashSet<string> _pinnedApps = new(StringComparer.OrdinalIgnoreCase);

    public bool CanPinApps => Selection.Count > 0;

    /// <summary>The check mark on Pin to top: every selected app is pinned.</summary>
    public bool SelectionIsPinned => Selection is { Count: > 0 } rows && rows.All(row => row.IsPinned);

    /// <summary>Keeps the selected apps at the top of the list, or lets them go back to their place in it.</summary>
    public void PinSelected(bool pin)
    {
        foreach (var row in Selection)
        {
            if (pin)
                _pinnedApps.Add(row.DisplayName);
            else
                _pinnedApps.Remove(row.DisplayName);
        }
        foreach (var row in Processes)
            row.IsPinned = _pinnedApps.Contains(row.DisplayName);
        UiPreferences.Save(UiPreferences.Load() with { PinnedApps = [.. _pinnedApps.Order(StringComparer.OrdinalIgnoreCase)] });
        OnPropertyChanged(nameof(SelectionIsPinned));
        OrderAppsNow();
    }

    public TrafficChartViewModel Chart { get; } = new();
    public ISeries[] ChartSeries => Chart.ChartSeries;
    public Axis[] ChartYAxes => Chart.ChartYAxes;
    public Axis[] ChartXAxes => Chart.ChartXAxes;

    public AskModeViewModel AskMode { get; }

    /// <summary>How the last thing the user did turned out, whichever tab it was on.</summary>
    public NoticeViewModel Notice { get; } = new();

    public void ShowError(string text) => Notice.Show(new Notice(text, IsError: true));

    /// <summary>Says so when the service made a change it couldn't save, for a change that shows by itself.</summary>
    private void ShowIfNotSaved(string? reply)
    {
        if (ViewModels.Notice.ForChange(string.Empty, reply) is { NotSaved: true } notSaved)
            Notice.Show(notSaved);
    }

    private string _processSearchText = string.Empty;
    public string ProcessSearchText
    {
        get => _processSearchText;
        set
        {
            if (SetField(ref _processSearchText, value ?? string.Empty))
            {
                ProcessesView.Refresh();
                NotifyProcessEmptyState();
            }
        }
    }

    private bool _showActiveOnly;
    public bool ShowActiveOnly
    {
        get => _showActiveOnly;
        set
        {
            if (SetField(ref _showActiveOnly, value))
            {
                ProcessesView.Refresh();
                NotifyProcessEmptyState();
            }
        }
    }

    private bool _isServiceConnected;

    /// <summary>
    /// The service answers, so the numbers on screen are its own. That holds for an engine that
    /// failed to start too: the pill is red, and the service is still there to take changes.
    /// </summary>
    public bool IsServiceConnected => _isServiceConnected;

    /// <summary>The service answered after being away, so an open tab reads its lists again.</summary>
    public event Action? ServiceConnected;

    private void UpdateServiceConnected()
    {
        var connected = MarketingCapture.IsEnabled || _engineStatus is not null
            || _statusTracker.Current.State == ConnectionState.Connected;
        if (connected == _isServiceConnected)
            return;
        _isServiceConnected = connected;
        OnPropertyChanged(nameof(IsServiceConnected));
        OnMetricHintsChanged();
        OnPcLimitChanged();
        OnEditAccessChanged();
        NotifyProcessEmptyState();
        OnStartTypeWarningChanged();
    }

    public string SpeedHint => MetricHint("Metric_LiveTotal");
    public string DownloadHint => LocalHint(_lastLocalSpeeds?.Down);
    public string UploadHint => LocalHint(_lastLocalSpeeds?.Up);

    /// <summary>What never went over the internet, which the speed above it leaves out.</summary>
    private string LocalHint(long? bytesPerSecond) => IsServiceConnected && bytesPerSecond is { } local
        ? LocalizationManager.Format("Metric_PlusLocal", ProcessViewModel.FormatBytes(local))
        : SpeedHint;

    public string ActiveAppsHint => MetricHint("Metric_ApplicationsHint");

    /// <summary>What a number at the top counts, or that it's a zero only because the service isn't answering.</summary>
    private string MetricHint(string key) => LocalizationManager.Text(IsServiceConnected ? key : "Metric_Waiting");

    /// <summary>
    /// What the cards at the top show: the measurement, or Unknown while the service isn't
    /// answering, as the whole-PC card says, since a zero there would read as a real one.
    /// </summary>
    public string DownloadCardText => IsServiceConnected ? TotalDownload : LocalizationManager.Text("PcLimit_Unknown");
    public string UploadCardText => IsServiceConnected ? TotalUpload : LocalizationManager.Text("PcLimit_Unknown");
    public string ActiveAppsCardText => IsServiceConnected
        ? ActiveAppCount.ToString(CultureInfo.CurrentCulture)
        : LocalizationManager.Text("PcLimit_Unknown");

    private void OnMetricHintsChanged()
    {
        OnPropertyChanged(nameof(DownloadCardText));
        OnPropertyChanged(nameof(UploadCardText));
        OnPropertyChanged(nameof(ActiveAppsCardText));
        OnPropertyChanged(nameof(DownloadSpeedName));
        OnPropertyChanged(nameof(UploadSpeedName));
        OnPropertyChanged(nameof(SpeedHint));
        OnPropertyChanged(nameof(DownloadHint));
        OnPropertyChanged(nameof(UploadHint));
        OnPropertyChanged(nameof(ActiveAppsHint));
    }

    public string? ProcessEmptyMessage => ComputeProcessEmptyMessage(
        IsServiceConnected,
        visibleCount: ProcessesView.IsEmpty ? 0 : 1,
        hasFilter: !string.IsNullOrWhiteSpace(ProcessSearchText) || ShowActiveOnly,
        isConnecting: _statusTracker.Current.State == ConnectionState.Connecting);

    public bool HasProcessEmptyMessage => ProcessEmptyMessage is not null;

    internal static string? ComputeProcessEmptyMessage(bool isConnected, int visibleCount, bool hasFilter, bool isConnecting = false)
    {
        if (visibleCount > 0)
            return null;
        if (!isConnected)
            return LocalizationManager.Text(isConnecting ? "ProcessGrid_EmptyConnecting" : "Empty_NotConnected");
        return hasFilter
            ? LocalizationManager.Text("ProcessGrid_EmptyFiltered")
            : LocalizationManager.Text("ProcessGrid_EmptyWaiting");
    }

    private void NotifyProcessEmptyState()
    {
        OnPropertyChanged(nameof(ProcessEmptyMessage));
        OnPropertyChanged(nameof(HasProcessEmptyMessage));
    }

    private readonly ServiceStatusTracker _statusTracker = new();
    internal ServiceStatusTracker StatusTracker => _statusTracker;

    private string _statusText = LocalizationManager.Text("Status_Disconnected");
    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    private string? _statusDetail;
    /// <summary>Why the engine or service isn't working and what to do about it, shown under the header.</summary>
    public string? StatusDetail
    {
        get => _statusDetail;
        set
        {
            if (SetField(ref _statusDetail, value))
            {
                OnPropertyChanged(nameof(HasStatusDetail));
                OnDriverWarningChanged();
                OnStartTypeWarningChanged();
            }
        }
    }

    public bool HasStatusDetail => !string.IsNullOrEmpty(StatusDetail);

    /// <summary>The service is installed and stopped, so the strip offers to start it.</summary>
    public bool OffersServiceStart => _statusTracker.Current.CanStart;
    public bool CanStartService => OffersServiceStart && !_startingService;
    private bool _startingService;

    internal Func<ProcessStartInfo, Task<int?>> RunElevated { get; set; } = ServiceStart.RunAsync;
    internal Func<Task<int?>> ReadServiceStopCode { get; set; } = ServiceStart.ReadStopCodeAsync;
    internal Func<Task<ServiceStartType?>> ReadServiceStartType { get; set; } = ServiceStart.ReadStartTypeAsync;

    /// <summary>How Windows starts the stopped service, read once each time it's found stopped: reading takes running sc.</summary>
    private ServiceStartType? _stoppedStartType;
    private bool _stoppedStartTypeRead;

    /// <summary>
    /// Starts the service as administrator and says how it went: that it answers, or why Windows
    /// didn't start it, in Windows' own words. The usual reconnecting finds the service.
    /// </summary>
    public async Task StartServiceAsync()
    {
        if (!CanStartService)
            return;
        _startingService = true;
        OnPropertyChanged(nameof(CanStartService));
        var starting = new Notice(LocalizationManager.Text("ServiceStart_Working"), Stays: true);
        Notice.Show(starting);
        try
        {
            // A cleanup tool may have set it to start by hand or not at all, and then it wouldn't
            // start, or not with Windows: set it back in the same administrator step.
            var startType = await ReadServiceStartType();
            if (await RunElevated(ServiceStart.BuildStartInfo(
                    setAutomatic: startType is ServiceStartType.Manual or ServiceStartType.Disabled)) is not { } exitCode)
                Notice.Withdraw(starting);
            else if (exitCode is not (0 or ServiceStart.AlreadyRunning))
                ShowError(LocalizationManager.Format("ServiceStart_Failed", new Win32Exception(exitCode).Message));
            else
                Notice.Show(await WaitForServiceAsync());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowError(LocalizationManager.Format("ServiceStart_Failed", ex.Message));
        }
        finally
        {
            // Whatever happened, the strip reads the start type again next time it finds it stopped.
            _stoppedStartTypeRead = false;
            _startingService = false;
            OnPropertyChanged(nameof(CanStartService));
        }
    }

    /// <summary>Windows says a service started before it has done anything, and it can still stop right after.</summary>
    private async Task<Notice> WaitForServiceAsync()
    {
        var started = Stopwatch.StartNew();
        while (!IsServiceConnected)
        {
            if (await ReadServiceStopCode() is { } stopCode)
                return new Notice(stopCode == 0
                    ? LocalizationManager.Text("ServiceStart_Stopped")
                    : LocalizationManager.Format("ServiceStart_Failed", new Win32Exception(stopCode).Message), IsError: true);
            if (started.Elapsed > ServiceStart.AnswerTimeout)
                return new Notice(LocalizationManager.Text("ServiceStart_NoAnswer"), IsError: true);
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        return new Notice(LocalizationManager.Text("ServiceStart_Done"));
    }

    /// <summary>
    /// That Windows' driver policy would block the driver, for as long as limits work. A pause or an
    /// engine that's down has the strip to itself. Null when there's nothing to warn about.
    /// </summary>
    public string? DriverWarning => _engineStatus?.DriverBlockWarnedAt is null || HasStatusDetail
        ? null
        : LocalizationManager.Text("DriverWarning_Text");

    public bool HasDriverWarning => DriverWarning is not null;

    private void OnDriverWarningChanged()
    {
        OnPropertyChanged(nameof(DriverWarning));
        OnPropertyChanged(nameof(HasDriverWarning));
        OnStartTypeWarningChanged();
    }

    internal Func<ServiceStartType?> ReadRunningStartType { get; set; } = ServiceStart.ReadRegisteredStartType;

    /// <summary>How Windows starts the service while it runs, read on connecting and once a minute after.</summary>
    private ServiceStartType? _runningStartType;
    private bool _settingStartWithWindows;

    /// <summary>Polls come every second, and a cleanup tool changes the start type rarely.</summary>
    private const int StartTypePollEvery = 60;

    /// <summary>
    /// That the running service won't start with Windows, so limits stop after a restart. It shares the
    /// row with the strip and the driver warning and gives way to both. Null when it will start with
    /// Windows or Windows doesn't say.
    /// </summary>
    public string? StartTypeWarning => !IsServiceConnected || HasStatusDetail || HasDriverWarning ? null : _runningStartType switch
    {
        ServiceStartType.Manual => LocalizationManager.Text("StartType_Warning_Manual"),
        ServiceStartType.Disabled => LocalizationManager.Text("StartType_Warning_Disabled"),
        _ => null
    };

    public bool HasStartTypeWarning => StartTypeWarning is not null;
    public bool CanSetStartWithWindows => HasStartTypeWarning && !_settingStartWithWindows;

    private void OnStartTypeWarningChanged()
    {
        OnPropertyChanged(nameof(StartTypeWarning));
        OnPropertyChanged(nameof(HasStartTypeWarning));
        OnPropertyChanged(nameof(CanSetStartWithWindows));
    }

    internal void ReadStartTypeWhileConnected()
    {
        var startType = ReadRunningStartType();
        if (startType == _runningStartType)
            return;
        _runningStartType = startType;
        OnStartTypeWarningChanged();
    }

    /// <summary>Sets the running service to start with Windows in one administrator step, and says how it went.</summary>
    public async Task SetStartWithWindowsAsync()
    {
        if (!CanSetStartWithWindows)
            return;
        _settingStartWithWindows = true;
        OnPropertyChanged(nameof(CanSetStartWithWindows));
        try
        {
            if (await RunElevated(ServiceStart.BuildStartWithWindowsInfo()) is not { } exitCode)
                return;
            if (exitCode != 0)
            {
                ShowError(LocalizationManager.Format("StartType_FixFailed", new Win32Exception(exitCode).Message));
                return;
            }
            ReadStartTypeWhileConnected();
            if (!HasStartTypeWarning)
                Notice.Show(new Notice(LocalizationManager.Text("StartType_Fixed")));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowError(LocalizationManager.Format("StartType_FixFailed", ex.Message));
        }
        finally
        {
            _settingStartWithWindows = false;
            OnPropertyChanged(nameof(CanSetStartWithWindows));
        }
    }

    /// <summary>The icon beside it: two bars for a pause, a warning sign for anything that's wrong.</summary>
    public string StatusGlyph => _statusTracker.Current.Paused ? "\uE769" : "\uE7BA";

    private Brush _statusColor = ThemeManager.GetBrush("MutedTextBrush");
    public Brush StatusColor
    {
        get => _statusColor;
        set => SetField(ref _statusColor, value);
    }

    private long _lastTotalDownloadBytes;
    private long _lastTotalUploadBytes;

    /// <summary>The part of the two above that didn't go over the internet, or null from a service that doesn't say.</summary>
    private (long Down, long Up)? _lastLocalSpeeds;

    /// <summary>Takes the speeds a snapshot has. What the chart and the tray icon show stays all of it.</summary>
    internal void ApplySpeeds(TrafficSnapshot snapshot)
    {
        _lastTotalDownloadBytes = snapshot.TotalDownloadBytesPerSecond;
        _lastTotalUploadBytes = snapshot.TotalUploadBytesPerSecond;
        _lastLocalSpeeds = snapshot is { InternetDownloadBytesPerSecond: { } down, InternetUploadBytesPerSecond: { } up }
            ? (_lastTotalDownloadBytes - down, _lastTotalUploadBytes - up)
            : null;
        ShowSpeeds();
    }

    private void ShowSpeeds()
    {
        TotalDownload = ProcessViewModel.FormatBytes(_lastTotalDownloadBytes - (_lastLocalSpeeds?.Down ?? 0));
        TotalUpload = ProcessViewModel.FormatBytes(_lastTotalUploadBytes - (_lastLocalSpeeds?.Up ?? 0));
        OnMetricHintsChanged();
    }

    private string _totalDownload = ProcessViewModel.FormatBytes(0);
    public string TotalDownload
    {
        get => _totalDownload;
        set
        {
            if (SetField(ref _totalDownload, value))
                OnPropertyChanged(nameof(DownloadSpeedName));
        }
    }

    public string DownloadSpeedName => LocalizationManager.Format("Metric_DownloadAutomation", DownloadCardText);

    private string _totalUpload = ProcessViewModel.FormatBytes(0);
    public string TotalUpload
    {
        get => _totalUpload;
        set
        {
            if (SetField(ref _totalUpload, value))
                OnPropertyChanged(nameof(UploadSpeedName));
        }
    }

    public string UploadSpeedName => LocalizationManager.Format("Metric_UploadAutomation", UploadCardText);

    private int _activeAppCount;

    /// <summary>The apps Active only would keep: those with traffic in the last few seconds.</summary>
    public int ActiveAppCount
    {
        get => _activeAppCount;
        set
        {
            if (SetField(ref _activeAppCount, value))
                OnPropertyChanged(nameof(ActiveAppsCardText));
        }
    }

    private int _activeRuleCount;
    public int ActiveRuleCount
    {
        get => _activeRuleCount;
        set
        {
            if (SetField(ref _activeRuleCount, value))
                OnPropertyChanged(nameof(ActiveRulesDisplay));
        }
    }

    public string ActiveRulesDisplay => LocalizationManager.Format("StatusBar_ActiveRules", ActiveRuleCount);

    private int _recentAlertCount;
    public int RecentAlertCount
    {
        get => _recentAlertCount;
        set
        {
            if (SetField(ref _recentAlertCount, value))
            {
                OnPropertyChanged(nameof(RecentAlertsDisplay));
                OnPropertyChanged(nameof(HasRecentAlerts));
            }
        }
    }

    public bool HasRecentAlerts => RecentAlertCount > 0;

    public string RecentAlertsDisplay => LocalizationManager.Format("StatusBar_RecentAlerts", RecentAlertCount);

    private bool _isAdmin;
    public bool IsAdmin
    {
        get => _isAdmin;
        set
        {
            if (SetField(ref _isAdmin, value))
            {
                OnPropertyChanged(nameof(CanElevate));
                OnPropertyChanged(nameof(CanControlEngine));
                OnPropertyChanged(nameof(PauseResumeTooltip));
                OnEditAccessChanged();
            }
        }
    }

    public bool CanElevate => !IsAdmin;

    public RulesViewModel RulesViewModel { get; }

    private string? ChangesRefused => _changesRefused;
    private string? _changesRefused;

    private string? EditHint => LimitMenu.EditHint(IsAdmin, ChangesRefused)
        ?? (IsServiceConnected ? null : LocalizationManager.Text("Edit_NotConnected"));

    private void UpdateRulesAccess()
    {
        RulesViewModel.CanEdit = EditHint is null;
        RulesViewModel.EditHint = EditHint;
        RulesViewModel.CanElevate = CanElevate;
        RulesViewModel.ChangesRefused = ChangesRefused;
    }

    private void OnEditAccessChanged()
    {
        AskMode.NotifyAccessChanged();
        OnLimitMenuChanged();
        UpdateRulesAccess();
        OnPropertyChanged(nameof(CanEditPcLimit));
        OnPropertyChanged(nameof(PcLimitButtonHint));
        OnProfilesAccessChanged();
    }

    private ProcessViewModel? _selectedProcess;
    public ProcessViewModel? SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (SetField(ref _selectedProcess, value))
                OnLimitMenuChanged();
        }
    }

    private IReadOnlyList<ProcessViewModel> _selectedProcesses = [];

    /// <summary>Every app selected in the list, which the right-click menu acts on together.</summary>
    public IReadOnlyList<ProcessViewModel> SelectedProcesses
    {
        get => _selectedProcesses;
        set
        {
            _selectedProcesses = value;
            OnLimitMenuChanged();
        }
    }

    private IReadOnlyList<ProcessViewModel> Selection =>
        _selectedProcesses.Count > 0 ? _selectedProcesses
        : SelectedProcess is { } one ? [one]
        : [];

    public bool CanEditLimits => LimitMenuHint is null;
    public bool CanStartPowerWatch => IsServiceConnected && Selection.Count == 1;
    public string? PowerWatchMenuHint => CanStartPowerWatch ? null : LocalizationManager.Text("PowerWatch_MenuDisabledHint");

    /// <summary>
    /// Tooltip on the limit menu items saying why they're unavailable, or null when they work.
    /// With several apps selected, one Windows protects doesn't turn the menu off: the change
    /// skips it and says why.
    /// </summary>
    public string? LimitMenuHint => EditHint
        ?? (LimitMenu.HintKey(IsAdmin, Selection.Count > 0) is { } key ? LocalizationManager.Text(key) : null)
        ?? (Selection.All(row => row.ProtectedReason is not null) ? Selection[0].ProtectedReason : null);

    /// <summary>
    /// The check mark on Leave out of the whole-PC limit: every selected app is left out. With only
    /// some of them left out it's unchecked, and picking it leaves out the rest.
    /// </summary>
    public bool SelectionSkipsPcLimit => Selection is { Count: > 0 } rows && rows.All(row =>
        _lastProcesses.Any(p => p.SkipsPcLimit
            && string.Equals(p.ProcessName, row.ProcessName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.ProcessPath, row.ProcessPath, StringComparison.OrdinalIgnoreCase)));

    private void OnLimitMenuChanged()
    {
        OnPropertyChanged(nameof(SelectionSkipsPcLimit));
        OnPropertyChanged(nameof(CanPinApps));
        OnPropertyChanged(nameof(SelectionIsPinned));
        OnPropertyChanged(nameof(CanEditLimits));
        OnPropertyChanged(nameof(LimitMenuHint));
        OnPropertyChanged(nameof(CanStartPowerWatch));
        OnPropertyChanged(nameof(PowerWatchMenuHint));
    }

    private readonly PcLimitCard _pcLimitCard = new();
    private readonly AppLimitActions _appLimits;

    /// <summary>The limit every app shares now, as the service last reported it: the active profile's own when it has one.</summary>
    public WholePcLimit PcLimit => _pcLimitCard.InForce;

    /// <summary>The limit for every profile without one of its own.</summary>
    internal WholePcLimit SharedPcLimit => _pcLimitCard.Limit;

    /// <summary>The active profile's own limit, or null when it has none.</summary>
    internal WholePcLimit? ProfilePcLimit => _pcLimitCard.ProfileLimit;
    public string PcLimitDisplay => IsServiceConnected ? _pcLimitCard.Display : LocalizationManager.Text("PcLimit_Unknown");
    public string PcLimitHint => IsServiceConnected ? _pcLimitCard.Hint
        : _pcLimitCard.Error ?? LocalizationManager.Text("Metric_Waiting");
    public bool PcLimitHintIsError => _pcLimitCard.Error is not null;
    public bool CanEditPcLimit => EditHint is null;
    public string? PcLimitButtonHint => EditHint;

    private void OnPcLimitChanged(bool changed = true)
    {
        if (!changed)
            return;
        OnPropertyChanged(nameof(PcLimit));
        OnPropertyChanged(nameof(PcLimitDisplay));
        OnPropertyChanged(nameof(PcLimitHint));
        OnPropertyChanged(nameof(PcLimitHintIsError));
    }

    public async Task ChangePcLimitAsync(WholePcLimitChange change)
    {
        if (change.IsEmpty)
            return;
        var reply = _client.State == ConnectionState.Connected
            ? await _client.SendCommandAsync($"CHANGE_PC_LIMIT {JsonSerializer.Serialize(change, JsonOptions)}")
            : null;
        _pcLimitCard.Answered(reply, change.ApplyTo(_pcLimitCard.Limit));
        OnPcLimitChanged();
        ShowIfNotSaved(reply);
    }

    /// <summary>Gives a profile a whole-PC limit of its own, or takes it away with null. False, with why shown, when it didn't take.</summary>
    public async Task<bool> SetProfilePcLimitAsync(string name, WholePcLimit? limit)
    {
        var (error, reply) = await SendProfileCommandAsync(ProfilePcLimitCommand(name, limit));
        if (error is not null)
            ShowError(error);
        else
            ShowIfNotSaved(reply);
        return error is null;
    }

    private static string ProfilePcLimitCommand(string name, WholePcLimit? limit) =>
        $"SET_PROFILE_PC_LIMIT {JsonSerializer.Serialize(new { name, limit }, JsonOptions)}";

    /// <summary>What the whole-PC limit's dialog offers to help pick one.</summary>
    public PcLimitHelp PcLimitHelp => new(
        async () =>
        {
            var reply = await _client.SendCommandAsync("PC_LIMIT_SUGGESTION");
            return reply is null || RulesViewModel.ErrorOf(reply) is not null
                ? null
                : JsonSerializer.Deserialize<PcLimitSuggestion>(reply, JsonOptions);
        },
        () => new RoundTripCheck(RoundTripCheck.PingServerAsync,
            _ => Task.FromResult(_lastTotalDownloadBytes - (_lastLocalSpeeds?.Down ?? 0))));

    private DiagnosticInfo? _engineStatus;

    /// <summary>Latest non-secret service diagnostics reported by STATUS, or null while disconnected.</summary>
    public DiagnosticInfo? EngineDiagnostics => _engineStatus;

    public async Task<AutoPauseConfig?> GetAutoPauseConfigAsync()
    {
        var reply = await _client.SendCommandAsync("AUTO_PAUSE");
        if (reply is null || RulesViewModel.ErrorOf(reply) is not null)
            return null;
        return AutoPauseConfig.TryParseJson(reply, out var config, out _) ? config : null;
    }

    public async Task<string?> SaveAutoPauseConfigAsync(AutoPauseConfig config)
    {
        var payload = JsonSerializer.Serialize(config.Normalized(), JsonOptions);
        var reply = await _client.SendCommandAsync($"SET_AUTO_PAUSE {payload}");
        if (reply is null)
            return LocalizationManager.Text("Engine_ConnectionLost");
        if (RulesViewModel.ErrorOf(reply) is { } err)
            return err;
        if (!AutoPauseConfig.TryParseJson(reply, out _, out var parseError))
            return parseError ?? LocalizationManager.Text("Settings_InvalidServiceResponse");
        ShowIfNotSaved(reply);
        return null;
    }

    /// <summary>The networks set as metered, or null when the service doesn't say, like one from before they could be.</summary>
    public async Task<MeteredNetworks?> GetMeteredNetworksAsync() =>
        MeteredNetworksIn(await _client.SendCommandAsync("METERED_NETWORKS"));

    public async Task SaveMeteredNetworksAsync(MeteredNetworks networks)
    {
        var reply = await _client.SendCommandAsync($"SET_METERED_NETWORKS {JsonSerializer.Serialize(networks, JsonOptions)}");
        if (reply is null)
            ShowError(LocalizationManager.Text("Engine_ConnectionLost"));
        else if (MeteredNetworksIn(reply) is null)
            ShowError(RulesViewModel.ErrorOf(reply) ?? LocalizationManager.Text("Settings_InvalidServiceResponse"));
        else
            ShowIfNotSaved(reply);
    }

    /// <summary>Turns the REST API on or off, from now on and after restarts.</summary>
    public async Task SetRestApiAsync(bool on)
    {
        var reply = await _client.SendCommandAsync("SET_REST_API " + JsonSerializer.Serialize(new { on }, JsonOptions));
        if (reply is null)
            ShowError(LocalizationManager.Text("Engine_ConnectionLost"));
        else if (RulesViewModel.ErrorOf(reply) is { } error)
            ShowError(error);
    }

    private static MeteredNetworks? MeteredNetworksIn(string? reply)
    {
        if (reply is null || RulesViewModel.ErrorOf(reply) is not null)
            return null;
        try
        {
            return MeteredNetworks.Parse(reply);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Saves the whole setup to <paramref name="path"/>. Null when that worked, or why it didn't.</summary>
    public async Task<string?> BackUpSetupAsync(string path)
    {
        var reply = await _client.SendCommandAsync("BACKUP");
        if (RulesViewModel.ErrorOf(reply) is { } error)
            return error;
        try
        {
            using var backup = JsonDocument.Parse(reply!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(backup, BackupFileOptions));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LocalizationManager.Format("Rules_FileError", ex.Message);
        }
    }

    /// <summary>
    /// Puts the backup in <paramref name="path"/> in place of the setup and says how much changed.
    /// Undo puts back what was there, when the service could say what that was.
    /// </summary>
    public async Task RestoreSetupAsync(string path)
    {
        // The service hangs up on a longer request, which read as a lost connection, and a huge
        // file would have been read whole first.
        var tooBig = LocalizationManager.Format("Setup_RestoreTooBig", Path.GetFileName(path),
            ByteFormatting.FormatBytes(IpcProtocol.MaxElevatedRequestLength));
        string backup;
        try
        {
            if (new FileInfo(path).Length > IpcProtocol.MaxElevatedRequestLength)
            {
                ShowError(tooBig);
                return;
            }
            using var file = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            // Over the pipe it goes on one line.
            backup = JsonSerializer.Serialize(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowError(LocalizationManager.Format("Rules_FileError", ex.Message));
            return;
        }
        // Escaped names can make the line longer than the file.
        if ("RESTORE ".Length + backup.Length > IpcProtocol.MaxElevatedRequestLength)
        {
            ShowError(tooBig);
            return;
        }
        var before = await _client.SendCommandAsync("BACKUP");
        if (await SendRestoreAsync(backup) is not { } reply)
            return;

        var (_, was, now) = JsonSerializer.Deserialize<RestoreResult>(reply, JsonOptions)!;
        var notice = ViewModels.Notice.ForChange(LocalizationManager.Format("Setup_Restored", Path.GetFileName(path),
            now.Rules, was.Rules, now.Alerts, was.Alerts, now.Profiles, was.Profiles), reply);
        Notice.Show(before is null || RulesViewModel.ErrorOf(before) is not null ? notice : notice with
        {
            ActionText = LocalizationManager.Text("Rules_Undo"),
            Action = async () =>
            {
                if (await SendRestoreAsync(before) is { } undone)
                    Notice.Show(ViewModels.Notice.ForChange(LocalizationManager.Text("Setup_RestoreUndone"), undone));
            }
        });
    }

    /// <summary>The service's reply, or null after showing why it didn't restore.</summary>
    private async Task<string?> SendRestoreAsync(string backup)
    {
        var reply = await _client.SendCommandAsync($"RESTORE {backup}");
        if (reply is null || RulesViewModel.ErrorOf(reply) is not null)
        {
            ShowError(reply is null ? LocalizationManager.Text("Engine_ConnectionLost") : RulesViewModel.ErrorOf(reply)!);
            return null;
        }
        await RulesViewModel.RefreshAsync();
        return reply;
    }

    /// <summary>How long the service keeps history, which Settings shows and changes.</summary>
    internal HistoryRetentionEditor HistorySettings { get; }

    public ObservableCollection<string> Profiles { get; } = [ProfilesState.DefaultProfileName];
    private string _activeProfile = ProfilesState.DefaultProfileName;
    private bool _profileCommandRunning;

    public string ActiveProfile
    {
        get => _activeProfile;
        private set
        {
            if (SetField(ref _activeProfile, value))
            {
                RulesViewModel.ActiveProfile = value;
                OnPropertyChanged(nameof(CanDeleteActiveProfile));
                OnPropertyChanged(nameof(ProfileDeleteHint));
                ProfilesChanged?.Invoke();
            }
        }
    }

    public bool CanManageProfiles => EditHint is null && (_client.State == ConnectionState.Connected || MarketingCapture.IsEnabled) && !_profileCommandRunning;
    public bool CanDeleteActiveProfile => CanManageProfiles && !ProfilesState.IsDefaultName(ActiveProfile);
    public string? ProfileHint => EditHint;
    public string ProfileAddHint => ProfileHint ?? LocalizationManager.Text("Profile_AddHint");
    public string ProfileDeleteHint => ProfileHint ?? LocalizationManager.Text("Profile_DeleteHint");
    public string ProfileTriggersHint => ProfileHint ?? LocalizationManager.Text("Profile_TriggersHint");
    public string ProfileMenuHint => ProfileHint ?? LocalizationManager.Text("Profile_MenuAutomation");
    public event Action? ProfilesChanged;

    /// <summary>What the service last said about the profiles: what switches to each, and what chose the active one.</summary>
    private ProfilesSnapshot _profilesSnapshot = new();

    /// <summary>The profile list as the pickers show it: Automatic first when a program or network can switch the profile.</summary>
    public ObservableCollection<string> ProfileChoices { get; } = [ProfilesState.DefaultProfileName];

    public string SelectedProfileChoice => HasProfileTriggers && _profilesSnapshot.Automatic ? ProfileText.Automatic : ActiveProfile;

    private bool HasProfileTriggers => _profilesSnapshot.Profiles.Any(p => p.Programs.Count > 0 || p.Networks.Count > 0);

    /// <summary>What chose the active profile. Null while no program or network can, since it's always the one picked then.</summary>
    public string? ProfileReason => HasProfileTriggers && _profilesSnapshot.Choice is { } choice ? ProfileText.ReasonOf(ActiveProfile, choice) : null;
    public bool HasProfileReason => ProfileReason is not null;

    /// <summary>The profiles with what switches to each, for the dialog that changes it.</summary>
    internal IReadOnlyList<ProfileSummary> ProfileDetails => _profilesSnapshot.Profiles;

    /// <summary>Automatic stands until someone picks a profile. With nothing listed yet, listing something is how it's asked for.</summary>
    internal bool WantsAutomaticProfile => !HasProfileTriggers || _profilesSnapshot.Automatic;

    /// <summary>True when the list changed, which leaves a picker without its selection.</summary>
    private bool ShowProfileChoices()
    {
        List<string> choices = HasProfileTriggers ? [ProfileText.Automatic, .. Profiles] : [.. Profiles];
        bool changed = !choices.SequenceEqual(ProfileChoices, StringComparer.Ordinal);
        if (changed)
        {
            ProfileChoices.Clear();
            foreach (var choice in choices)
                ProfileChoices.Add(choice);
        }
        OnPropertyChanged(nameof(SelectedProfileChoice));
        OnPropertyChanged(nameof(ProfileReason));
        OnPropertyChanged(nameof(HasProfileReason));
        return changed;
    }

    /// <summary>Saves what switches to the profiles in <paramref name="changed"/>, then turns Automatic on or off.</summary>
    /// <param name="automatic">Null leaves it as it is.</param>
    public async Task SaveProfileTriggersAsync(IReadOnlyDictionary<string, ProfileTriggers> changed, bool? automatic)
    {
        string? error = null, reply = null;
        foreach (var (name, triggers) in changed)
        {
            (error, reply) = await SendProfileCommandAsync(
                $"SET_PROFILE_TRIGGERS {JsonSerializer.Serialize(new { name, triggers.Programs, triggers.Networks }, JsonOptions)}");
            if (error is not null)
                break;
        }
        if (error is null && automatic is { } on && on != _profilesSnapshot.Automatic)
            (error, reply) = await UseProfileAsync(on ? ProfileText.Automatic : ActiveProfile);
        if (error is not null)
            ShowError(error);
        else if (reply is not null)
            Notice.Show(ViewModels.Notice.ForChange(LocalizationManager.Text("Profile_TriggersSaved"), reply));
    }

    private void OnProfilesAccessChanged()
    {
        ShowProfileChoices();
        OnPropertyChanged(nameof(CanManageProfiles));
        OnPropertyChanged(nameof(CanDeleteActiveProfile));
        OnPropertyChanged(nameof(ProfileHint));
        OnPropertyChanged(nameof(ProfileAddHint));
        OnPropertyChanged(nameof(ProfileTriggersHint));
        OnPropertyChanged(nameof(ProfileDeleteHint));
        OnPropertyChanged(nameof(ProfileMenuHint));
        ProfilesChanged?.Invoke();
    }

    internal bool ApplyProfilesReply(string? reply)
    {
        if (reply is null || RulesViewModel.ErrorOf(reply) is not null)
            return false;
        ProfilesSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<ProfilesSnapshot>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }
        if (snapshot is null)
            return false;

        var names = snapshot.Profiles
            .Select(p => p.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
            names.Add(ProfilesState.DefaultProfileName);

        bool listChanged = names.Count != Profiles.Count
            || !names.SequenceEqual(Profiles, StringComparer.Ordinal);
        if (listChanged)
        {
            Profiles.Clear();
            foreach (var name in names)
                Profiles.Add(name);
        }

        var nextActive = string.IsNullOrWhiteSpace(snapshot.ActiveProfile)
            ? ProfilesState.DefaultProfileName
            : snapshot.ActiveProfile;
        bool activeChanged = !string.Equals(_activeProfile, nextActive, StringComparison.Ordinal);
        _activeProfile = nextActive;
        bool automaticChanged = snapshot.Automatic != _profilesSnapshot.Automatic;
        _profilesSnapshot = snapshot;
        OnPcLimitChanged(_pcLimitCard.ReportProfile(snapshot.Profiles.Find(p => p.IsActive)));
        bool choicesChanged = ShowProfileChoices();
        if (listChanged || activeChanged || automaticChanged || choicesChanged)
        {
            RulesViewModel.ActiveProfile = nextActive;
            OnPropertyChanged(nameof(ActiveProfile));
            OnPropertyChanged(nameof(CanDeleteActiveProfile));
            OnPropertyChanged(nameof(ProfileDeleteHint));
            ProfilesChanged?.Invoke();
        }
        return true;
    }

    /// <summary>
    /// Switches from the tray, which shows what comes back in a balloon: why it didn't switch, or
    /// that the switch couldn't be saved. Null when there's nothing to say.
    /// </summary>
    public async Task<string?> SwitchProfileAsync(string name)
    {
        var (error, reply) = await UseProfileAsync(name);
        return error ?? (ServiceProblem.NotSavedIn(reply) is { } problem ? ServiceProblemText.Of(problem) : null);
    }

    private Task<(string? Error, string? Reply)> UseProfileAsync(string name) =>
        SendProfileCommandAsync(name == ProfileText.Automatic
            ? """USE_PROFILE {"automatic":true}"""
            : $"USE_PROFILE {JsonSerializer.Serialize(new { name }, JsonOptions)}");

    private Task<(string? Error, string? Reply)> CreateProfileAsync(string name) =>
        SendProfileCommandAsync($"ADD_PROFILE {JsonSerializer.Serialize(new { name }, JsonOptions)}");

    /// <summary>Makes the profile and switches to it, so its first rule can go in right away.</summary>
    private async Task<(string? Error, string? Reply)> CreateAndUseProfileAsync(string name)
    {
        var created = await CreateProfileAsync(name);
        return created.Error is null ? await UseProfileAsync(name) : created;
    }

    public async Task AddProfileAsync(string name)
    {
        var (error, reply) = await CreateAndUseProfileAsync(name);
        Notice.Show(ViewModels.Notice.ForChange(error ?? LocalizationManager.Format("Profile_Created", name), reply, isError: error is not null));
    }

    public async Task PickProfileAsync(string name)
    {
        var (error, reply) = await UseProfileAsync(name);
        if (error is not null)
            ShowError(error);
        else
            ShowIfNotSaved(reply);
    }

    /// <summary>
    /// Deletes the active profile right away. The service keeps the rules made for it, so making
    /// the profile again brings it all back, which is what Undo does.
    /// </summary>
    public async Task DeleteActiveProfileAsync()
    {
        if (!CanDeleteActiveProfile)
            return;
        var name = ActiveProfile;
        var before = _profilesSnapshot;
        var (error, reply) = await SendProfileCommandAsync($"DELETE_PROFILE {JsonSerializer.Serialize(new { name }, JsonOptions)}");
        if (error is not null)
        {
            ShowError(error);
            return;
        }
        Notice.Show(ViewModels.Notice.ForChange(LocalizationManager.Format("Profile_Deleted", name), reply) with
        {
            ActionText = LocalizationManager.Text("Rules_Undo"),
            Action = () => RestoreProfileAsync(name, before)
        });
    }

    /// <param name="before">The profiles as they were, so what switched to this one comes back with it.</param>
    private async Task RestoreProfileAsync(string name, ProfilesSnapshot before)
    {
        // One a program or network had switched to comes back by itself, over the same profile as before.
        bool switchedTo = before.Choice is { By: ProfileChooser.Program or ProfileChooser.Network };
        var (error, reply) = switchedTo ? await CreateProfileAsync(name) : await CreateAndUseProfileAsync(name);
        if (error is null
            && before.Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } was
            && (was.Programs.Count > 0 || was.Networks.Count > 0))
        {
            (error, reply) = await SendProfileCommandAsync(
                $"SET_PROFILE_TRIGGERS {JsonSerializer.Serialize(new { name, was.Programs, was.Networks }, JsonOptions)}");
        }
        if (error is null && before.Profiles.Find(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.PcLimit is { } limit)
            (error, reply) = await SendProfileCommandAsync(ProfilePcLimitCommand(name, limit));
        if (error is null && before.Automatic && !switchedTo)
            (error, reply) = await UseProfileAsync(ProfileText.Automatic);
        Notice.Show(ViewModels.Notice.ForChange(error ?? LocalizationManager.Format("Profile_Restored", name), reply, isError: error is not null));
    }

    /// <summary>Why it didn't go through, or null and the service's reply.</summary>
    private async Task<(string? Error, string? Reply)> SendProfileCommandAsync(string command)
    {
        if (!CanManageProfiles)
            return (ProfileHint ?? LocalizationManager.Text("Engine_ConnectionLost"), null);

        _profileCommandRunning = true;
        OnProfilesAccessChanged();
        try
        {
            var reply = await _client.SendCommandAsync(command);
            if (reply is null)
            {
                OnDisconnected();
                return (LocalizationManager.Text("Engine_ConnectionLost"), null);
            }
            if (RulesViewModel.ErrorOf(reply) is { } err)
                return (err, null);
            ApplyProfilesReply(reply);
            _ = RulesViewModel.RefreshAsync();
            return (null, reply);
        }
        finally
        {
            _profileCommandRunning = false;
            OnProfilesAccessChanged();
        }
    }

    private bool _engineCommandRunning;

    public bool IsPaused => _engineStatus?.Paused == true;
    public bool StayPaused => _engineStatus?.StayPaused == true;

    /// <summary>The network the service last said the PC is on. Null until it has said.</summary>
    public NetworkState? CurrentNetwork => _engineStatus?.Network;

    /// <summary>Which network counts as metered because the user said so. Null when none does.</summary>
    public string? MeteredReason => CurrentNetwork?.MeteredByUser is { } name ? LocalizationManager.Format("Status_MeteredByUser", name) : null;
    public bool HasMeteredReason => MeteredReason is not null;
    public bool CanControlEngine => IsAdmin && (_client.State == ConnectionState.Connected || MarketingCapture.IsEnabled) && !_engineCommandRunning;
    public string PauseResumeDisplay => LocalizationManager.Text(IsPaused ? "Action_Resume" : "Action_Pause");
    public string PauseResumeTooltip => IsAdmin
        ? LocalizationManager.Text(IsPaused ? "Pause_ResumeHint" : "Pause_PauseHint")
        : LocalizationManager.Text("Menu_AdminRequired");

    public event Action? EngineStateChanged;
    public event Action<TrayNotice>? TrayNoticeRaised;
    public event Action<PowerWatchAction, string, TimeSpan>? PowerWatchRestoreRequested;

    private readonly TransferPowerWatch _powerWatch = new(maxGap: TransferPowerWatch.MaxCheckGap);
    internal Action<PowerWatchAction> ExecutePowerAction { get; set; } = TransferPowerWatch.ExecuteSystemPowerAction;
    internal bool IsEditingPowerWatch { get; set; }

    public TransferPowerWatchConfig? PowerWatchConfig => _powerWatch.Config;
    public bool HasPowerWatch => _powerWatch.IsActive;
    public bool IsPowerWatchFinalWarning => _powerWatch.IsFinalWarning;
    public string PowerWatchBannerText => _powerWatch.FormatBannerText();

    public void StartPowerWatch(TransferPowerWatchConfig config)
    {
        _powerWatch.Start(config);
        NotifyPowerWatchChanged();
    }

    public void UpdatePowerWatch(TransferPowerWatchConfig config)
    {
        _powerWatch.Update(config);
        NotifyPowerWatchChanged();
    }

    /// <summary>What a copy of the app started as administrator needs to carry the watch on, or null when there's none.</summary>
    internal PowerWatchHandOver? PowerWatchToHandOver =>
        _powerWatch is { IsActive: true, Config: { } config }
            ? new PowerWatchHandOver(config, _powerWatch.Phase != PowerWatchPhase.WaitingForTraffic)
            : null;

    internal void TakeOverPowerWatch(PowerWatchHandOver watch)
    {
        _powerWatch.TakeOver(watch.Config, watch.Armed);
        NotifyPowerWatchChanged();
    }

    public void CancelPowerWatch()
    {
        _powerWatch.Cancel();
        NotifyPowerWatchChanged();
    }

    internal void TickPowerWatch(IReadOnlyList<ProcessTrafficInfo> processes)
    {
        if (!_powerWatch.IsActive || IsEditingPowerWatch)
            return;

        // A paused or stopped engine counts nothing, so every transfer looks finished.
        if (_engineStatus is { Paused: true } or { Running: false })
        {
            _powerWatch.OnServiceDisconnected();
            NotifyPowerWatchChanged();
            return;
        }

        var result = _powerWatch.Tick(processes);
        NotifyPowerWatchChanged();

        if (result.ShouldRestoreFromTray && _powerWatch.Config is { } cfg)
        {
            PowerWatchRestoreRequested?.Invoke(result.Action, cfg.ProcessName, _powerWatch.Remaining);
        }
        else if (result.ShouldExecuteAction)
        {
            try
            {
                ExecutePowerAction(result.Action);
            }
            catch (Exception ex)
            {
                TrayNoticeRaised?.Invoke(new TrayNotice("PowerWatch_FailedTitle", ex.Message, IsWarning: true));
            }
        }
    }

    private void NotifyPowerWatchChanged()
    {
        OnPropertyChanged(nameof(HasPowerWatch));
        OnPropertyChanged(nameof(IsPowerWatchFinalWarning));
        OnPropertyChanged(nameof(PowerWatchBannerText));
    }

    public Task PauseAsync(bool stayPaused) =>
        RunEngineCommandAsync(EnginePause.PauseCommand(stayPaused),
            (reply, status) => EnginePause.AfterPause(reply, status, stayPaused));

    /// <summary>Pauses until the engine resumes by itself after <paramref name="minutes"/>.</summary>
    public Task PauseForAsync(int minutes) =>
        RunEngineCommandAsync(EnginePause.PauseCommand(stayPaused: false, minutes),
            (reply, status) => EnginePause.AfterPause(reply, status));

    public Task ResumeAsync() => RunEngineCommandAsync(EnginePause.ResumeCommand, EnginePause.AfterResume);

    private async Task RunEngineCommandAsync(string command, Func<string?, DiagnosticInfo?, TrayNotice> describe)
    {
        if (!CanControlEngine)
            return;

        _engineCommandRunning = true;
        OnPropertyChanged(nameof(CanControlEngine));
        try
        {
            var reply = await _client.SendCommandAsync(command);
            var status = ServiceStatusTracker.ParseDiagnostics(reply);
            if (status is not null)
            {
                _statusTracker.StatusReceived(status);
                ApplyEngineStatus(status, announceUnload: false);
            }

            TrayNoticeRaised?.Invoke(describe(reply, status));
            if (reply is null)
                OnDisconnected();
        }
        finally
        {
            _engineCommandRunning = false;
            OnPropertyChanged(nameof(CanControlEngine));
        }
    }

    internal void ApplyEngineStatus(DiagnosticInfo? status, bool announceUnload)
    {
        var previous = _engineStatus;
        _engineStatus = status;
        RulesViewModel.Network = status?.Network;
        RulesViewModel.IsEnginePaused = IsPaused;
        // What couldn't be saved has been since, from here or from onl.
        if (previous?.Problem?.Kind == ServiceProblemKinds.Change && status is not null
            && status.Problem?.Kind != ServiceProblemKinds.Change)
            Notice.DismissNotSaved();

        if (announceUnload && status is not null && EnginePause.AfterPoll(previous, status) is { } notice)
            TrayNoticeRaised?.Invoke(notice);
        // A pause or resume says how it went itself, so only a poll announces an engine that stopped.
        if (status is not null && _tray.EngineReported(status, announceUnload) is { } stopped)
            TrayNoticeRaised?.Invoke(stopped);
        UpdateTrayTooltip();
        if (previous?.Paused != status?.Paused || previous?.StayPaused != status?.StayPaused)
        {
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(StayPaused));
            OnPropertyChanged(nameof(PauseResumeDisplay));
            OnPropertyChanged(nameof(PauseResumeTooltip));
            EngineStateChanged?.Invoke();
        }
        OnPropertyChanged(nameof(CanControlEngine));
        if (previous?.Network?.MeteredByUser != status?.Network?.MeteredByUser)
        {
            OnPropertyChanged(nameof(MeteredReason));
            OnPropertyChanged(nameof(HasMeteredReason));
        }
        if (previous?.DriverBlockWarnedAt != status?.DriverBlockWarnedAt)
            OnDriverWarningChanged();
        if (status is not null && status.ChangesRefused != _changesRefused)
        {
            _changesRefused = status.ChangesRefused;
            OnEditAccessChanged();
        }
        UpdateServiceConnected();
    }

    private readonly TrayStatus _tray = new();
    private IReadOnlyList<ProcessTrafficInfo> _lastProcesses = [];

    private string _trayTooltip = TrayStatus.Tooltip(connected: false, status: null, limitsInForce: 0);

    /// <summary>What the tray icon says: the PC's speeds and how many limits hold, or that the engine is paused or stopped.</summary>
    public string TrayTooltip
    {
        get => _trayTooltip;
        private set => SetField(ref _trayTooltip, value);
    }

    /// <summary>The service answers when it sent a status, or when the pill says connected without one.</summary>
    private void UpdateTrayTooltip() => TrayTooltip = TrayStatus.Tooltip(
        connected: _engineStatus is not null || _statusTracker.Current.State == ConnectionState.Connected,
        _engineStatus,
        TrayStatus.LimitsInForce(_lastProcesses, PcLimit),
        _lastTotalDownloadBytes, _lastTotalUploadBytes);

    /// <summary>
    /// A notice for each data cap used up since the last look, read every few polls. The Rules tab
    /// says what such a cap does.
    /// </summary>
    private async Task PollQuotasAsync()
    {
        var reply = await _client.SendCommandAsync("QUOTAS");
        RulesViewModel.QuotasReported(reply);
        foreach (var notice in _tray.QuotasReported(reply))
            TrayNoticeRaised?.Invoke(notice);
    }

    private string _permissionDisplay = string.Empty;
    public string PermissionDisplay
    {
        get => _permissionDisplay;
        set => SetField(ref _permissionDisplay, value);
    }

    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly UpdateChecker? _updates;
    private readonly DispatcherTimer? _updateTimer;
    private readonly CancellationTokenSource _updateCts = new();
    private UpdateInfo? _availableUpdate;

    /// <summary>Whether Settings can turn the check for new versions on or off. Policy can decide it instead.</summary>
    public bool CanToggleUpdates => _updates is { DisabledByPolicy: false };

    /// <summary>Whether the app checks for new versions.</summary>
    public bool UpdatesEnabled => _updates?.Enabled == true;

    public bool IsUpdateAvailable => _availableUpdate is not null;

    public string UpdateAvailableDisplay => _availableUpdate is { } update
        ? LocalizationManager.Format("Update_Available", update.Version.ToString(3))
        : string.Empty;

    private static readonly Version AppVersion = typeof(MainViewModel).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>How much of the update is downloaded, in percent, or null when none is being installed.</summary>
    private int? _updateDownloaded;
    public bool CanInstallUpdate => _updateDownloaded is null;

    public string UpdateInstallDisplay => _updateDownloaded is { } percent
        ? LocalizationManager.Format("Update_Downloading", percent)
        : LocalizationManager.Text("Update_Install");

    public HistoryViewModel HistoryViewModel { get; }
    public ConnectionLogViewModel ConnectionLogViewModel { get; }
    public bool IsConnectionLogActive { get; set; }
    public bool IsRulesTabActive { get; set; }

    // Forwarded AskMode properties/events so existing XAML bindings and code-behind stay unchanged.
    public bool AskModeEnabled => AskMode.AskModeEnabled;
    public bool AskWhenMetered => AskMode.AskWhenMetered;
    public string? AskOnReason => AskMode.AskOnReason;
    public bool HasAskOnReason => AskMode.HasAskOnReason;
    public IReadOnlyList<AskPrompt> AskPending => AskMode.AskPending;
    public bool HasAskPending => AskMode.HasAskPending;
    public string AskPendingDisplay => AskMode.AskPendingDisplay;
    public bool CanChangeAskMode => AskMode.CanChangeAskMode;
    public string AskModeHint => AskMode.AskModeHint;
    public string AskWhenMeteredHint => AskMode.AskWhenMeteredHint;

    public event Action? AskPromptsArrived
    {
        add => AskMode.AskPromptsArrived += value;
        remove => AskMode.AskPromptsArrived -= value;
    }

    public async Task SetAskModeAsync(bool enabled) =>
        ShowLimitOutcome(await AskMode.SetAskModeAsync(enabled));

    public async Task SetAskWhenMeteredAsync(bool on) =>
        ShowLimitOutcome(await AskMode.SetAskWhenMeteredAsync(on));

    public Task<string?> AnswerAskAsync(AskAnswer answer) => AskMode.AnswerAskAsync(answer);

    public MainViewModel()
    {
        ProcessesView = CollectionViewSource.GetDefaultView(Processes);
        // Each row keeps what the view last decided for it, so a poll can tell whether that changed.
        ProcessesView.Filter = item =>
        {
            if (item is not ProcessViewModel row)
                return false;
            var shown = MatchesProcessFilter(row, ProcessSearchText, ShowActiveOnly, DateTime.UtcNow);
            row.ShownByFilter = shown;
            return shown;
        };

        AskMode = new AskModeViewModel(
            command => _client.SendCommandAsync(command),
            () => _client.State == ConnectionState.Connected,
            () => EditHint);
        AskMode.PropertyChanged += OnAskModePropertyChanged;
        AskMode.NoticeRaised += Notice.Show;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick += async (_, _) => await PollServiceAsync();

        _reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _reconnectTimer.Tick += async (_, _) => await TryConnectAsync();

        HistoryViewModel = new HistoryViewModel(_client);
        ConnectionLogViewModel = new ConnectionLogViewModel(_client);
        RulesViewModel = new RulesViewModel(command => _client.SendCommandAsync(command));
        HistoryViewModel.NoticeRaised += Notice.Show;
        HistorySettings = new HistoryRetentionEditor(command => _client.SendCommandAsync(command), Notice);
        ConnectionLogViewModel.NoticeRaised += Notice.Show;
        RulesViewModel.NoticeRaised += Notice.Show;
        _appLimits = new AppLimitActions(command => _client.SendCommandAsync(command), () => _engineStatus);

        _statusTracker.Changed += ApplyStatus;
        ThemeManager.ThemeChanged += OnThemeChanged;
        TextScale.Changed += Chart.ApplyTheme;
        LocalizationManager.CultureChanged += OnCultureChanged;
        DisplayUnits.UnitChanged += OnDisplayUnitChanged;
        Chart.ApplyTheme();
        DetectAdmin();
        if (!MarketingCapture.IsEnabled)
        {
            var saved = UiPreferences.Load();
            _pinnedApps.UnionWith(saved.PinnedApps ?? []);
            if (saved.AppSortColumn is { } column)
                _order.SortBy(column, saved.AppSortDirection);

            _updates = new UpdateChecker(UpdateHttp, UiPaths.SettingsFile("update-check.json"), UpdateChecker.PolicyDisablesChecks);
            if (!_updates.DisabledByPolicy)
            {
                _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
                _updateTimer.Tick += async (_, _) => await CheckForUpdateAsync();
                _updateTimer.Start();
            }
        }

        RefreshLocalizedStrings();
        if (MarketingCapture.IsEnabled)
        {
            ApplyMarketingFixture();
        }
        else
        {
            _ = TryConnectAsync();
            _ = CheckForUpdateAsync();
        }
    }

    private void OnAskModePropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        OnPropertyChanged(e.PropertyName);

    private async Task CheckForUpdateAsync()
    {
        if (_updates is null) return;
        try
        {
            if (CanInstallUpdate)
                UpdateInstaller.RemoveDownloads();
            SetAvailableUpdate(await _updates.CheckAsync(AppVersion, _updateCts.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SetAvailableUpdate(UpdateInfo? update)
    {
        if (Equals(_availableUpdate, update)) return;
        _availableUpdate = update;
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(UpdateAvailableDisplay));
    }

    public void SetUpdatesEnabled(bool enable)
    {
        if (_updates is not { DisabledByPolicy: false } || _updates.Enabled == enable) return;
        _updates.SetEnabled(enable);
        OnPropertyChanged(nameof(UpdatesEnabled));
        if (enable)
            _ = CheckForUpdateAsync();
        else
            SetAvailableUpdate(null);
    }

    /// <summary>Downloads the setup of the latest release, checks it and starts it. Only the Update button calls this.</summary>
    public async Task InstallUpdateAsync()
    {
        if (!CanInstallUpdate || _updates is null)
            return;
        SetUpdateDownloaded(0);
        Notice.Show(new Notice(LocalizationManager.Text("Update_Working"), Stays: true));
        try
        {
            using var installer = new UpdateInstaller(_updates.DisabledByPolicy);
            var install = new UpdateInstall(installer, setup => Process.Start(setup)?.Dispose());
            // A report can arrive after the outcome.
            var progress = new Progress<int>(percent => SetUpdateDownloaded(CanInstallUpdate ? null : percent));
            Notice.Show(await install.RunAsync(AppVersion, progress, _updateCts.Token));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            SetUpdateDownloaded(null);
        }
    }

    private void SetUpdateDownloaded(int? percent)
    {
        _updateDownloaded = percent;
        OnPropertyChanged(nameof(CanInstallUpdate));
        OnPropertyChanged(nameof(UpdateInstallDisplay));
    }

    public void OpenReleasePage() => OpenPage(UpdateChecker.ReleasesPage);

    /// <summary>What to do before Windows blocks the driver.</summary>
    public void OpenDriverGuide() => OpenPage(DriverBlockEvents.PlannedBlockGuide);

    private void OpenPage(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowError(LocalizationManager.Format("Update_OpenFailed", address, ex.Message));
        }
    }

    private bool _makingDiagnostics;
    public bool CanMakeDiagnostics => !_makingDiagnostics;

    /// <summary>
    /// Says where the file went, what it left out, what to check on this PC, or why it failed. The
    /// tooltip has each part left out and each thing to check on its own line.
    /// </summary>
    private void ShowDiagnostics(DiagnosticsOutcome outcome) => Notice.Show(new Notice(
        outcome.Message,
        outcome.IsError,
        outcome.Warnings.Count == 0 && outcome.Cautions is not { Count: > 0 } ? null
            : string.Join(Environment.NewLine,
                new[] { outcome.Message, string.Empty }.Concat(outcome.Warnings).Concat(outcome.Cautions ?? [])),
        Stays: _makingDiagnostics));

    /// <summary>
    /// Makes the diagnostics file <c>onl diagnose</c> makes and shows it in Explorer. It works with
    /// the service gone too: what the service would have said is named as left out.
    /// </summary>
    public async Task MakeDiagnosticsFileAsync()
    {
        if (_makingDiagnostics)
            return;
        _makingDiagnostics = true;
        OnPropertyChanged(nameof(CanMakeDiagnostics));
        ShowDiagnostics(new DiagnosticsOutcome(LocalizationManager.Text("Diagnose_Working"), IsError: false, []));
        try
        {
            // The file is made off the window's thread, and the pipe is asked from this one, as the polls do.
            var window = Dispatcher.CurrentDispatcher;
            var file = new DiagnosticsFile(
                command => window.InvokeAsync(() => _client.SendCommandAsync(command)).Task.Unwrap(),
                ShowInExplorer);
            var outcome = await file.CreateAsync();
            _makingDiagnostics = false;
            ShowDiagnostics(outcome);
        }
        finally
        {
            _makingDiagnostics = false;
            OnPropertyChanged(nameof(CanMakeDiagnostics));
        }
    }

    private static void ShowInExplorer(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();

    private void ApplyMarketingFixture()
    {
        DisplayUnits.SetUseBitsPerSecond(false);
        IsAdmin = true;
        PermissionDisplay = LocalizationManager.Text("Mode_Administrator");
        ApplySpeeds(new TrafficSnapshot
        {
            TotalDownloadBytesPerSecond = (long)(18.6 * 1024 * 1024),
            TotalUploadBytesPerSecond = (long)(2.4 * 1024 * 1024),
            InternetDownloadBytesPerSecond = (long)(18.6 * 1024 * 1024),
            InternetUploadBytesPerSecond = (long)(2.4 * 1024 * 1024)
        });
        ActiveAppCount = 5;
        ActiveRuleCount = 3;
        OnPcLimitChanged(_pcLimitCard.Report(MarketingFixtures.PcLimitFixture));
        RecentAlertCount = 1;
        _statusTracker.StatusReceived(new DiagnosticInfo { Running = true });
        ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);

        MarketingFixtures.PopulateMainView(Chart, Processes);
        _order.Apply(Processes);
        NotifyProcessEmptyState();
        Profiles.Clear();
        Profiles.Add(ProfilesState.DefaultProfileName);
        Profiles.Add("Gaming");
        Profiles.Add("Work");
        ActiveProfile = ProfilesState.DefaultProfileName;
        ShowProfileChoices();
        HistoryViewModel.ApplyMarketingFixture();
        ConnectionLogViewModel.ApplyMarketingFixture();
        RulesViewModel.ApplyMarketingFixture();
    }

    private void DetectAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        IsAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        PermissionDisplay = IsAdmin
            ? LocalizationManager.Text("Mode_Administrator")
            : LocalizationManager.Text("Mode_ReadOnly");
    }

    private async Task TryConnectAsync()
    {
        _statusTracker.ConnectStarting();
        var connected = await _client.ConnectAsync();

        if (connected)
        {
            OnPcLimitChanged(_pcLimitCard.Reconnected());
            Notice.DismissError();
            _stoppedStartTypeRead = false;
            _reconnectTimer.Stop();
            _pollTimer.Start();
            await PollServiceAsync();
            ReadStartTypeWhileConnected();
            if (IsServiceConnected)
                ServiceConnected?.Invoke();
        }
        else
        {
            _pollTimer.Stop();
            if (!_reconnectTimer.IsEnabled)
                _reconnectTimer.Start();

            var install = ServiceStatusTracker.DetectInstallState();
            if (install == ServiceInstallState.Installed && _client.Impostor is null && !_stoppedStartTypeRead)
            {
                _stoppedStartTypeRead = true;
                _stoppedStartType = await ReadServiceStartType();
            }
            _statusTracker.ConnectFailed(install, _client.LastError, _client.Impostor, _stoppedStartType);
        }
    }

    private long _pollsStarted;
    private bool _polling;

    /// <summary>Data caps are read on the first poll and every fifth after: they fill over minutes, not seconds.</summary>
    private const int QuotaPollEvery = 5;

    private async Task PollServiceAsync()
    {
        if (_polling)
            return;
        _polling = true;
        try
        {
            long poll = ++_pollsStarted;
            var statusJson = await _client.SendCommandAsync("STATUS");
            if (statusJson is null)
            {
                OnDisconnected();
                return;
            }
            var diagnostics = ServiceStatusTracker.ParseDiagnostics(statusJson);
            _statusTracker.StatusReceived(diagnostics);
            if (diagnostics is not null)
            {
                ApplyEngineStatus(diagnostics, announceUnload: true);
                HistoryViewModel.DaysKept = diagnostics.StatsRetentionDays;
                HistorySettings.WithdrawUndoIfLate(DateTime.UtcNow);
                ActiveRuleCount = diagnostics.ActiveRules;
            }
            if (poll % StartTypePollEvery == 0)
                ReadStartTypeWhileConnected();

            var snapshotJson = await _client.SendCommandAsync("SNAPSHOT");
            if (snapshotJson is null)
            {
                OnDisconnected();
                return;
            }

            try
            {
                var snapshot = JsonSerializer.Deserialize<TrafficSnapshot>(snapshotJson, JsonOptions);
                if (snapshot is null) return;

                ApplySpeeds(snapshot);
                Chart.AddSample(snapshot.TotalDownloadBytesPerSecond, snapshot.TotalUploadBytesPerSecond);

                UpdateProcessList(snapshot.Processes, poll);
                TickPowerWatch(snapshot.Processes);
            }
            catch
            {
                // Malformed response — ignore this tick
            }

            OnPcLimitChanged(_pcLimitCard.ReportReply(await _client.SendCommandAsync("PC_LIMIT")));
            UpdateTrayTooltip();
            if (poll % QuotaPollEvery == 1)
            {
                await PollQuotasAsync();
                if (IsRulesTabActive)
                    await RulesViewModel.PollPublishersAsync();
            }
            if (poll % QuotaPollEvery == 1
                || (diagnostics is not null && (!string.Equals(diagnostics.ActiveProfile, ActiveProfile, StringComparison.OrdinalIgnoreCase)
                    || diagnostics.ProfileChoice != _profilesSnapshot.Choice)))
                ApplyProfilesReply(await _client.SendCommandAsync("PROFILES"));
            RulesViewModel.ShowRulesThatRanOut();
            await PollConnectionsAsync();
            AskMode.ApplyStatusReply(await _client.SendCommandAsync("ASK"));
            await PollAlertEventsAsync();
            if (IsConnectionLogActive)
                await ConnectionLogViewModel.LoadAsync();
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task PollAlertEventsAsync()
    {
        var alertsJson = await _client.SendCommandAsync("ALERT_EVENTS");
        if (alertsJson is null) return;

        try
        {
            var alerts = JsonSerializer.Deserialize<List<BandwidthAlertEvent>>(alertsJson, JsonOptions);
            if (alerts is null) return;

            RecentAlertCount = alerts.Count;
            foreach (var alert in alerts.OrderBy(a => a.TriggeredAt))
            {
                if (!_seenAlertIds.Add(alert.Id))
                    continue;

                if (_alertEventsInitialized)
                    BandwidthAlertRaised?.Invoke(alert);
            }

            if (_seenAlertIds.Count > 1000)
            {
                var recentIds = alerts.Select(a => a.Id).ToHashSet();
                _seenAlertIds.IntersectWith(recentIds);
            }

            _alertEventsInitialized = true;
        }
        catch
        {
            // Malformed alert response — ignore this tick
        }
    }

    internal void UpdateProcessList(IReadOnlyList<ProcessTrafficInfo> processes, long poll)
    {
        _lastProcesses = processes;
        OnPcLimitChanged(_pcLimitCard.ReportLeftOut(processes));
        OnPropertyChanged(nameof(SelectionSkipsPcLimit));
        // Rows hold still while one is edited or the pointer is on the list, and catch up after.
        var held = ProcessListOrder.Holds(Processes, IsPointerOnAppList);
        var existingByPid = new Dictionary<uint, ProcessViewModel>();
        var existingByPath = new Dictionary<string, ProcessViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Processes)
        {
            existingByPid[p.ProcessId] = p;
            if (p.SharedPath is not null)
                existingByPath[p.SharedPath] = p;
        }

        var shown = new HashSet<ProcessViewModel>();
        foreach (var app in AppTraffic.Of(processes))
        {
            var proc = app.Total;
            // An app keeps its row when the process it went by exits. A process that had a row to
            // itself brings that along when it joins its app, or takes the app's when it's on its own again.
            var existing = app.Path is not null && existingByPath.TryGetValue(app.Path, out var row) && !shown.Contains(row)
                ? row
                : ProcessRowText.RowFor(existingByPid, proc) is { } own && !shown.Contains(own) ? own : null;
            if (existing is not null)
            {
                shown.Add(existing);
                existing.ProcessId = proc.ProcessId;
                existing.FirstSeenAt = proc.FirstSeenAt;
                existing.ShowProcesses(app);
                existing.DownloadBytesPerSecond = proc.CurrentDownloadBytesPerSecond;
                existing.UploadBytesPerSecond = proc.CurrentUploadBytesPerSecond;
                if (proc.CurrentDownloadBytesPerSecond > 0 || proc.CurrentUploadBytesPerSecond > 0)
                    existing.LastTrafficAt = DateTime.UtcNow;
                else if (proc.LastActivityAt > existing.LastTrafficAt)
                    existing.LastTrafficAt = proc.LastActivityAt;
                existing.DownloadDisplay = ProcessViewModel.FormatBytes(proc.CurrentDownloadBytesPerSecond);
                existing.UploadDisplay = ProcessViewModel.FormatBytes(proc.CurrentUploadBytesPerSecond);
                existing.LimitDisplay = ProcessRowText.LimitText(proc);
                existing.Services = proc.Services;
                existing.ProcessPath = proc.ProcessPath ?? existing.ProcessPath;
                ShowRowControls(existing, proc, poll);
                var reason = ProcessRowText.ProtectedReason(proc);
                if (existing.ProtectedReason != reason)
                {
                    existing.ProtectedReason = reason;
                    if (Selection.Contains(existing))
                        OnLimitMenuChanged();
                }
            }
            else
            {
                row = new ProcessViewModel
                {
                    ProcessId = proc.ProcessId,
                    ProcessName = proc.ProcessName,
                    FirstSeenAt = proc.FirstSeenAt,
                    ProcessPath = proc.ProcessPath,
                    Services = proc.Services,
                    ProtectedReason = ProcessRowText.ProtectedReason(proc),
                    DownloadBytesPerSecond = proc.CurrentDownloadBytesPerSecond,
                    UploadBytesPerSecond = proc.CurrentUploadBytesPerSecond,
                    LastTrafficAt = proc.CurrentDownloadBytesPerSecond > 0 || proc.CurrentUploadBytesPerSecond > 0
                        ? DateTime.UtcNow
                        : proc.LastActivityAt,
                    DownloadDisplay = ProcessViewModel.FormatBytes(proc.CurrentDownloadBytesPerSecond),
                    UploadDisplay = ProcessViewModel.FormatBytes(proc.CurrentUploadBytesPerSecond),
                    LimitDisplay = ProcessRowText.LimitText(proc),
                    PriorityPicked = OnPriorityPicked
                };
                shown.Add(row);
                row.ShowProcesses(app);
                ShowRowControls(row, proc, poll);
                if (held)
                    Processes.Add(row);
                else
                    Processes.Insert(_order.PlaceFor(Processes, row), row);
            }
        }

        for (int i = Processes.Count - 1; i >= 0; i--)
        {
            if (!shown.Contains(Processes[i]))
                Processes.RemoveAt(i);
        }

        if (!held)
            _order.Apply(Processes);

        var now = DateTime.UtcNow;
        ActiveAppCount = Processes.Count(row => IsActive(row, now));
        if (FilterChanged(Processes, ProcessSearchText, ShowActiveOnly, now))
            ProcessesView.Refresh();
        NotifyProcessEmptyState();
    }

    internal static readonly TimeSpan ActiveIdleWindow = TimeSpan.FromSeconds(10);

    internal static bool IsActive(ProcessViewModel row, DateTime utcNow) =>
        row.DownloadBytesPerSecond > 0 || row.UploadBytesPerSecond > 0 || utcNow - row.LastTrafficAt <= ActiveIdleWindow;

    /// <summary>
    /// Whether the list has to be filtered again because a row would now show or hide. Filtering
    /// again rebuilds every row of the grid, which takes the cursor out of a limit box and closes
    /// an open priority list, so it waits while a row is being edited. A later poll catches up.
    /// </summary>
    internal static bool FilterChanged(IReadOnlyCollection<ProcessViewModel> rows, string? searchText, bool activeOnly,
        DateTime utcNow)
    {
        if (!activeOnly && string.IsNullOrWhiteSpace(searchText))
            return false;
        if (rows.Any(r => r.IsEditingLimit || r.IsPickingPriority))
            return false;
        return rows.Any(r => r.ShownByFilter != MatchesProcessFilter(r, searchText, activeOnly, utcNow));
    }

    /// <summary>Matches a process row against the Applications search box and Active-only toggle.</summary>
    internal static bool MatchesProcessFilter(ProcessViewModel row, string? searchText, bool activeOnly, DateTime utcNow)
    {
        if (activeOnly && !IsActive(row, utcNow))
            return false;

        if (string.IsNullOrWhiteSpace(searchText))
            return true;

        var needle = searchText.Trim();
        if (row.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.ShownName.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.ProcessName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;

        if (row.Services is { Count: > 0 } services)
        {
            foreach (var service in services)
            {
                if (service.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// How long a row keeps what a change from it shows. The service reads blocks, limits and
    /// priority into its snapshot only once a second or so, so a poll that starts right after the
    /// change can still carry the old ones.
    /// </summary>
    internal static readonly TimeSpan RowChangeHold = TimeSpan.FromSeconds(2);

    private void ShowRowControls(ProcessViewModel row, ProcessTrafficInfo proc, long poll)
    {
        row.InlineHint = ProcessRowText.InlineHint(proc, EditHint);
        row.StartedBy = proc.StartedBy;
        row.IsPinned = _pinnedApps.Contains(row.DisplayName);
        if (row.IsBusy || poll < row.HeldUntilPoll || DateTime.UtcNow < row.HeldUntil)
            return;
        row.IsBlocked = proc.IsBlocked;
        row.ShowPriority(proc.TrafficPriority);
        row.ShowLimits(proc.DownloadLimitBytesPerSecond ?? 0, proc.UploadLimitBytesPerSecond ?? 0);
        row.ShowOverLimit(proc.DownloadOverLimitBytesPerSecond ?? 0, proc.UploadOverLimitBytesPerSecond ?? 0);
    }

    private async Task PollConnectionsAsync()
    {
        foreach (var row in Processes.Where(p => p.IsExpanded).ToList())
        {
            List<OpenConnection>? open = [];
            foreach (var processId in row.ProcessIds)
            {
                List<OpenConnection>? some = null;
                var reply = await _client.SendCommandAsync($"CONNECTIONS {processId}");
                if (reply is not null && RulesViewModel.ErrorOf(reply) is null)
                {
                    try
                    {
                        some = JsonSerializer.Deserialize<List<OpenConnection>>(reply, JsonOptions);
                    }
                    catch (JsonException)
                    {
                        // An answer that can't be read counts as no answer.
                    }
                }
                if (some is null)
                {
                    open = null;
                    break;
                }
                open.AddRange(some);
            }
            if (!row.IsExpanded)
                continue;
            if (open is null)
                row.ShowConnectionsFailed();
            else
                row.ShowConnections(open.OrderByDescending(c => c.EstablishedAt).ToList(), DateTime.UtcNow);
        }
    }

    /// <summary>Closes one connection under an opened row. It leaves the list with the next read.</summary>
    internal async Task CloseConnectionAsync(ConnectionRow row)
    {
        var reply = await _client.SendCommandAsync($"CLOSE_CONNECTION {JsonSerializer.Serialize(row.Connection, JsonOptions)}");
        var error = RulesViewModel.WriteErrorOf(reply);
        ShowLimitOutcome(new LimitOutcome(error ?? LocalizationManager.Format("Connections_Closing", row.Remote), IsError: error is not null));
    }

    /// <summary>
    /// The limits in force on the row's program and its services, for the Set limit dialog to start
    /// from. Null when they can't be read, which the line beside the tabs then says.
    /// </summary>
    internal async Task<Func<string?, BandwidthRule?>?> ReadLimitsAsync(ProcessViewModel row)
    {
        var (limits, error) = await _appLimits.ReadLimitsAsync(row.ProcessName, row.ProcessPath);
        if (error is not null)
            ShowLimitOutcome(error);
        return limits;
    }

    public async Task SetLimitAsync(string processName, long downloadBytesPerSec, long uploadBytesPerSec,
        string? serviceName = null, string? processPath = null, bool setActiveUntil = false, DateTime? activeUntil = null) =>
        ShowLimitOutcome(await _appLimits.SetAsync(processName, downloadBytesPerSec, uploadBytesPerSec, serviceName, processPath,
            setActiveUntil, activeUntil));

    /// <summary>
    /// Limits every selected app to the same rates, from a preset or the dialog. An app whose limit
    /// can't be set from the list (a Windows process, a svchost, a blocked app) is left alone and
    /// the notice says why. <paramref name="rows"/> are the apps the dialog was opened for: one that
    /// exits meanwhile leaves the selection and would miss its limit without a word.
    /// </summary>
    public async Task LimitSelectedAsync(long downloadBytesPerSec, long uploadBytesPerSec,
        bool setActiveUntil = false, DateTime? activeUntil = null, IReadOnlyList<ProcessViewModel>? rows = null)
    {
        rows ??= Selection.ToList();
        if (rows.Count == 0 || !CanEditLimits)
            return;
        ShowLimitOutcome(await AppLimitActions.ForEachAsync(
            rows.Select(row => new AppChange(row.ShownName, row.CanEditLimitInline ? null : row.LimitHint,
                () => RunRowActionAsync(row,
                    () => _appLimits.SetAsync(row.ProcessName, downloadBytesPerSec, uploadBytesPerSec, serviceName: null,
                        row.ProcessPath, setActiveUntil, activeUntil),
                    outcome =>
                    {
                        if (!outcome.IsError)
                            row.AcceptLimits(downloadBytesPerSec, uploadBytesPerSec);
                    },
                    show: false))).ToList(),
            "AppLimit_Set", "AppLimit_SetSome",
            RuleRow.LimitOf(new BandwidthRule { DownloadBytesPerSecond = downloadBytesPerSec, UploadBytesPerSecond = uploadBytesPerSec })));
    }

    /// <summary>Blocks every selected app. Their limits stay for when they're unblocked.</summary>
    public async Task BlockSelectedAsync()
    {
        var rows = Selection.ToList();
        if (rows.Count == 0 || !CanEditLimits)
            return;
        ShowLimitOutcome(await AppLimitActions.ForEachAsync(
            rows.Select(row => new AppChange(row.ShownName, row.InlineHint,
                () => RunRowActionAsync(row,
                    () => _appLimits.BlockAsync(row.ProcessName, row.ProcessPath),
                    outcome =>
                    {
                        if (!outcome.IsError)
                            row.IsBlocked = true;
                    },
                    show: false))).ToList(),
            "AppLimit_BlockedMany", "AppLimit_BlockedSome"));
    }

    /// <summary>Leaves every selected app out of the whole-PC limit, or puts them back under it.</summary>
    public async Task LeaveSelectedOutOfPcLimitAsync(bool leaveOut)
    {
        var rows = Selection.ToList();
        if (rows.Count == 0 || !CanEditLimits)
            return;
        ShowLimitOutcome(await AppLimitActions.ForEachAsync(
            rows.Select(row => new AppChange(row.ShownName, row.InlineHint,
                () => RunRowActionAsync(row,
                    () => _appLimits.SetSkipPcLimitAsync(row.ProcessName, row.ProcessPath, leaveOut, AskModeEnabled),
                    show: false))).ToList(),
            leaveOut ? "AppLimit_LeftOutMany" : "AppLimit_PutBackMany",
            leaveOut ? "AppLimit_LeftOutSome" : "AppLimit_PutBackSome"));
        // Picking the item flips its check mark. One that stays as it was goes back with this.
        OnPropertyChanged(nameof(SelectionSkipsPcLimit));
    }

    /// <summary>Removes the rules on every selected app, and on the services in a selected svchost.</summary>
    public async Task RemoveSelectedLimitsAsync()
    {
        var rows = Selection.ToList();
        if (rows.Count == 0 || !CanEditLimits)
            return;
        ShowLimitOutcome(await AppLimitActions.ForEachAsync(
            rows.Select(row => new AppChange(row.ShownName, row.ProtectedReason,
                () => _appLimits.RemoveAsync(row.ProcessName, row.Services, row.ProcessPath))).ToList(),
            "AppLimit_RemovedMany", "AppLimit_RemovedSome"));
    }

    private readonly SemaphoreSlim _rowActions = new(1, 1);

    /// <summary>
    /// Makes a change from a row, holding what the row shows until the service has caught up.
    /// <paramref name="show"/> false leaves the notice to the caller, which says several rows'
    /// changes in one.
    /// </summary>
    private async Task<LimitOutcome> RunRowActionAsync(ProcessViewModel row, Func<Task<LimitOutcome>> action,
        Action<LimitOutcome>? done = null, bool show = true)
    {
        row.IsBusy = true;
        await _rowActions.WaitAsync();
        try
        {
            var outcome = await action();
            done?.Invoke(outcome);
            if (show)
                ShowLimitOutcome(outcome);
            return outcome;
        }
        finally
        {
            _rowActions.Release();
            row.HeldUntilPoll = _pollsStarted + 1;
            row.HeldUntil = DateTime.UtcNow + RowChangeHold;
            row.IsBusy = false;
        }
    }

    public Task ToggleBlockAsync(ProcessViewModel row)
    {
        if (!row.CanEditInline)
            return Task.CompletedTask;
        bool block = !row.IsBlocked;
        return RunRowActionAsync(row,
            () => block
                ? _appLimits.BlockAsync(row.ProcessName, row.ProcessPath)
                : _appLimits.UnblockAsync(row.ProcessName, row.ProcessPath, AskModeEnabled),
            outcome =>
            {
                if (!outcome.IsError)
                    row.IsBlocked = block;
            });
    }

    public async Task CommitInlineLimitAsync(ProcessViewModel row)
    {
        if (!row.CanEditLimitInline)
        {
            row.RevertLimitText();
            return;
        }
        var unit = DisplayUnits.RateUnit;
        if (!RuleDraft.TrySpeed(row.DownloadLimitText, unit, row.DownloadLimitBytes, out var down)
            || !RuleDraft.TrySpeed(row.UploadLimitText, unit, row.UploadLimitBytes, out var up))
        {
            ShowLimitOutcome(new LimitOutcome(
                LocalizationManager.Text(unit == RateDisplayUnit.BitsPerSecond ? "Inline_BadNumberBits" : "Inline_BadNumber"),
                IsError: true));
            row.RevertLimitText();
            return;
        }
        if (down == row.DownloadLimitBytes && up == row.UploadLimitBytes)
        {
            row.RevertLimitText();
            return;
        }
        // Only the box that was typed in changes. The other can show the speed a used-up data cap
        // slowed the app to, which would stay on as its limit after the cap resets.
        long? newDown = down == row.DownloadLimitBytes ? null : down;
        long? newUp = up == row.UploadLimitBytes ? null : up;
        await RunRowActionAsync(row,
            () => down == 0 && up == 0
                ? _appLimits.ClearLimitAsync(row.ProcessName, row.ProcessPath)
                : _appLimits.SetAsync(row.ProcessName, newDown, newUp, serviceName: null, row.ProcessPath),
            outcome =>
            {
                if (outcome.IsError)
                    row.RevertLimitText();
                else
                    row.AcceptLimits(down, up);
            });
    }

    private async void OnPriorityPicked(ProcessViewModel row, TrafficPriority priority)
    {
        if (!row.CanEditLimitInline)
        {
            row.RevertPriority();
            return;
        }
        await RunRowActionAsync(row,
            () => _appLimits.SetPriorityAsync(row.ProcessName, row.ProcessPath, priority, AskModeEnabled),
            outcome =>
            {
                // The list goes back to the priority the program has, rather than wait out the hold.
                if (outcome.IsError)
                    row.RevertPriority();
            });
    }

    private void ShowLimitOutcome(LimitOutcome outcome) =>
        Notice.Show(ViewModels.Notice.ForChange(outcome.Message, outcome.LastWrite, outcome.IsError));

    public LiveChartsCore.Painting.Paint? ChartTooltipBackgroundPaint => Chart.TooltipBackgroundPaint;
    public LiveChartsCore.Painting.Paint? ChartTooltipTextPaint => Chart.TooltipTextPaint;

    private void OnThemeChanged(AppTheme _)
    {
        Chart.ApplyTheme();
        OnPropertyChanged(nameof(ChartTooltipBackgroundPaint));
        OnPropertyChanged(nameof(ChartTooltipTextPaint));
        ApplyStatus(_statusTracker.Current);
    }

    private void OnCultureChanged() => RefreshLocalizedStrings();

    private void RefreshLocalizedStrings()
    {
        ApplyStatus(_statusTracker.Current);
        OnDriverWarningChanged();
        // It was worded in the language before. Making the diagnostics file says how it went when it's done.
        if (!_makingDiagnostics)
            Notice.Clear();
        OnLimitMenuChanged();
        UpdateRulesAccess();
        RulesViewModel.Relocalize();
        OnPropertyChanged(nameof(ProfileReason));
        OnPropertyChanged(nameof(MeteredReason));
        PermissionDisplay = IsAdmin
            ? LocalizationManager.Text("Mode_Administrator")
            : LocalizationManager.Text("Mode_ReadOnly");

        Chart.Relocalize();
        AskMode.Relocalize();
        HistoryViewModel.Relocalize();
        ConnectionLogViewModel.Relocalize();
        NotifyProcessEmptyState();

        OnMetricHintsChanged();
        OnPropertyChanged(nameof(ActiveRulesDisplay));
        OnPcLimitChanged();
        OnPropertyChanged(nameof(PcLimitButtonHint));
        OnPropertyChanged(nameof(RecentAlertsDisplay));
        OnPropertyChanged(nameof(PauseResumeDisplay));
        OnPropertyChanged(nameof(PauseResumeTooltip));
        OnPropertyChanged(nameof(DownloadSpeedName));
        OnPropertyChanged(nameof(UploadSpeedName));
        OnPropertyChanged(nameof(UpdateAvailableDisplay));
        OnPropertyChanged(nameof(UpdateInstallDisplay));
        OnProfilesAccessChanged();
        NotifyPowerWatchChanged();
        PriorityChoice.Relocalize();
        foreach (var row in Processes)
            row.Relocalize();
        UpdateTrayTooltip();
    }

    private void OnDisplayUnitChanged(RateDisplayUnit _)
    {
        ShowSpeeds();
        Chart.RefreshAxisLabels();
        foreach (var row in Processes)
            row.RefreshRateDisplays();
        OnPcLimitChanged();
        UpdateTrayTooltip();
        RulesViewModel.Relocalize();
        NotifyPowerWatchChanged();
    }

    internal void OnDisconnected()
    {
        _pollTimer.Stop();
        _client.Disconnect();
        if (!_makingDiagnostics)
            Notice.Clear();
        Processes.Clear();
        ActiveAppCount = 0;
        ActiveRuleCount = 0;
        ApplySpeeds(new TrafficSnapshot());
        HistoryViewModel.Clear();
        ConnectionLogViewModel.Reset();
        RulesViewModel.ServiceLost();
        _statusTracker.Disconnected();
        ApplyEngineStatus(null, announceUnload: false);
        // What the service was asking about went with it. After reconnecting it says again.
        AskMode.Reset();
        _powerWatch.OnServiceDisconnected();
        NotifyPowerWatchChanged();
        _profilesSnapshot = new ProfilesSnapshot();
        OnPcLimitChanged(_pcLimitCard.ReportProfile(null));
        Profiles.Clear();
        Profiles.Add(ProfilesState.DefaultProfileName);
        ActiveProfile = ProfilesState.DefaultProfileName;
        OnProfilesAccessChanged();
        NotifyProcessEmptyState();
        if (!_reconnectTimer.IsEnabled)
            _reconnectTimer.Start();
    }

    private void ApplyStatus(ServiceStatusView status)
    {
        UpdateServiceConnected();
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(OffersServiceStart));
        OnPropertyChanged(nameof(CanStartService));
        StatusText = status.ResolveText();
        StatusDetail = status.ResolveDetail();
        StatusColor = status.Paused
            ? ThemeManager.GetBrush("WarningBrush")
            : status.State switch
            {
                ConnectionState.Connected => ThemeManager.GetBrush(status.Problem is null ? "SuccessBrush" : "WarningBrush"),
                ConnectionState.Connecting => ThemeManager.GetBrush("WarningBrush"),
                ConnectionState.Error => ThemeManager.GetBrush("DangerBrush"),
                _ => ThemeManager.GetBrush("MutedTextBrush")
            };
        OnPropertyChanged(nameof(CanControlEngine));
        OnPropertyChanged(nameof(CanStartPowerWatch));
        OnPropertyChanged(nameof(PowerWatchMenuHint));
        ConnectionLogViewModel.NotifyConnectionStateChanged();
        HistoryViewModel.OnStateChanged();
        OnProfilesAccessChanged();
        NotifyProcessEmptyState();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<BandwidthAlertEvent>? BandwidthAlertRaised;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        TextScale.Changed -= Chart.ApplyTheme;
        LocalizationManager.CultureChanged -= OnCultureChanged;
        DisplayUnits.UnitChanged -= OnDisplayUnitChanged;
        AskMode.PropertyChanged -= OnAskModePropertyChanged;
        Notice.Clear();
        _pollTimer.Stop();
        _reconnectTimer.Stop();
        _updateTimer?.Stop();
        _updateCts.Cancel();
        _updateCts.Dispose();
        _rowActions.Dispose();
        HistoryViewModel.Dispose();
        _client.Dispose();
    }
}
