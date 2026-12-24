using System.Text.RegularExpressions;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The setup's own texts. With one missing, Inno Setup still builds it and shows the English one.</summary>
public sealed class InstallerTextTests
{
    [Fact]
    public void EveryText_IsThereInEveryLanguage_WithTheSamePlaceholders()
    {
        var problems = Problems(File.ReadAllText(Path.Combine(RepoFiles.Root, "installer", "OpenNetLimit.iss")));

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void AMissingText_IsNamedWithItsLanguage()
    {
        var problems = Problems("""
            [Languages]
            Name: "english"; MessagesFile: "compiler:Default.isl"
            Name: "french"; MessagesFile: "compiler:Languages\French.isl"
            [CustomMessages]
            english.Where=It's in %1.
            french.Where=C'est ici.
            english.Remove=Remove it
            [Messages]
            french.UninstalledAll=%1 est parti.
            """);

        Assert.Equal(
        [
            "OpenNetLimit.iss: french.Remove is missing",
            "OpenNetLimit.iss: english.UninstalledAll is missing",
            "OpenNetLimit.iss: french.Where has other placeholders than english.Where"
        ], problems);
    }

    private static List<string> Problems(string script)
    {
        var languages = Regex.Matches(script, @"^Name: ""(\w+)""; MessagesFile:", RegexOptions.Multiline).Select(match => match.Groups[1].Value).Distinct().ToList();
        var texts = Regex.Matches(script, @"^(\w+)\.(\w+)=(.*?)\r?$", RegexOptions.Multiline)
            .ToDictionary(match => (Language: match.Groups[1].Value, Key: match.Groups[2].Value), match => match.Groups[3].Value);
        var expected = from key in texts.Keys.Select(text => text.Key).Distinct()
                       from language in languages
                       select (language, key);
        var missing = expected.Where(text => !texts.ContainsKey(text)).Select(text => $"OpenNetLimit.iss: {text.language}.{text.key} is missing");
        var different = texts.Where(text => texts.TryGetValue((languages[0], text.Key.Key), out var first) && !Placeholders(first).SetEquals(Placeholders(text.Value)))
            .Select(text => $"OpenNetLimit.iss: {text.Key.Language}.{text.Key.Key} has other placeholders than {languages[0]}.{text.Key.Key}");
        return [.. missing, .. different];
    }

    private static HashSet<string> Placeholders(string text) => [.. Regex.Matches(text, @"%\d").Select(match => match.Value)];
}
