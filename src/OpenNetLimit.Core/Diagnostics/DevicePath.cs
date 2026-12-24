using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// The kernel's names for files, like \Device\HarddiskVolume3\Tools\WinDivert64.sys. Windows'
/// Code Integrity log uses them. Which drive a volume is differs between PCs, so Windows is asked.
/// </summary>
public static class DevicePath
{
    /// <summary>
    /// The names <paramref name="file"/> can be logged under: where it really is, with links and
    /// substituted drives followed, and what the path as written says, which works for a file
    /// that's gone too. Empty when Windows can't tell either.
    /// </summary>
    public static IReadOnlyList<string> Of(string file) =>
        new[] { RealPath(file), FromAny(file) }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Whether two paths lead to one file.</summary>
    public static bool Same(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase)
        || Of(first).Intersect(Of(second), StringComparer.OrdinalIgnoreCase).Any();

    /// <summary>A path in any of the forms the kernel uses, as a device path. Null when it has no folder to go by.</summary>
    public static string? FromAny(string? path)
    {
        const string device = @"\Device\", systemRoot = @"\SystemRoot\";
        path = path?.Trim() ?? string.Empty;
        if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
            return path;
        if (path.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path[systemRoot.Length..]);
        else if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];

        return path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
            && VolumeOf(path[..2]) is { } volume ? volume + path[2..] : null;
    }

    /// <summary>The volume a drive letter stands for. For a substituted drive that's a volume and a folder.</summary>
    private static string? VolumeOf(string drive)
    {
        var buffer = new char[1024];
        if (QueryDosDevice(drive, buffer, buffer.Length) == 0)
            return null;
        // A list of targets, each ending in a NUL. The first is the one in use.
        var target = new string(buffer, 0, Array.IndexOf(buffer, '\0'));
        return target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ? target : FromAny(target);
    }

    private static string? RealPath(string file)
    {
        const uint asDevicePath = 2; // VOLUME_NAME_NT
        try
        {
            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new char[1024];
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, asDevicePath);
            return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone, often into quarantine, or kept from this account. The path as written still says where it was.
            return null;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int QueryDosDevice(string drive, [Out] char[] target, int length);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}
