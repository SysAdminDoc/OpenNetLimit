using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.UI.Services;

/// <summary>The programs running on the PC, with or without traffic.</summary>
internal static class RunningPrograms
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>The longest path Windows has, in characters.</summary>
    private const int MaxPathChars = 32767;

    /// <summary>
    /// The full path of each program that's running, once however many processes it has. It asks for
    /// nothing but the path, which a game's anti-cheat allows where opening the process for more is
    /// turned down. One that can't be read is left out.
    /// </summary>
    public static IReadOnlyCollection<string> ReadPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new char[MaxPathChars + 1];
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)process.Id);
                var size = buffer.Length;
                if (!handle.IsInvalid && QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                    paths.Add(new string(buffer, 0, size));
            }
        }
        return paths;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);
}
