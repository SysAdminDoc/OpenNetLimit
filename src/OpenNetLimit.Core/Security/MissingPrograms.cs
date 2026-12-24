using System.IO;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Security;

/// <summary>
/// Which rules are on a program that isn't on this PC any more: uninstalled, moved, or updated into
/// a new folder. It says so only when that's certain. A drive that's unplugged, a network folder or
/// one Windows won't let this user into says nothing about the program.
/// </summary>
public static class MissingPrograms
{
    /// <summary>
    /// Whether the one file <paramref name="rule"/> is on is gone from a fixed drive that's there.
    /// Reads the disk, so not for the packet path or a window's own thread.
    /// </summary>
    public static bool IsGone(BandwidthRule rule) => IsGone(rule, TypeOf);

    internal static bool IsGone(BandwidthRule rule, Func<string, DriveType> typeOf)
    {
        // Only fixed drives are looked at. A look at a network one could take minutes, and would
        // sign in to whatever server the rule names.
        if (rule.OnlyProgramFile() is not { } path || !LocalDrivePathValidator.HasLocalDrivePrefix(path)
            || typeOf(path[..3]) != DriveType.Fixed)
            return false;
        // This follows links itself and never opens a network one, and anything but a plain "no
        // such file" (no access, a locked drive, a link to a drive that isn't there) isn't an answer.
        return !LocalDrivePathValidator.TryResolveLocalFile(path, out _, out var status, out _, allowNonLinkReparsePoints: true)
            && status == LocalPathValidationStatus.NotFound;
    }

    private static DriveType TypeOf(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType;
        }
        catch (ArgumentException)
        {
            return DriveType.Unknown;
        }
    }
}
