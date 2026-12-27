using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// Where <see cref="DiagnoseBundle"/> reads what Windows knows: the services, the event logs, the
/// Windows build, Memory Integrity, the antivirus products and the accounts. A reader throws when it
/// can't read its part, and the bundle notes that as a warning. Tests swap in their own.
/// </summary>
public sealed record DiagnoseSources
{
    /// <summary>The newest entries read from the event log.</summary>
    internal const int EventCount = 50;

    private static readonly TimeSpan QuickProgram = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SlowProgram = TimeSpan.FromSeconds(20);

    /// <summary><c>sc query</c> for a service: whether it's installed and running.</summary>
    public Func<string, CancellationToken, Task<string>> QueryService { get; init; } =
        (name, ct) => RunScAsync("query", name, ct);

    /// <summary><c>sc qc</c> for a service: how it's set up, the file it runs included.</summary>
    public Func<string, CancellationToken, Task<string>> QueryServiceConfig { get; init; } =
        (name, ct) => RunScAsync("qc", name, ct);

    /// <summary><c>sc query</c> with no name: every service that's running.</summary>
    public Func<CancellationToken, Task<string>> RunningServices { get; init; } =
        ct => RunAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), ["query"], QuickProgram, exitCodeFails: true, ct);

    /// <summary>The service's latest entries in the Application event log, newest first.</summary>
    public Func<CancellationToken, Task<string>> ServiceEvents { get; init; } = ReadServiceEventsAsync;

    /// <summary>What Windows' Code Integrity log says about any WinDivert driver file, newest first.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<DriverBlockEvent>>> DriverBlocks { get; init; } =
        ct => DriverBlockEvents.ReadAsync(within: null, SlowProgram, ct);

    /// <summary>The Windows build with its update number, version and edition, like 26100.2605 (24H2, Professional).</summary>
    public Func<CancellationToken, Task<string>> WindowsBuild { get; init; } = ReadWindowsBuildAsync;

    /// <summary>Whether Memory Integrity (core isolation) is on. It can keep a driver from loading.</summary>
    public Func<CancellationToken, Task<string>> MemoryIntegrity { get; init; } = ReadMemoryIntegrityAsync;

    /// <summary>Which mode the Windows Driver Policy is in, from <c>CiTool.exe -lp -json</c>. It can keep the driver from loading.</summary>
    public Func<CancellationToken, Task<string>> DriverPolicy { get; init; } = ct => DriverPolicyMode.ReadAsync(QuickProgram, ct);

    /// <summary>The antivirus products Windows Security Center knows about.</summary>
    public Func<CancellationToken, Task<string>> Antivirus { get; init; } = ReadAntivirusAsync;

    /// <summary>Whose accounts are on this PC, so their names can be taken out of the bundle.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<LocalAccount>>> Accounts { get; init; } =
        ct => OperatingSystem.IsWindows() ? LocalAccounts.ReadAsync(ct) : throw new PlatformNotSupportedException("This isn't Windows.");

    /// <summary>
    /// Authenticode signer and expiry summary for a driver binary, without echoing its file path.
    /// Returns null when the file cannot be read or is unsigned.
    /// </summary>
    public Func<string, string?> ReadDriverSignature { get; init; } = ReadDriverSignatureInfo;

    /// <summary>Where <c>onl selftest</c> left its last result.</summary>
    public string LastSelfTestFile { get; init; } = DiagnoseBundle.LastSelfTestPath;

    // sc answers for a service that isn't installed with an error code and the reason, which is
    // what the bundle should show, so its exit code isn't a failure.
    private static Task<string> RunScAsync(string verb, string name, CancellationToken ct) =>
        RunAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), [verb, name], QuickProgram, exitCodeFails: false, ct);

    private static Task<string> ReadServiceEventsAsync(CancellationToken ct) =>
        RunAsync(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
            ["qe", "Application", "/q:*[System[Provider[@Name='OpenNetLimit']]]",
             $"/c:{EventCount.ToString(CultureInfo.InvariantCulture)}", "/rd:true", "/f:text"],
            SlowProgram, exitCodeFails: true, ct);

    private static async Task<string> ReadAntivirusAsync(CancellationToken ct)
    {
        // Windows Server has no Security Center, and the query fails there.
        var names = await RunAsync(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-Command",
             "Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction Stop | ForEach-Object { $_.displayName }"],
            SlowProgram, exitCodeFails: true, ct);
        var products = names.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return products.Count == 0 ? "none reported" : string.Join(", ", products);
    }

    private static Task<string> ReadWindowsBuildAsync(CancellationToken _)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This isn't Windows.");
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")
            ?? throw new InvalidOperationException("Windows' CurrentVersion registry key is missing.");
        var build = key.GetValue("CurrentBuildNumber") as string
            ?? Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);
        if (key.GetValue("UBR") is int update)
            build += "." + update.ToString(CultureInfo.InvariantCulture);
        var details = new[] { key.GetValue("DisplayVersion") as string, key.GetValue("EditionID") as string }
            .Where(detail => !string.IsNullOrWhiteSpace(detail))
            .ToList();
        return Task.FromResult(details.Count == 0 ? build : $"{build} ({string.Join(", ", details)})");
    }

    /// <summary>Reads the Authenticode signer CN and UTC expiry date of a driver binary without leaking its path.</summary>
    internal static string? ReadDriverSignatureInfo(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057
            using var baseCert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            using var cert = new X509Certificate2(baseCert);
            return FormatDriverSignature(
                cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false),
                cert.NotAfter.ToUniversalTime(),
                DateTime.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    internal static string FormatDriverSignature(string? signerName, DateTime notAfterUtc, DateTime nowUtc)
    {
        var signer = string.IsNullOrWhiteSpace(signerName) ? "unknown signer" : signerName.Trim();
        var expiryUtc = AsUtc(notAfterUtc);
        var currentUtc = AsUtc(nowUtc);
        var expiry = expiryUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var state = expiryUtc < currentUtc ? " (expired)" : string.Empty;
        return $"signed by {signer}, expires {expiry} UTC{state}";
    }

    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    private static Task<string> ReadMemoryIntegrityAsync(CancellationToken _)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This isn't Windows.");
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
        return Task.FromResult(key?.GetValue("Enabled") switch
        {
            1 => "on",
            0 => "off",
            null => "off (never turned on)",
            var other => $"set to {other}"
        });
    }

    /// <summary>
    /// Runs one of Windows' own programs with no window and returns what it printed. Throws when it
    /// can't start, runs past <paramref name="timeout"/>, or (with <paramref name="exitCodeFails"/>)
    /// exits with an error.
    /// </summary>
    internal static async Task<string> RunAsync(string program, string[] arguments, TimeSpan timeout,
        bool exitCodeFails, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        var name = Path.GetFileName(program);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{name} didn't start.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var text = (await output).Trim();
            var error = (await errors).Trim();
            if (exitCodeFails && process.ExitCode != 0)
            {
                var reason = (error.Length > 0 ? error : text).Split('\n')[0].Trim();
                throw new InvalidOperationException(reason.Length > 0
                    ? reason
                    : $"{name} stopped with exit code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
            }
            return text.Length > 0 ? text : error;
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            if (ct.IsCancellationRequested)
                throw;
            throw new TimeoutException($"{name} didn't finish within {timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} seconds.");
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It finished on its own meanwhile.
        }
        catch (Win32Exception)
        {
            // Windows wouldn't stop it. It's left to finish by itself.
        }
    }
}
