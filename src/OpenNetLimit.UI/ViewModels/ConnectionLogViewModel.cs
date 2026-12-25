using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Data;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

public enum ConnectionLogActionFilter
{
    All,
    Blocked,
    Waiting
}

public sealed class ConnectionLogRow : INotifyPropertyChanged
{
    public long Sequence { get; init; }
    public DateTime TimestampUtc { get; init; }
    public uint ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public string Protocol { get; init; } = string.Empty;
    public string LocalEndpoint { get; init; } = string.Empty;
    public string RemoteEndpoint { get; init; } = string.Empty;
    public string? RemoteDomain { get; init; }
    public string RuleName { get; init; } = string.Empty;

    public string TimestampDisplay => TimestampUtc.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);

    public bool IsBlocked => Action.Equals("Blocked", StringComparison.OrdinalIgnoreCase);
    public bool IsWaiting => Action.Equals("Waiting", StringComparison.OrdinalIgnoreCase);

    public string ActionDisplay => Action.ToLowerInvariant() switch
    {
        "blocked" => LocalizationManager.Text("ConnLog_ActionBlocked"),
        "waiting" => LocalizationManager.Text("ConnLog_ActionWaiting"),
        "established" => LocalizationManager.Text("ConnLog_ActionEstablished"),
        _ => Action
    };

    // The service names Ask mode in English, as it does the actions.
    public string RuleDisplay => RuleName.Equals("Ask mode", StringComparison.Ordinal)
        ? LocalizationManager.Text("ConnLog_RuleAskMode")
        : RuleName;

    public string RemoteDisplay => string.IsNullOrWhiteSpace(RemoteDomain)
        ? RemoteEndpoint
        : $"{RemoteDomain} ({RemoteEndpoint})";

    public string FormatTsvLine() =>
        string.Join('\t',
            TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            SanitizeTsv(ProcessName),
            SanitizeTsv(Action),
            SanitizeTsv(Protocol),
            SanitizeTsv(RemoteDisplay),
            SanitizeTsv(RuleName));

    private static string SanitizeTsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.AsSpan().IndexOfAny('\t', '\r', '\n') < 0)
            return value;
        return value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ');
    }

    internal bool ContentEquals(ConnectionLogRow other) =>
        Sequence == other.Sequence
        && TimestampUtc == other.TimestampUtc
        && ProcessId == other.ProcessId
        && string.Equals(ProcessName, other.ProcessName, StringComparison.Ordinal)
        && string.Equals(Action, other.Action, StringComparison.Ordinal)
        && string.Equals(Protocol, other.Protocol, StringComparison.Ordinal)
        && string.Equals(RemoteEndpoint, other.RemoteEndpoint, StringComparison.Ordinal)
        && string.Equals(RemoteDomain, other.RemoteDomain, StringComparison.Ordinal)
        && string.Equals(RuleName, other.RuleName, StringComparison.Ordinal);

    internal void Relocalize()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RuleDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimestampDisplay)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ConnectionLogViewModel : INotifyPropertyChanged
{
    private const int MaxDisplayEntries = 200;

    private readonly Func<string, Task<string?>> _sendCommand;
    private readonly Func<bool> _isConnected;
    private long _generation;
    private long _clearedThroughSequence;
    private DateTime? _clearedThroughUtc;
    private long _highestSeenSequence;
    private bool _loaded;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public ObservableCollection<ConnectionLogRow> Entries { get; } = [];
    public ICollectionView EntriesView { get; }

    private ConnectionLogActionFilter _actionFilter = ConnectionLogActionFilter.All;
    public ConnectionLogActionFilter ActionFilter
    {
        get => _actionFilter;
        set
        {
            if (SetField(ref _actionFilter, value))
            {
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterBlocked));
                OnPropertyChanged(nameof(IsFilterWaiting));
                RefreshFilter();
            }
        }
    }

    public bool IsFilterAll
    {
        get => _actionFilter == ConnectionLogActionFilter.All;
        set { if (value) ActionFilter = ConnectionLogActionFilter.All; }
    }

    public bool IsFilterBlocked
    {
        get => _actionFilter == ConnectionLogActionFilter.Blocked;
        set { if (value) ActionFilter = ConnectionLogActionFilter.Blocked; }
    }

    public bool IsFilterWaiting
    {
        get => _actionFilter == ConnectionLogActionFilter.Waiting;
        set { if (value) ActionFilter = ConnectionLogActionFilter.Waiting; }
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetField(ref _searchText, value ?? string.Empty))
                RefreshFilter();
        }
    }

    private string? _statusMessage;
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    /// <summary>How a copy turned out, for the line beside the tabs.</summary>
    public event Action<Notice>? NoticeRaised;

    private bool _statusMessageIsError;
    public bool StatusMessageIsError
    {
        get => _statusMessageIsError;
        private set => SetField(ref _statusMessageIsError, value);
    }

    public bool HasVisibleEntries => !EntriesView.IsEmpty;
    public bool CanCopy => !EntriesView.IsEmpty;
    public bool CanClear => Entries.Count > 0;

    public ConnectionLogViewModel(PipeClient client)
        : this(command => client.SendCommandAsync(command), () => client.State == ConnectionState.Connected)
    {
    }

    internal ConnectionLogViewModel(Func<string, Task<string?>> sendCommand, Func<bool> isConnected)
    {
        _sendCommand = sendCommand;
        _isConnected = isConnected;

        EntriesView = CollectionViewSource.GetDefaultView(Entries);
        EntriesView.Filter = item => item is ConnectionLogRow row && MatchesFilter(row, _actionFilter, _searchText);
    }

    internal static bool MatchesFilter(ConnectionLogRow row, ConnectionLogActionFilter actionFilter, string? searchText)
    {
        if (actionFilter == ConnectionLogActionFilter.Blocked && !row.IsBlocked)
            return false;
        if (actionFilter == ConnectionLogActionFilter.Waiting && !row.IsWaiting)
            return false;

        if (string.IsNullOrWhiteSpace(searchText))
            return true;

        var needle = searchText.Trim();
        return row.ProcessName.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.RemoteEndpoint.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || (row.RemoteDomain?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
            || row.RuleName.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.RuleDisplay.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.Protocol.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.Action.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || row.ActionDisplay.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    public async Task LoadAsync()
    {
        long gen = ++_generation;
        NotifyConnectionStateChanged();
        if (!_isConnected())
        {
            ClearEntries(resetWatermark: false);
            return;
        }

        var response = await _sendCommand("CONNECTION_LOG");
        if (gen != _generation)
            return;
        if (!_isConnected())
        {
            ClearEntries(resetWatermark: false);
            return;
        }
        if (response is null)
            return;

        try
        {
            var raw = JsonSerializer.Deserialize<List<LogDto>>(response, JsonOptions);
            if (raw is null || gen != _generation)
                return;

            var rows = new List<ConnectionLogRow>(raw.Count);
            for (int i = raw.Count - 1; i >= 0; i--)
            {
                var dto = raw[i];
                var utc = NormalizeUtc(dto.Timestamp);
                if (dto.Sequence > _highestSeenSequence)
                    _highestSeenSequence = dto.Sequence;

                if (dto.Sequence > 0)
                {
                    if (dto.Sequence <= _clearedThroughSequence)
                        continue;
                }
                else if (_clearedThroughUtc is { } cleared && utc <= cleared)
                {
                    continue;
                }

                rows.Add(new ConnectionLogRow
                {
                    Sequence = dto.Sequence,
                    TimestampUtc = utc,
                    ProcessId = dto.ProcessId,
                    ProcessName = dto.ProcessName ?? string.Empty,
                    Action = dto.Action ?? string.Empty,
                    Protocol = dto.Protocol ?? string.Empty,
                    LocalEndpoint = dto.LocalEndpoint ?? string.Empty,
                    RemoteEndpoint = dto.RemoteEndpoint ?? string.Empty,
                    RemoteDomain = dto.RemoteDomain,
                    RuleName = dto.RuleName ?? string.Empty
                });
            }

            _loaded = true;
            SyncEntries(rows);
            NotifyConnectionStateChanged();
        }
        catch (JsonException)
        {
            // Ignore malformed response
        }
    }

    public void Clear()
    {
        _generation++;
        if (_highestSeenSequence > 0)
        {
            _clearedThroughSequence = Math.Max(_clearedThroughSequence, _highestSeenSequence);
            _clearedThroughUtc = null;
        }
        else if (Entries.Count > 0)
        {
            var maxTs = Entries[0].TimestampUtc;
            foreach (var row in Entries)
            {
                if (row.TimestampUtc > maxTs)
                    maxTs = row.TimestampUtc;
            }
            _clearedThroughUtc = maxTs;
        }
        else
        {
            _clearedThroughUtc = DateTime.UtcNow;
        }

        ClearEntries(resetWatermark: false);
        StatusMessage = null;
    }

    public void Reset()
    {
        _generation++;
        _loaded = false;
        ClearEntries(resetWatermark: true);
        StatusMessage = null;
    }

    public string BuildCopyText(IReadOnlyList<ConnectionLogRow>? selected = null)
    {
        IReadOnlyList<ConnectionLogRow> rows = selected is { Count: > 0 }
            ? selected
            : EntriesView.Cast<ConnectionLogRow>().ToList();

        if (rows.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("Time\tProcess\tAction\tProtocol\tRemote\tRule");
        foreach (var row in rows)
            sb.AppendLine(row.FormatTsvLine());
        return sb.ToString();
    }

    public void ReportCopied(int count)
    {
        StatusMessageIsError = false;
        StatusMessage = count == 1
            ? LocalizationManager.Text("ConnLog_CopiedOne")
            : LocalizationManager.Format("ConnLog_Copied", count);
        NoticeRaised?.Invoke(new Notice(StatusMessage));
    }

    public void ReportCopyFailed(string error)
    {
        StatusMessageIsError = true;
        StatusMessage = LocalizationManager.Format("ConnLog_CopyFailed", error);
        NoticeRaised?.Invoke(new Notice(StatusMessage, IsError: true));
    }

    internal void ApplyMarketingFixture()
    {
        var now = DateTime.UtcNow;
        ReplaceEntries(
        [
            new ConnectionLogRow
            {
                Sequence = 3,
                TimestampUtc = now.AddSeconds(-4),
                ProcessId = 4120,
                ProcessName = "telemetry-agent",
                Action = "Blocked",
                Protocol = "TCP",
                LocalEndpoint = "192.168.1.24:54812",
                RemoteEndpoint = "203.0.113.42:443",
                RemoteDomain = "metrics.example.net",
                RuleName = "Block telemetry"
            },
            new ConnectionLogRow
            {
                Sequence = 2,
                TimestampUtc = now.AddSeconds(-18),
                ProcessId = 8840,
                ProcessName = "updater",
                Action = "Waiting",
                Protocol = "TCP",
                LocalEndpoint = "192.168.1.24:54790",
                RemoteEndpoint = "198.51.100.17:443",
                RemoteDomain = "updates.example.org",
                RuleName = "Ask mode"
            },
            new ConnectionLogRow
            {
                Sequence = 1,
                TimestampUtc = now.AddSeconds(-35),
                ProcessId = 3204,
                ProcessName = "steam",
                Action = "Established",
                Protocol = "TCP",
                LocalEndpoint = "192.168.1.24:54601",
                RemoteEndpoint = "192.0.2.88:443",
                RemoteDomain = "cdn.steamstatic.com",
                RuleName = string.Empty
            }
        ]);
    }

    /// <summary>
    /// Why no rows show: no service, nothing seen yet, or nothing that fits the filter. Null while
    /// rows show or the first ones are on their way.
    /// </summary>
    public string? EmptyMessage => HasVisibleEntries ? null
        : !_isConnected() && !MarketingCapture.IsEnabled ? LocalizationManager.Text("Empty_NotConnected")
        : Entries.Count > 0 ? LocalizationManager.Text("ConnLog_Empty")
        : _loaded ? LocalizationManager.Text("ConnLog_EmptyYet")
        : null;

    public bool IsLoading => Entries.Count == 0 && EmptyMessage is null;

    internal void NotifyConnectionStateChanged()
    {
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(IsLoading));
    }

    internal void Relocalize()
    {
        StatusMessage = null;
        StatusMessageIsError = false;
        foreach (var row in Entries)
            row.Relocalize();
        RefreshFilter();
    }

    /// <summary>
    /// Updates <see cref="Entries"/> without clearing existing row instances when the snapshot is
    /// unchanged or only has new rows prepended, preserving DataGrid selection and scroll position.
    /// </summary>
    private void SyncEntries(List<ConnectionLogRow> incoming)
    {
        if (incoming.Count == Entries.Count)
        {
            bool identical = true;
            for (int i = 0; i < incoming.Count; i++)
            {
                if (!incoming[i].ContentEquals(Entries[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
                return;
        }

        // Fast incremental path when monotonic sequence IDs are present and existing rows are still a suffix.
        if (Entries.Count > 0 && incoming.Count > 0 && Entries[0].Sequence > 0 && incoming[0].Sequence >= Entries[0].Sequence)
        {
            long headSeq = Entries[0].Sequence;
            int newCount = 0;
            while (newCount < incoming.Count && incoming[newCount].Sequence > headSeq)
                newCount++;

            if (newCount > 0 && newCount < incoming.Count && incoming[newCount].Sequence == headSeq)
            {
                for (int i = newCount - 1; i >= 0; i--)
                    Entries.Insert(0, incoming[i]);
                while (Entries.Count > MaxDisplayEntries)
                    Entries.RemoveAt(Entries.Count - 1);
                NotifyEntryState();
                return;
            }
        }

        ReplaceEntries(incoming);
    }

    private void ReplaceEntries(IReadOnlyList<ConnectionLogRow> rows)
    {
        Entries.Clear();
        foreach (var row in rows)
            Entries.Add(row);
        RefreshFilter();
    }

    private void ClearEntries(bool resetWatermark)
    {
        if (resetWatermark)
        {
            _clearedThroughSequence = 0;
            _clearedThroughUtc = null;
            _highestSeenSequence = 0;
        }
        Entries.Clear();
        RefreshFilter();
    }

    private void RefreshFilter()
    {
        EntriesView.Refresh();
        NotifyEntryState();
    }

    private void NotifyEntryState()
    {
        OnPropertyChanged(nameof(HasVisibleEntries));
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanClear));
        NotifyConnectionStateChanged();
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private sealed class LogDto
    {
        public long Sequence { get; set; }
        public DateTime Timestamp { get; set; }
        public uint ProcessId { get; set; }
        public string? ProcessName { get; set; }
        public string? Action { get; set; }
        public string? Protocol { get; set; }
        public string? LocalEndpoint { get; set; }
        public string? RemoteEndpoint { get; set; }
        public string? RemoteDomain { get; set; }
        public string? RuleName { get; set; }
    }
}
