using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using OpenNetLimit.Core.Updates;

namespace OpenNetLimit.CLI;

/// <summary>
/// <c>onl update</c> says whether there's a newer release, and <c>onl update install</c> installs it
/// the way the app's Update button does.
/// </summary>
internal static class UpdateCommand
{
    internal const string Usage = "Usage: onl update [install]";

    internal static async Task<int> RunAsync(string[] args)
    {
        using var installer = new UpdateInstaller(UpdateChecker.PolicyDisablesChecks);
        return await RunAsync(args, typeof(UpdateCommand).Assembly.GetName().Version!, installer,
            setup => Process.Start(setup)?.Dispose(), Console.Out, Console.Error);
    }

    /// <param name="start">Starts a program.</param>
    /// <returns>0 when it's known whether there's a newer one, or setup was started, and 1 otherwise.</returns>
    internal static async Task<int> RunAsync(string[] args, Version current, UpdateInstaller installer,
        Action<ProcessStartInfo> start, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        bool install = args is [var verb] && verb.Equals("install", StringComparison.OrdinalIgnoreCase);
        if (args.Length > 0 && !install)
        {
            error.WriteLine(Usage);
            return 1;
        }
        try
        {
            var update = await installer.FindAsync(current, ct);
            if (update is null)
            {
                output.WriteLine($"There's nothing newer than the {current.ToString(3)} you have.");
                return 0;
            }
            var version = update.Version.ToString(3);
            if (!install)
            {
                output.WriteLine($"Version {version} is available, and you have {current.ToString(3)}. Run `onl update install` to install it.");
                return 0;
            }
            output.WriteLine($"Downloading {UpdateInstaller.SetupName(update.Version)} from GitHub...");
            using var setup = await installer.DownloadAsync(current, progress: null, ct);
            output.WriteLine($"Its SHA-256 is the one GitHub has: {setup.Sha256.ToLowerInvariant()}");
            setup.Start(start);
            output.WriteLine("Setup is open. Follow it to finish the update.");
            return 0;
        }
        catch (UpdateRefusedException ex)
        {
            error.WriteLine($"Error: {ex.Message} Nothing was installed.");
        }
        catch (Win32Exception ex)
        {
            error.WriteLine($"Error: setup didn't start, so nothing was changed. {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            error.WriteLine($"Error: couldn't get the update from GitHub. {ex.Message}");
        }
        return 1;
    }
}
