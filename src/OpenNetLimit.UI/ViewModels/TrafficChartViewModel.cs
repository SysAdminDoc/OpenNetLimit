using System.Collections.ObjectModel;
using LiveChartsCore;
using LiveChartsCore.Defaults;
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
public sealed class TrafficChartViewModel
{
    public const int MaxPoints = 60;

    private readonly ObservableCollection<ObservableValue> _downloadPoints = [];
    private readonly ObservableCollection<ObservableValue> _uploadPoints = [];

    public ISeries[] ChartSeries { get; }

    public Axis[] ChartYAxes { get; } =
    [
        new Axis
        {
            MinLimit = 0,
            Labeler = FormatRateAxis,
            // The default floor of 3 splits the step finer on a short chart until the labels pile up.
            MinSeparators = 2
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
                Stroke = new SolidColorPaint(new SKColor(0x2C, 0xCA, 0xF6)) { StrokeThickness = 3 },
                Fill = new SolidColorPaint(new SKColor(0x2C, 0xCA, 0xF6, 0x28)),
                LineSmoothness = 0.3
            },
            new LineSeries<ObservableValue>
            {
                Values = _uploadPoints,
                Name = LocalizationManager.Text("Chart_Upload"),
                GeometrySize = 0,
                Stroke = new SolidColorPaint(new SKColor(0x4B, 0xE5, 0xA2)) { StrokeThickness = 3 },
                Fill = new SolidColorPaint(new SKColor(0x4B, 0xE5, 0xA2, 0x24)),
                LineSmoothness = 0.3
            }
        ];
        RefreshAxisLabels();
    }

    public void AddSample(long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        _downloadPoints.Add(new ObservableValue(downloadBytesPerSecond));
        _uploadPoints.Add(new ObservableValue(uploadBytesPerSecond));
        while (_downloadPoints.Count > MaxPoints) _downloadPoints.RemoveAt(0);
        while (_uploadPoints.Count > MaxPoints) _uploadPoints.RemoveAt(0);
    }

    public void LoadSamples(IEnumerable<double> downloadBytesPerSecond, IEnumerable<double> uploadBytesPerSecond)
    {
        _downloadPoints.Clear();
        _uploadPoints.Clear();
        foreach (var value in downloadBytesPerSecond)
            _downloadPoints.Add(new ObservableValue(value));
        foreach (var value in uploadBytesPerSecond)
            _uploadPoints.Add(new ObservableValue(value));
    }

    public void Relocalize()
    {
        if (ChartSeries[0] is LineSeries<ObservableValue> downloadSeries)
            downloadSeries.Name = LocalizationManager.Text("Chart_Download");
        if (ChartSeries[1] is LineSeries<ObservableValue> uploadSeries)
            uploadSeries.Name = LocalizationManager.Text("Chart_Upload");
    }

    public void ApplyTheme()
    {
        var colors = ThemeManager.GetChartColors();
        var labelPaint = new SolidColorPaint(new SKColor(colors.LabelR, colors.LabelG, colors.LabelB));
        var gridPaint = new SolidColorPaint(new SKColor(colors.GridR, colors.GridG, colors.GridB)) { StrokeThickness = 1 };

        foreach (var axis in ChartYAxes)
        {
            axis.LabelsPaint = labelPaint;
            axis.NamePaint = labelPaint;
            axis.SeparatorsPaint = gridPaint;
        }

        foreach (var axis in ChartXAxes)
            axis.LabelsPaint = labelPaint;
    }

    public void RefreshAxisLabels()
    {
        var unit = DisplayUnits.RateUnit;
        // Allocate a fresh closure capturing the active unit so LiveChartsCore's Axis.Labeler
        // setter sees a distinct delegate and raises PropertyChanged to redraw tick labels.
        Func<double, string> labeler = value => ByteFormatting.FormatRateAxis(value, unit);
        foreach (var axis in ChartYAxes)
            axis.Labeler = labeler;
    }

    internal static string FormatRateAxis(double bytesPerSecond) =>
        DisplayUnits.FormatRateAxis(bytesPerSecond);
}
