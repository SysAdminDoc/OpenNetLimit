using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SkiaSharp;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;

namespace OpenNetLimit.UI.Services;

public enum AppTheme
{
    Dark,
    Light
}

public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly string ThemePath = UiPaths.SettingsFile("theme.txt");

    private static readonly IReadOnlyDictionary<string, string> DarkPalette = new Dictionary<string, string>
    {
        ["WindowBackgroundBrush"] = "#080D16",
        ["PanelBackgroundBrush"] = "#0F1726",
        ["SurfaceRaisedBrush"] = "#131E30",
        ["ControlBackgroundBrush"] = "#172337",
        ["ControlHoverBrush"] = "#1F304A",
        ["ControlPressedBrush"] = "#263A58",
        ["InputBackgroundBrush"] = "#0B1220",
        ["InputBorderBrush"] = "#667D9E",
        ["ControlBorderBrush"] = "#2F4361",
        ["TextBrush"] = "#F4F7FB",
        ["MutedTextBrush"] = "#93A4BC",
        ["BorderBrush"] = "#22324A",
        ["GridBackgroundBrush"] = "#0B1321",
        ["GridHeaderBrush"] = "#111C2D",
        ["GridAltRowBrush"] = "#0E1929",
        ["GridLineBrush"] = "#1D2B41",
        ["SelectionBrush"] = "#123D55",
        ["SelectionTextBrush"] = "#FFFFFF",
        ["HighlightBrush"] = "#1F304A",
        ["HighlightTextBrush"] = "#F4F7FB",
        ["PlaceholderBrush"] = "#1F304A",
        ["DisabledTextBrush"] = "#8192A8",
        ["StatusBarBackgroundBrush"] = "#0B1220",
        ["AccentBrush"] = "#27C7F3",
        ["AccentHoverBrush"] = "#4CD4F7",
        ["AccentPressedBrush"] = "#1AB5E0",
        ["AccentTextBrush"] = "#061019",
        ["AccentSoftBrush"] = "#153C4B",
        ["DownloadBrush"] = "#2CCAF6",
        ["UploadBrush"] = "#4BE5A2",
        ["SuccessBrush"] = "#4BE5A2",
        ["WarningBrush"] = "#F2C66D",
        ["DangerBrush"] = "#F58795"
    };

    private static readonly IReadOnlyDictionary<string, string> LightPalette = new Dictionary<string, string>
    {
        ["WindowBackgroundBrush"] = "#F3F7FB",
        ["PanelBackgroundBrush"] = "#FFFFFF",
        ["SurfaceRaisedBrush"] = "#F8FBFE",
        ["ControlBackgroundBrush"] = "#EAF1F7",
        ["ControlHoverBrush"] = "#DFEAF3",
        ["ControlPressedBrush"] = "#D2E0EC",
        ["InputBackgroundBrush"] = "#FFFFFF",
        ["InputBorderBrush"] = "#6B8095",
        ["ControlBorderBrush"] = "#A9BBCB",
        ["TextBrush"] = "#142033",
        ["MutedTextBrush"] = "#4F6075",
        ["BorderBrush"] = "#D5E0EA",
        ["GridBackgroundBrush"] = "#FFFFFF",
        ["GridHeaderBrush"] = "#F0F5F9",
        ["GridAltRowBrush"] = "#F7FAFC",
        ["GridLineBrush"] = "#E1E9F0",
        ["SelectionBrush"] = "#D8F2FA",
        ["SelectionTextBrush"] = "#142033",
        ["HighlightBrush"] = "#DFEAF3",
        ["HighlightTextBrush"] = "#142033",
        ["PlaceholderBrush"] = "#DFEAF3",
        ["DisabledTextBrush"] = "#687789",
        ["StatusBarBackgroundBrush"] = "#EAF1F7",
        ["AccentBrush"] = "#00668A",
        ["AccentHoverBrush"] = "#005A7A",
        ["AccentPressedBrush"] = "#004A66",
        ["AccentTextBrush"] = "#FFFFFF",
        ["AccentSoftBrush"] = "#DDF3F8",
        ["DownloadBrush"] = "#006890",
        ["UploadBrush"] = "#0E6B47",
        ["SuccessBrush"] = "#0E6B47",
        ["WarningBrush"] = "#855200",
        ["DangerBrush"] = "#AB3142"
    };

    public static AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public static event Action<AppTheme>? ThemeChanged;

    public static void ApplySavedTheme()
    {
        ApplyTheme(LoadSavedTheme(), save: false);
    }

    public static void ToggleTheme()
    {
        ApplyTheme(CurrentTheme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark, save: true);
    }

    public static void ApplyTheme(AppTheme theme)
    {
        ApplyTheme(theme, save: true);
    }

    /// <summary>True while a Windows contrast theme is on. Its colors then replace the app's own.</summary>
    public static bool IsHighContrast => SystemParameters.HighContrast;

    public static MediaBrush GetBrush(string key)
    {
        if (System.Windows.Application.Current?.TryFindResource(key) is MediaBrush brush)
            return brush;
        return Palette(CurrentTheme).TryGetValue(key, out var color)
            ? CreateBrush(color)
            : System.Windows.Media.Brushes.Gray;
    }

    /// <summary>A palette color for the charts, which draw with Skia and can't use the brushes.</summary>
    public static SKColor GetChartColor(string key, byte alpha = 0xFF)
    {
        var color = Palette(CurrentTheme)[key];
        return new SKColor(color.R, color.G, color.B, alpha);
    }

    /// <summary>Re-applies the theme when a Windows contrast theme is switched on or off.</summary>
    public static void FollowHighContrast()
    {
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
                ApplyTheme(CurrentTheme, save: false);
        };
    }

    /// <summary>Every color the app uses in <paramref name="theme"/>, or the Windows contrast theme's while one is on.</summary>
    internal static IReadOnlyDictionary<string, MediaColor> Palette(AppTheme theme, bool? highContrast = null)
    {
        if (highContrast ?? IsHighContrast)
            return HighContrastPalette();
        return (theme == AppTheme.Dark ? DarkPalette : LightPalette).ToDictionary(
            entry => entry.Key, entry => (MediaColor)MediaColorConverter.ConvertFromString(entry.Value));
    }

    private static Dictionary<string, MediaColor> HighContrastPalette()
    {
        // Pairs Windows guarantees to be readable: window with window text, highlight with highlight text.
        var colors = DarkPalette.Keys.ToDictionary(key => key, _ => System.Windows.SystemColors.WindowTextColor);
        foreach (var key in new[]
                 {
                     "WindowBackgroundBrush", "PanelBackgroundBrush", "SurfaceRaisedBrush", "ControlBackgroundBrush",
                     "ControlHoverBrush", "ControlPressedBrush", "InputBackgroundBrush", "GridBackgroundBrush",
                     "GridHeaderBrush", "GridAltRowBrush", "StatusBarBackgroundBrush", "AccentSoftBrush"
                 })
            colors[key] = System.Windows.SystemColors.WindowColor;
        foreach (var key in new[] { "AccentBrush", "AccentHoverBrush", "AccentPressedBrush", "SelectionBrush", "HighlightBrush" })
            colors[key] = System.Windows.SystemColors.HighlightColor;
        foreach (var key in new[] { "AccentTextBrush", "SelectionTextBrush", "HighlightTextBrush" })
            colors[key] = System.Windows.SystemColors.HighlightTextColor;
        foreach (var key in new[] { "DisabledTextBrush", "PlaceholderBrush" })
            colors[key] = System.Windows.SystemColors.GrayTextColor;
        // The two chart lines need to be told apart.
        colors["DownloadBrush"] = System.Windows.SystemColors.HotTrackColor;
        return colors;
    }

    public static void ApplyWindowTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            var background = Palette(CurrentTheme)["WindowBackgroundBrush"];
            int dark = background.R + background.G + background.B < 3 * 128 ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref dark, sizeof(int));
        }
        catch
        {
            // Best-effort on older Windows builds or headless test hosts.
        }
    }

    internal static void ApplyTheme(AppTheme theme, bool save)
    {
        CurrentTheme = theme;
        var app = System.Windows.Application.Current;
        if (app is not null)
        {
            var resources = app.Resources;
            foreach (var (key, value) in Palette(theme))
                resources[key] = CreateBrush(value);

            foreach (Window openWindow in app.Windows)
                ApplyWindowTitleBar(openWindow);
        }

        if (save)
            SaveTheme(theme);

        ThemeChanged?.Invoke(theme);
    }

    private static AppTheme LoadSavedTheme()
    {
        try
        {
            if (!File.Exists(ThemePath))
                return AppTheme.Dark;

            var value = File.ReadAllText(ThemePath).Trim();
            return Enum.TryParse<AppTheme>(value, ignoreCase: true, out var theme)
                ? theme
                : AppTheme.Dark;
        }
        catch
        {
            return AppTheme.Dark;
        }
    }

    private static void SaveTheme(AppTheme theme)
    {
        try
        {
            var dir = Path.GetDirectoryName(ThemePath);
            if (dir is not null)
                Directory.CreateDirectory(dir);
            File.WriteAllText(ThemePath, theme.ToString());
        }
        catch
        {
            // Best-effort user preference persistence.
        }
    }

    private static SolidColorBrush CreateBrush(MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
