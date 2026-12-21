using System.Collections;
using System.Globalization;
using System.Resources;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using Xunit;
using Image = System.Windows.Controls.Image;

namespace OpenNetLimit.Tests;

/// <summary>
/// The first-run wizard as a screen reader finds it: the real window, built with the app's styles
/// and never shown. These switch the language, so they share that collection.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class SetupWizardTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    public void EveryControlInTheWizard_HasANameInTheLanguageShown(string culture)
    {
        var original = LocalizationManager.CurrentCultureCode;
        try
        {
            LocalizationManager.SetCulture(culture, save: false);
            var translations = Translations(culture);

            WpfApp.Run(() =>
            {
                var controls = Controls(new SetupWizard()).ToList();

                Assert.NotEmpty(controls);
                Assert.Empty(controls.Where(c => string.IsNullOrWhiteSpace(AutomationProperties.GetName(c))).Select(Describe));
                // From the translations, not typed into the window, so they follow the language.
                Assert.Empty(controls.Where(c => !translations.Contains(AutomationProperties.GetName(c))).Select(Describe));
            });
        }
        finally
        {
            LocalizationManager.SetCulture(original, save: false);
        }
    }

    [Fact]
    public void TheNextButtonsName_SaysFinishOnTheLastStep_AndNextAgainAfterBack() => WpfApp.Run(() =>
    {
        var wizard = new SetupWizard();
        // It opens on the first step, with that step marked in the list on the left, before
        // any layout has run.
        Assert.Equal(0, wizard.Pages.SelectedIndex);
        Assert.NotEqual(System.Windows.Media.Brushes.Transparent, wizard.StepOne.Background);

        Click(wizard.BtnNext);
        Click(wizard.BtnNext);
        Assert.Equal(LocalizationManager.Text("Action_Finish"), AutomationProperties.GetName(wizard.BtnNext));

        Click(wizard.BtnBack);
        Assert.Equal(LocalizationManager.Text("Action_Next"), AutomationProperties.GetName(wizard.BtnNext));
    });

    [Theory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    public void SetupWizardSidebar_AndPrimaryButton_MeetWcagAaContrastInBothThemes(AppTheme theme) => WpfApp.Run(() =>
    {
        var previous = ThemeManager.CurrentTheme;
        try
        {
            ThemeManager.ApplyTheme(theme, save: false);
            var wizard = new SetupWizard();
            wizard.BtnNext.ApplyTemplate();
            wizard.BtnNext.Measure(new System.Windows.Size(200, 50));
            wizard.BtnNext.Arrange(new System.Windows.Rect(0, 0, 200, 50));
            wizard.BtnNext.UpdateLayout();

            var renderedNextLabel = FindVisualChild<TextBlock>(wizard.BtnNext);
            Assert.NotNull(renderedNextLabel);

            var sidebarBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.Sidebar.Background).Color;
            var stepBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.StepOne.Background).Color;
            var windowBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.FindResource("WindowBackgroundBrush")).Color;
            var textFg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.FindResource("TextBrush")).Color;
            var mutedFg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.FindResource("MutedTextBrush")).Color;
            var accentBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.BtnNext.Background).Color;
            var accentHoverBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.FindResource("AccentHoverBrush")).Color;
            var accentPressedBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.FindResource("AccentPressedBrush")).Color;
            var expectedAccentFg = Assert.IsType<System.Windows.Media.SolidColorBrush>(wizard.FindResource("AccentTextBrush")).Color;
            var renderedNextFg = Assert.IsType<System.Windows.Media.SolidColorBrush>(renderedNextLabel.Foreground).Color;

            // The implicit app TextBlock style must not hijack PrimaryButton's foreground.
            Assert.Equal(expectedAccentFg, renderedNextFg);

            // PrimaryButton's ControlTemplate must bind hover/pressed to AccentHoverBrush/AccentPressedBrush.
            var templateSetters = wizard.BtnNext.Template.Triggers
                .OfType<Trigger>()
                .SelectMany(t => t.Setters.OfType<Setter>())
                .ToList();
            Assert.Contains(templateSetters, s => s.Property == Border.BackgroundProperty
                && s.Value is DynamicResourceExtension dr && Equals(dr.ResourceKey, "AccentHoverBrush"));
            Assert.Contains(templateSetters, s => s.Property == Border.BackgroundProperty
                && s.Value is DynamicResourceExtension dr && Equals(dr.ResourceKey, "AccentPressedBrush"));

            Assert.True(ContrastRatio(sidebarBg, textFg) >= 4.5,
                $"Sidebar text contrast too low in {theme}: {ContrastRatio(sidebarBg, textFg):F2}");
            Assert.True(ContrastRatio(sidebarBg, mutedFg) >= 4.5,
                $"Sidebar muted text contrast too low in {theme}: {ContrastRatio(sidebarBg, mutedFg):F2}");
            Assert.True(ContrastRatio(stepBg, accentBg) >= 4.5,
                $"Active step number contrast too low in {theme}: {ContrastRatio(stepBg, accentBg):F2}");
            Assert.True(ContrastRatio(stepBg, textFg) >= 4.5,
                $"Active step label contrast too low in {theme}: {ContrastRatio(stepBg, textFg):F2}");
            Assert.True(ContrastRatio(windowBg, accentBg) >= 4.5,
                $"Eyebrow accent contrast too low in {theme}: {ContrastRatio(windowBg, accentBg):F2}");
            Assert.True(ContrastRatio(accentBg, renderedNextFg) >= 4.5,
                $"Primary button contrast too low in {theme}: {ContrastRatio(accentBg, renderedNextFg):F2}");
            Assert.True(ContrastRatio(accentHoverBg, renderedNextFg) >= 4.5,
                $"Primary button hover contrast too low in {theme}: {ContrastRatio(accentHoverBg, renderedNextFg):F2}");
            Assert.True(ContrastRatio(accentPressedBg, renderedNextFg) >= 4.5,
                $"Primary button pressed contrast too low in {theme}: {ContrastRatio(accentPressedBg, renderedNextFg):F2}");
        }
        finally
        {
            ThemeManager.ApplyTheme(previous, save: false);
        }
    });

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    [Fact]
    public void UiXaml_UsesThemeBrushesAndWindows10IconFontFallback()
    {
        var uiDir = FindUiSourceDirectory();
        var xamlFiles = System.IO.Directory.GetFiles(uiDir, "*.xaml", System.IO.SearchOption.AllDirectories);
        Assert.NotEmpty(xamlFiles);

        foreach (var file in xamlFiles)
        {
            var name = System.IO.Path.GetFileName(file);
            var text = System.IO.File.ReadAllText(file);

            // Every Segoe Fluent Icons reference must fall back to Segoe MDL2 Assets for Windows 10.
            var matches = System.Text.RegularExpressions.Regex.Matches(text, @"FontFamily=""([^""]*Segoe Fluent Icons[^""]*)""");
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                Assert.Contains("Segoe MDL2 Assets", m.Groups[1].Value, StringComparison.Ordinal);
            }

            // Outside App.xaml's palette definitions, windows/dialogs must not hardcode hex backgrounds.
            if (!name.Equals("App.xaml", StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotMatch(@"Background=""#[0-9A-Fa-f]{6,8}""", text);
            }
        }
    }

    private static string FindUiSourceDirectory()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = System.IO.Path.Combine(dir.FullName, "src", "OpenNetLimit.UI");
            if (System.IO.Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate src/OpenNetLimit.UI from test output directory.");
    }

    private static double ContrastRatio(System.Windows.Media.Color a, System.Windows.Media.Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        double hi = Math.Max(la, lb);
        double lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double RelativeLuminance(System.Windows.Media.Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    /// <summary>What UI Automation lists as controls: every Control (the window, buttons, the pages) and the logo.</summary>
    private static IEnumerable<FrameworkElement> Controls(DependencyObject element)
    {
        if (element is Control or Image)
            yield return (FrameworkElement)element;
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
        {
            foreach (var control in Controls(child))
                yield return control;
        }
    }

    private static string Describe(FrameworkElement control) =>
        $"{control.GetType().Name} {control.Name} '{AutomationProperties.GetName(control)}'";

    private static HashSet<string> Translations(string culture)
    {
        var resources = new ResourceManager("OpenNetLimit.UI.Resources.Strings", typeof(LocalizationManager).Assembly);
        var set = resources.GetResourceSet(culture == "en" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture),
            createIfNotExists: true, tryParents: false)!;
        return set.Cast<DictionaryEntry>().Select(e => (string)e.Value!).ToHashSet(StringComparer.Ordinal);
    }
}
