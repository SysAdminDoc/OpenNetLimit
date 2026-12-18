using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// A process held open so Windows can't hand its ID to another one, which can say whether it has exited.
/// </summary>
internal interface IHeldProcess : IDisposable
{
    bool HasExited { get; }

    /// <summary>
    /// From when the ID may be another process's, when the one asked for is gone and wasn't held:
    /// no process had the ID then, or the one that has it now started then. A name read for the
    /// ID before that time was the old process's.
    /// </summary>
    DateTime? IdFreeSince => null;

    /// <summary>
    /// <see cref="IdFreeSince"/> by <see cref="Environment.TickCount64"/>, when it's known. Setting
    /// the clock doesn't move the tick count, so names that have one are told old from new by it.
    /// </summary>
    long? IdFreeSinceTickMs => null;

    /// <summary>When the process held started, if it's held and that could be read.</summary>
    DateTime? StartedUtc => null;

    /// <summary>
    /// <see cref="StartedUtc"/> by <see cref="Environment.TickCount64"/>, counted back from when it
    /// was held, so a cutoff made from the start can go by the tick count too.
    /// </summary>
    long? StartedTickMs => null;
}

/// <summary>
/// Holds a process seen at <paramref name="firstSeenUtc"/>, and at <paramref name="firstSeenTickMs"/>
/// by <see cref="Environment.TickCount64"/> when that's known. One that has exited, with
/// <see cref="IHeldProcess.IdFreeSince"/>, when no process has the ID or the one that has it
/// started later. <see cref="HeldProcess.Unheld"/> when it can't be held, so it's taken to be
/// running. Null is taken as exited, with nothing known about the ID since.
/// </summary>
internal delegate IHeldProcess? HoldProcess(uint processId, DateTime firstSeenUtc, long? firstSeenTickMs);

internal sealed class HeldProcess : IHeldProcess
{
    /// <summary>A process that couldn't be held. It never reads as exited.</summary>
    public static readonly IHeldProcess Unheld = new NotHeld();

    private const uint Synchronize = 0x00100000;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInvalidParameter = 87;

    /// <summary>
    /// Windows stamps a process's start with the time as of the clock's last tick, up to 15.6 ms
    /// before it really started. A name read in that gap would look newer than the process.
    /// </summary>
    internal static readonly TimeSpan StartStampLag = TimeSpan.FromMilliseconds(16);

    /// <summary>
    /// How far a name's time can be past the clock, or the clock step back, before it's taken for
    /// the clock being set. A process's start is read up to <see cref="StartStampLag"/> late, and
    /// Windows Time steps the clock once it's more than about a second off, which after a sleep
    /// can be a few seconds either way.
    /// </summary>
    internal static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(5);

    private readonly ProcessWait _process;

    private HeldProcess(SafeWaitHandle handle, DateTime? startedUtc, long? startedTickMs)
    {
        _process = new ProcessWait(handle);
        StartedUtc = startedUtc;
        StartedTickMs = startedTickMs;
    }

    public bool HasExited => _process.WaitOne(0);

    public DateTime? StartedUtc { get; }

    public long? StartedTickMs { get; }

    public void Dispose() => _process.Dispose();

    public static IHeldProcess? Hold(uint processId, DateTime firstSeenUtc, long? firstSeenTickMs = null)
    {
        // The idle process and the kernel never exit, and Windows won't open the idle one.
        if (processId is 0 or 4)
            return Unheld;
        // Anything named for the ID before this was named for this process or an earlier one.
        var lookedAt = DateTime.UtcNow;
        long lookedAtMs = Environment.TickCount64;
        var handle = OpenProcess(Synchronize | ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return error == ErrorInvalidParameter ? new Gone(lookedAt, lookedAtMs) : Unheld;
        }
        DateTime? startedUtc = null;
        long? startedTickMs = null;
        if (GetProcessTimes(handle, out long created, out _, out _, out _))
        {
            var started = DateTime.FromFileTimeUtc(created);
            long nowMs = Environment.TickCount64;
            var now = DateTime.UtcNow;
            startedTickMs = TickCountAt(started, now, nowMs);
            if (StartedSince(started, startedTickMs, firstSeenUtc, firstSeenTickMs, now))
            {
                handle.Dispose();
                // The start by the tick count, counted back from now. Right unless the clock was
                // set between the new process starting and now.
                var freeSince = started + StartStampLag;
                return new Gone(freeSince, nowMs - (long)(now - freeSince).TotalMilliseconds);
            }
            startedUtc = started;
        }
        return new HeldProcess(handle, startedUtc, startedTickMs);
    }

    /// <summary>
    /// A process's start at <paramref name="startedUtc"/> by the tick count, counted back from
    /// <paramref name="nowUtc"/>, which is <paramref name="nowMs"/>. Right unless the clock was set
    /// between the start and now. Null when the clock reads before the start: it was set back since
    /// by more than the process has run (time sync putting right a clock that was hours fast at
    /// boot, say), and counted back the start would land after now, so every name read since it
    /// started would look older than it.
    /// </summary>
    internal static long? TickCountAt(DateTime startedUtc, DateTime nowUtc, long nowMs) =>
        startedUtc > nowUtc ? null : nowMs - (long)(nowUtc - startedUtc).TotalMilliseconds;

    /// <summary>
    /// A process held for the ID that turned out to have started at <paramref name="startedUtc"/>,
    /// after a name read for the ID: the one named exited, and the ID went to this one. It reads
    /// as exited, freed from the start by the clock, and by the tick count when the hold read
    /// that, and lets the hold go with it.
    /// </summary>
    internal static IHeldProcess StartedAfterAName(IHeldProcess held, DateTime startedUtc) =>
        new Gone(startedUtc + StartStampLag, held.StartedTickMs + (long)StartStampLag.TotalMilliseconds, held);

    /// <summary>
    /// When the process that has the ID started, as a FILETIME. Null when it can't be opened or
    /// nothing has the ID. The idle process and the kernel never change, so theirs is zero.
    /// </summary>
    internal static long? StartedAt(uint processId)
    {
        if (processId is 0 or 4)
            return 0;
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
            return null;
        return GetProcessTimes(handle, out long created, out _, out _, out _) ? created : null;
    }

    /// <summary>
    /// Whether a process created at <paramref name="createdUtc"/> started after <paramref name="sinceUtc"/>,
    /// so it can't be the one seen then and the ID went to another process. One created after
    /// <paramref name="nowUtc"/> means the clock was set back since, which says nothing either way.
    /// </summary>
    internal static bool StartedSince(DateTime createdUtc, DateTime sinceUtc, DateTime nowUtc) =>
        createdUtc > sinceUtc && createdUtc <= nowUtc;

    /// <summary>
    /// <see cref="StartedSince(DateTime, DateTime, DateTime)"/>, by the tick count when the start
    /// and the time since both have one. Setting the clock in between doesn't move it, so it can't
    /// pass off a new process as the one seen, or an old one as new.
    /// </summary>
    internal static bool StartedSince(DateTime createdUtc, long? createdTickMs, DateTime sinceUtc, long? sinceTickMs,
        DateTime nowUtc) =>
        createdTickMs is { } createdMs && sinceTickMs is { } sinceMs
            ? createdMs > sinceMs
            : StartedSince(createdUtc, sinceUtc, nowUtc);

    private sealed class ProcessWait : WaitHandle
    {
        public ProcessWait(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private sealed class NotHeld : IHeldProcess
    {
        public bool HasExited => false;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A process that exited, whose ID may be another one's from <see cref="IdFreeSince"/> on. A
    /// hold on the process that has the ID now is let go with it.
    /// </summary>
    private sealed class Gone(DateTime idFreeSince, long? idFreeSinceTickMs, IHeldProcess? held = null) : IHeldProcess
    {
        public bool HasExited => true;

        public DateTime? IdFreeSince => idFreeSince;

        public long? IdFreeSinceTickMs => idFreeSinceTickMs;

        public void Dispose() => held?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeWaitHandle process, out long creationTime, out long exitTime,
        out long kernelTime, out long userTime);
}
