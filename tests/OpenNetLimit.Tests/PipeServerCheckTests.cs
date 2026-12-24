using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenNetLimit.Core.IPC;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The app and onl send nothing to a pipe with the service's name that isn't the service's.</summary>
public sealed class PipeServerCheckTests
{
    [Theory]
    [InlineData("S-1-5-18", true)] // LocalSystem
    [InlineData("S-1-5-32-544", true)] // Administrators
    [InlineData("S-1-5-32-545", false)] // Users
    [InlineData("S-1-5-32-551", false)] // Backup Operators
    [InlineData("S-1-5-19", false)] // Local Service
    [InlineData("S-1-5-20", false)] // Network Service
    [InlineData("S-1-1-0", false)] // Everyone
    [InlineData("S-1-5-21-1-2-3-500", false)] // the Administrator account, which can run without elevation
    [InlineData("S-1-5-21-1-2-3-1001", false)] // someone's account
    public void OnlyTheSystemAndAdministrators_CountAsTheService(string owner, bool trusted)
    {
        Assert.Equal(trusted, PipeServerCheck.IsServiceOwner(new SecurityIdentifier(owner)));
    }

    // What the check rests on: Windows won't let a program without elevation make a pipe the check
    // trusts, or give a pipe it made to someone the check trusts.
    [Theory]
    [InlineData(WellKnownSidType.LocalSystemSid)]
    [InlineData(WellKnownSidType.BuiltinAdministratorsSid)]
    public void AProgramWithoutElevation_CantMakeAPipeThatPasses(WellKnownSidType owner)
    {
        Assert.SkipWhen(TestAccount.IsElevated, "Only a program without elevation is refused.");
        var trusted = new SecurityIdentifier(owner, null);
        var claim = new PipeSecurity();
        claim.SetOwner(trusted);

        var refused = Assert.Throws<IOException>(() => NamedPipeServerStreamAcl.Create($"OpenNetLimit-test-{Guid.NewGuid():N}",
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, claim).Dispose());
        const int ErrorInvalidOwner = 1307;
        Assert.Equal(ErrorInvalidOwner, refused.HResult & 0xFFFF);

        using var own = new PipeSquatter();
        var security = own.Pipe.GetAccessControl();
        security.SetOwner(trusted);
        Assert.Throws<InvalidOperationException>(() => own.Pipe.SetAccessControl(security));
        Assert.Equal(TestAccount.User, PipeServerCheck.OwnerOf(own.Pipe));
    }
}

/// <summary>Who the tests run as.</summary>
internal static class TestAccount
{
    public static SecurityIdentifier User { get; }

    public static bool IsElevated { get; }

    static TestAccount()
    {
        using var self = WindowsIdentity.GetCurrent();
        User = self.User!;
        IsElevated = new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Takes a pipe the tests made for the service's, so a test can stand in for the service.</summary>
    public static bool Trusts(SecurityIdentifier owner) => owner == User || PipeServerCheck.IsServiceOwner(owner);
}

/// <summary>
/// A program that took a pipe's name before the service did, and keeps what it's sent. It owns the
/// pipe under the account's own name, as any program without elevation would, elevated tests included.
/// </summary>
internal sealed class PipeSquatter : IDisposable
{
    public string Name { get; } = $"OpenNetLimit-test-{Guid.NewGuid():N}";

    public NamedPipeServerStream Pipe { get; }

    /// <summary>Everything the first client sent before it hung up.</summary>
    public Task<byte[]> Received { get; }

    public PipeSquatter(int maxInstances = 1)
    {
        var security = new PipeSecurity();
        security.SetOwner(TestAccount.User);
        security.AddAccessRule(new PipeAccessRule(TestAccount.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        Pipe = NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, security);
        Received = Task.Run(async () =>
        {
            using var received = new MemoryStream();
            try
            {
                await Pipe.WaitForConnectionAsync();
                await Pipe.CopyToAsync(received);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The client hung up, or the test let the name go.
            }
            return received.ToArray();
        });
    }

    public void Dispose() => Pipe.Dispose();
}
