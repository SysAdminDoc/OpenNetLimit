using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The one-window guard across elevation. Each test uses names of its own, so a copy of the app
/// running on this PC is never asked to show itself or exit.
/// </summary>
public sealed class SingleInstanceTests
{
    private readonly string _prefix = $@"Local\OpenNetLimit.Tests.{Guid.NewGuid():N}.";

    [Fact]
    public void ANormalLaunch_WhileAnElevatedCopyRuns_BringsThatOneUpAndExits()
    {
        using var shown = new ManualResetEventSlim();
        using var elevated = SingleInstance.TryAcquire(elevated: true, shown.Set, () => { }, _prefix);
        Assert.NotNull(elevated);

        using var normal = SingleInstance.TryAcquire(elevated: false, () => { }, () => { }, _prefix);

        Assert.Null(normal);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)), "The elevated copy was never asked to show its window.");
    }

    [Fact]
    public void ANormalLaunch_WithNoOtherCopy_Runs()
    {
        using var normal = SingleInstance.TryAcquire(elevated: false, () => { }, () => { }, _prefix);

        Assert.NotNull(normal);
    }

    [Fact]
    public void AnElevatedCopysActivateEvent_CanBeSetByTheUsersOwnProcesses_EvenAtLowIntegrity()
    {
        using var shown = new ManualResetEventSlim();
        using var elevated = SingleInstance.TryAcquire(elevated: true, shown.Set, () => { }, _prefix);
        var name = SingleInstance.ActivateEventName(elevated: true, _prefix);

        // The user's own account may set it and wait on it, which a normal launch needs since its
        // Administrators group is turned off.
        using (var readable = EventWaitHandleAcl.OpenExisting(name, EventWaitHandleRights.ReadPermissions))
        {
            var user = WindowsIdentity.GetCurrent().User!;
            var rules = readable.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
                .Cast<EventWaitHandleAccessRule>();
            Assert.Contains(rules, rule => rule.IdentityReference == user && rule.AccessControlType == AccessControlType.Allow
                && rule.EventWaitHandleRights.HasFlag(EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize));
        }

        // A process below the creator's integrity level can't write to an object unless its label lets it.
        var failure = AtLowIntegrity(() =>
        {
            Assert.True(EventWaitHandle.TryOpenExisting(name, out var signal));
            using (signal)
                signal.Set();
        });

        Assert.Null(failure);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)), "Setting the event from low integrity didn't reach the elevated copy.");
    }

    [Fact]
    public void AnElevatedCopyRunAsAnotherAdministrator_CanStillBeBroughtUpFromTheSignedInUsersLaunch()
    {
        using var elevated = SingleInstance.TryAcquire(elevated: true, () => { }, () => { }, _prefix);
        var name = SingleInstance.ActivateEventName(elevated: true, _prefix);

        // Someone without admin rights who ran it with an administrator's password gets a copy that
        // runs as that administrator in their own session. Their normal launch has to reach it.
        using var readable = EventWaitHandleAcl.OpenExisting(name, EventWaitHandleRights.ReadPermissions);
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var rules = readable.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<EventWaitHandleAccessRule>();
        Assert.Contains(rules, rule => rule.IdentityReference == interactive && rule.AccessControlType == AccessControlType.Allow
            && rule.EventWaitHandleRights.HasFlag(EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize));
    }

    /// <summary>
    /// Runs <paramref name="action"/> on a thread of its own as this user at low integrity, the
    /// level Windows gives sandboxed processes, and returns what it threw.
    /// </summary>
    private static Exception? AtLowIntegrity(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var token = LowIntegrityToken();
                if (!SetThreadToken(IntPtr.Zero, token.DangerousGetHandle()))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetThreadToken failed.");
                try
                {
                    action();
                }
                finally
                {
                    RevertToSelf();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();
        thread.Join();
        return failure;
    }

    private static Microsoft.Win32.SafeHandles.SafeAccessTokenHandle LowIntegrityToken()
    {
        const uint TokenDuplicate = 0x0002, TokenQuery = 0x0008, TokenImpersonate = 0x0004, TokenAdjustDefault = 0x0080;
        const int SecurityImpersonation = 2, TokenImpersonation = 2, TokenIntegrityLevel = 25;
        const uint SeGroupIntegrity = 0x20;

        if (!OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenQuery, out var process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken failed.");
        using (process)
        {
            if (!DuplicateTokenEx(process, TokenQuery | TokenImpersonate | TokenAdjustDefault, IntPtr.Zero,
                    SecurityImpersonation, TokenImpersonation, out var lowered))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed.");

            var low = new SecurityIdentifier("S-1-16-4096");
            var sid = new byte[low.BinaryLength];
            low.GetBinaryForm(sid, 0);
            var sidMemory = Marshal.AllocHGlobal(sid.Length);
            try
            {
                Marshal.Copy(sid, 0, sidMemory, sid.Length);
                var label = new TokenMandatoryLabel { Sid = sidMemory, Attributes = SeGroupIntegrity };
                if (!SetTokenInformation(lowered, TokenIntegrityLevel, ref label, Marshal.SizeOf<TokenMandatoryLabel>() + sid.Length))
                {
                    var error = Marshal.GetLastWin32Error();
                    lowered.Dispose();
                    throw new Win32Exception(error, "Lowering the token's integrity failed.");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(sidMemory);
            }
            return lowered;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenMandatoryLabel
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access,
        out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, uint access,
        IntPtr attributes, int impersonationLevel, int tokenType, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle duplicate);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int informationClass,
        ref TokenMandatoryLabel information, int length);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadToken(IntPtr thread, IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();
}
