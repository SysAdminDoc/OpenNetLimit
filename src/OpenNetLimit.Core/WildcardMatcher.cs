namespace OpenNetLimit.Core;

public static class WildcardMatcher
{
    public static bool IsMatch(string input, string pattern) =>
        IsMatchCore(input.AsSpan(), pattern.AsSpan(), allowSeparatorInWildcard: true);

    /// <summary>
    /// Matches a Windows executable path against a wildcard pattern. A <c>*</c> at the very start or
    /// end matches across folders (<c>C:\Games\*</c>, <c>C:\Games*</c>, <c>*\chrome.exe</c>,
    /// <c>*steam*</c>), while one in the middle (<c>...\Discord\app-*\Discord.exe</c>) stays within a
    /// single folder or file name.
    /// </summary>
    public static bool IsPathMatch(string path, string pattern)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(pattern))
            return false;

        var pathSpan = path.AsSpan();
        var patSpan = pattern.AsSpan();

        // Trailing "\*" or "/*" (with no earlier interior wildcard): recursive folder prefix match.
        if (patSpan.Length >= 2 && patSpan[^1] == '*' && IsSep(patSpan[^2])
            && patSpan[..^1].IndexOfAny('*', '?') < 0)
        {
            return pathSpan.Length >= patSpan.Length - 1
                && PathSegmentEquals(pathSpan[..(patSpan.Length - 1)], patSpan[..(patSpan.Length - 1)]);
        }

        // Leading "*": the rest can start anywhere in the path.
        if (patSpan[0] == '*')
        {
            var rest = patSpan.TrimStart('*');
            if (rest.IsEmpty)
                return true;
            for (int i = 0; i < pathSpan.Length; i++)
            {
                if (MatchPathSegments(pathSpan[i..], rest))
                    return true;
            }
            return false;
        }

        return MatchPathSegments(pathSpan, patSpan);
    }

    private static bool MatchPathSegments(ReadOnlySpan<char> path, ReadOnlySpan<char> pattern)
    {
        int pi = 0;
        int qi = 0;

        while (pi < path.Length && qi < pattern.Length)
        {
            // A trailing "*" right after a separator matches any remaining subpath (including empty or repeated separators).
            if (qi == pattern.Length - 1 && pattern[qi] == '*' && qi > 0 && IsSep(pattern[qi - 1]))
                return true;

            // Consume matching separators
            bool pSep = IsSep(path[pi]);
            bool qSep = IsSep(pattern[qi]);
            if (pSep || qSep)
            {
                if (pSep != qSep)
                    return false;
                pi++;
                qi++;
                continue;
            }

            int pEnd = pi;
            while (pEnd < path.Length && !IsSep(path[pEnd])) pEnd++;
            int qEnd = qi;
            while (qEnd < pattern.Length && !IsSep(pattern[qEnd])) qEnd++;

            var pSeg = path[pi..pEnd];
            var qSeg = pattern[qi..qEnd];
            if (!IsMatchCore(pSeg, qSeg, allowSeparatorInWildcard: false))
                return false;
            // A trailing "*" goes on past this folder, into the ones below it.
            if (qEnd == pattern.Length && pattern[^1] == '*')
                return true;

            pi = pEnd;
            qi = qEnd;
        }

        // Trailing "\*" after matching folder separator also matches a path ending right at the separator.
        if (pi == path.Length && qi == pattern.Length - 1 && pattern[qi] == '*' && qi > 0 && IsSep(pattern[qi - 1]))
            return true;

        return pi == path.Length && qi == pattern.Length;
    }

    private static bool PathSegmentEquals(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (IsSep(a[i]) && IsSep(b[i]))
                continue;
            if (char.ToLowerInvariant(a[i]) != char.ToLowerInvariant(b[i]))
                return false;
        }
        return true;
    }

    private static bool IsSep(char c) => c is '\\' or '/';

    private static bool IsMatchCore(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool allowSeparatorInWildcard)
    {
        int i = 0, j = 0;
        int starI = -1, starJ = -1;

        while (i < input.Length)
        {
            if (j < pattern.Length && (char.ToLowerInvariant(pattern[j]) == char.ToLowerInvariant(input[i])
                || (pattern[j] == '?' && (allowSeparatorInWildcard || !IsSep(input[i])))))
            {
                i++;
                j++;
            }
            else if (j < pattern.Length && pattern[j] == '*')
            {
                starI = i;
                starJ = j++;
            }
            else if (starJ >= 0 && (allowSeparatorInWildcard || !IsSep(input[starI])))
            {
                i = ++starI;
                j = starJ + 1;
            }
            else
            {
                return false;
            }
        }

        while (j < pattern.Length && pattern[j] == '*') j++;
        return j == pattern.Length;
    }
}
