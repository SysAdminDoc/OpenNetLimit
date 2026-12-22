using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
        ["InputBorderBrush"] = "#2B3D58",
        ["TextBrush"] = "#F4F7FB",
        ["MutedTextBrush"] = "#93A4BC",
        ["BorderBrush"] = "#22324A",
        ["GridBackgroundBrush"] = "#0B1321",
        ["GridHeaderBrush"] = "#111C2D",
        ["GridAltRowBrush"] = "#0E1929",
        ["GridLineBrush"] = "#1D2B41",
        ["SelectionBrush"] = "#123D55",
        ["SelectionTextBrush"] = "#FFFFFF",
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
        ["DangerBrush"] = "#F27887"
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
        ["InputBorderBrush"] = "#9EB2C4",
        ["TextBrush"] = "#142033",
        ["MutedTextBrush"] = "#4F6075",
        ["BorderBrush"] = "#D5E0EA",
        ["GridBackgroundBrush"] = "#FFFFFF",
        ["GridHeaderBrush"] = "#F0F5F9",
        ["GridAltRowBrush"] = "#F7FAFC",
        ["GridLineBrush"] = "#E1E9F0",
        ["SelectionBrush"] = "#D8F2FA",
        ["SelectionTextBrush"] = "#142033",
        ["DisabledTextBrush"] = "#687789",
        ["StatusBarBackgroundBrush"] = "#EAF1F7",
        ["AccentBrush"] = "#006B8F",
        ["AccentHoverBrush"] = "#005A7A",
        ["AccentPressedBrush"] = "#004A66",
        ["AccentTextBrush"] = "#FFFFFF",
        ["AccentSoftBrush"] = "#DDF3F8",
        ["DownloadBrush"] = "#0074A0",
        ["UploadBrush"] = "#12764F",
        ["SuccessBrush"] = "#12764F",
        ["WarningBrush"] = "#8F5900",
        ["DangerBrush"] = "#B53A4A"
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

    public static MediaBrush GetBrush(string key)
    {
        if (System.Windows.Application.Current?.TryFindResource(key) is MediaBrush brush)
            return brush;
        var palette = CurrentTheme == AppTheme.Dark ? DarkPalette : LightPalette;
        return palette.TryGetValue(key, out var hex)
            ? CreateBrush(hex)
            : System.Windows.Media.Brushes.Gray;
    }

    public static SkiaThemeColors GetChartColors()
    {
        return CurrentTheme == AppTheme.Dark
            ? new SkiaThemeColors(
                LabelR: 0x93, LabelG: 0xA4, LabelB: 0xBC,
                GridR: 0x1D, GridG: 0x2B, GridB: 0x41,
                DownloadR: 0x2C, DownloadG: 0xCA, DownloadB: 0xF6,
                UploadR: 0x4B, UploadG: 0xE5, UploadB: 0xA2,
                TooltipBgR: 0x13, TooltipBgG: 0x1E, TooltipBgB: 0x30,
                TooltipTextR: 0xF4, TooltipTextG: 0xF7, TooltipTextB: 0xFB)
            : new SkiaThemeColors(
                LabelR: 0x4F, LabelG: 0x60, LabelB: 0x75,
                GridR: 0xE1, GridG: 0xE9, GridB: 0xF0,
                DownloadR: 0x00, DownloadG: 0x74, DownloadB: 0xA0,
                UploadR: 0x12, UploadG: 0x76, UploadB: 0x4F,
                TooltipBgR: 0xFF, TooltipBgG: 0xFF, TooltipBgB: 0xFF,
                TooltipTextR: 0x14, TooltipTextG: 0x20, TooltipTextB: 0x33);
    }

    public static void ApplyWindowTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            int dark = CurrentTheme == AppTheme.Dark ? 1 : 0;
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
        var palette = theme == AppTheme.Dark ? DarkPalette : LightPalette;
        var app = System.Windows.Application.Current;
        if (app is not null)
        {
            var resources = app.Resources;
            foreach (var (key, value) in palette)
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

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public readonly record struct SkiaThemeColors(
    byte LabelR, byte LabelG, byte LabelB,
    byte GridR, byte GridG, byte GridB,
    byte DownloadR, byte DownloadG, byte DownloadB,
    byte UploadR, byte UploadG, byte UploadB,
    byte TooltipBgR, byte TooltipBgG, byte TooltipBgB,
    byte TooltipTextR, byte TooltipTextG, byte TooltipTextB);
