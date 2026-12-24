using System.Diagnostics;
using System.Security.Principal;
using OpenNetLimit.Core.Diagnostics;

namespace OpenNetLimit.CLI;

/// <summary>
/// <c>onl data remove</c>: deletes the rules, history and saved keys that uninstalling leaves
/// behind. The uninstaller runs it too when its box is checked.
/// </summary>
internal static class DataCommand
{
    internal const string Usage = "Usage: onl data remove";

    internal const string AdminHint =
        "Removing the rules, history and saved keys needs administrator rights. Run onl from an Administrator terminal.";

    /// <summary>What it works on. Tests fill in a temp folder and a service that isn't real.</summary>
    internal sealed class Target
    {
        public required string DataFolder { get; init; }
        public required bool IsAdministrator { get; init; }
        public required Func<bool> ServiceIsRunning { get; init; }

        /// <summary>Asks Windows to stop the service. <see cref="ServiceIsRunning"/> says whether it did.</summary>
        public required Action StopService { get; init; }

        /// <summary>How long the service may take to exit, and then its files to come free.</summary>
        public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);

        public static Target ThisPc() => new()
        {
            DataFolder = DiagnoseBundle.ServiceDataFolder,
            IsAdministrator = RunsAsAdministrator(),
            ServiceIsRunning = ServiceProcessExists,
            StopService = RunNetStop
        };
    }

    /// <summary>
    /// 0 when everything is gone, 2 when the folder is but a saved key may not be (why goes to
    /// stderr), 1 when it was refused or didn't work.
    /// </summary>
    internal static async Task<int> RunAsync(string[] args, Target target, TextWriter output, TextWriter error,
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe, CancellationToken ct = default)
    {
        if (args is not [var verb] || !verb.Equals("remove", StringComparison.OrdinalIgnoreCase))
        {
            error.WriteLine(Usage);
            return 1;
        }
        if (!target.IsAdministrator)
        {
            error.WriteLine(AdminHint);
            return 1;
        }
        var folder = target.DataFolder;
        if (Problem(folder) is { } problem)
        {
            error.WriteLine($"Error: {problem} Nothing was removed.");
            return 1;
        }

        // Windows keeps the saved keys for the service's account and shows them to no other, so only
        // the service can remove them, and only while it runs.
        bool wasRunning = target.ServiceIsRunning();
        var kept = wasRunning ? await ClearKeysAsync(sendPipe, ct) : SavedKeys;
        if (wasRunning)
        {
            target.StopService();
            if (!await WaitAsync(() => !target.ServiceIsRunning(), target.Patience, ct))
            {
                error.WriteLine($"Error: the OpenNetLimit service didn't stop, so {folder} is still there. "
                    + "Stop it with `sc.exe stop OpenNetLimit`, then run this again.");
                return 1;
            }
        }

        bool existed = Directory.Exists(folder);
        string? failure = null;
        if (!await WaitAsync(() => (failure = TryDelete(folder)) is null, target.Patience, ct))
        {
            error.WriteLine($"Error: couldn't remove everything in {folder}. {failure}");
            return 1;
        }

        output.WriteLine(existed ? $"Removed the rules and history in {folder}." : $"There are no rules or history to remove: {folder} doesn't exist.");
        if (wasRunning)
            output.WriteLine("The service is stopped. It starts with nothing saved when Windows restarts, or now with `sc.exe start OpenNetLimit`.");
        if (kept.Count == 0)
        {
            output.WriteLine("The service holds no saved keys anymore.");
            return 0;
        }
        var which = string.Join(" or ", kept.Select(key => $"{key.Name} with `{key.SetCommand}`"));
        error.WriteLine($"Note: if you saved {which}, it's still there. Only the service can remove it, "
            + (wasRunning ? "and it didn't." : "and it isn't running.") + " Start the service and run this again to remove it too.");
        return 2;
    }

    /// <summary>
    /// Why this folder isn't one to delete, or null. Windows says where ProgramData is, and with no
    /// answer from it the path would mean a folder beside wherever onl was started.
    /// </summary>
    internal static string? Problem(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || Path.GetFullPath(folder) != folder || Path.GetFileName(folder) != "OpenNetLimit")
            return $"'{folder}' isn't where OpenNetLimit keeps its data.";
        return Directory.Exists(folder) && IsLink(new DirectoryInfo(folder))
            ? $"{folder} is a link to another folder. Delete the link and what it points at yourself."
            : null;
    }

    /// <summary>The keys the service saves in its own Credential Manager store.</summary>
    private static readonly IReadOnlyList<(string Clear, string Name, string SetCommand)> SavedKeys =
    [
        ("CLEAR_API_KEY", "an API key", "onl api-key set"),
        ("CLEAR_VIRUSTOTAL_KEY", "a VirusTotal key", "onl virustotal-key set")
    ];

    /// <summary>Has the service remove each saved key, and returns the ones it may still hold.</summary>
    private static async Task<IReadOnlyList<(string Clear, string Name, string SetCommand)>> ClearKeysAsync(
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe, CancellationToken ct)
    {
        var kept = new List<(string Clear, string Name, string SetCommand)>();
        foreach (var key in SavedKeys)
        {
            try
            {
                if (!(await sendPipe(key.Clear, ct)).Succeeded)
                    kept.Add(key);
            }
            catch (Exception ex) when (LocalPipeTransport.IsUnreachable(ex))
            {
                kept.Add(key);
            }
        }
        return kept;
    }

    /// <summary>Tries until it's true, for as long as <paramref name="patience"/>. Tries at least once.</summary>
    private static async Task<bool> WaitAsync(Func<bool> done, TimeSpan patience, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed >= patience)
                return false;
            await Task.Delay(250, ct);
        }
        return true;
    }

    /// <summary>Null when the folder is gone, or what Windows said about the first file that couldn't be deleted.</summary>
    private static string? TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Delete(new DirectoryInfo(folder));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Deletes a folder with everything in it. A link in it goes, and what it points at stays.
    /// (Directory.Delete with recursive does that too, but then fails over the junction.)
    /// </summary>
    private static void Delete(DirectoryInfo folder)
    {
        foreach (var entry in folder.GetFileSystemInfos())
        {
            if (entry is DirectoryInfo inside && !IsLink(inside))
            {
                Delete(inside);
                continue;
            }
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                entry.Attributes &= ~FileAttributes.ReadOnly;
            entry.Delete();
        }
        folder.Delete();
    }

    private static bool IsLink(DirectoryInfo folder) => folder.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool RunsAsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>By its process, which has let go of its files once it's gone. Windows calls a service stopped a little earlier.</summary>
    private static bool ServiceProcessExists()
    {
        var processes = Process.GetProcessesByName("OpenNetLimit.Service");
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    /// <summary>net.exe, unlike sc.exe, waits for the service to stop.</summary>
    private static void RunNetStop()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "net.exe"), ["stop", "OpenNetLimit", "/y"])
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        process?.WaitForExit(TimeSpan.FromSeconds(60));
    }
}
