namespace OpenNetLimit.Tests;

/// <summary>
/// A new folder for tests that check who can change a folder and every folder above it. %TEMP%
/// won't do on a PC where a sandbox tool gave its own users' group the right to change it, so
/// these go in %LOCALAPPDATA%, which only the user, administrators and the system can change.
/// </summary>
internal static class PrivateTestFolder
{
    public static string Create(string prefix)
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenNetLimit.Tests");
        return Directory.CreateDirectory(Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"))).FullName;
    }
}
