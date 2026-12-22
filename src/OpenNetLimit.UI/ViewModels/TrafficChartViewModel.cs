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

    private readonly ObservableCollection<ObservableValue> _downloadPoints = [];
    private readonly ObservableCollection<ObservableValue> _uploadPoints = [];
    private Paint? _tooltipBackgroundPaint;
    private Paint? _tooltipTextPaint;

    public ISeries[] ChartSeries { get; }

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
        ApplyTheme();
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

        if (ChartSeries[0] is LineSeries<ObservableValue> downloadSeries)
        {
            downloadSeries.Stroke = new SolidColorPaint(new SKColor(colors.DownloadR, colors.DownloadG, colors.DownloadB)) { StrokeThickness = 3 };
            downloadSeries.Fill = new SolidColorPaint(new SKColor(colors.DownloadR, colors.DownloadG, colors.DownloadB, 0x28));
        }
        if (ChartSeries[1] is LineSeries<ObservableValue> uploadSeries)
        {
            uploadSeries.Stroke = new SolidColorPaint(new SKColor(colors.UploadR, colors.UploadG, colors.UploadB)) { StrokeThickness = 3 };
            uploadSeries.Fill = new SolidColorPaint(new SKColor(colors.UploadR, colors.UploadG, colors.UploadB, 0x24));
        }

        TooltipBackgroundPaint = new SolidColorPaint(new SKColor(colors.TooltipBgR, colors.TooltipBgG, colors.TooltipBgB));
        TooltipTextPaint = new SolidColorPaint(new SKColor(colors.TooltipTextR, colors.TooltipTextG, colors.TooltipTextB));

        foreach (var axis in ChartYAxes)
        {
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
    }

    internal static string FormatRateAxis(double bytesPerSecond) =>
        DisplayUnits.FormatRateAxis(bytesPerSecond);
}
