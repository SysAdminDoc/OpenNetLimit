using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Keeps a window inside the screen it opens on, and the main window's app list in sight. A
/// 1920x1080 screen at 150% scale leaves about 1280x690 to work with, less than the main window's
/// designed size, and a window taller than the screen opens with its title bar off the top, where
/// it can't be moved or minimized (issue #8).
/// </summary>
public static class WindowFit
{
    /// <summary>The size and minimum size a window gets on a work area of the given size.</summary>
    public readonly record struct Fitted(double Width, double Height, double MinWidth, double MinHeight);

    /// <summary>
    /// Shrinks the size, and the minimum size with it, to the work area. A size that already fits
    /// is left alone, and an empty work area (one that couldn't be read) changes nothing.
    /// </summary>
    public static Fitted Fit(double width, double height, double minWidth, double minHeight, Rect workArea)
    {
        if (workArea.IsEmpty || workArea.Width <= 0 || workArea.Height <= 0)
            return new Fitted(width, height, minWidth, minHeight);
        return new Fitted(
            Math.Min(width, workArea.Width),
            Math.Min(height, workArea.Height),
            Math.Min(minWidth, workArea.Width),
            Math.Min(minHeight, workArea.Height));
    }

    /// <summary>The Real-time tab's row of stat cards, its margin included (the first row in MainWindow.xaml).</summary>
    public const double StatCardsHeight = 104;

    /// <summary>
    /// The least the live chart gets when it shows, its margin included. Below this its axis labels
    /// crowd each other.
    /// </summary>
    public const double ChartMinHeight = 160;

    /// <summary>
    /// What the Applications card needs for its header (about 70), the column headings (about 39)
    /// and five apps (about 40.5 each, with their limit boxes and priority list).
    /// </summary>
    public const double AppListMinHeight = 315;

    /// <summary>
    /// Whether a Real-time tab this tall has room for the live chart as well as five apps in the
    /// list. On a shorter one the chart steps aside, since the app list is what people come for.
    /// </summary>
    public static bool ShowsChart(double realtimeHeight) =>
        realtimeHeight >= StatCardsHeight + ChartMinHeight + AppListMinHeight;

    /// <summary>Fits the window to the work area. Call it before the window is shown.</summary>
    public static void Apply(Window window, Rect workArea)
    {
        var fitted = Fit(window.Width, window.Height, window.MinWidth, window.MinHeight, workArea);
        window.MinWidth = fitted.MinWidth;
        window.MinHeight = fitted.MinHeight;
        window.Width = fitted.Width;
        window.Height = fitted.Height;
    }

    /// <summary>
    /// The work area, in device-independent units, of the screen under the mouse pointer, which is
    /// where <see cref="WindowStartupLocation.CenterScreen"/> puts a new window. Empty when it can't
    /// be read.
    /// </summary>
    public static Rect WorkAreaUnderCursor(Visual visual)
    {
        try
        {
            var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(visual);
            return new Rect(area.Left / dpi.DpiScaleX, area.Top / dpi.DpiScaleY,
                area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Rect.Empty;
        }
    }
}
