using System.Collections.Frozen;

namespace OpenNetLimit.Core;

/// <summary>
/// The parts of Windows that start everything else: the desktop starts what people open, the
/// service manager starts the services. What they start has nothing to do with them, so a rule
/// that includes the programs a program starts never reaches through one of these.
/// </summary>
public static class ShellPrograms
{
    /// <summary>File names without ".exe", as <see cref="ProcessNames.Normalize"/> gives them.</summary>
    private static readonly FrozenSet<string> Names = FrozenSet.ToFrozenSet(
        ["explorer", "services", "smss", "svchost", "userinit", "wininit", "winlogon"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the program is one of them, going by its file when that's known and its name when not.</summary>
    public static bool Contains(string? processName, string? processPath) =>
        ProcessNames.Normalize(processPath is null ? processName : Path.GetFileName(processPath)) is { } name
        && Names.Contains(name);
}
