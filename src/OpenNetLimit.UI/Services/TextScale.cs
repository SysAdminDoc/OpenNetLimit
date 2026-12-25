using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// The size of the app's text. Everything in a window grows with it, so a row or a button always has
/// room for its words. A dialog gets wider too, and the main window scrolls on a screen too small for it.
/// </summary>
public static class TextScale
{
    /// <summary>The sizes Settings offers, in percent.</summary>
    public static readonly IReadOnlyList<int> Choices = [100, 115, 130, 150];

    public static int Percent { get; private set; } = 100;
    public static double Factor => Percent / 100.0;

    public static event Action? Changed;

    /// <summary>The size to start with: the one picked in Settings, or the closest to Windows' own until there is one.</summary>
    public static int For(UiPreferencesData preferences, Func<int>? windowsPercent = null)
    {
        int wanted = preferences.TextSizePercent ?? (windowsPercent ?? WindowsPercent)();
        return Choices.MinBy(choice => Math.Abs(choice - wanted));
    }

    /// <summary>The slider in Windows' Settings under Accessibility, Text size: 100 to 225, or 100 when it was never moved.</summary>
    private static int WindowsPercent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility", writable: false);
            return key?.GetValue("TextScaleFactor") as int? ?? 100;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return 100;
        }
    }

    /// <summary>Changes the size everywhere, in the windows that are open too.</summary>
    public static void Set(int percent)
    {
        if (percent == Percent)
            return;
        double by = percent / (double)Percent;
        Percent = percent;
        var app = System.Windows.Application.Current;
        app.Resources["TextScale"] = Scaled(Factor);
        app.Resources["ChartScale"] = Scaled(1 / Factor);
        app.Resources["ChartTooltipTextSize"] = ChartTooltipTextSize * Factor;
        foreach (Window window in app.Windows)
        {
            if (GetFollows(window))
                WindowFit.Resize(window, by);
        }
        Changed?.Invoke();
    }

    /// <summary>The chart library's own size for the text under the pointer.</summary>
    private const double ChartTooltipTextSize = 16;

    private static ScaleTransform Scaled(double factor)
    {
        var scale = new ScaleTransform(factor, factor);
        scale.Freeze();
        return scale;
    }

    /// <summary>Set by the style every window has, so a new window follows the text size without doing anything.</summary>
    public static readonly DependencyProperty FollowsProperty = DependencyProperty.RegisterAttached(
        "Follows", typeof(bool), typeof(TextScale), new PropertyMetadata(false, OnFollowsChanged));

    public static bool GetFollows(DependencyObject window) => (bool)window.GetValue(FollowsProperty);
    public static void SetFollows(DependencyObject window, bool value) => window.SetValue(FollowsProperty, value);

    private static void OnFollowsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // The style arrives while the window's XAML is still loading, before its size and its content.
        if (d is Window { IsInitialized: false } window && e.NewValue is true)
            window.Initialized += (_, _) => Start(window);
    }

    private static void Start(Window window)
    {
        window.Width *= Factor;
        window.Height *= Factor;
        if (window.Content is FrameworkElement content)
            content.SetResourceReference(FrameworkElement.LayoutTransformProperty, "TextScale");
    }
}
