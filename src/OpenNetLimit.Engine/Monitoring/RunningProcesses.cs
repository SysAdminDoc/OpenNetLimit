using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using OpenNetLimit.Core;

namespace OpenNetLimit.Engine.Monitoring;

/// <param name="ParentId">
/// The ID of the process that started it, as it was then. That one may have exited, and its ID may
/// have gone to another process since.
/// </param>
/// <param name="StartedAt">When it started, as a file time.</param>
/// <param name="Name">Its file's name, without ".exe".</param>
internal readonly record struct RunningProcess(uint ProcessId, uint ParentId, long StartedAt, string Name);

/// <summary>Lists every program running on the PC with the one that started it, in one call to the kernel.</summary>
internal static class RunningProcesses
{
    private const int SystemProcessInformationClass = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    /// <exception cref="Win32Exception">The list can't be read.</exception>
    public static unsafe IReadOnlyList<RunningProcess> Read()
    {
        int size = 1 << 20;
        while (true)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                fixed (byte* start = buffer)
                {
                    int status = NtQuerySystemInformation(SystemProcessInformationClass, start, buffer.Length, out int needed);
                    if (status == StatusInfoLengthMismatch)
                    {
                        // Some room on top: processes start between the two calls.
                        size = Math.Max(needed, buffer.Length) + (64 << 10);
                        continue;
                    }
                    if (status != 0)
                        throw new Win32Exception(RtlNtStatusToDosError(status));
                    return Parse(start);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static unsafe List<RunningProcess> Parse(byte* entry)
    {
        var processes = new List<RunningProcess>(512);
        while (true)
        {
            var process = (SystemProcessInformation*)entry;
            var name = process->NameLength > 0 && process->Name is not null
                ? new string(process->Name, 0, process->NameLength / sizeof(char))
                : string.Empty;
            // One that has exited stays listed until its last thread is off the processor for good, up
            // to 70 ms later on a busy PC. Its handles are closed before anyone hears it exited, and
            // nothing that runs a program has none.
            if (process->HandleCount != 0)
                processes.Add(new RunningProcess((uint)process->ProcessId, (uint)process->ParentId, process->CreateTime,
                    ProcessNames.Normalize(name)!));
            if (process->NextEntryOffset == 0)
                return processes;
            entry += process->NextEntryOffset;
        }
    }

    /// <summary>The start of SYSTEM_PROCESS_INFORMATION. Each entry has its threads after it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SystemProcessInformation
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public ushort NameLength;
        public ushort NameMaximumLength;
        public char* Name;
        public int BasePriority;
        public nint ProcessId;
        public nint ParentId;
        public uint HandleCount;
    }

    [DllImport("ntdll.dll")]
    private static extern unsafe int NtQuerySystemInformation(int infoClass, void* info, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);
}
