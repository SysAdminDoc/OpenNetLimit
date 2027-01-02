using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenNetLimit.Core;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Hears of every process that starts from <c>Microsoft-Windows-Kernel-Process</c>, however soon it
/// exits again. Windows hands the events over up to a second after they happen. When the session
/// can't open, nothing comes and what goes by it carries on without. The caller takes care that
/// only one thread starts and stops it at a time.
/// </summary>
/// <param name="onStart">Gets each process with its program's full path, on the session's own thread.</param>
internal sealed class EtwProcessWatcher(Func<IEtwSession> sessionFactory, Action<RunningProcess, string> onStart)
{
    internal const ushort EventIdProcessStart = 1;
    private const ulong ProcessKeyword = 0x10;

    internal static readonly EtwProvider KernelProcess = new("OpenNetLimit-ProcessStarts",
        new Guid("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716"), ProcessKeyword, EventIdProcessStart);

    private IEtwSession? _session;

    /// <summary>Starts listening. Never throws on ETW session limits or access denials.</summary>
    public void Start()
    {
        if (_session is not null)
            return;
        IEtwSession? session = null;
        string reason;
        try
        {
            session = sessionFactory();
            var result = session.Start((eventId, version, _, userData) => HandleEvent(eventId, version, userData));
            if (result.Started)
            {
                _session = session;
                return;
            }
            reason = result.DegradedReason ?? new Win32Exception((int)result.ErrorCode).Message;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }
        session?.Dispose();
        Trace.TraceWarning($"Can't hear of programs as they start ({reason}), so one that starts another and exits at once can be missed.");
    }

    public void Stop()
    {
        if (_session is not { } session)
            return;
        _session = null;
        try
        {
            session.Dispose();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Stopping the ETW session for started programs failed: {ex.Message}");
        }
    }

    private void HandleEvent(ushort eventId, byte version, ReadOnlySpan<byte> userData)
    {
        if (eventId == EventIdProcessStart && TryParseStart(version, userData, out var process, out var devicePath))
            onStart(process, ProcessImage.DrivePath(devicePath));
    }

    /// <summary>
    /// Reads a process start event. Version 1 put flags before the program's path, and version 3 put
    /// sequence numbers and the token's integrity level in too. What later ones added is after it.
    /// </summary>
    internal static bool TryParseStart(byte version, ReadOnlySpan<byte> data, out RunningProcess process, out string devicePath)
    {
        process = default;
        devicePath = string.Empty;
        var (startedAt, parentAt, pathAt) = version switch { 0 => (4, 12, 20), < 3 => (4, 12, 24), _ => (12, 20, 48) };
        if (data.Length < pathAt + 2)
            return false;
        // The integrity level is a SID: eight bytes, then four for each part its second byte counts.
        if (version >= 3 && (pathAt += 8 + 4 * data[pathAt + 1]) > data.Length)
            return false;

        var path = MemoryMarshal.Cast<byte, char>(data[pathAt..]);
        int end = path.IndexOf('\0');
        if (end < 2 || path[0] != '\\')
            return false;
        devicePath = path[..end].ToString();
        process = new RunningProcess(BinaryPrimitives.ReadUInt32LittleEndian(data),
            BinaryPrimitives.ReadUInt32LittleEndian(data[parentAt..]), BinaryPrimitives.ReadInt64LittleEndian(data[startedAt..]),
            ProcessNames.Normalize(Path.GetFileName(devicePath))!);
        return true;
    }
}
