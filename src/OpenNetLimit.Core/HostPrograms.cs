using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Core;

/// <summary>
/// Programs that do nothing of their own: each process runs whatever app or script it was started
/// for, so two of them under one path are usually two apps that have nothing to do with each other.
/// Their processes don't share a limit, a data cap's slowdown or a share of the whole-PC limit.
/// </summary>
/// <remarks>
/// Only ones people run network apps in. svchost isn't here: it has rules of its own (see
/// <see cref="Models.BandwidthRule.IsServiceHost"/>). Neither is Electron, whose apps each come
/// with an .exe under their own name.
/// </remarks>
public static partial class HostPrograms
{
    /// <summary>File names without ".exe", as <see cref="ProcessNames.Normalize"/> gives them.</summary>
    public static readonly FrozenSet<string> Names = FrozenSet.ToFrozenSet(
    [
        "dotnet",
        "java",
        "javaw",
        // Shared by every app that shows web pages in WebView2. One app's traffic all goes through
        // one of these processes, so a limit for each process is a limit for each app.
        "msedgewebview2",
        "node",
        "powershell",
        "pwsh",
        "python",
        "pythonw"
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the process is one of them, going by its file when that's known and its name when not.</summary>
    public static bool Contains(string processName, string? processPath) =>
        ProcessNames.Normalize(processPath is null ? processName : Path.GetFileName(processPath)) is { } name
        && (Names.Contains(name) || VersionedPython().IsMatch(name));

    /// <summary>Python from the Microsoft Store runs as python3.12, and python.org's free-threaded build as python3.14t.</summary>
    [GeneratedRegex(@"^pythonw?\d+(\.\d+)*t?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionedPython();
}
