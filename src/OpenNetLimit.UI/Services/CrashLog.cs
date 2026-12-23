using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Writes what went wrong to crash.log beside the UI's settings, so a bug report can include it.
/// </summary>
internal static class CrashLog
{
    internal const string FileName = "crash.log";

    /// <summary>Past this size the log starts over, keeping the last one as crash.log.old.</summary>
    internal const long MaxBytes = 1024 * 1024;

    private static readonly object Gate = new();

    public static string FilePath => UiPaths.SettingsFile(FileName);

    /// <summary>
    /// Adds the exception, when it happened and what caught it to the log. Returns the log's path,
    /// or null when the log couldn't be written (that goes to the trace instead).
    /// </summary>
    public static string? Write(string source, Exception exception)
    {
        Trace.TraceError($"{source}: {exception}");
        try
        {
            var path = FilePath;
            var entry = Entry(source, exception, DateTimeOffset.Now);
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var existing = new FileInfo(path);
                if (existing.Exists && existing.Length > MaxBytes)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, entry);
            }
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Trace.TraceError($"Couldn't write the crash log: {ex.Message}");
            return null;
        }
    }

    /// <summary>The date is written the same on every PC, since the log gets read on another one.</summary>
    internal static string Entry(string source, Exception exception, DateTimeOffset now)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        return string.Create(CultureInfo.InvariantCulture,
            $"[{now:yyyy-MM-dd HH:mm:ss zzz}] {source} (OpenNetLimit {version}){Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
    }
}
