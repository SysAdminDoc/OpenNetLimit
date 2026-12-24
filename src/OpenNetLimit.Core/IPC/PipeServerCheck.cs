using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Core.IPC;

/// <summary>
/// The pipe with the service's name belongs to some other program, so the client sent it nothing.
/// The message says which program and what to do about it.
/// </summary>
public sealed class NotTheServiceException(string? programName, uint? processId) : Exception(Explain(programName, processId))
{
    /// <summary>The program holding the pipe, or null when Windows won't say.</summary>
    public string? ProgramName { get; } = programName;

    public uint? ProcessId { get; } = processId;

    private static string Explain(string? programName, uint? processId)
    {
        var who = programName is null ? "Another program" : $"Another program, {programName} (process {processId}),";
        return $"{who} is using the OpenNetLimit service's pipe name, so nothing was sent to it. Close it, and if the "
            + "service is stopped, start it from an administrator PowerShell with: Start-Service OpenNetLimit. "
            + "A service run from source has to run as administrator.";
    }
}

/// <summary>
/// Whether the pipe a client just connected to is the service's. While the service is stopped any
/// program can create a pipe with its name, and a client that doesn't look sends that program
/// everything meant for the service, a new API key included.
/// <para>
/// The answer is the owner of the pipe, read from the handle the client already holds. Windows lets
/// a program name only itself as the owner of what it creates: its own account, or a group its token
/// may own things for, which Administrators is in an elevated token alone. Any other owner takes the
/// restore privilege, which standard users don't have. The process id Windows gives for the server
/// only goes in the message. It stays the creator's after that process has exited and the id belongs
/// to another one, and a standard user can't open the service's process to see who it runs as.
/// </para>
/// </summary>
public static class PipeServerCheck
{
    /// <summary>
    /// Throws <see cref="NotTheServiceException"/> unless the pipe belongs to the service. Call it
    /// right after connecting: even a <see cref="StreamWriter"/> made on the pipe can send bytes.
    /// </summary>
    /// <param name="trusts">Which owners count as the service, <see cref="IsServiceOwner"/> when null. Tests pass their own.</param>
    public static void RequireTheService(NamedPipeClientStream pipe, Func<SecurityIdentifier, bool>? trusts = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The OpenNetLimit service runs on Windows only.");

        if (OwnerOf(pipe) is { } owner && (trusts ?? IsServiceOwner)(owner))
            return;
        var (name, processId) = ServerProgram(pipe);
        throw new NotTheServiceException(name, processId);
    }

    /// <summary>
    /// LocalSystem, which the installed service runs as, or Administrators, which Windows makes the
    /// owner of most things LocalSystem or an elevated administrator creates.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsServiceOwner(SecurityIdentifier owner) =>
        owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    [SupportedOSPlatform("windows")]
    internal static SecurityIdentifier? OwnerOf(PipeStream pipe) =>
        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

    private static (string? Name, uint? ProcessId) ServerProgram(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
            return (null, null);
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return (process.ProcessName, processId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // It has exited since.
            return (null, null);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
