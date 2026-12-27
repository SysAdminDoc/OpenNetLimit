using System.Text.RegularExpressions;

namespace OpenNetLimit.Core;

/// <summary>
/// Detects versioned installation folder segments in executable paths (such as Electron
/// <c>app-1.0.9165</c>, browser <c>131.0.6778.205</c>, or MSIX package folders) and converts
/// them into segment-scoped wildcard patterns that survive auto-updates.
/// </summary>
public static partial class VersionedPathWildcards
{
    // Prefix + numeric version segment, e.g. app-1.0.9165, v2.3.4, ver_1.2, release-2026.1.0-beta
    [GeneratedRegex(@"^(?<prefix>(?:app|v|ver|version|rel|release|build)[-_.]?)(?<ver>\d+(?:\.\d+)+(?:[-_.][A-Za-z0-9]+)*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedVersionRegex();

    // Pure dotted numeric version folder, e.g. 131.0.6778.205 or 1.2.3
    [GeneratedRegex(@"^\d+(?:\.\d+){1,4}(?:[-_.][A-Za-z0-9]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PureVersionRegex();

    // MSIX / WindowsApps folder: PackageName_1.2.3.4_x64__publisherHash
    [GeneratedRegex(@"^(?<pkg>[A-Za-z0-9.\-]+)_\d+(?:\.\d+){1,4}_[A-Za-z0-9]+__(?<pub>[a-z0-9]{13})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MsixFolderRegex();

    // A user's or a service account's temp folder, or Windows' own two, with something in it
    [GeneratedRegex(@"^[A-Z]:\\(?:.+?\\AppData\\Local\\Temp|Windows\\(?:System)?Temp)(?=\\[^\\])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TempFolderRegex();

    /// <summary>
    /// The path Ask mode offers for a program whose own path won't be the same next time. An
    /// installer or updater in a temp folder runs from a new one each time, so what's offered is
    /// the same file in any folder there (<c>...\Temp\*\setup.exe</c>), and only with a verified
    /// <paramref name="publisher"/> for the rule to go by, since any program can put a file there.
    /// Each folder below the temp folder becomes a <c>*</c>, which stays within one folder, so
    /// another program of the same publisher's still asks. One right in the temp folder has the
    /// same path next time and gets nothing. Elsewhere it's <see cref="SuggestWildcardPath"/>.
    /// </summary>
    public static string? SuggestForAsk(string? processPath, string? publisher)
    {
        if (TempFolderRegex().Match(processPath ?? string.Empty) is not { Success: true } temp)
            return SuggestWildcardPath(processPath);
        var below = processPath![(temp.Length + 1)..].Split('\\');
        if (string.IsNullOrWhiteSpace(publisher) || below.Length < 2)
            return null;
        return temp.Value + string.Concat(Enumerable.Repeat(@"\*", below.Length - 1)) + @"\" + below[^1];
    }

    /// <summary>Whether <paramref name="path"/> is in a temp folder, as a suggestion from <see cref="SuggestForAsk"/> for one is.</summary>
    public static bool InTempFolder(string? path) => TempFolderRegex().IsMatch(path ?? string.Empty);

    /// <summary>
    /// Returns a segment-wildcarded path if <paramref name="processPath"/> contains at least one
    /// versioned directory segment; otherwise returns <c>null</c>. Never wildcards the drive root
    /// or the executable file name itself.
    /// </summary>
    public static string? SuggestWildcardPath(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
            return null;

        var trimmed = processPath.Trim();
        if (trimmed.Contains('*') || trimmed.Contains('?'))
            return null;

        char sep = trimmed.Contains('\\') ? '\\' : '/';
        var segments = trimmed.Split(['\\', '/']);
        if (segments.Length < 3)
            return null;

        bool changed = false;
        // Skip index 0 (drive/root) and last index (executable filename).
        for (int i = 1; i < segments.Length - 1; i++)
        {
            var seg = segments[i];
            if (string.IsNullOrEmpty(seg))
                continue;

            var msix = MsixFolderRegex().Match(seg);
            if (msix.Success)
            {
                segments[i] = $"{msix.Groups["pkg"].Value}_*__{msix.Groups["pub"].Value}";
                changed = true;
                continue;
            }

            var prefixed = PrefixedVersionRegex().Match(seg);
            if (prefixed.Success)
            {
                segments[i] = prefixed.Groups["prefix"].Value + "*";
                changed = true;
                continue;
            }

            if (PureVersionRegex().IsMatch(seg))
            {
                segments[i] = "*";
                changed = true;
            }
        }

        return changed ? string.Join(sep, segments) : null;
    }
}
