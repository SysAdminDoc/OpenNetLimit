using System.Security;
using Microsoft.Win32;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// How Windows starts a service: the Start value of its registry key, which any user can read, so
/// it's cheap enough to check while the service runs. 2 is with Windows, delayed or not, 3 by hand
/// and 4 not at all.
/// </summary>
public static class ServiceStartValue
{
    public const int Automatic = 2;
    public const int Manual = 3;
    public const int Disabled = 4;

    /// <summary>The service's Start value, or null when it isn't installed or Windows won't say.</summary>
    public static int? Read(string serviceName)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            return key?.GetValue("Start") as int?;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
