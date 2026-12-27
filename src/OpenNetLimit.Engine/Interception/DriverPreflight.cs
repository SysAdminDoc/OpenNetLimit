using System.ComponentModel;
using System.Diagnostics;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Diagnostics;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Checks the shared <c>WinDivert</c> driver service around the engine's first open. Another
/// WinDivert program can be loading the driver at the same moment (a handle opened while the
/// driver is still starting crashes Windows, basil00/WinDivert#408), or can have left a
/// registration that points at a folder it deleted, which fails every open with error 2 or 3.
/// When Windows itself refuses the driver, it looks up which policy did.
/// </summary>
public sealed class DriverPreflight
{
    /// <summary>How long a start or stop that's under way is waited on.</summary>
    public static readonly TimeSpan PendingLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The service manager reports a kernel driver as StartPending for as long as its
    /// DriverEntry runs (measured at 4 to 11 ms on a warm load, longer on a cold boot).
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// WinDivert.dll holds this named mutex while it registers and starts the driver (the name
    /// is in the 2.2.2 DLL). It has no <c>Global\</c> prefix, so holding it only keeps programs
    /// in the service's own session from registering mid-check. A program in a user session is
    /// caught by the re-read and the stopped check instead.
    /// </summary>
    internal const string InstallMutexName = "WinDivertDriverInstallMutex";
    private static readonly TimeSpan InstallLockLimit = TimeSpan.FromSeconds(5);

    /// <summary>ERROR_SERVICE_MARKED_FOR_DELETE: deleted, but a handle to it is still open.</summary>
    private const int ErrorServiceMarkedForDelete = 1072;

    /// <summary>ERROR_INVALID_IMAGE_HASH and ERROR_DRIVER_BLOCKED: Windows refused to load the driver.</summary>
    private const int ErrorInvalidImageHash = 577;
    private const int ErrorDriverBlocked = 1275;

    /// <summary>Windows writes the event that says why a moment after the open fails.</summary>
    internal static readonly TimeSpan BlockEventDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest the error waits for that event, the delay above and both looks included. Kept
    /// clear of two seconds, so a slow PC doesn't go past them.
    /// </summary>
    internal static readonly TimeSpan BlockEventLimit = TimeSpan.FromSeconds(1.8);

    private readonly IDriverService _service;
    private readonly Action<TimeSpan, CancellationToken> _sleep;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<IDisposable?> _lockInstall;
    private readonly Func<CancellationToken, IReadOnlyList<DriverBlockEvent>> _recentBlocks;

    public DriverPreflight(IDriverService service,
        Action<TimeSpan, CancellationToken>? sleep = null, Func<string, bool>? fileExists = null,
        Func<IDisposable?>? lockInstall = null, Func<CancellationToken, IReadOnlyList<DriverBlockEvent>>? recentBlocks = null)
    {
        _service = service;
        _sleep = sleep ?? Sleep;
        _fileExists = fileExists ?? File.Exists;
        _lockInstall = lockInstall ?? LockInstall;
        _recentBlocks = recentBlocks ?? ReadRecentBlocks;
    }

    /// <summary>
    /// Waits while another program is starting or stopping the driver, so the engine's open
    /// can't reach it halfway through DriverEntry.
    /// </summary>
    /// <returns>What it waited for, or null when it didn't wait.</returns>
    /// <exception cref="InvalidOperationException">The driver is still starting after <see cref="PendingLimit"/>.</exception>
    public string? WaitWhileDriverIsChanging(CancellationToken cancellationToken)
    {
        var state = TryQueryState();
        var waited = TimeSpan.Zero;
        while (state is DriverServiceState.StartPending or DriverServiceState.StopPending && waited < PendingLimit)
        {
            _sleep(PollInterval, cancellationToken);
            waited += PollInterval;
            state = TryQueryState();
        }
        if (state == DriverServiceState.StartPending)
        {
            throw new InvalidOperationException(
                $"Another program has been starting the WinDivert driver for over {PendingLimit.TotalSeconds:0} s. " +
                "Opening it before it finishes can crash Windows, so the engine didn't start. Restart Windows and try again.");
        }
        return waited == TimeSpan.Zero
            ? null
            : $"Waited {waited.TotalMilliseconds:0} ms for another program to finish starting or stopping the WinDivert driver.";
    }

    /// <summary>
    /// Opens the handle that loads the driver. When that fails with error 2 or 3 it finds out
    /// why: a dead registration another program left is removed and the open tried once more,
    /// and otherwise the error says what was found. When Windows refused the driver, the error
    /// says which policy did.
    /// </summary>
    public T OpenLoadingDriver<T>(Func<T> open, Func<string> driverFolder, CancellationToken cancellationToken = default)
    {
        try
        {
            return open();
        }
        catch (WinDivertOpenException ex) when (ex.NativeErrorCode is 2 or 3)
        {
            var diagnosis = DiagnoseMissingFile(driverFolder());
            if (!diagnosis.RetryOpen)
                throw ex.WithDetail(diagnosis.Reason);

            Trace.TraceWarning(diagnosis.Reason);
            try
            {
                return open();
            }
            catch (WinDivertOpenException retryFailure)
            {
                throw retryFailure.WithDetail(WhatRefusedIt(retryFailure, driverFolder, cancellationToken) is { } refusal
                    ? $"{diagnosis.Reason} {refusal}"
                    : AfterFailedRetry(diagnosis, retryFailure.NativeErrorCode));
            }
        }
        catch (WinDivertOpenException ex)
        {
            if (WhatRefusedIt(ex, driverFolder, cancellationToken) is { } refusal)
                throw ex.WithDetail(refusal);
            throw;
        }
    }

    /// <summary>
    /// What Windows' own log says refused the driver. Null when Windows didn't refuse it, or when
    /// the log can't be read within <see cref="BlockEventLimit"/>.
    /// </summary>
    private string? WhatRefusedIt(WinDivertOpenException failure, Func<string> driverFolder, CancellationToken cancellationToken)
    {
        if (failure.NativeErrorCode is not (ErrorInvalidImageHash or ErrorDriverBlocked))
            return null;

        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(BlockEventLimit);
        var token = limit.Token;
        string? soFar = null;
        // On a thread of its own, so whatever it gets stuck in, starting a program included, the
        // error doesn't wait for it.
        var lookup = Task.Run(() => LookUpRefusal(driverFolder, early => Volatile.Write(ref soFar, early), token), CancellationToken.None);
        try
        {
            return lookup.WaitAsync(token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reason = ex is OperationCanceledException ? "it took too long" : ex.Message;
            Trace.TraceWarning($"Reading the Code Integrity event log failed, so what blocked the driver may not be known: {reason}");
            return Volatile.Read(ref soFar);
        }
        finally
        {
            _ = lookup.ContinueWith(_ => limit.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <param name="foundEarly">Told what the first look found when the second could still find better.</param>
    private string LookUpRefusal(Func<string> driverFolder, Action<string> foundEarly, CancellationToken limit)
    {
        var elapsed = Stopwatch.StartNew();
        var ours = Path.Combine(driverFolder(), WinDivertDriverFile.Name);
        // WinDivert.dll starts the driver that's already registered, and registers its own only
        // when there's none. So the file Windows refused can be another program's.
        var loading = ImagePathToFile(TryRegisteredImagePath()) ?? ours;
        var whose = DevicePath.Same(loading, ours)
            ? string.Empty
            : $"Windows was loading {loading}, which another program registered. ";

        var events = DriverBlockEvents.Match(_recentBlocks(limit), loading);
        if (!events.Any(IsTheAnswer))
        {
            if (events.Any(e => e.Copy != DriverCopy.Other))
                foundEarly(whose + DriverBlockEvents.Explain(events));

            // The wait gets shorter when the log is slow, to leave the second look twice the time the first took.
            var wait = BlockEventLimit - 3 * elapsed.Elapsed;
            _sleep(wait > BlockEventDelay ? BlockEventDelay : wait > TimeSpan.Zero ? wait : TimeSpan.Zero, limit);
            events = DriverBlockEvents.Match(_recentBlocks(limit), loading);
        }
        return whose + DriverBlockEvents.Explain(events);

        static bool IsTheAnswer(DriverBlockEvent entry) => entry is { EventId: DriverBlockEvents.Blocked, Copy: DriverCopy.Ours };
    }

    private static IReadOnlyList<DriverBlockEvent> ReadRecentBlocks(CancellationToken cancellationToken) =>
        DriverBlockEvents.ReadAsync(DriverBlockEvents.Recent, BlockEventLimit, cancellationToken).GetAwaiter().GetResult();

    /// <summary>
    /// Explains an open that failed with error 2 or 3, and removes a registration whose driver
    /// file is gone when that's safe. <paramref name="driverFolder"/> holds the WinDivert.dll
    /// that was loaded, which looks for the driver file next to itself.
    /// </summary>
    public MissingFileDiagnosis DiagnoseMissingFile(string driverFolder)
    {
        string ourDriver = Path.Combine(driverFolder, WinDivertDriverFile.Name);
        if (!_fileExists(ourDriver))
        {
            return new MissingFileDiagnosis(false,
                $"{WinDivertDriverFile.Name} is missing from {driverFolder}. Antivirus software often quarantines it. " +
                "Restore it from quarantine and allow it, or reinstall OpenNetLimit.");
        }

        string? imagePath = TryRegisteredImagePath();
        if (imagePath is null)
        {
            return new MissingFileDiagnosis(false,
                $"{WinDivertDriverFile.Name} is in {driverFolder} and no other program's WinDivert driver registration was found, " +
                "so Windows is missing another file the driver needs. Reinstall OpenNetLimit, and check whether antivirus blocked part of it.");
        }

        string? registered = ImagePathToFile(imagePath);
        if (registered is null)
        {
            return new MissingFileDiagnosis(false,
                $"The shared WinDivert driver service points at {imagePath}, a path OpenNetLimit can't check, and Windows couldn't find a file it needs. " +
                "If no other program is using WinDivert, run `sc.exe delete WinDivert` from an administrator prompt, then restart OpenNetLimit.");
        }
        if (_fileExists(registered))
        {
            return new MissingFileDiagnosis(false,
                $"The shared WinDivert driver service points at {registered}, and Windows still couldn't find a file it needs.");
        }

        using var installLock = _lockInstall();
        if (installLock is null)
            return LeftInPlace(registered);

        // Read again under the lock: another program may have replaced the registration since.
        string? registeredNow = ImagePathToFile(TryRegisteredImagePath());
        if (!string.Equals(registeredNow, registered, StringComparison.OrdinalIgnoreCase))
        {
            return new MissingFileDiagnosis(true,
                $"The shared WinDivert driver service pointed at {registered}, which no longer exists, and another program changed it while OpenNetLimit was checking. It was left alone.");
        }
        if (TryQueryState() != DriverServiceState.Stopped)
            return LeftInPlace(registered);

        try
        {
            _service.DeleteRegistration();
            return new MissingFileDiagnosis(true,
                $"Removed a WinDivert driver registration left by another program. It pointed at {registered}, which no longer exists.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorServiceMarkedForDelete)
        {
            return new MissingFileDiagnosis(false,
                $"The shared WinDivert driver service points at {registered}, which no longer exists. Windows is already removing it, " +
                "but a program still has it open, often the Services window. Close that program or restart Windows, then restart OpenNetLimit.");
        }
        catch (Win32Exception ex)
        {
            return new MissingFileDiagnosis(false,
                $"The shared WinDivert driver service points at {registered}, which no longer exists, and removing it failed ({ex.Message}). " +
                "Run `sc.exe delete WinDivert` from an administrator prompt, then restart OpenNetLimit.");
        }
    }

    /// <summary>What to tell the user when the open failed again after a dead registration was dealt with.</summary>
    internal static string AfterFailedRetry(MissingFileDiagnosis diagnosis, int nativeErrorCode) =>
        nativeErrorCode == ErrorServiceMarkedForDelete
            ? $"{diagnosis.Reason} Windows hasn't finished removing it because a program still has it open, often the Services window. " +
              "Close that program or restart Windows, then restart OpenNetLimit."
            : $"{diagnosis.Reason} Opening the driver still failed after that.";

    private static MissingFileDiagnosis LeftInPlace(string registered) => new(false,
        $"The shared WinDivert driver service points at {registered}, which no longer exists. Another program registered it. " +
        "Restart Windows, or run `sc.exe delete WinDivert` from an administrator prompt, then restart OpenNetLimit.");

    /// <summary>
    /// The file a service ImagePath names. Kernel driver paths come as <c>\??\C:\...</c>,
    /// <c>\??\UNC\server\...</c>, <c>\SystemRoot\...</c> or <c>System32\drivers\...</c>.
    /// Null for an empty path or a kernel object path such as <c>\Device\...</c> or
    /// <c>\??\GLOBALROOT\...</c>, which a user-mode check can't follow.
    /// </summary>
    internal static string? ImagePathToFile(string? imagePath, string? systemRoot = null)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;
        systemRoot ??= Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

        string path = imagePath.Trim().Trim('"');
        if (path.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[@"\??\UNC\".Length..];
        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            // GLOBALROOT\Device\... and Volume{GUID}\... are object paths too. Taken as relative
            // paths they'd never exist, and a driver that does exist could be removed.
            string rest = path[4..];
            return rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\' ? rest : null;
        }
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(systemRoot, path[@"\SystemRoot\".Length..]);
        if (path.StartsWith('\\') && !path.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        if (!Path.IsPathRooted(path))
            return Path.Combine(systemRoot, path);
        return path;
    }

    private DriverServiceState? TryQueryState()
    {
        try
        {
            return _service.QueryState();
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private string? TryRegisteredImagePath()
    {
        try
        {
            return _service.RegisteredImagePath();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    internal static IDisposable? LockInstall()
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(false, InstallMutexName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            // Without the lock the registration is left alone, and the open keeps its own error.
            Trace.TraceWarning($"Taking WinDivert's install lock failed: {ex.Message}");
            return null;
        }
        try
        {
            if (mutex.WaitOne(InstallLockLimit))
                return new HeldMutex(mutex);
        }
        catch (AbandonedMutexException)
        {
            // A program died holding it. The wait still took ownership.
            return new HeldMutex(mutex);
        }
        mutex.Dispose();
        return null;
    }

    private sealed class HeldMutex(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    internal static void Sleep(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.WaitHandle.WaitOne(delay);
        cancellationToken.ThrowIfCancellationRequested();
    }
}

/// <param name="RetryOpen">A dead registration was dealt with, so opening again can work.</param>
/// <param name="Reason">What was found and what the user can do.</param>
public sealed record MissingFileDiagnosis(bool RetryOpen, string Reason);
