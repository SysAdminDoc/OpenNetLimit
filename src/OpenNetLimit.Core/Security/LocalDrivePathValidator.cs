using System.IO;

namespace OpenNetLimit.Core.Security;

public enum LocalPathValidationStatus
{
    Ok,
    InvalidPath,
    NotFound,
    AccessDenied,
    TooManyLinks
}

/// <summary>
/// Validates that a file path stays on a local non-network Windows drive across every directory
/// component and every symbolic link or NTFS junction, inspecting each link's own target before
/// anything opens it. Prevents SYSTEM services from initiating outbound SMB authentication to UNC
/// shares or opening Windows device / GLOBALROOT / Volume GUID namespaces.
/// </summary>
public static class LocalDrivePathValidator
{
    public const int DefaultMaxHops = 16;

    /// <summary>
    /// Returns true if <paramref name="path"/> begins with an explicit ASCII local drive root
    /// (<c>X:\</c> or <c>X:/</c>) and contains no NUL characters.
    /// </summary>
    public static bool HasLocalDrivePrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (path.IndexOf('\0') >= 0)
            return false;
        if (path[0] is '\\' or '/')
            return false;
        return path.Length >= 3
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && path[2] is '\\' or '/';
    }

    /// <summary>
    /// Validates <paramref name="rawPath"/> top-down and resolves every symbolic link and junction
    /// hop into a canonical local file path safe to open.
    /// </summary>
    public static bool TryResolveLocalFile(
        string? rawPath,
        out string resolvedPath,
        out LocalPathValidationStatus status,
        out string error,
        bool allowNonLinkReparsePoints = false,
        int maxHops = DefaultMaxHops)
    {
        resolvedPath = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "path is required";
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "path must be a full local drive path";
            return false;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "network (UNC) and device paths are not allowed";
            return false;
        }

        if (!HasLocalDrivePrefix(trimmed))
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "path must be a full local drive path";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "invalid file path";
            return false;
        }

        if (!HasLocalDrivePrefix(fullPath))
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "network (UNC) and device paths are not allowed";
            return false;
        }

        int remainingHops = maxHops;
        return TryResolveInternal(
            fullPath,
            expectFile: true,
            allowNonLinkReparsePoints,
            ref remainingHops,
            out resolvedPath,
            out status,
            out error);
    }

    /// <summary>
    /// Parses a reparse point's <c>LinkTarget</c> into a normalized local drive path.
    /// Rejects UNC shares, <c>\??\GLOBALROOT\...</c>, <c>\??\Volume{...}</c>, <c>\Device\...</c>,
    /// rooted paths without a drive letter, and colon-bearing segments (ADS / device prefixes).
    /// </summary>
    internal static bool TryParseLinkTarget(string rawTarget, string parentDir, out string resolvedTarget)
    {
        resolvedTarget = string.Empty;
        if (string.IsNullOrWhiteSpace(rawTarget) || rawTarget.IndexOf('\0') >= 0)
            return false;

        var candidate = rawTarget;

        // Windows junctions commonly store targets with an NT or Win32 extended prefix
        // (e.g. "\??\C:\Dir" or "\\?\C:\Dir"). Strip the prefix ONLY when followed directly
        // by an ASCII drive root; anything else ("\??\GLOBALROOT\...", "\??\Volume{...}",
        // "\??\UNC\...", "\??\Device\...") is rejected immediately.
        if (candidate.StartsWith(@"\??\", StringComparison.Ordinal) ||
            candidate.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var stripped = candidate[4..];
            if (!HasLocalDrivePrefix(stripped))
                return false;
            candidate = stripped;
        }
        else if (candidate[0] is '\\' or '/')
        {
            // Reject "\\server\share", "\Device\Mup\...", and drive-less rooted paths ("\Windows\...").
            return false;
        }
        else if (candidate.Contains(':'))
        {
            // Only an explicit "X:\" or "X:/" drive prefix may contain a colon.
            if (!HasLocalDrivePrefix(candidate))
                return false;
        }

        // Check individual segments after any drive root for stray colons (ADS, malformed prefixes).
        var checkStart = HasLocalDrivePrefix(candidate) ? 3 : 0;
        if (candidate.IndexOf(':', checkStart) >= 0)
            return false;

        string normalized;
        try
        {
            normalized = HasLocalDrivePrefix(candidate)
                ? Path.GetFullPath(candidate)
                : Path.GetFullPath(candidate, parentDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!HasLocalDrivePrefix(normalized))
            return false;

        resolvedTarget = normalized;
        return true;
    }

    private static bool TryResolveInternal(
        string fullPath,
        bool expectFile,
        bool allowNonLinkReparsePoints,
        ref int remainingHops,
        out string resolvedPath,
        out LocalPathValidationStatus status,
        out string error)
    {
        resolvedPath = string.Empty;

        if (remainingHops < 0)
        {
            status = LocalPathValidationStatus.TooManyLinks;
            error = "too many links in the path";
            return false;
        }

        if (expectFile && (fullPath.EndsWith('\\') || fullPath.EndsWith('/')))
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "path must name a file, not a directory";
            return false;
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root) || !HasLocalDrivePrefix(root))
        {
            status = LocalPathValidationStatus.InvalidPath;
            error = "path must be rooted on a local drive";
            return false;
        }

        if (!IsLocalFixedOrRemovableDrive(root))
        {
            status = LocalPathValidationStatus.AccessDenied;
            error = "network drives are not allowed";
            return false;
        }

        var parts = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            if (expectFile)
            {
                status = LocalPathValidationStatus.InvalidPath;
                error = "path must name a file, not a drive root";
                return false;
            }
            if (!Directory.Exists(root))
            {
                status = LocalPathValidationStatus.NotFound;
                error = $"drive root not found: {root}";
                return false;
            }
            resolvedPath = root;
            status = LocalPathValidationStatus.Ok;
            error = string.Empty;
            return true;
        }

        var current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            var segment = parts[i];
            if (segment.Contains(':'))
            {
                status = LocalPathValidationStatus.InvalidPath;
                error = "path contains an invalid segment";
                return false;
            }

            current = Path.Join(current, segment);
            bool isFileSegment = expectFile && i == parts.Length - 1;

            FileAttributes attributes;
            try
            {
                // Reads the entry's own attributes without following or opening a link target.
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                status = LocalPathValidationStatus.NotFound;
                error = isFileSegment ? "file not found" : $"parent directory not found: {current}";
                return false;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                status = LocalPathValidationStatus.AccessDenied;
                error = "the path can't be checked for links";
                return false;
            }

            if (isFileSegment && (attributes & FileAttributes.Directory) != 0)
            {
                status = LocalPathValidationStatus.InvalidPath;
                error = "path must name a file, not a directory";
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) == 0)
                continue;

            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            string? rawTarget;
            try
            {
                rawTarget = isDirectory
                    ? new DirectoryInfo(current).LinkTarget
                    : new FileInfo(current).LinkTarget;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                status = LocalPathValidationStatus.AccessDenied;
                error = "the path can't be checked for links";
                return false;
            }

            if (string.IsNullOrWhiteSpace(rawTarget))
            {
                if (allowNonLinkReparsePoints && rawTarget is null)
                    continue;

                status = LocalPathValidationStatus.AccessDenied;
                error = "reparse point target could not be verified";
                return false;
            }

            if (--remainingHops < 0)
            {
                status = LocalPathValidationStatus.TooManyLinks;
                error = "too many links in the path";
                return false;
            }

            var parentDir = Path.GetDirectoryName(current) ?? root;
            if (!TryParseLinkTarget(rawTarget, parentDir, out var resolvedTarget))
            {
                status = LocalPathValidationStatus.AccessDenied;
                error = "links to network or device paths are not allowed";
                return false;
            }

            // Recursively validate every ancestor and link hop of the target, then continue
            // walking any remaining path segments from the resolved canonical target.
            if (!TryResolveInternal(
                    resolvedTarget,
                    expectFile: isFileSegment,
                    allowNonLinkReparsePoints,
                    ref remainingHops,
                    out var canonicalTarget,
                    out status,
                    out error))
            {
                return false;
            }

            current = canonicalTarget;
        }

        resolvedPath = current;
        status = LocalPathValidationStatus.Ok;
        error = string.Empty;
        return true;
    }

    private static bool IsLocalFixedOrRemovableDrive(string root)
    {
        try
        {
            var driveType = new DriveInfo(root).DriveType;
            return driveType is not (DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
