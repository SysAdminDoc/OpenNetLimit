using System.IO;
using System.Security.Principal;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// What "Restart as administrator" carries into the elevated copy. With Windows Administrator
/// Protection on, that copy runs as a hidden account with a profile and registry of its own, so it
/// would open in the default language and theme, with the setup wizard and none of the
/// preferences, and its start-at-sign-in switch would write that account's registry. The copy that
/// isn't elevated names its settings folder and its user on the command line. The elevated one
/// copies the settings into its own folder before reading any, and never writes to the user's
/// folder. Under plain UAC both are the same, and nothing changes.
/// </summary>
internal sealed record SettingsCarry(string Folder, SecurityIdentifier? User)
{
    private const string FolderOption = "--settings-from";
    private const string UserOption = "--settings-user";

    /// <summary>The files that make the copy look and start like the user's.</summary>
    internal static readonly string[] Files = ["culture.txt", "theme.txt", "ui-preferences.json", "setup-complete"];

    /// <summary>Far more than any of them holds. A bigger file isn't one of these.</summary>
    internal const long MaxFileBytes = 64 * 1024;

    public static string[] ArgumentsFor(string folder, SecurityIdentifier? user) =>
        user is null ? [FolderOption, folder] : [FolderOption, folder, UserOption, user.Value];

    /// <summary>The carry in the arguments, or null when there's none or its folder isn't a full path.</summary>
    public static SettingsCarry? FromArguments(IReadOnlyList<string> args)
    {
        string? folder = null;
        SecurityIdentifier? user = null;
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i].Equals(FolderOption, StringComparison.OrdinalIgnoreCase))
                folder = args[i + 1];
            else if (args[i].Equals(UserOption, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    user = new SecurityIdentifier(args[i + 1]);
                }
                catch (ArgumentException)
                {
                    user = null;
                }
            }
        }
        return folder is not null && Path.IsPathFullyQualified(folder) ? new SettingsCarry(folder, user) : null;
    }

    /// <summary>
    /// Copies <see cref="Files"/> from <see cref="Folder"/> into <paramref name="ownFolder"/>,
    /// replacing what's there, unless they're the same folder. A file that's missing, too big or a
    /// link is skipped. Returns how many were copied.
    /// </summary>
    public int CopyInto(string ownFolder)
    {
        string from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
        string to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownFolder));
        if (from.Equals(to, StringComparison.OrdinalIgnoreCase))
            return 0;

        int copied = 0;
        foreach (var name in Files)
        {
            try
            {
                var source = new FileInfo(Path.Combine(from, name));
                if (!source.Exists || source.Length > MaxFileBytes || source.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var bytes = File.ReadAllBytes(source.FullName);
                Directory.CreateDirectory(to);
                var target = Path.Combine(to, name);
                File.WriteAllBytes(target + ".tmp", bytes);
                File.Move(target + ".tmp", target, overwrite: true);
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The copy opens with what it has, as it did before.
            }
        }
        return copied;
    }

    /// <summary>The user to write the start-at-sign-in entry for, when it isn't the one this copy runs as.</summary>
    public SecurityIdentifier? OtherUser(SecurityIdentifier? current) =>
        User is not null && User != current ? User : null;
}
