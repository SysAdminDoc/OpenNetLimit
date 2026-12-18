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
