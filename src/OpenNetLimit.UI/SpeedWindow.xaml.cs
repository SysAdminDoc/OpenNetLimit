using System.Windows;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI;

/// <summary>
/// The download and upload speeds in a small window that stays on top of the others. It opens only
/// when asked for, from the tray menu or Settings, never takes the keyboard from another program, and
/// comes back where it was left.
/// </summary>
public partial class SpeedWindow : Window
{
    /// <summary>How far it keeps from the screen's edges before it's been moved.</summary>
    internal const double EdgeGap = 16;

    public SpeedWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        var preferences = UiPreferences.Load();
        var place = Place(preferences.SpeedWindowLeft, preferences.SpeedWindowTop, MeasuredSize(), WindowFit.WorkAreas(this));
        Left = place.X;
        Top = place.Y;
    }

    /// <summary>
    /// Where the window opens: where it was left, kept inside the screen it's on, or the main screen's
    /// bottom right corner when it hasn't been moved yet or the screen it was on is gone.
    /// </summary>
    internal static System.Windows.Point Place(double? left, double? top, System.Windows.Size size, IReadOnlyList<Rect> workAreas)
    {
        if (workAreas.Count == 0)
            return new System.Windows.Point(left ?? 0, top ?? 0);
        if (left is double x && top is double y)
        {
            var middle = new System.Windows.Point(x + size.Width / 2, y + size.Height / 2);
            foreach (var area in workAreas)
            {
                if (area.Contains(middle))
                {
                    return new System.Windows.Point(
                        Math.Max(area.Left, Math.Min(x, area.Right - size.Width)),
                        Math.Max(area.Top, Math.Min(y, area.Bottom - size.Height)));
                }
            }
        }
        var main = workAreas[0];
        return new System.Windows.Point(main.Right - size.Width - EdgeGap, main.Bottom - size.Height - EdgeGap);
    }

    /// <summary>The size it'll open at, which the window itself doesn't know until it's shown.</summary>
    private System.Windows.Size MeasuredSize()
    {
        if (Content is not FrameworkElement content)
            return new System.Windows.Size(Width, 0);
        var frame = BorderThickness;
        content.Measure(new System.Windows.Size(Math.Max(0, Width - frame.Left - frame.Right), double.PositiveInfinity));
        return new System.Windows.Size(Width, content.DesiredSize.Height + frame.Top + frame.Bottom);
    }

    /// <summary>Saves where it is now, for the next time it opens.</summary>
    internal void RememberPlace() =>
        UiPreferences.Save(UiPreferences.Load() with { SpeedWindowLeft = Left, SpeedWindowTop = Top });

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
            return;
        DragMove();
        RememberPlace();
    }

    /// <summary>Closed with its own button it stays closed, unlike when the app exits with it open.</summary>
    private void OnClose(object sender, RoutedEventArgs e)
    {
        UiPreferences.Save(UiPreferences.Load() with { SpeedWindowOpen = false });
        Close();
    }
}
