using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// One OpenNetLimit window per elevation. A second launch at the same elevation brings the first
/// one's window up and exits. A launch as administrator takes over from a window that isn't, since
/// only an administrator's can make changes: it asks that one to exit and waits for it.
/// Windows won't let a process that isn't elevated open an elevated one's mutex or event, so each
/// elevation has names of its own, and one that isn't elevated never sees an elevated one's.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private const string Prefix = @"Local\OpenNetLimit.UI.";

    /// <summary>ASFW_ANY: any process may bring its window to the front.</summary>
    private const uint AnyProcess = uint.MaxValue;

    /// <summary>How long an administrator's launch waits for the other window to close.</summary>
    internal static readonly TimeSpan TakeOverWait = TimeSpan.FromSeconds(5);

    private readonly Mutex _mutex;
    private readonly List<WaitHandle> _handles = [];
    private readonly List<RegisteredWaitHandle> _waits = [];

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    internal static string MutexName(bool elevated) => Prefix + "SingleInstance." + Level(elevated);

    internal static string ActivateEventName(bool elevated) => Prefix + "Activate." + Level(elevated);

    /// <summary>Set by an administrator's launch to close the window that isn't elevated.</summary>
    internal static string ExitEventName => Prefix + "Exit." + Level(elevated: false);

    private static string Level(bool elevated) => elevated ? "Admin" : "User";

    /// <summary>
    /// Holds the single-instance mutex for this elevation, or returns null after asking the
    /// instance already holding it to show its window. <paramref name="activate"/> and
    /// <paramref name="exit"/> run on a thread-pool thread when another launch asks for them.
    /// </summary>
    public static SingleInstance? TryAcquire(bool elevated, Action activate, Action exit)
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName(elevated), out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            Signal(ActivateEventName(elevated));
            return null;
        }

        if (elevated)
            TakeOverFromUnelevated();

        var instance = new SingleInstance(mutex);
        instance.Listen(new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName(elevated)), activate);
        if (!elevated)
            instance.Listen(new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName), exit);
        return instance;
    }

    private void Listen(EventWaitHandle handle, Action callback)
    {
        _handles.Add(handle);
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => callback(), null, Timeout.Infinite,
            executeOnlyOnce: false));
    }

    /// <summary>Sets the named event, letting its owner bring a window to the front.</summary>
    private static void Signal(string eventName)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(eventName, out var signal))
                return; // Starting up or shutting down; nothing to bring up.
            using (signal)
            {
                AllowSetForegroundWindow(AnyProcess);
                signal.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Trace.TraceWarning($"Couldn't bring up the running OpenNetLimit window: {ex.Message}");
        }
    }

    /// <summary>
    /// Asks a window that isn't elevated to exit, then waits for it to let go of its mutex so the
    /// two never run side by side.
    /// </summary>
    private static void TakeOverFromUnelevated()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ExitEventName, out var exit))
                return;
            using (exit)
                exit.Set();

            if (!Mutex.TryOpenExisting(MutexName(elevated: false), out var other))
                return;
            using (other)
            {
                try
                {
                    if (other.WaitOne(TakeOverWait))
                        other.ReleaseMutex();
                    else
                        Trace.TraceWarning("The OpenNetLimit window that isn't elevated didn't close in time.");
                }
                catch (AbandonedMutexException)
                {
                    // It ended without letting go, which still means it's gone. The wait owns it now.
                    other.ReleaseMutex();
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Trace.TraceWarning($"Couldn't take over from the running OpenNetLimit window: {ex.Message}");
        }
    }

    public void Dispose()
    {
        foreach (var wait in _waits)
            wait.Unregister(null);
        _waits.Clear();
        foreach (var handle in _handles)
            handle.Dispose();
        _handles.Clear();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not held by this thread: Windows lets go of it when the process ends.
        }
        _mutex.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
