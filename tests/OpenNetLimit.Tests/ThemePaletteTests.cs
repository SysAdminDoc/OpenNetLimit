using System.Windows;
using System.Windows.Controls;
using OpenNetLimit.UI.Services;
using Xunit;
using MediaColor = System.Windows.Media.Color;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class ThemePaletteTests
{
    private static readonly string[] Surfaces =
    [
        "WindowBackgroundBrush", "PanelBackgroundBrush", "SurfaceRaisedBrush", "ControlBackgroundBrush",
        "ControlHoverBrush", "ControlPressedBrush", "InputBackgroundBrush", "GridBackgroundBrush",
        "GridHeaderBrush", "GridAltRowBrush", "StatusBarBackgroundBrush", "AccentSoftBrush", "SelectionBrush"
    ];

    [Theory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    public void EveryTextColor_ReadsOnEverySurface(AppTheme theme)
    {
        var palette = ThemeManager.Palette(theme, highContrast: false);
        var textColors = new[]
        {
            "TextBrush", "MutedTextBrush", "AccentBrush", "DownloadBrush", "UploadBrush", "SuccessBrush",
            "WarningBrush", "DangerBrush"
        };
        foreach (var text in textColors)
            foreach (var surface in Surfaces)
                AssertContrast(palette, text, surface, 4.5);

        AssertContrast(palette, "SelectionTextBrush", "SelectionBrush", 4.5);
        AssertContrast(palette, "HighlightTextBrush", "HighlightBrush", 4.5);
        foreach (var fill in new[] { "AccentBrush", "AccentHoverBrush", "AccentPressedBrush" })
            AssertContrast(palette, "AccentTextBrush", fill, 4.5);
        // Unavailable text is exempt from 4.5:1, but still has to be readable.
        foreach (var surface in Surfaces)
            AssertContrast(palette, "DisabledTextBrush", surface, 3);
    }

    [Theory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    public void InputEdgesAndTheFocusRing_StandOutWhereTheySit(AppTheme theme)
    {
        var palette = ThemeManager.Palette(theme, highContrast: false);
        foreach (var surface in new[]
                 {
                     "WindowBackgroundBrush", "PanelBackgroundBrush", "SurfaceRaisedBrush", "InputBackgroundBrush",
                     "ControlBackgroundBrush", "GridBackgroundBrush", "GridAltRowBrush"
                 })
        {
            AssertContrast(palette, "InputBorderBrush", surface, 3);
            AssertContrast(palette, "AccentBrush", surface, 3);
        }
    }

    [Fact]
    public void WindowsContrastTheme_GivesEveryColorTheAppUses()
    {
        var dark = ThemeManager.Palette(AppTheme.Dark, highContrast: false).Keys.Order(StringComparer.Ordinal);
        Assert.Equal(dark, ThemeManager.Palette(AppTheme.Light, highContrast: false).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(dark, ThemeManager.Palette(AppTheme.Dark, highContrast: true).Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>Arrow keys move this through a menu or a drop-down list, and nothing else says where you are.</summary>
    [Theory]
    [InlineData(AppTheme.Dark, false)]
    [InlineData(AppTheme.Light, false)]
    [InlineData(AppTheme.Dark, true)]
    public void TheHighlightedMenuItem_LooksDifferentFromTheRest(AppTheme theme, bool highContrast)
    {
        var palette = ThemeManager.Palette(theme, highContrast);
        Assert.NotEqual(palette["SurfaceRaisedBrush"], palette["HighlightBrush"]);
    }

    [Fact]
    public void MenusAndLists_UseTheHighlightColors() => WpfApp.Run(() =>
    {
        foreach (var type in new[] { typeof(MenuItem), typeof(ComboBoxItem) })
        {
            var style = Assert.IsType<Style>(System.Windows.Application.Current.FindResource(type));
            var template = Assert.IsType<ControlTemplate>(style.Setters.OfType<Setter>().Single(s => s.Property == Control.TemplateProperty).Value);
            var highlighted = Assert.Single(template.Triggers.OfType<Trigger>(), t => t.Property.Name == "IsHighlighted");
            var keys = highlighted.Setters.OfType<Setter>().Select(s => ((DynamicResourceExtension)s.Value).ResourceKey).Distinct();
            Assert.Equal(["HighlightBrush", "HighlightTextBrush"], keys.Order());
        }
    });

    [Fact]
    public void CutText_ShowsInFullOnHover_AndTextThatFitsShowsNothing() => WpfApp.Run(() =>
    {
        var block = new TextBlock { Text = "A rule for a program with quite a long name", TextTrimming = TextTrimming.CharacterEllipsis };
        Lay(block, 60);
        Assert.Equal(block.Text, TrimmedText.HoverText(block));

        Lay(block, 900);
        Assert.Null(TrimmedText.HoverText(block));

        // The file name fits, but the path behind it isn't on screen.
        block.Text = "Spotify.exe";
        TrimmedText.SetFullText(block, @"C:\Program Files\Spotify\Spotify.exe");
        Lay(block, 900);
        Assert.Equal(@"C:\Program Files\Spotify\Spotify.exe", TrimmedText.HoverText(block));

        block.Text = string.Empty;
        Assert.Null(TrimmedText.HoverText(block));
    });

    private static void Lay(TextBlock block, double width)
    {
        block.Width = width;
        block.Measure(new System.Windows.Size(width, 40));
        block.Arrange(new Rect(0, 0, width, 40));
        block.UpdateLayout();
    }

    private static void AssertContrast(IReadOnlyDictionary<string, MediaColor> palette, string over, string under, double least)
    {
        double ratio = Contrast(palette[over], palette[under]);
        Assert.True(ratio >= least, $"{over} on {under} is {ratio:F2}:1, under {least}:1");
    }

    private static double Contrast(MediaColor a, MediaColor b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(MediaColor c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
