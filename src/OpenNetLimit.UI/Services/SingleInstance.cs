using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// One OpenNetLimit window per user. A second launch at the same elevation brings the first
/// one's window up and exits. A launch as administrator takes over from a window that isn't, since
/// only an administrator's can make changes: it asks that one to exit and waits for it. A normal
/// launch while an administrator's window runs brings that one up and exits too.
/// Windows won't let a process that isn't elevated open what an elevated one makes, so each
/// elevation has names of its own, and the elevated copy makes its activate event with a security
/// descriptor that lets the signed-in user's processes set it, whatever their integrity level, even
/// when the copy was elevated with another administrator's account.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    /// <summary>Where the app's names start. Tests pass their own so a running copy isn't disturbed.</summary>
    internal const string DefaultPrefix = @"Local\OpenNetLimit.UI.";

    /// <summary>ASFW_ANY: any process may bring its window to the front.</summary>
    private const uint AnyProcess = uint.MaxValue;

    /// <summary>SDDL_REVISION_1, the only revision there is.</summary>
    private const uint SddlRevision = 1;

    /// <summary>How long an administrator's launch waits for the other window to close.</summary>
    internal static readonly TimeSpan TakeOverWait = TimeSpan.FromSeconds(5);

    private readonly Mutex _mutex;
    private readonly List<WaitHandle> _handles = [];
    private readonly List<RegisteredWaitHandle> _waits = [];

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    internal static string MutexName(bool elevated, string prefix = DefaultPrefix) =>
        prefix + "SingleInstance." + Level(elevated);

    internal static string ActivateEventName(bool elevated, string prefix = DefaultPrefix) =>
        prefix + "Activate." + Level(elevated);

    /// <summary>Set by an administrator's launch to close the window that isn't elevated.</summary>
    internal static string ExitEventName(string prefix = DefaultPrefix) => prefix + "Exit." + Level(elevated: false);

    private static string Level(bool elevated) => elevated ? "Admin" : "User";

    /// <summary>
    /// Holds the single-instance mutex for this elevation, or returns null after asking the
    /// instance already running to show its window. <paramref name="activate"/> and
    /// <paramref name="exit"/> run on a thread-pool thread when another launch asks for them.
    /// </summary>
    public static SingleInstance? TryAcquire(bool elevated, Action activate, Action exit, string prefix = DefaultPrefix)
    {
        // An administrator's window can do everything this one could, so a normal launch hands over to it.
        if (!elevated && Signal(ActivateEventName(elevated: true, prefix)))
            return null;

        var mutex = new Mutex(initiallyOwned: true, MutexName(elevated, prefix), out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            Signal(ActivateEventName(elevated, prefix));
            return null;
        }

        var instance = new SingleInstance(mutex);
        if (elevated)
        {
            // Made before the takeover, so a normal launch from here on finds it rather than starting.
            instance.Listen(CreateSharedEvent(ActivateEventName(elevated: true, prefix)), activate);
            TakeOverFromUnelevated(prefix);
        }
        else
        {
            instance.Listen(new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName(elevated: false, prefix)), activate);
            instance.Listen(new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName(prefix)), exit);
        }
        return instance;
    }

    private void Listen(WaitHandle handle, Action callback)
    {
        _handles.Add(handle);
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => callback(), null, Timeout.Infinite,
            executeOnlyOnce: false));
    }

    /// <summary>Sets the named event, letting its owner bring a window to the front. Returns whether it was set.</summary>
    private static bool Signal(string eventName)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(eventName, out var signal))
                return false; // Starting up or shutting down; nothing to bring up.
            using (signal)
            {
                AllowSetForegroundWindow(AnyProcess);
                return signal.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Trace.TraceWarning($"Couldn't bring up the running OpenNetLimit window: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The elevated copy's activate event. By default an elevated process's objects are open to
    /// administrators alone and labeled high integrity, so a normal launch couldn't set it. This
    /// one lets the same user, and anyone signed in at the console, set it and wait on it: a copy
    /// elevated with another administrator's password runs as that administrator, and the signed-in
    /// user's normal launch has to reach it too. Its name is local to the session, so no other
    /// session can. The low label lets that through from any integrity level. If Windows won't make
    /// it that way, it's made the old way: a normal launch then starts its own window, as it did before.
    /// </summary>
    private static WaitHandle CreateSharedEvent(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        if (user is not null && ConvertStringSecurityDescriptorToSecurityDescriptorW(
                $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x100002;;;{user.Value})(A;;0x100002;;;IU)S:(ML;;NW;;;LW)",
                SddlRevision, out var descriptor, IntPtr.Zero))
        {
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = descriptor
                };
                var handle = CreateEventW(ref attributes, manualReset: false, initialState: false, name);
                if (!handle.IsInvalid)
                    return new NamedEvent(handle);
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                Trace.TraceWarning($"Couldn't make the window's activate event for normal launches: {new Win32Exception(error).Message}");
            }
            finally
            {
                LocalFree(descriptor);
            }
        }
        else
        {
            Trace.TraceWarning($"Couldn't build the activate event's security descriptor: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }
        return new EventWaitHandle(false, EventResetMode.AutoReset, name);
    }

    /// <summary>
    /// Asks a window that isn't elevated to exit, then waits for it to let go of its mutex so the
    /// two never run side by side.
    /// </summary>
    private static void TakeOverFromUnelevated(string prefix)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ExitEventName(prefix), out var exit))
                return;
            using (exit)
                exit.Set();

            if (!Mutex.TryOpenExisting(MutexName(elevated: false, prefix), out var other))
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

    /// <summary>An event made through CreateEventW, so it can carry a security descriptor of its own.</summary>
    private sealed class NamedEvent : WaitHandle
    {
        public NamedEvent(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor,
        uint stringSdRevision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateEventW(ref SecurityAttributes eventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, string name);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
