using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>What reading a process's token found.</summary>
public enum TokenCheck
{
    /// <summary>
    /// Not checked, the process is gone, or this service doesn't run as SYSTEM and so can't
    /// read tokens it doesn't own. Nothing is known either way.
    /// </summary>
    NotChecked,

    /// <summary>SYSTEM, LocalService, NetworkService, or a token carrying a service SID.</summary>
    SystemOrService,

    /// <summary>An ordinary user's token.</summary>
    User,

    /// <summary>
    /// Running as SYSTEM, the process or its token refused to open. Windows' own processes outside
    /// the protected (PPL) ones never refuse SYSTEM, so for those this means someone locked it.
    /// </summary>
    Unreadable
}

/// <summary>
/// Checks whether a running process executes under a Windows system or service security token
/// (SYSTEM, LocalService, NetworkService, or carrying the NT AUTHORITY\SERVICE / NT SERVICE\*
/// group SID). Prevents a regular user from launching System32\svchost.exe to spoof Windows
/// protection.
/// </summary>
internal static class ProcessToken
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int TokenGroupsClass = 2;
    private const uint SeGroupEnabled = 0x00000004;
    private const int ErrorInvalidParameter = 87;

    private static readonly Lazy<bool> RunningAsSystem = new(() =>
    {
        using var self = WindowsIdentity.GetCurrent();
        return self.IsSystem;
    });

    /// <summary>The cache the packet path, the monitor and the reconciler share.</summary>
    internal static TokenCheckCache Shared { get; } = new(Check, () => Environment.TickCount64);

    /// <summary>Cached by process ID, safe for the packet path. See <see cref="TokenCheckCache"/>.</summary>
    public static TokenCheck CheckCached(uint processId) => Shared.Get(processId);

    /// <summary>
    /// <see cref="CheckCached"/> as true (system or service), false (user) or null (anything
    /// else). <paramref name="identifiedAt"/> is ignored: entries go by process ID alone and are
    /// dropped when the process exits (<see cref="Forget"/>). Keyed by it, every flow of one
    /// svchost missed the cache and read the token again on every packet.
    /// </summary>
    public static bool? IsSystemOrServiceCached(uint processId, DateTime? identifiedAt = null) =>
        ToBool(Shared.Get(processId));

    /// <summary>Drops what's cached for a process that exited, before its ID goes to another.</summary>
    public static void Forget(uint processId) => Shared.Forget(processId);

    internal static void ClearCache() => Shared.Clear();

    internal static bool? ToBool(TokenCheck check) => check switch
    {
        TokenCheck.SystemOrService => true,
        TokenCheck.User => false,
        _ => null
    };

    internal static TokenCheck FromBool(bool? value) => value switch
    {
        true => TokenCheck.SystemOrService,
        false => TokenCheck.User,
        null => TokenCheck.NotChecked
    };

    /// <summary>
    /// Queries the live OS token of <paramref name="processId"/>.
    /// Returns <c>true</c> for SYSTEM/LocalService/NetworkService/service-SID tokens,
    /// <c>false</c> for ordinary user tokens, and <c>null</c> when the process or token cannot
    /// be opened (e.g. PPL processes such as lsass/csrss or an already-exited PID).
    /// </summary>
    public static bool? IsSystemOrService(uint processId) => ToBool(Check(processId));

    /// <summary>Reads the live OS token of <paramref name="processId"/>. Not cached.</summary>
    public static TokenCheck Check(uint processId)
    {
        if (processId is 0 or 4)
            return TokenCheck.SystemOrService;

        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
        {
            // Gone already, or refused. Only SYSTEM can tell a refusal means anything.
            int error = Marshal.GetLastWin32Error();
            return error != ErrorInvalidParameter && RunningAsSystem.Value ? TokenCheck.Unreadable : TokenCheck.NotChecked;
        }

        if (!OpenProcessToken(process, TokenQuery, out var token) || token.IsInvalid)
        {
            token.Dispose();
            return RunningAsSystem.Value ? TokenCheck.Unreadable : TokenCheck.NotChecked;
        }

        using (token)
        {
            var userSid = ReadTokenUserSid(token);
            if (userSid is null)
                return RunningAsSystem.Value ? TokenCheck.Unreadable : TokenCheck.NotChecked;

            if (IsWellKnownSystemAccount(userSid))
                return TokenCheck.SystemOrService;

            var groups = ReadEnabledGroupSids(token);
            return IsSystemOrServiceSid(userSid, groups) ? TokenCheck.SystemOrService : TokenCheck.User;
        }
    }

    /// <summary>
    /// Pure SID evaluation helper: returns true if the user SID is SYSTEM/LocalService/NetworkService
    /// or if any enabled group SID is NT AUTHORITY\SERVICE (S-1-5-6) or an NT SERVICE\* SID (S-1-5-80-*).
    /// </summary>
    internal static bool IsSystemOrServiceSid(SecurityIdentifier userSid, IEnumerable<SecurityIdentifier>? enabledGroupSids = null)
    {
        if (IsWellKnownSystemAccount(userSid))
            return true;

        if (enabledGroupSids is null)
            return false;

        foreach (var group in enabledGroupSids)
        {
            if (group.IsWellKnown(WellKnownSidType.ServiceSid)
                || group.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWellKnownSystemAccount(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || sid.IsWellKnown(WellKnownSidType.LocalServiceSid)
        || sid.IsWellKnown(WellKnownSidType.NetworkServiceSid);

    private static SecurityIdentifier? ReadTokenUserSid(SafeAccessTokenHandle token)
    {
        GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out uint needed);
        if (needed == 0 || needed > 65_536)
            return null;

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, TokenUserClass, buffer, needed, out _))
                return null;

            IntPtr sidPtr = Marshal.ReadIntPtr(buffer);
            return sidPtr == IntPtr.Zero ? null : new SecurityIdentifier(sidPtr);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<SecurityIdentifier> ReadEnabledGroupSids(SafeAccessTokenHandle token)
    {
        var result = new List<SecurityIdentifier>();
        GetTokenInformation(token, TokenGroupsClass, IntPtr.Zero, 0, out uint needed);
        if (needed == 0 || needed > 262_144)
            return result;

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, TokenGroupsClass, buffer, needed, out _))
                return result;

            int groupCount = Marshal.ReadInt32(buffer);
            // TOKEN_GROUPS starts with DWORD GroupCount followed by pointer-aligned SID_AND_ATTRIBUTES[]
            IntPtr entryPtr = buffer + IntPtr.Size;
            int stride = Marshal.SizeOf<SidAndAttributes>();
            for (int i = 0; i < groupCount; i++)
            {
                var entry = Marshal.PtrToStructure<SidAndAttributes>(entryPtr + i * stride);
                if (entry.Sid != IntPtr.Zero && (entry.Attributes & SeGroupEnabled) != 0)
                    result.Add(new SecurityIdentifier(entry.Sid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle processHandle, uint desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);
}

/// <summary>
/// Token checks by process ID. An entry goes when its process exits (<see cref="Forget"/>) and
/// after a minute in any case, so an ID Windows hands to another process is read afresh.
/// </summary>
internal sealed class TokenCheckCache
{
    internal const int MaxEntries = 1024;
    internal const long TtlMs = 60_000;

    private readonly Func<uint, TokenCheck> _read;
    private readonly Func<long> _tickMs;
    private readonly ConcurrentDictionary<uint, Entry> _entries = new();

    /// <summary>Bumped by every forget, so a read that started before one isn't stored after it.</summary>
    private long _forgets;

    private readonly record struct Entry(TokenCheck Result, long CachedAtMs);

    internal TokenCheckCache(Func<uint, TokenCheck> read, Func<long> tickMs)
    {
        _read = read;
        _tickMs = tickMs;
    }

    internal int Count => _entries.Count;

    public TokenCheck Get(uint processId)
    {
        if (processId is 0 or 4)
            return TokenCheck.SystemOrService;

        long now = _tickMs();
        if (_entries.TryGetValue(processId, out var entry) && now - entry.CachedAtMs < TtlMs)
            return entry.Result;

        long forgets = Interlocked.Read(ref _forgets);
        var result = _read(processId);
        if (Interlocked.Read(ref _forgets) == forgets)
        {
            if (_entries.Count >= MaxEntries)
                _entries.Clear();
            _entries[processId] = new Entry(result, now);
        }
        return result;
    }

    public void Forget(uint processId)
    {
        Interlocked.Increment(ref _forgets);
        _entries.TryRemove(processId, out _);
    }

    public void Clear() => _entries.Clear();
}
