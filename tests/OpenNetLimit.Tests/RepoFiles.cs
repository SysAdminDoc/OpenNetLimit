using System.Runtime.CompilerServices;

namespace OpenNetLimit.Tests;

/// <summary>Finds the repository's own files, for the tests that read its scripts and guides.</summary>
internal static class RepoFiles
{
    public static string Root { get; } = Find();

    private static string Find([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
}
