using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

public class HistoryViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly PipeClient _client;
    private CancellationTokenSource? _loadCts;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ObservableCollection<ObservableValue> _receivedPoints = [];
    private readonly ObservableCollection<ObservableValue> _sentPoints = [];
    private readonly ObservableCollection<string> _labels = [];

    public ISeries[] HistorySeries { get; }

    public Axis[] HistoryYAxes { get; } =
    [
        new Axis
        {
            Name = LocalizationManager.Text("History_Bytes"),
            MinLimit = 0,
            Labeler = v => FormatMB(v)
        }
    ];

    public Axis[] HistoryXAxes { get; }

    private ObservableCollection<string> _processNames = ["ALL"];
    public ObservableCollection<string> ProcessNames
    {
        get => _processNames;
        set => SetField(ref _processNames, value);
    }

    private string _selectedProcess = "ALL";
    public string SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (SetField(ref _selectedProcess, value))
                _ = LoadDataAsync();
        }
    }

    private bool _isHourly = true;
    public bool IsHourly
    {
        get => _isHourly;
        set
        {
            if (SetField(ref _isHourly, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDaily)));
                _ = LoadDataAsync();
            }
        }
    }

    public bool IsDaily
    {
        get => !_isHourly;
        set
        {
            if (value != !_isHourly)
            {
                IsHourly = !value;
            }
        }
    }

    /// <summary>What the chart shows, kept for Export, and whether it's hours or days.</summary>
    private IReadOnlyList<HistoryEntry> _shown = [];
    private bool _shownHourly = true;

    /// <summary>The chart shows a range, so there's something to save.</summary>
    public bool CanExport => _shown.Count > 0;

    /// <summary>The file name Export suggests, which says whether the rows are hours or days.</summary>
    public string ExportFileName => _shownHourly ? "opennetlimit-history-hourly.csv" : "opennetlimit-history-daily.csv";

    private string? _exportMessage;

    /// <summary>Where the last export went, or why it couldn't be saved. Shown under the title.</summary>
    public string? ExportMessage
    {
        get => _exportMessage;
        private set
        {
            if (SetField(ref _exportMessage, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasExportMessage)));
        }
    }

    public bool HasExportMessage => ExportMessage is not null;

    private bool _exportMessageIsError;
    public bool ExportMessageIsError
    {
        get => _exportMessageIsError;
        private set => SetField(ref _exportMessageIsError, value);
    }

    private void Show(IReadOnlyList<HistoryEntry> entries, bool hourly)
    {
        _shown = entries;
        _shownHourly = hourly;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanExport)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExportFileName)));
    }

    /// <summary>
    /// Saves the range the chart shows to <paramref name="path"/> as CSV, with times in this PC's
    /// time zone, then says under the title where it went or why it didn't. UTF-8 with a byte
    /// order mark, so Excel reads names outside ASCII right.
    /// </summary>
    public async Task ExportToAsync(string path)
    {
        var entries = _shown;
        try
        {
            await File.WriteAllTextAsync(path, FormatCsv(entries, _shownHourly, TimeZoneInfo.Local),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            ExportMessageIsError = false;
            ExportMessage = LocalizationManager.Format("History_Exported", entries.Count, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ExportMessageIsError = true;
            ExportMessage = LocalizationManager.Format("History_ExportFailed", ex.Message);
        }
    }

    public HistoryViewModel(PipeClient client)
    {
        _client = client;

        HistorySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _receivedPoints,
                Name = LocalizationManager.Text("History_Received"),
                Fill = new SolidColorPaint(new SKColor(0x2C, 0xCA, 0xF6, 0xE6)),
                MaxBarWidth = 20
            },
            new ColumnSeries<ObservableValue>
            {
                Values = _sentPoints,
                Name = LocalizationManager.Text("History_Sent"),
                Fill = new SolidColorPaint(new SKColor(0x4B, 0xE5, 0xA2, 0xD8)),
                MaxBarWidth = 20
            }
        ];

        HistoryXAxes =
        [
            new Axis
            {
                Labels = _labels,
                LabelsRotation = 45,
                TextSize = 10
            }
        ];

        ThemeManager.ThemeChanged += OnThemeChanged;
        ApplyChartTheme();
    }

    internal void ApplyMarketingFixture()
    {
        _labels.Clear();
        _receivedPoints.Clear();
        _sentPoints.Clear();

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
                BytesSent = (long)(sent[i] * 1024 * 1024)
            });
            _labels.Add(FormatLabel(entries[i].Period, isHourly: true, TimeZoneInfo.Local));
            _receivedPoints.Add(new ObservableValue(received[i]));
            _sentPoints.Add(new ObservableValue(sent[i]));
        }
        Show(entries, hourly: true);

        ProcessNames = new ObservableCollection<string>
        {
            "ALL",
            "msedge",
            "steam",
            "OneDrive",
            "Teams"
        };
    }

    public async Task LoadDataAsync()
    {
        // Cancel and dispose any previous in-flight load to prevent
        // interleaved chart updates and avoid leaking WaitHandles
        var oldCts = _loadCts;
        oldCts?.Cancel();
        oldCts?.Dispose();
        var cts = _loadCts = new CancellationTokenSource();

        if (_client.State != ConnectionState.Connected)
            return;

        var command = _isHourly ? "STATS_HOURLY" : "STATS_DAILY";
        var processFilter = _selectedProcess == "ALL" ? "" : $" {_selectedProcess}";
        var response = await _client.SendCommandAsync($"{command}{processFilter}");
        if (response is null || cts.Token.IsCancellationRequested) return;

        try
        {
            var entries = JsonSerializer.Deserialize<List<HistoryEntry>>(response, JsonOptions);
            if (entries is null || cts.Token.IsCancellationRequested) return;

            _receivedPoints.Clear();
            _sentPoints.Clear();
            _labels.Clear();

            foreach (var entry in entries)
            {
                var label = FormatLabel(entry.Period, _isHourly, TimeZoneInfo.Local);
                _labels.Add(label);
                _receivedPoints.Add(new ObservableValue(entry.BytesReceived / (1024.0 * 1024)));
                _sentPoints.Add(new ObservableValue(entry.BytesSent / (1024.0 * 1024)));
            }
            Show(entries, _isHourly);
        }
        catch (JsonException)
        {
            // Invalid response — ignore
        }

        if (!cts.Token.IsCancellationRequested)
            await LoadProcessListAsync();
    }

    private async Task LoadProcessListAsync()
    {
        var response = await _client.SendCommandAsync("STATS_TOP");
        if (response is null) return;

        try
        {
            var entries = JsonSerializer.Deserialize<List<TopEntry>>(response, JsonOptions);
            if (entries is null) return;

            var names = new ObservableCollection<string> { "ALL" };
            foreach (var entry in entries)
                names.Add(entry.ProcessName);

            ProcessNames = names;
        }
        catch (JsonException)
        {
            // Invalid response — ignore
        }
    }

    private const string CsvHeader = "process_name,period_utc,start_local,end_local,bytes_received,bytes_sent";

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
                .Append(entry.BytesSent.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        return csv.ToString();
    }

    /// <summary>
    /// When a period the service names ("2026-12-18T14" for an hour, "2026-12-18" for a day,
    /// both UTC) starts and ends in <paramref name="zone"/>. Null when it isn't one of those.
    /// </summary>
    internal static (DateTime Start, DateTime End)? LocalSpan(string period, bool hourly, TimeZoneInfo zone)
    {
        if (!DateTime.TryParseExact(period, hourly ? "yyyy-MM-dd'T'HH" : "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
            return null;
        var end = hourly ? start.AddHours(1) : start.AddDays(1);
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

    /// <summary>The chart's label for a period: the hour in <paramref name="zone"/>, or the day.</summary>
    internal static string FormatLabel(string period, bool isHourly, TimeZoneInfo zone)
    {
        if (isHourly && LocalSpan(period, hourly: true, zone) is { } hour)
            return hour.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (!isHourly && period.Length >= 10)
        {
            // "2024-01-15" → "Jan 15"
            if (DateTime.TryParse(period, out var dt))
                return dt.ToString("MMM dd");
        }
        return period;
    }

    private static string FormatMB(double value)
    {
        if (value >= 1024)
            return $"{value / 1024:F1} GB";
        return $"{value:F0} MB";
    }

    private void OnThemeChanged(AppTheme _)
    {
        ApplyChartTheme();
    }

    private void ApplyChartTheme()
    {
        var colors = ThemeManager.GetChartColors();
        var labelPaint = new SolidColorPaint(new SKColor(colors.LabelR, colors.LabelG, colors.LabelB));
        var gridPaint = new SolidColorPaint(new SKColor(colors.GridR, colors.GridG, colors.GridB)) { StrokeThickness = 1 };

        foreach (var axis in HistoryYAxes)
        {
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
            axis.SeparatorsPaint = gridPaint;
        }

        foreach (var axis in HistoryXAxes)
        {
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
        }
    }

    public void Dispose()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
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
    }

    private class TopEntry
    {
        public string ProcessName { get; set; } = string.Empty;
        public long TotalBytesReceived { get; set; }
        public long TotalBytesSent { get; set; }
    }
}
