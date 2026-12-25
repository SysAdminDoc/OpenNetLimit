using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

public class ProcessViewModel : INotifyPropertyChanged
{
    public ProcessViewModel() => Connections.CollectionChanged += (_, _) =>
    {
        OnPropertyChanged(nameof(HasConnections));
        OnPropertyChanged(nameof(ConnectionsMessage));
    };

    private uint _processId;

    /// <summary>The process, or the one of the app's that was seen first, which changes when that one exits.</summary>
    public uint ProcessId
    {
        get => _processId;
        set
        {
            if (!SetField(ref _processId, value))
                return;
            OnPropertyChanged(nameof(ProcessIdText));
            OnPropertyChanged(nameof(NameHint));
        }
    }

    /// <summary>The process ID, empty for an app with several. The opened row lists those.</summary>
    public string ProcessIdText => HasProcesses ? string.Empty : ProcessId.ToString(CultureInfo.InvariantCulture);

    public string ProcessName { get; init; } = string.Empty;

    /// <summary>When the service first saw the process, which tells it apart from an earlier one with its ID.</summary>
    public DateTime FirstSeenAt { get; set; }

    /// <summary>The path whose processes the row is for, null when it's for one process on its own.</summary>
    internal string? SharedPath { get; private set; }

    private IReadOnlyList<ProcessTrafficInfo> _processes = [];

    // What the app's exited processes had moved. The service only reports the ones still running.
    private long _exitedReceived;
    private long _exitedSent;

    /// <summary>The app runs more than one process, and the opened row lists them.</summary>
    public bool HasProcesses => _processes.Count > 1;

    /// <summary>The processes the row is for.</summary>
    internal IReadOnlyList<uint> ProcessIds => _processes.Count > 0 ? _processes.Select(p => p.ProcessId).ToList() : [ProcessId];

    /// <summary>The app's processes while the row is open.</summary>
    public ObservableCollection<AppProcessRow> ProcessRows { get; } = [];

    /// <summary>
    /// The processes the service reports for the app, and what they moved together with the ones
    /// that have exited. Each one's speeds are only worded while the row is open.
    /// </summary>
    internal void ShowProcesses(AppTraffic app)
    {
        var processes = app.Processes;
        if (app.Path is null || !app.Path.Equals(SharedPath, StringComparison.OrdinalIgnoreCase))
            _exitedReceived = _exitedSent = 0;
        else
        {
            foreach (var exited in _processes.Where(was =>
                !processes.Any(p => p.ProcessId == was.ProcessId && p.FirstSeenAt == was.FirstSeenAt)))
            {
                _exitedReceived += exited.TotalBytesReceived;
                _exitedSent += exited.TotalBytesSent;
            }
        }
        SharedPath = app.Path;
        TotalBytesReceived = app.Total.TotalBytesReceived + _exitedReceived;
        TotalBytesSent = app.Total.TotalBytesSent + _exitedSent;
        TotalDownDisplay = FormatTotalBytes(TotalBytesReceived);
        TotalUpDisplay = FormatTotalBytes(TotalBytesSent);

        var count = _processes.Count;
        _processes = processes;
        if (processes.Count != count)
        {
            OnPropertyChanged(nameof(HasProcesses));
            OnPropertyChanged(nameof(ProcessIdText));
            OnPropertyChanged(nameof(ListName));
            OnPropertyChanged(nameof(NameHint));
        }
        UpdateProcessRows();
    }

    private void UpdateProcessRows()
    {
        IReadOnlyList<ProcessTrafficInfo> shown = IsExpanded && HasProcesses ? _processes : [];
        for (int i = ProcessRows.Count - 1; i >= 0; i--)
        {
            if (!shown.Any(ProcessRows[i].IsFor))
                ProcessRows.RemoveAt(i);
        }
        foreach (var process in shown)
        {
            if (ProcessRows.FirstOrDefault(r => r.IsFor(process)) is { } row)
                row.Update(process);
            else
                ProcessRows.Add(new AppProcessRow(process));
        }
    }

    private string? _processPath;

    /// <summary>Where the program runs from, null until the service has read it.</summary>
    public string? ProcessPath
    {
        get => _processPath;
        set
        {
            if (!SetField(ref _processPath, value))
                return;
            OnPropertyChanged(nameof(NameHint));
            _iconAsked = false;
            _appIcon = null;
            OnPropertyChanged(nameof(AppIcon));
            AskProgramName(value);
        }
    }

    private string? _programName;

    /// <summary>
    /// The program's own name for itself (its file description, such as "Microsoft Photos"), null
    /// until it's read and for a program with none worth showing.
    /// </summary>
    internal string? ProgramName
    {
        get => _programName;
        set
        {
            if (!SetField(ref _programName, value))
                return;
            OnPropertyChanged(nameof(ShownName));
            OnPropertyChanged(nameof(ListName));
            OnPropertyChanged(nameof(NameHint));
        }
    }

    private void AskProgramName(string? path)
    {
        if (path is not { Length: > 0 })
        {
            ProgramName = null;
            return;
        }
        var name = AppNames.Of(path);
        if (name.IsCompleted)
            ProgramName = name.Result;
        else
            _ = ShowProgramNameAsync(name, path);
    }

    private async Task ShowProgramNameAsync(Task<string?> name, string path)
    {
        var read = await name;
        if (path == ProcessPath)
            ProgramName = read;
    }

    private ImageSource? _appIcon;
    private bool _iconAsked;

    /// <summary>
    /// The program's own icon, asked for once the row first comes on screen. Null until it's read,
    /// and for a program with none or a file that can't be read.
    /// </summary>
    public ImageSource? AppIcon
    {
        get
        {
            if (!_iconAsked && ProcessPath is { Length: > 0 } path)
            {
                _iconAsked = true;
                var icon = AppIcons.Of(path);
                if (icon.IsCompleted)
                    _appIcon = icon.Result;
                else
                    _ = ShowIconAsync(icon, path);
            }
            return _appIcon;
        }
    }

    private async Task ShowIconAsync(Task<ImageSource?> icon, string path)
    {
        var read = await icon;
        if (path == ProcessPath)
            SetField(ref _appIcon, read, nameof(AppIcon));
    }

    private IReadOnlyList<string>? _services;

    /// <summary>The Windows services running in the process, null when there are none or they aren't known.</summary>
    public IReadOnlyList<string>? Services
    {
        get => _services;
        set
        {
            // A new list comes with every poll. Only a different one changes the row.
            if (_services is null ? value is null : value is not null && _services.SequenceEqual(value))
                return;
            _services = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Services)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
            OnPropertyChanged(nameof(ShownName));
            OnPropertyChanged(nameof(ListName));
            OnPropertyChanged(nameof(NameHint));
        }
    }

    /// <summary>The process name (with a svchost's services), which pins are kept by.</summary>
    public string DisplayName => ProcessRowText.DisplayName(ProcessName, Services);

    /// <summary>
    /// The name the list shows: the program's own name when it has one, else the process name. A
    /// svchost keeps its services, which say more than "Host Process for Windows Services".
    /// </summary>
    public string ShownName => ProgramName is { } program && !ProcessRowText.IsServiceHost(ProcessName)
        ? program
        : DisplayName;

    /// <summary>
    /// The name in the list, with how many processes the app runs when it's more than one. While
    /// its limit isn't holding, a second line says so.
    /// </summary>
    public string ListName
    {
        get
        {
            var name = HasProcesses
                ? string.Create(CultureInfo.InvariantCulture, $"{ShownName} ({_processes.Count})")
                : ShownName;
            return IsOverLimit
                ? name + Environment.NewLine + LocalizationManager.Format("Row_OverLimit",
                    ProcessRowText.RatesText(_overLimit.Download, _overLimit.Upload))
                : name;
        }
    }

    /// <summary>What the app moves each way its limit isn't holding, 0 where it holds.</summary>
    private (long Download, long Upload) _overLimit;

    /// <summary>The app's limit isn't holding: it has been well over it for 10 seconds.</summary>
    public bool IsOverLimit => _overLimit != default;

    internal void ShowOverLimit(long download, long upload)
    {
        if (!SetField(ref _overLimit, (download, upload), nameof(IsOverLimit)))
            return;
        OnPropertyChanged(nameof(ListName));
        OnPropertyChanged(nameof(NameHint));
    }

    /// <summary>
    /// The tooltip on the name: all of it, the process ID (or how many there are), where the
    /// program runs from, and what being over the limit means while it is.
    /// </summary>
    public string NameHint => string.Join(Environment.NewLine, new[]
    {
        ShownName,
        ShownName == DisplayName ? null : DisplayName,
        HasProcesses
            ? LocalizationManager.Format("Process_CountHint", _processes.Count)
            : LocalizationManager.Format("Process_IdHint", ProcessId),
        ProcessPath,
        IsPinned ? LocalizationManager.Text("Row_PinnedHint") : null,
        StartedByHint,
        IsOverLimit ? LocalizationManager.Text("Row_OverLimitHint") : null
    }.Where(line => !string.IsNullOrEmpty(line)));

    private bool _isPinned;

    /// <summary>The user keeps the app at the top of the list.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (SetField(ref _isPinned, value))
                OnPropertyChanged(nameof(NameHint));
        }
    }

    private string? _startedBy;

    /// <summary>The program whose rule this one follows because that one started it, or null.</summary>
    public string? StartedBy
    {
        get => _startedBy;
        set
        {
            if (!SetField(ref _startedBy, value))
                return;
            OnPropertyChanged(nameof(NameHint));
            OnRowControlsChanged();
        }
    }

    /// <summary>Says whose rule it follows, since none in the list is on this program. Null when it's not another's.</summary>
    private string? StartedByHint => StartedBy is null ? null : LocalizationManager.Format("Row_StartedByHint", StartedBy);

    private string? _protectedReason;

    /// <summary>Why no rule slows the process, or null when rules apply to it.</summary>
    public string? ProtectedReason
    {
        get => _protectedReason;
        set => SetField(ref _protectedReason, value);
    }

    public long DownloadBytesPerSecond { get; set; }
    public long UploadBytesPerSecond { get; set; }
    public long TotalBytesReceived { get; set; }
    public long TotalBytesSent { get; set; }
    public DateTime LastTrafficAt { get; set; } = DateTime.UtcNow;

    private string _downloadDisplay = FormatBytes(0);
    public string DownloadDisplay
    {
        get => _downloadDisplay;
        set => SetField(ref _downloadDisplay, value);
    }

    private string _uploadDisplay = FormatBytes(0);
    public string UploadDisplay
    {
        get => _uploadDisplay;
        set => SetField(ref _uploadDisplay, value);
    }

    private string _totalDownDisplay = "0 B";
    public string TotalDownDisplay
    {
        get => _totalDownDisplay;
        set => SetField(ref _totalDownDisplay, value);
    }

    private string _totalUpDisplay = "0 B";
    public string TotalUpDisplay
    {
        get => _totalUpDisplay;
        set => SetField(ref _totalUpDisplay, value);
    }

    private string _limitDisplay = LocalizationManager.Text("Limit_None");
    public string LimitDisplay
    {
        get => _limitDisplay;
        set => SetField(ref _limitDisplay, value);
    }

    private bool _isBlocked;

    /// <summary>A rule cuts the program off.</summary>
    public bool IsBlocked
    {
        get => _isBlocked;
        set
        {
            if (!SetField(ref _isBlocked, value))
                return;
            OnPropertyChanged(nameof(BlockButtonText));
            OnRowControlsChanged();
        }
    }

    public string BlockButtonText => LocalizationManager.Text(IsBlocked ? "Inline_Unblock" : "Inline_Block");

    private string? _inlineHint;

    /// <summary>Why the row's Block, limit and priority controls are off, or null when they work.</summary>
    public string? InlineHint
    {
        get => _inlineHint;
        set
        {
            if (SetField(ref _inlineHint, value))
                OnRowControlsChanged();
        }
    }

    public bool CanEditInline => InlineHint is null;

    /// <summary>A blocked program sends nothing, so its limit and priority wait until it's unblocked.</summary>
    public bool CanEditLimitInline => CanEditInline && !IsBlocked;

    /// <summary>The tooltip on the limit boxes and the priority list.</summary>
    public string LimitHint => InlineHint
        ?? AfterStartedByHint(IsBlocked
            ? "Inline_BlockedHint"
            : DisplayUnits.UseBitsPerSecond ? "Inline_LimitHintBits" : "Inline_LimitHint");

    public string DownloadLimitAutomationName => LocalizationManager.Text(
        DisplayUnits.UseBitsPerSecond ? "Inline_DownloadAutomationBits" : "Inline_DownloadAutomation");

    public string UploadLimitAutomationName => LocalizationManager.Text(
        DisplayUnits.UseBitsPerSecond ? "Inline_UploadAutomationBits" : "Inline_UploadAutomation");

    public string BlockHint => InlineHint
        ?? AfterStartedByHint(IsBlocked ? "Inline_UnblockHint" : "Inline_BlockHint");

    private string AfterStartedByHint(string key) => StartedByHint is { } hint
        ? hint + Environment.NewLine + LocalizationManager.Text(key)
        : LocalizationManager.Text(key);

    private void OnRowControlsChanged()
    {
        OnPropertyChanged(nameof(CanEditInline));
        OnPropertyChanged(nameof(CanEditLimitInline));
        OnPropertyChanged(nameof(LimitHint));
        OnPropertyChanged(nameof(BlockHint));
    }

    /// <summary>The words that depend on the language, after it changes.</summary>
    internal void Relocalize()
    {
        OnPropertyChanged(nameof(BlockButtonText));
        OnPropertyChanged(nameof(LimitHint));
        OnPropertyChanged(nameof(BlockHint));
        OnPropertyChanged(nameof(DownloadLimitAutomationName));
        OnPropertyChanged(nameof(UploadLimitAutomationName));
        OnPropertyChanged(nameof(ListName));
        OnPropertyChanged(nameof(NameHint));
        OnPropertyChanged(nameof(ConnectionsMessage));
        foreach (var process in ProcessRows)
            process.Relocalize();
    }

    private TrafficPriority _priority = TrafficPriority.Normal;

    /// <summary>
    /// The priority the row shows. Picking one in the list asks for it through
    /// <see cref="PriorityPicked"/>. What the service reports comes in through <see cref="ShowPriority"/>.
    /// </summary>
    public TrafficPriority Priority
    {
        get => _priority;
        set
        {
            if (_priority == value)
                return;
            _priority = value;
            OnPropertyChanged();
            PriorityPicked?.Invoke(this, value);
        }
    }

    internal Action<ProcessViewModel, TrafficPriority>? PriorityPicked { get; set; }

    /// <summary>The priority the service last reported, which a pick it turned down goes back to.</summary>
    internal TrafficPriority ReportedPriority { get; private set; } = TrafficPriority.Normal;

    /// <summary>The priority list is open, so the list mustn't be rebuilt under it.</summary>
    internal bool IsPickingPriority { get; set; }

    internal void ShowPriority(TrafficPriority priority)
    {
        ReportedPriority = priority;
        if (_priority == priority)
            return;
        _priority = priority;
        OnPropertyChanged(nameof(Priority));
    }

    /// <summary>The list shows the priority the service reported again, after a pick that didn't go through.</summary>
    internal void RevertPriority() => ShowPriority(ReportedPriority);

    /// <summary>The limits in force, in bytes per second, 0 for none.</summary>
    internal long DownloadLimitBytes { get; private set; }
    internal long UploadLimitBytes { get; private set; }

    private string _downloadLimitText = string.Empty;

    /// <summary>The download limit box, in KB/s. Empty for no limit.</summary>
    public string DownloadLimitText
    {
        get => _downloadLimitText;
        set => SetField(ref _downloadLimitText, value);
    }

    private string _uploadLimitText = string.Empty;
    public string UploadLimitText
    {
        get => _uploadLimitText;
        set => SetField(ref _uploadLimitText, value);
    }

    /// <summary>The user is typing in a limit box, which the service's numbers mustn't overwrite.</summary>
    internal bool IsEditingLimit { get; set; }

    /// <summary>The limits the service reports. The boxes follow unless the user is typing in one.</summary>
    internal void ShowLimits(long download, long upload)
    {
        DownloadLimitBytes = download;
        UploadLimitBytes = upload;
        if (!IsEditingLimit)
            RevertLimitText();
    }

    /// <summary>The limits went through, so the boxes show them even while one still has the cursor.</summary>
    internal void AcceptLimits(long download, long upload)
    {
        DownloadLimitBytes = download;
        UploadLimitBytes = upload;
        RevertLimitText();
    }

    internal void RevertLimitText()
    {
        DownloadLimitText = InputRateText(DownloadLimitBytes, DisplayUnits.RateUnit);
        UploadLimitText = InputRateText(UploadLimitBytes, DisplayUnits.RateUnit);
    }

    /// <summary>Whole input units (KB/s or Kbps), rounded up so a limit set in bytes never shows as none. Empty for none.</summary>
    public static string InputRateText(long bytes, RateDisplayUnit unit) =>
        bytes > 0 ? RuleDraft.Units(bytes, DisplayUnits.InputUnitBytes(unit)) : string.Empty;

    /// <summary>A change from the row is on its way, so the service's last numbers are out of date.</summary>
    internal bool IsBusy { get; set; }

    /// <summary>The first poll that started after the row's last change, the first to show it.</summary>
    internal long HeldUntilPoll { get; set; }

    /// <summary>
    /// Until when the row keeps what its last change shows. The service takes a moment to read
    /// the change into its snapshot, so the first poll after it can still carry the old state.
    /// </summary>
    internal DateTime HeldUntil { get; set; }

    /// <summary>Whether the app list's filter showed the row when it last ran, null before it has.</summary>
    internal bool? ShownByFilter { get; set; }

    private bool _isExpanded;

    /// <summary>The row shows its processes, when there are several, and its open connections under it.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetField(ref _isExpanded, value))
                return;
            UpdateProcessRows();
            if (!value)
            {
                _connectionsReadAt = null;
                _connectionsFailed = false;
                Connections.Clear();
                OnPropertyChanged(nameof(ConnectionsMessage));
            }
        }
    }

    public ObservableCollection<ConnectionRow> Connections { get; } = [];

    // When the connections were last read, to work their rates out from.
    private DateTime? _connectionsReadAt;
    private bool _connectionsFailed;

    public bool HasConnections => Connections.Count > 0;

    /// <summary>What the opened row says while it has no connections to list, null when it has some.</summary>
    public string? ConnectionsMessage =>
        HasConnections ? null
        : _connectionsFailed ? LocalizationManager.Text("Connections_Failed")
        : _connectionsReadAt is null ? LocalizationManager.Text("Connections_Reading")
        : LocalizationManager.Text("Connections_None");

    internal void ShowConnections(IReadOnlyList<OpenConnection> open, DateTime readAt)
    {
        ConnectionList.Update(Connections, open, (readAt - _connectionsReadAt)?.TotalSeconds);
        _connectionsReadAt = readAt;
        _connectionsFailed = false;
        OnPropertyChanged(nameof(ConnectionsMessage));
    }

    /// <summary>The service couldn't say. Connections already listed stay, since the next answer is a second away.</summary>
    internal void ShowConnectionsFailed()
    {
        _connectionsFailed = true;
        OnPropertyChanged(nameof(ConnectionsMessage));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    internal void RefreshRateDisplays()
    {
        DownloadDisplay = FormatBytes(DownloadBytesPerSecond);
        UploadDisplay = FormatBytes(UploadBytesPerSecond);
        if (ProtectedReason is null && !IsBlocked)
            LimitDisplay = ProcessRowText.RatesText(DownloadLimitBytes, UploadLimitBytes);
        OnPropertyChanged(nameof(ListName));
        OnPropertyChanged(nameof(LimitHint));
        OnPropertyChanged(nameof(DownloadLimitAutomationName));
        OnPropertyChanged(nameof(UploadLimitAutomationName));
        if (!IsEditingLimit)
            RevertLimitText();
        foreach (var process in ProcessRows)
            process.RefreshRateDisplays();
        foreach (var conn in Connections)
            conn.RefreshRateDisplays();
    }

    public static string FormatBytes(long bytes) => DisplayUnits.FormatRate(bytes);

    public static string FormatTotalBytes(long bytes) => ByteFormatting.FormatBytes(bytes);
}
