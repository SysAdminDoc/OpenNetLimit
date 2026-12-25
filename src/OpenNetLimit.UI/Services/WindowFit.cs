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
    /// What the Applications card needs for its header (about 60), the column headings (about 37)
    /// and five apps (about 40 each, with their limit boxes and priority list).
    /// </summary>
    public const double AppListMinHeight = 300;

    /// <summary>
    /// Whether a Real-time tab this tall has room for the live chart as well as five apps in the
    /// list. On a shorter one the chart steps aside, since the app list is what people come for.
    /// </summary>
    public static bool ShowsChart(double realtimeHeight) =>
        realtimeHeight >= StatCardsHeight + ChartMinHeight + AppListMinHeight;

    /// <summary>
    /// The least the main window's page is laid out at. With less, on a small screen with big text, it
    /// scrolls instead of cutting off buttons or leaving a list no rows. The window's own minimum less
    /// its frame is a little over this.
    /// </summary>
    public const double PageMinWidth = 960, PageMinHeight = 636;

    /// <summary>Fits the window to the work area. Call it before the window is shown.</summary>
    public static void Apply(Window window, Rect workArea)
    {
        var fitted = Fit(window.Width, window.Height, window.MinWidth, window.MinHeight, workArea);
        window.MinWidth = fitted.MinWidth;
        window.MinHeight = fitted.MinHeight;
        window.Width = fitted.Width;
        window.Height = fitted.Height;
    }

    /// <summary>Makes an open window bigger or smaller along with its text, without leaving the screen it's on.</summary>
    public static void Resize(Window window, double by)
    {
        window.Width *= by;
        window.Height *= by;
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;
        var area = WorkArea(Forms.Screen.FromHandle(handle), window);
        Apply(window, area);
        if (window.WindowState != WindowState.Normal || area.IsEmpty)
            return;
        window.Left = Math.Max(area.Left, Math.Min(window.Left, area.Right - window.Width));
        if (!double.IsNaN(window.Height))
            window.Top = Math.Max(area.Top, Math.Min(window.Top, area.Bottom - window.Height));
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
            return WorkArea(Forms.Screen.FromPoint(Forms.Cursor.Position), visual);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Rect.Empty;
        }
    }

    /// <summary>
    /// The work area of every screen, the main one's first, in device-independent units. Empty when
    /// they can't be read.
    /// </summary>
    public static IReadOnlyList<Rect> WorkAreas(Visual visual)
    {
        try
        {
            return [.. Forms.Screen.AllScreens.OrderByDescending(screen => screen.Primary).Select(screen => WorkArea(screen, visual))];
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    private static Rect WorkArea(Forms.Screen screen, Visual visual)
    {
        var area = screen.WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(visual);
        return new Rect(area.Left / dpi.DpiScaleX, area.Top / dpi.DpiScaleY,
            area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);
    }
}
