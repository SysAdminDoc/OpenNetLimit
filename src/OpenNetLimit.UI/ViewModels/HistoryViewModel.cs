using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Painting;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using SkiaSharp;

namespace OpenNetLimit.UI.ViewModels;

public enum HistorySpan
{
    Last24Hours = 1,
    Last7Days = 7,
    Last30Days = 30,
    Last90Days = 90,
    Last12Months = 365
}

public sealed class TopApplicationRow
{
    public string ProcessName { get; init; } = string.Empty;
    public long BytesReceived { get; init; }
    public long BytesSent { get; init; }
    public long TotalBytes => BytesReceived + BytesSent;
    public double SharePercent { get; init; }

    public string DownloadedDisplay => ByteFormatting.FormatBytes(BytesReceived);
    public string UploadedDisplay => ByteFormatting.FormatBytes(BytesSent);
    public string TotalDisplay => ByteFormatting.FormatBytes(TotalBytes);
    public string ShareDisplay => string.Create(ByteFormatting.Numbers, $"{SharePercent:0.0}%");
}

public class HistoryViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<string, Task<string?>> _sendCommand;
    private readonly Func<bool> _isConnected;
    private CancellationTokenSource? _loadCts;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ObservableCollection<ObservableValue> _receivedPoints = [];
    private readonly ObservableCollection<ObservableValue> _sentPoints = [];
    private readonly ObservableCollection<string> _labels = [];

    public ISeries[] HistorySeries { get; }

    private Paint? _tooltipBackgroundPaint;
    private Paint? _tooltipTextPaint;

    public Paint? TooltipBackgroundPaint
    {
        get => _tooltipBackgroundPaint;
        private set => SetField(ref _tooltipBackgroundPaint, value);
    }

    public Paint? TooltipTextPaint
    {
        get => _tooltipTextPaint;
        private set => SetField(ref _tooltipTextPaint, value);
    }

    public Axis[] HistoryYAxes { get; } =
    [
        new Axis
        {
            MinLimit = 0,
            ForceStepToMin = true
        }
    ];

    public Axis[] HistoryXAxes { get; }

    public ObservableCollection<TopApplicationRow> TopApplications { get; } = [];

    public bool HasTopApplications => TopApplications.Count > 0;

    private bool _loading;
    private bool _chartFailed;
    private bool _topFailed;

    public bool IsLoadingChart => _loading && !HasChartData;
    public bool IsLoadingTop => _loading && !HasTopApplications;

    /// <summary>Why the chart has nothing to show, or null while it has something or is loading.</summary>
    public string? ChartEmptyText => HasChartData || _loading ? null
        : EmptyReason(_chartFailed) ?? LocalizationManager.Text("History_ChartEmpty");

    public string? TopEmptyText => HasTopApplications || _loading ? null
        : EmptyReason(_topFailed) ?? LocalizationManager.Text("History_TopAppsEmpty");

    private string? EmptyReason(bool failed) =>
        !_isConnected() && !MarketingCapture.IsEnabled ? LocalizationManager.Text("Empty_NotConnected")
        : failed ? LocalizationManager.Text("History_LoadFailed")
        : null;

    private void SetLoading(bool loading)
    {
        _loading = loading;
        OnStateChanged();
    }

    internal void OnStateChanged()
    {
        foreach (var name in new[] { nameof(IsLoadingChart), nameof(IsLoadingTop), nameof(ChartEmptyText), nameof(TopEmptyText), nameof(Subtitle) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static string AllProcessesLabel => LocalizationManager.Text("History_AllProcesses");
    private bool _isAllSelected = true;

    public bool HasChartData => _shown.Count > 0;

    /// <summary>
    /// How much of what the chart shows went over the internet and how much stayed on the local
    /// network. What a version older than the split counted is a figure of its own.
    /// </summary>
    public string Subtitle
    {
        get
        {
            if (_shown.Count == 0)
                return LocalizationManager.Text("History_Subtitle");
            var total = _shown.Sum(e => e.BytesReceived + e.BytesSent);
            if (_shown.All(e => e.InternetBytesReceived is null))
                return LocalizationManager.Format("History_NotSplit", ByteFormatting.FormatBytes(total));
            var internet = _shown.Sum(e => (e.InternetBytesReceived ?? 0) + (e.InternetBytesSent ?? 0));
            var local = _shown.Sum(e => (e.LocalBytesReceived ?? 0) + (e.LocalBytesSent ?? 0));
            var older = total - internet - local;
            return older > 0
                ? LocalizationManager.Format("History_SplitWithOlder", ByteFormatting.FormatBytes(internet),
                    ByteFormatting.FormatBytes(local), ByteFormatting.FormatBytes(older))
                : LocalizationManager.Format("History_Split", ByteFormatting.FormatBytes(internet), ByteFormatting.FormatBytes(local));
        }
    }

    private ObservableCollection<string> _processNames = [AllProcessesLabel];
    public ObservableCollection<string> ProcessNames
    {
        get => _processNames;
        set => SetField(ref _processNames, value);
    }

    private string _selectedProcess = AllProcessesLabel;
    private bool _updatingProcessList;
    public string SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (_updatingProcessList)
                return;
            var all = AllProcessesLabel;
            bool isAll = string.IsNullOrWhiteSpace(value)
                || value.Equals("ALL", StringComparison.OrdinalIgnoreCase)
                || value.Equals(all, StringComparison.OrdinalIgnoreCase);
            var normalized = isAll ? all : value;
            _isAllSelected = isAll;
            if (SetField(ref _selectedProcess, normalized))
                _ = LoadDataAsync();
        }
    }

    private HistorySpan _selectedSpan = HistorySpan.Last24Hours;
    public HistorySpan SelectedSpan
    {
        get => _selectedSpan;
        set
        {
            if (SetField(ref _selectedSpan, value))
            {
                OnSpanChanged();
                _ = LoadDataAsync();
            }
        }
    }

    public int SpanDays => (int)_selectedSpan;

    public bool Is24Hours
    {
        get => _selectedSpan == HistorySpan.Last24Hours;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last24Hours;
        }
    }

    public bool Is7Days
    {
        get => _selectedSpan == HistorySpan.Last7Days;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last7Days;
        }
    }

    public bool Is30Days
    {
        get => _selectedSpan == HistorySpan.Last30Days;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last30Days;
        }
    }

    public bool Is90Days
    {
        get => _selectedSpan == HistorySpan.Last90Days;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last90Days;
        }
    }

    public bool Is12Months
    {
        get => _selectedSpan == HistorySpan.Last12Months;
        set
        {
            if (value) SelectedSpan = HistorySpan.Last12Months;
        }
    }

    private int _daysKept = HistoryRetention.Default.DailyDays;

    /// <summary>
    /// The days of daily totals the service keeps, 0 for all of them. 12 months is there to pick
    /// only when it can show more than 90 days does.
    /// </summary>
    public int DaysKept
    {
        get => _daysKept;
        set
        {
            if (!SetField(ref _daysKept, value))
                return;
            OnTwelveMonthsChanged();
            if (Is12Months && !CanShow12Months)
                SelectedSpan = HistorySpan.Last90Days;
        }
    }

    public bool CanShow12Months => _daysKept == HistoryRetention.Keep || _daysKept > (int)HistorySpan.Last90Days;

    /// <summary>Why 12 months can't be picked, or null when it can.</summary>
    public string? TwelveMonthsHint => CanShow12Months ? null : LocalizationManager.Format("History_Span12mHint", _daysKept);

    private void OnTwelveMonthsChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanShow12Months)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TwelveMonthsHint)));
    }

    public bool IsHourly
    {
        get => _selectedSpan == HistorySpan.Last24Hours;
        set
        {
            if (value && _selectedSpan != HistorySpan.Last24Hours)
                SelectedSpan = HistorySpan.Last24Hours;
            else if (!value && _selectedSpan == HistorySpan.Last24Hours)
                SelectedSpan = HistorySpan.Last30Days;
        }
    }

    public bool IsDaily
    {
        get => !IsHourly;
        set
        {
            if (value && _selectedSpan == HistorySpan.Last24Hours)
                SelectedSpan = HistorySpan.Last30Days;
            else if (!value && _selectedSpan != HistorySpan.Last24Hours)
                SelectedSpan = HistorySpan.Last24Hours;
        }
    }

    private void OnSpanChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpanDays)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is24Hours)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is7Days)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is30Days)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is90Days)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is12Months)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHourly)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDaily)));
    }

    /// <summary>What the chart shows, kept for Export, and the range it covers: hours for a day, months for a year, days for the rest.</summary>
    private IReadOnlyList<HistoryEntry> _shown = [];
    private HistorySpan _shownSpan = HistorySpan.Last24Hours;
    private bool ShownHourly => _shownSpan == HistorySpan.Last24Hours;

    /// <summary>The chart shows a range, so there's something to save.</summary>
    public bool CanExport => _shown.Count > 0;

    /// <summary>The file name Export suggests, which says whether the rows are hours, days or months.</summary>
    public string ExportFileName => _shownSpan switch
    {
        HistorySpan.Last24Hours => "opennetlimit-history-hourly.csv",
        HistorySpan.Last12Months => "opennetlimit-history-monthly.csv",
        _ => "opennetlimit-history-daily.csv"
    };

    private string? _exportMessage;

    /// <summary>Where the last export went, or why it couldn't be saved.</summary>
    public string? ExportMessage
    {
        get => _exportMessage;
        private set => SetField(ref _exportMessage, value);
    }

    /// <summary>How an export turned out, for the line beside the tabs.</summary>
    public event Action<Notice>? NoticeRaised;

    private bool _exportMessageIsError;
    public bool ExportMessageIsError
    {
        get => _exportMessageIsError;
        private set => SetField(ref _exportMessageIsError, value);
    }

    private void Show(IReadOnlyList<HistoryEntry> entries, HistorySpan span)
    {
        _shown = entries;
        _shownSpan = span;
        DrawChart();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanExport)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasChartData)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExportFileName)));
        OnStateChanged();
    }

    /// <summary>
    /// Draws what's shown in one unit, picked from the tallest bar, so the axis never mixes MB and GB.
    /// </summary>
    private void DrawChart()
    {
        _labels.Clear();
        _receivedPoints.Clear();
        _sentPoints.Clear();
        var largest = _shown.Count == 0 ? 0 : _shown.Max(e => Math.Max(e.BytesReceived, e.BytesSent));
        var (unit, name) = ChartUnit(largest);
        foreach (var entry in _shown)
        {
            _labels.Add(FormatLabel(entry.Period, ShownHourly, TimeZoneInfo.Local));
            _receivedPoints.Add(new ObservableValue(entry.BytesReceived / unit));
            _sentPoints.Add(new ObservableValue(entry.BytesSent / unit));
        }
        // The top grid line sits just over the tallest bar. The chart's own choice leaves a band empty above it.
        var step = AxisStep(largest / unit);
        HistoryYAxes[0].MinStep = step;
        HistoryYAxes[0].MaxLimit = Math.Max(1, Math.Ceiling(largest / unit / step)) * step;
        HistoryYAxes[0].Labeler = value => value.ToString("0.##", CultureInfo.CurrentCulture) + " " + name;
    }

    /// <summary>
    /// The gap between two grid lines in the chart's unit: 1, 2 or 5 times a power of ten, as small
    /// as it can be with no more than four lines above zero.
    /// </summary>
    internal static double AxisStep(double tallest)
    {
        for (var scale = 0.1; ; scale *= 10)
        {
            foreach (var digit in (double[])[1, 2, 5])
            {
                if (tallest <= 4 * digit * scale)
                    return digit * scale;
            }
        }
    }

    internal static (double Bytes, string Name) ChartUnit(long largest) => largest switch
    {
        >= 1024L * 1024 * 1024 => (1024.0 * 1024 * 1024, "GB"),
        >= 1024L * 1024 => (1024.0 * 1024, "MB"),
        _ => (1024.0, "KB")
    };

    /// <summary>
    /// Saves the range the chart shows to <paramref name="path"/> as CSV, with times in this PC's
    /// time zone, then says where it went or why it didn't. UTF-8 with a byte
    /// order mark, so Excel reads names outside ASCII right.
    /// </summary>
    public async Task ExportToAsync(string path)
    {
        var entries = _shown;
        try
        {
            await File.WriteAllTextAsync(path, FormatCsv(entries, ShownHourly, TimeZoneInfo.Local),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            ExportMessageIsError = false;
            var file = Path.GetFileName(path);
            ExportMessage = entries.Count == 1
                ? LocalizationManager.Format("History_ExportedOne", file)
                : LocalizationManager.Format("History_Exported", entries.Count, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ExportMessageIsError = true;
            ExportMessage = LocalizationManager.Format("History_ExportFailed", ex.Message);
        }
        NoticeRaised?.Invoke(new Notice(ExportMessage, ExportMessageIsError, ExportMessageIsError ? null : path));
    }

    public HistoryViewModel(PipeClient client)
        : this(command => client.SendCommandAsync(command), () => client.State == ConnectionState.Connected)
    {
    }

    internal HistoryViewModel(Func<string, Task<string?>> sendCommand, Func<bool> isConnected)
    {
        _sendCommand = sendCommand;
        _isConnected = isConnected;

        HistorySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _receivedPoints,
                Name = LocalizationManager.Text("History_Received"),
                MaxBarWidth = 20
            },
            new ColumnSeries<ObservableValue>
            {
                Values = _sentPoints,
                Name = LocalizationManager.Text("History_Sent"),
                MaxBarWidth = 20
            }
        ];

        HistoryXAxes =
        [
            new Axis
            {
                Labels = _labels
            }
        ];

        ThemeManager.ThemeChanged += OnThemeChanged;
        TextScale.Changed += ApplyChartTheme;
        ApplyChartTheme();
        DrawChart();
    }

    internal void Relocalize()
    {
        if (HistorySeries.Length >= 2)
        {
            HistorySeries[0].Name = LocalizationManager.Text("History_Received");
            HistorySeries[1].Name = LocalizationManager.Text("History_Sent");
        }

        var allLabel = AllProcessesLabel;
        _updatingProcessList = true;
        try
        {
            if (ProcessNames.Count > 0)
                ProcessNames[0] = allLabel;
            if (_isAllSelected)
            {
                _selectedProcess = allLabel;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedProcess)));
            }
        }
        finally
        {
            _updatingProcessList = false;
        }

        ExportMessage = null;
        ExportMessageIsError = false;
        OnTwelveMonthsChanged();
        DrawChart();
        OnStateChanged();
    }

    internal void ApplyMarketingFixture()
    {
        double[] received = [420, 680, 930, 760, 1180, 1440, 1320, 1710, 1580, 1860];
        double[] sent = [110, 160, 240, 180, 310, 380, 340, 460, 410, 520];

        // 8 AM to 5 PM today, as the service would send them, so Export saves what the chart shows.
        var entries = new List<HistoryEntry>();
        for (int i = 0; i < received.Length; i++)
        {
            var start = TimeZoneInfo.ConvertTimeToUtc(DateTime.Today.AddHours(8 + i), TimeZoneInfo.Local);
            entries.Add(new HistoryEntry
            {
                ProcessName = "ALL",
                Period = start.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture),
                BytesReceived = (long)(received[i] * 1024 * 1024),
                BytesSent = (long)(sent[i] * 1024 * 1024),
                InternetBytesReceived = (long)(received[i] * 0.9 * 1024 * 1024),
                InternetBytesSent = (long)(sent[i] * 0.9 * 1024 * 1024),
                LocalBytesReceived = (long)(received[i] * 1024 * 1024) - (long)(received[i] * 0.9 * 1024 * 1024),
                LocalBytesSent = (long)(sent[i] * 1024 * 1024) - (long)(sent[i] * 0.9 * 1024 * 1024)
            });
        }
        Show(entries, HistorySpan.Last24Hours);

        ApplyTopEntries(
        [
            new TopEntry { ProcessName = "steam", TotalBytesReceived = 6_420L * 1024 * 1024, TotalBytesSent = 410L * 1024 * 1024 },
            new TopEntry { ProcessName = "msedge", TotalBytesReceived = 3_180L * 1024 * 1024, TotalBytesSent = 890L * 1024 * 1024 },
            new TopEntry { ProcessName = "OneDrive", TotalBytesReceived = 1_450L * 1024 * 1024, TotalBytesSent = 1_240L * 1024 * 1024 },
            new TopEntry { ProcessName = "Teams", TotalBytesReceived = 830L * 1024 * 1024, TotalBytesSent = 570L * 1024 * 1024 }
        ]);
    }

    public async Task LoadDataAsync()
    {
        // Cancel and dispose any previous in-flight load to prevent
        // interleaved chart updates and avoid leaking WaitHandles
        var oldCts = _loadCts;
        oldCts?.Cancel();
        oldCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        // Read now: once a newer load has disposed the source, asking it for the token throws.
        var ct = _loadCts.Token;

        if (!_isConnected())
        {
            Clear();
            return;
        }

        SetLoading(true);
        var span = _selectedSpan;
        var now = DateTime.UtcNow;
        var days = DaysBack(span, now);
        var response = await _sendCommand(ChartCommand(span, days, _isAllSelected ? null : _selectedProcess));
        if (ct.IsCancellationRequested) return;

        var rawEntries = ReadList<HistoryEntry>(response);
        _chartFailed = rawEntries is null;
        Show(rawEntries is null ? [] : FilterEntriesForSpan(rawEntries, span, now), span);

        await LoadTopApplicationsAsync(days, ct);
        if (!ct.IsCancellationRequested)
            SetLoading(false);
    }

    /// <summary>
    /// The days to ask the service for. 12 months starts on the first of a month, 11 months before
    /// this one, so every bar is a whole month up to today.
    /// </summary>
    internal static int DaysBack(HistorySpan span, DateTime utcNow) => span == HistorySpan.Last12Months
        ? (utcNow.Date - new DateTime(utcNow.Year, utcNow.Month, 1).AddMonths(-11)).Days
        : (int)span;

    /// <summary>The service answers a plain STATS_DAILY with 30 days, and further back only when it's told how far.</summary>
    private static string ChartCommand(HistorySpan span, int days, string? process) => span switch
    {
        HistorySpan.Last90Days or HistorySpan.Last12Months =>
            $"STATS_DAILY {JsonSerializer.Serialize(new { process, days }, JsonOptions)}",
        HistorySpan.Last24Hours => process is null ? "STATS_HOURLY" : $"STATS_HOURLY {process}",
        _ => process is null ? "STATS_DAILY" : $"STATS_DAILY {process}"
    };

    /// <summary>The list a reply holds, or null for no reply, an error, or anything else that isn't one.</summary>
    private static List<T>? ReadList<T>(string? reply)
    {
        if (reply is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<T>>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task LoadTopApplicationsAsync(int days, CancellationToken ct)
    {
        var response = await _sendCommand(string.Create(CultureInfo.InvariantCulture, $"STATS_TOP {days}"));
        if (ct.IsCancellationRequested) return;

        var entries = ReadList<TopEntry>(response);
        _topFailed = entries is null;
        if (entries is null)
            ClearTopApplications();
        else
            ApplyTopEntries(entries);
    }

    public void Clear()
    {
        _loadCts?.Cancel();
        _loading = _chartFailed = _topFailed = false;
        ClearTopApplications();
        Show([], _selectedSpan);
    }

    private void ClearTopApplications()
    {
        if (TopApplications.Count > 0)
        {
            TopApplications.Clear();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTopApplications)));
        }
    }

    private void ApplyTopEntries(IReadOnlyList<TopEntry> entries)
    {
        var rows = BuildTopApplications(entries);
        TopApplications.Clear();
        foreach (var row in rows)
            TopApplications.Add(row);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTopApplications)));

        var allLabel = AllProcessesLabel;
        var names = new ObservableCollection<string> { allLabel };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { allLabel, "ALL" };
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.ProcessName) && seen.Add(row.ProcessName))
                names.Add(row.ProcessName);
        }

        // Keep exact-case parity with ProcessNames so WPF ComboBox doesn't push null
        // when SQLite returns different casing (e.g. "Steam" vs "steam") across spans.
        string? matched = _isAllSelected ? allLabel : null;
        if (matched is null)
        {
            foreach (var name in names)
            {
                if (name.Equals(_selectedProcess, StringComparison.OrdinalIgnoreCase))
                {
                    matched = name;
                    break;
                }
            }
        }

        if (matched is not null)
        {
            if (!string.Equals(matched, _selectedProcess, StringComparison.Ordinal))
                _selectedProcess = matched;
        }
        else if (!string.IsNullOrWhiteSpace(_selectedProcess))
        {
            names.Add(_selectedProcess);
        }

        // Suppress WPF ComboBox transient SelectedItem=null write-backs during ItemsSource swap,
        // then notify SelectedProcess so the ComboBox binds cleanly to the exact-cased item.
        try
        {
            _updatingProcessList = true;
            ProcessNames = names;
        }
        finally
        {
            _updatingProcessList = false;
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedProcess)));
    }

    internal static IReadOnlyList<TopApplicationRow> BuildTopApplications(IReadOnlyList<TopEntry> entries)
    {
        if (entries.Count == 0)
            return [];

        double grandTotal = 0;
        foreach (var entry in entries)
        {
            var down = Math.Max(0L, entry.TotalBytesReceived);
            var up = Math.Max(0L, entry.TotalBytesSent);
            grandTotal += down + up;
        }

        return entries
            .Select(entry =>
            {
                var down = Math.Max(0L, entry.TotalBytesReceived);
                var up = Math.Max(0L, entry.TotalBytesSent);
                var total = down + up;
                var share = grandTotal > 0 ? Math.Clamp(total * 100.0 / grandTotal, 0.0, 100.0) : 0.0;
                return new TopApplicationRow
                {
                    ProcessName = entry.ProcessName,
                    BytesReceived = down,
                    BytesSent = up,
                    SharePercent = share
                };
            })
            .OrderByDescending(row => row.TotalBytes)
            .ThenBy(row => row.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static List<HistoryEntry> FilterEntriesForSpan(List<HistoryEntry> entries, HistorySpan span, DateTime utcNow)
    {
        if (span == HistorySpan.Last12Months)
            return ByMonth(entries);
        if (span != HistorySpan.Last7Days || entries.Count == 0)
            return entries;

        var cutoff = utcNow.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var filtered = new List<HistoryEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (DateTime.TryParseExact(entry.Period, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _))
            {
                if (string.CompareOrdinal(entry.Period, cutoff) >= 0)
                    filtered.Add(entry);
            }
            else
            {
                filtered.Add(entry);
            }
        }
        return filtered;
    }

    /// <summary>Daily totals added up per month, as "2026-12". A year of days is too many bars to read.</summary>
    private static List<HistoryEntry> ByMonth(List<HistoryEntry> days) => days
        .GroupBy(day => day.Period[..Math.Min(MonthFormat.Length, day.Period.Length)], StringComparer.Ordinal)
        .OrderBy(month => month.Key, StringComparer.Ordinal)
        .Select(month => new HistoryEntry
        {
            ProcessName = month.First().ProcessName,
            Period = month.Key,
            BytesReceived = month.Sum(day => day.BytesReceived),
            BytesSent = month.Sum(day => day.BytesSent),
            InternetBytesReceived = SumOfSplit(month, day => day.InternetBytesReceived),
            InternetBytesSent = SumOfSplit(month, day => day.InternetBytesSent),
            LocalBytesReceived = SumOfSplit(month, day => day.LocalBytesReceived),
            LocalBytesSent = SumOfSplit(month, day => day.LocalBytesSent)
        })
        .ToList();

    /// <summary>Null when none of the days is split, as the service says it for a day.</summary>
    private static long? SumOfSplit(IEnumerable<HistoryEntry> days, Func<HistoryEntry, long?> bytes) =>
        days.Any(day => bytes(day) is not null) ? days.Sum(bytes) : null;

    private const string MonthFormat = "yyyy-MM";

    private const string CsvHeader = "process_name,period_utc,start_local,end_local,bytes_received,bytes_sent,"
        + "internet_received,internet_sent,local_received,local_sent";

    /// <summary>
    /// The entries as CSV: the service's own columns (its <c>?format=csv</c>) plus when each
    /// period starts and ends in <paramref name="zone"/>. The service counts in UTC hours and
    /// days, so a day runs from the hour UTC midnight is here to the same hour the next day.
    /// Text a spreadsheet would run as a formula is written as text, like the service does.
    /// </summary>
    internal static string FormatCsv(IReadOnlyList<HistoryEntry> entries, bool hourly, TimeZoneInfo zone)
    {
        var csv = new StringBuilder(CsvHeader).Append("\r\n");
        foreach (var entry in entries)
        {
            var span = LocalSpan(entry.Period, hourly, zone);
            csv.Append(CsvText(entry.ProcessName)).Append(',')
                .Append(CsvText(entry.Period)).Append(',')
                .Append(span is { } start ? LocalText(start.Start) : string.Empty).Append(',')
                .Append(span is { } end ? LocalText(end.End) : string.Empty).Append(',')
                .Append(entry.BytesReceived.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(entry.BytesSent.ToString(CultureInfo.InvariantCulture));
            // Empty where the period isn't split.
            foreach (var part in new[] { entry.InternetBytesReceived, entry.InternetBytesSent, entry.LocalBytesReceived, entry.LocalBytesSent })
                csv.Append(',').Append(part?.ToString(CultureInfo.InvariantCulture));
            csv.Append("\r\n");
        }
        return csv.ToString();
    }

    /// <summary>
    /// When a period the service names ("2026-12-18T14" for an hour, "2026-12-18" for a day,
    /// both UTC) or a month of its days ("2026-12") starts and ends in <paramref name="zone"/>.
    /// Null when it isn't one of those.
    /// </summary>
    internal static (DateTime Start, DateTime End)? LocalSpan(string period, bool hourly, TimeZoneInfo zone)
    {
        bool monthly = !hourly && period.Length == MonthFormat.Length;
        if (!DateTime.TryParseExact(period, hourly ? "yyyy-MM-dd'T'HH" : monthly ? MonthFormat : "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
            return null;
        var end = hourly ? start.AddHours(1) : monthly ? start.AddMonths(1) : start.AddDays(1);
        return (TimeZoneInfo.ConvertTimeFromUtc(start, zone), TimeZoneInfo.ConvertTimeFromUtc(end, zone));
    }

    private static string LocalText(DateTime time) => time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// A CSV cell. A process name is whatever its program file is called, so one starting with
    /// = + - @ would run as a formula in Excel or Sheets. A leading quote makes it text.
    /// </summary>
    private static string CsvText(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// The chart's label for a period: the hour in <paramref name="zone"/>, the day or the month,
    /// the way the language writes them ("9 AM", "Dec 18" and "Dec 2026", or "9:00" and "18 dic").
    /// </summary>
    internal static string FormatLabel(string period, bool isHourly, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var dates = culture.DateTimeFormat;
        if (isHourly && LocalSpan(period, hourly: true, zone) is { } hour)
            return hour.Start.ToString(dates.ShortTimePattern.Contains('h') && hour.Start.Minute == 0
                ? HourPattern(dates.ShortTimePattern)
                : dates.ShortTimePattern, culture);
        if (!isHourly && DateTime.TryParseExact(period, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day.ToString(dates.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture);
        if (!isHourly && DateTime.TryParseExact(period, MonthFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return month.ToString(dates.YearMonthPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture);
        return period;
    }

    /// <summary>
    /// A 12-hour clock without its minutes: "h:mm tt" to "h tt". Windows puts a narrow space before
    /// the AM, which the chart's font may not have.
    /// </summary>
    private static string HourPattern(string shortTime) =>
        shortTime.Replace(":mm", string.Empty, StringComparison.Ordinal).Replace((char)0x202F, ' ');

    private void OnThemeChanged(AppTheme _)
    {
        ApplyChartTheme();
    }

    private void ApplyChartTheme()
    {
        var labelPaint = new SolidColorPaint(ThemeManager.GetChartColor("MutedTextBrush"));
        var gridPaint = new SolidColorPaint(ThemeManager.GetChartColor("GridLineBrush")) { StrokeThickness = 1 };

        if (HistorySeries.Length >= 2)
        {
            if (HistorySeries[0] is ColumnSeries<ObservableValue> recv)
                recv.Fill = new SolidColorPaint(ThemeManager.GetChartColor("DownloadBrush", 0xE6));
            if (HistorySeries[1] is ColumnSeries<ObservableValue> sent)
                sent.Fill = new SolidColorPaint(ThemeManager.GetChartColor("UploadBrush", 0xE6));
        }

        TooltipBackgroundPaint = new SolidColorPaint(ThemeManager.GetChartColor("SurfaceRaisedBrush"));
        TooltipTextPaint = new SolidColorPaint(ThemeManager.GetChartColor("TextBrush"));

        foreach (var axis in HistoryYAxes)
        {
            axis.TextSize = TrafficChartViewModel.AxisTextSize * TextScale.Factor;
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
            axis.SeparatorsPaint = gridPaint;
        }

        foreach (var axis in HistoryXAxes)
        {
            axis.TextSize = TrafficChartViewModel.AxisTextSize * TextScale.Factor;
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
        }
    }

    public void Dispose()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        TextScale.Changed -= ApplyChartTheme;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    internal sealed class HistoryEntry
    {
        public string ProcessName { get; set; } = string.Empty;
        public string Period { get; set; } = string.Empty;
        public long BytesReceived { get; set; }
        public long BytesSent { get; set; }

        /// <summary>How much of the two above is split, all four null when none of it is.</summary>
        public long? InternetBytesReceived { get; set; }
        public long? InternetBytesSent { get; set; }
        public long? LocalBytesReceived { get; set; }
        public long? LocalBytesSent { get; set; }
    }

    internal sealed class TopEntry
    {
        public string ProcessName { get; set; } = string.Empty;
        public long TotalBytesReceived { get; set; }
        public long TotalBytesSent { get; set; }
    }
}
