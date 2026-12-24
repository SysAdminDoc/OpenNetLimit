using System.Diagnostics;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Tests;

/// <summary>The Inno Setup compiler on this PC, when there's one build-release.ps1 would take.</summary>
internal static class InnoSetup
{
    public const string Missing = "Needs Inno Setup 7.1.1 or newer.";

    public static string? Find()
    {
        var folders = new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 };
        return folders
            .Select(Environment.GetFolderPath)
            .Select((path, i) => Path.Combine(i == 0 ? Path.Combine(path, "Programs") : path, "Inno Setup 7", "ISCC.exe"))
            .FirstOrDefault(path => File.Exists(path) && VersionOf(path) >= new Version(7, 1, 1));
    }

    public static (int ExitCode, string Output) Run(string program, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd() + errors.GetAwaiter().GetResult();
        if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{program} didn't finish. {output}");
        }
        return (process.ExitCode, output);
    }

    private static Version VersionOf(string compiler)
    {
        // The program's own version number is 0.0.0.0. With nothing to compile it still says which it is.
        var match = Regex.Match(Run(compiler, ["/O-", "-"]).Output, @"Inno Setup (\d+\.\d+\.\d+)");
        return match.Success ? Version.Parse(match.Groups[1].Value) : new Version();
    }
}
