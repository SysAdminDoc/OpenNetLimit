using System.Runtime.CompilerServices;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.Tests;

/// <summary>
/// Keeps the app's per-user settings out of the tests. A window reads them as it's built, so the
/// choices made on the PC the tests run on would change what a test sees, and a test that answers
/// a prompt would change them back.
/// </summary>
internal static class TestSettingsFolder
{
    [ModuleInitializer]
    internal static void Use()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"onl-settings-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(UiPaths.SettingsDirectoryVariable, folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left for Windows' own cleanup of the temp folder.
            }
        };
    }
}
