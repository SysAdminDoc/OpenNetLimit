using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using OpenNetLimit.Core;
using OpenNetLimit.UI;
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
    [Theory]
    [InlineData("Done.|Two skipped.", "Done. Two skipped.")]
    [InlineData("已限制。|跳过两个。", "已限制。跳过两个。")]
    [InlineData("无法读取上次自检结果：E:\\x|驱动已加载。", "无法读取上次自检结果：E:\\x 驱动已加载。")]
    [InlineData("|Only one.|", "Only one.")]
    public void JoinSentences_SpacesThemOut_ExceptAfterAFullWidthStop(string sentences, string expected) =>
        Assert.Equal(expected, LocalizationManager.JoinSentences(sentences.Split('|')));

    [Fact]
    public void SetCulture_LocalizesKnownKeysAndFallsBackToEnglish()
    {
        var originalCulture = LocalizationManager.CurrentCultureCode;

        try
        {
            LocalizationManager.SetCulture("es-MX", save: false);

            Assert.Equal("es", LocalizationManager.CurrentCultureCode);
            Assert.Equal("Descarga", LocalizationManager.Text("Chart_Download"));
            Assert.Equal("30 días", LocalizationManager.Format("Settings_RetentionDays", 30));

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
                Assert.Equal("30 天", LocalizationManager.Format("Settings_RetentionDays", 30));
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

    [Fact]
    public void SettingsLanguageAndTheme_ListEachLanguageByItsOwnName_AndGiveWhatsPickedOnSave()
    {
        WpfApp.Run(() =>
        {
            var originalCulture = LocalizationManager.CurrentCultureCode;
            try
            {
                LocalizationManager.SetCulture("es", save: false);
                var dialog = new SettingsDialog(new UiPreferencesData(), startMinimized: false, diagnostics: null,
                    updatesEnabled: true, canChangeUpdates: true);

                Assert.Equal(["English", "Español", LocalizationManager.LanguageName("zh-Hans"), "한국어"],
                    dialog.LanguageCombo.Items.Cast<object>().Select(item => item.ToString()));
                Assert.Equal("Español", dialog.LanguageCombo.SelectedItem?.ToString());
                Assert.Equal(ThemeManager.CurrentTheme, Assert.IsType<SettingsDialog.ThemeChoice>(dialog.ThemeCombo.SelectedItem).Theme);

                dialog.LanguageCombo.SelectedIndex = 2;
                dialog.ThemeCombo.SelectedItem = new SettingsDialog.ThemeChoice(AppTheme.Light);
                dialog.UpdatesCheck.IsChecked = false;
                Assert.True(dialog.TakeResults());

                // Nothing changes until the window that opened Settings applies what it gives.
                Assert.Equal("es", LocalizationManager.CurrentCultureCode);
                Assert.Equal(("zh-Hans", AppTheme.Light, (bool?)false),
                    (dialog.ResultCultureCode, dialog.ResultTheme, dialog.ResultUpdatesEnabled));
                dialog.Close();
            }
            finally
            {
                LocalizationManager.SetCulture(originalCulture, save: false);
            }
        });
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
        var problems = Problems(cultureCode, Strings(CultureInfo.InvariantCulture)!, Strings(CultureInfo.GetCultureInfo(cultureCode)));

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // What somebody translating the app gets to read when a string is missing.
    [Fact]
    public void AProblemWithATranslation_NamesTheFileAndTheString()
    {
        var english = new Dictionary<string, string> { ["Close"] = "Close", ["Used"] = "{0} of {1:N0}", ["Ok"] = "OK {0}" };

        Assert.Equal(
        [
            "Strings.fr.resx has no Close.",
            "Strings.fr.resx has Clsoe, which isn't in Strings.resx.",
            "Used in Strings.fr.resx needs the placeholders {0} {1:N0} and has {0} {1}."
        ], Problems("fr", english, new() { ["Clsoe"] = "Fermer", ["Used"] = "{0} sur {1}", ["Ok"] = "D'accord {0}" }));

        // In CultureOrder with no file for it. No translation will ever claim this one.
        Assert.Equal(["The app has no Strings.qps-ploc.resx. It goes beside Strings.resx in src/OpenNetLimit.UI/Resources."],
            Problems("qps-ploc", english, Strings(CultureInfo.GetCultureInfo("qps-ploc"))));
    }

    private static List<string> Problems(string cultureCode, Dictionary<string, string> english, Dictionary<string, string>? translated)
    {
        var file = $"Strings.{cultureCode}.resx";
        if (translated is null)
            return [$"The app has no {file}. It goes beside Strings.resx in src/OpenNetLimit.UI/Resources."];
        return
        [
            .. english.Keys.Except(translated.Keys).Order().Select(key => $"{file} has no {key}."),
            .. translated.Keys.Except(english.Keys).Order().Select(key => $"{file} has {key}, which isn't in Strings.resx."),
            .. from key in english.Keys.Intersect(translated.Keys).Order()
               let needed = string.Join(' ', Placeholders(english[key]))
               let found = string.Join(' ', Placeholders(translated[key]))
               where needed != found
               select $"{key} in {file} needs the placeholders {(needed == "" ? "(none)" : needed)} and has {(found == "" ? "(none)" : found)}."
        ];
    }

    /// <summary>Null when the app has no file for that language.</summary>
    private static Dictionary<string, string>? Strings(CultureInfo culture) =>
        new ResourceManager("OpenNetLimit.UI.Resources.Strings", typeof(LocalizationManager).Assembly)
            .GetResourceSet(culture, createIfNotExists: true, tryParents: false)?
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string)e.Value!);

    private static IEnumerable<string> Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+[^}]*\}").Select(m => m.Value).Distinct().Order();
}
