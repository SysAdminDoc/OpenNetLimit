using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Painting;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using OpenNetLimit.Core;
using OpenNetLimit.UI.Services;
using SkiaSharp;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// Owns the live download/upload rate time series, chart axes, theme styling, and axis formatting
/// displayed on the Applications tab.
/// </summary>
public sealed class TrafficChartViewModel : INotifyPropertyChanged
{
    public const int MaxPoints = 60;

    /// <summary>
    /// Axis labels match the app's small text, times the text size. The library's own 16 crowds a chart
    /// this short.
    /// </summary>
    internal const double AxisTextSize = 11;

    private readonly ObservableCollection<ObservableValue> _downloadPoints = [];
    private readonly ObservableCollection<ObservableValue> _uploadPoints = [];
    private Paint? _tooltipBackgroundPaint;
    private Paint? _tooltipTextPaint;

    public ISeries[] ChartSeries { get; }

    /// <summary>Nothing measured yet, which is how it stays without the service.</summary>
    public bool IsEmpty => _downloadPoints.Count == 0;

    public Paint? TooltipBackgroundPaint
    {
        get => _tooltipBackgroundPaint;
        private set
        {
            if (Equals(_tooltipBackgroundPaint, value)) return;
            _tooltipBackgroundPaint = value;
            OnPropertyChanged();
        }
    }

    public Paint? TooltipTextPaint
    {
        get => _tooltipTextPaint;
        private set
        {
            if (Equals(_tooltipTextPaint, value)) return;
            _tooltipTextPaint = value;
            OnPropertyChanged();
        }
    }

    public Axis[] ChartYAxes { get; } =
    [
        new Axis
        {
            MinLimit = 0,
            Labeler = FormatRateAxis,
            // The library steps in round numbers of bytes, which read as 10, 19 and 29 MB/s.
            ForceStepToMin = true
        }
    ];

    public Axis[] ChartXAxes { get; } =
    [
        new Axis
        {
            Labels = null,
            IsVisible = false
        }
    ];

    public TrafficChartViewModel()
    {
        ChartSeries =
        [
            new LineSeries<ObservableValue>
            {
                Values = _downloadPoints,
                Name = LocalizationManager.Text("Chart_Download"),
                GeometrySize = 0,
                LineSmoothness = 0.3
            },
            new LineSeries<ObservableValue>
            {
                Values = _uploadPoints,
                Name = LocalizationManager.Text("Chart_Upload"),
                GeometrySize = 0,
                LineSmoothness = 0.3
            }
        ];
        RefreshAxisLabels();
        ApplyTheme();
    }

    public void AddSample(long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        _downloadPoints.Add(new ObservableValue(downloadBytesPerSecond));
        _uploadPoints.Add(new ObservableValue(uploadBytesPerSecond));
        while (_downloadPoints.Count > MaxPoints) _downloadPoints.RemoveAt(0);
        while (_uploadPoints.Count > MaxPoints) _uploadPoints.RemoveAt(0);
        FitAxes();
        if (_downloadPoints.Count == 1)
            OnPropertyChanged(nameof(IsEmpty));
    }

    public void LoadSamples(IEnumerable<double> downloadBytesPerSecond, IEnumerable<double> uploadBytesPerSecond)
    {
        _downloadPoints.Clear();
        _uploadPoints.Clear();
        foreach (var value in downloadBytesPerSecond)
            _downloadPoints.Add(new ObservableValue(value));
        foreach (var value in uploadBytesPerSecond)
            _uploadPoints.Add(new ObservableValue(value));
        FitAxes();
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>
    /// Always a minute wide with the newest sample at the right edge, so the line comes in from
    /// the right while the first minute fills instead of being stretched over the whole chart.
    /// </summary>
    private void FitAxes()
    {
        var newest = _downloadPoints.Count - 1;
        ChartXAxes[0].MinLimit = newest - (MaxPoints - 1);
        ChartXAxes[0].MaxLimit = newest;

        var tallest = _downloadPoints.Concat(_uploadPoints).Max(p => p.Value) ?? 0;
        var step = RateStep(tallest, DisplayUnits.RateUnit);
        ChartYAxes[0].MinStep = step;
        ChartYAxes[0].MaxLimit = Math.Max(1, Math.Ceiling(tallest / step)) * step;
    }

    /// <summary>
    /// The gap between two grid lines, in bytes per second: 1, 2, 5, 10 and so on of the unit the
    /// labels are in, as small as it can be with no more than three lines above zero.
    /// </summary>
    internal static double RateStep(double tallest, RateDisplayUnit unit)
    {
        var bits = unit == RateDisplayUnit.BitsPerSecond;
        double kilo = bits ? 1000 : 1024;
        double scale = bits ? kilo / 8 : kilo;
        while (true)
        {
            foreach (var step in RoundSteps)
            {
                if (tallest <= 3 * step * scale)
                    return step * scale;
            }
            scale *= kilo;
        }
    }

    // It stops at 200, since three steps of 500 KB/s would be labeled "1 MB/s".
    private static readonly double[] RoundSteps = [1, 2, 5, 10, 20, 50, 100, 200];

    public void Relocalize()
    {
        if (ChartSeries[0] is LineSeries<ObservableValue> downloadSeries)
            downloadSeries.Name = LocalizationManager.Text("Chart_Download");
        if (ChartSeries[1] is LineSeries<ObservableValue> uploadSeries)
            uploadSeries.Name = LocalizationManager.Text("Chart_Upload");
    }

    public void ApplyTheme()
    {
        var labelPaint = new SolidColorPaint(ThemeManager.GetChartColor("MutedTextBrush"));
        var gridPaint = new SolidColorPaint(ThemeManager.GetChartColor("GridLineBrush")) { StrokeThickness = 1 };

        if (ChartSeries[0] is LineSeries<ObservableValue> downloadSeries)
        {
            downloadSeries.Stroke = new SolidColorPaint(ThemeManager.GetChartColor("DownloadBrush")) { StrokeThickness = 2.5f };
            downloadSeries.Fill = new SolidColorPaint(ThemeManager.GetChartColor("DownloadBrush", 0x28));
        }
        if (ChartSeries[1] is LineSeries<ObservableValue> uploadSeries)
        {
            uploadSeries.Stroke = new SolidColorPaint(ThemeManager.GetChartColor("UploadBrush")) { StrokeThickness = 2.5f };
            uploadSeries.Fill = new SolidColorPaint(ThemeManager.GetChartColor("UploadBrush", 0x24));
        }

        TooltipBackgroundPaint = new SolidColorPaint(ThemeManager.GetChartColor("SurfaceRaisedBrush"));
        TooltipTextPaint = new SolidColorPaint(ThemeManager.GetChartColor("TextBrush"));

        foreach (var axis in ChartYAxes)
        {
            axis.TextSize = AxisTextSize * TextScale.Factor;
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
            axis.SeparatorsPaint = gridPaint;
        }

        foreach (var axis in ChartXAxes)
            axis.LabelsPaint = labelPaint;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void RefreshAxisLabels()
    {
        var unit = DisplayUnits.RateUnit;
        // Allocate a fresh closure capturing the active unit so LiveChartsCore's Axis.Labeler
        // setter sees a distinct delegate and raises PropertyChanged to redraw tick labels.
        Func<double, string> labeler = value => ByteFormatting.FormatRateAxis(value, unit);
        foreach (var axis in ChartYAxes)
            axis.Labeler = labeler;
        // A round number of bytes isn't one of bits.
        if (_downloadPoints.Count > 0)
            FitAxes();
    }

    internal static string FormatRateAxis(double bytesPerSecond) =>
        DisplayUnits.FormatRateAxis(bytesPerSecond);
}
