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
