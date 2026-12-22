using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using OpenNetLimit.Core;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// Tests that switch the app language. Many tests compare against the current language's text,
/// so these run on their own instead of beside them.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CultureSwitchingCollection
{
    public const string Name = "Switches the app language";
}

[Collection(CultureSwitchingCollection.Name)]
public class LocalizationManagerTests
{
    [Fact]
    public void SetCulture_LocalizesKnownKeysAndFallsBackToEnglish()
    {
        var originalCulture = LocalizationManager.CurrentCultureCode;

        try
        {
            LocalizationManager.SetCulture("es-MX", save: false);

            Assert.Equal("es", LocalizationManager.CurrentCultureCode);
            Assert.Equal("Descarga", LocalizationManager.Text("Chart_Download"));
            Assert.Equal("Tema: Oscuro", LocalizationManager.Format("ThemeDisplay", LocalizationManager.Text("Theme_Dark")));

            // The pseudo-locale Windows uses for testing, which no translation will ever claim.
            LocalizationManager.SetCulture("qps-ploc", save: false);

            Assert.Equal("en", LocalizationManager.CurrentCultureCode);
            Assert.Equal("Download", LocalizationManager.Text("Chart_Download"));
            Assert.Equal("Unknown_Key", LocalizationManager.Text("Unknown_Key"));
        }
        finally
        {
            LocalizationManager.SetCulture(originalCulture, save: false);
        }
    }

    [Fact]
    public void SetCulture_NumbersProfilesAndTheLanguagesOwnNameFollowIt()
    {
        var originalCulture = LocalizationManager.CurrentCultureCode;

        try
        {
            LocalizationManager.SetCulture("es", save: false);

            Assert.Equal("1,50 GB", ByteFormatting.FormatBytes(3L * 512 * 1024 * 1024));
            Assert.Equal("2,5 MB/s", ByteFormatting.FormatRate(5 * 512 * 1024));
            Assert.Equal("45,6%", new TopApplicationRow { SharePercent = 45.6 }.ShareDisplay);
            Assert.Equal("Predeterminado", ProfileText.NameOf("Default"));
            Assert.Equal("Gaming", ProfileText.NameOf("Gaming"));
            Assert.Equal("Español", LocalizationManager.CurrentLanguageName);

            LocalizationManager.SetCulture("zh-Hans", save: false);

            Assert.Equal("默认", ProfileText.NameOf("Default"));
            Assert.StartsWith("中文", LocalizationManager.CurrentLanguageName, StringComparison.Ordinal);

            LocalizationManager.SetCulture("en", save: false);

            Assert.Equal("1.50 GB", ByteFormatting.FormatBytes(3L * 512 * 1024 * 1024));
            Assert.Equal("Default", ProfileText.NameOf("Default"));
            Assert.Equal("English", LocalizationManager.CurrentLanguageName);
        }
        finally
        {
            LocalizationManager.SetCulture(originalCulture, save: false);
        }
    }

    [Fact]
    public void SetCulture_ChineseFromWindows_PicksSimplifiedChineseOnlyForSimplifiedRegions()
    {
        var originalCulture = LocalizationManager.CurrentCultureCode;

        try
        {
            foreach (var windowsCulture in new[] { "zh-CN", "zh-SG", "zh-Hans" })
            {
                LocalizationManager.SetCulture(windowsCulture, save: false);

                Assert.Equal("zh-Hans", LocalizationManager.CurrentCultureCode);
                Assert.Equal("下载", LocalizationManager.Text("Chart_Download"));
                Assert.Equal("主题：深色", LocalizationManager.Format("ThemeDisplay", LocalizationManager.Text("Theme_Dark")));
            }

            // Traditional Chinese has no translation, so it stays on English rather than Simplified.
            LocalizationManager.SetCulture("zh-TW", save: false);
            Assert.Equal("en", LocalizationManager.CurrentCultureCode);

            LocalizationManager.SetCulture("not-a-culture", save: false);
            Assert.Equal("en", LocalizationManager.CurrentCultureCode);
        }
        finally
        {
            LocalizationManager.SetCulture(originalCulture, save: false);
        }
    }

    // Every language the app offers, so a new one is checked as soon as it's added to the list.
    public static TheoryData<string> Translations()
    {
        var data = new TheoryData<string>();
        foreach (var cultureCode in LocalizationManager.SupportedCultureCodes.Where(code => code != "en"))
            data.Add(cultureCode);
        return data;
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void EveryString_HasATranslationWithTheSamePlaceholders(string cultureCode)
    {
        var resources = new ResourceManager("OpenNetLimit.UI.Resources.Strings", typeof(LocalizationManager).Assembly);
        var english = Strings(resources, CultureInfo.InvariantCulture);
        var translated = Strings(resources, CultureInfo.GetCultureInfo(cultureCode));

        Assert.Empty(english.Keys.Except(translated.Keys).Order());
        Assert.Empty(translated.Keys.Except(english.Keys).Order());
        Assert.Empty(english.Keys
            .Where(key => !Placeholders(english[key]).SequenceEqual(Placeholders(translated[key])))
            .Order());
    }

    private static Dictionary<string, string> Strings(ResourceManager resources, CultureInfo culture) =>
        resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string)e.Value!);

    private static IEnumerable<string> Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+[^}]*\}").Select(m => m.Value).Distinct().Order();
}
