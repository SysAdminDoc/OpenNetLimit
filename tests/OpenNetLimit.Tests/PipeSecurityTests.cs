using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Service.IPC;
using Xunit;

namespace OpenNetLimit.Tests;

public class PipeSecurityTests
{
    [Fact]
    public void ServiceWithoutElevation_CanOpenTheNextPipeInstance()
    {
        var name = $"OpenNetLimit-test-{Guid.NewGuid():N}";

        using var first = PipeServer.CreateSecurePipe(name, firstInstance: true);
        using var second = PipeServer.CreateSecurePipe(name, firstInstance: false);

        Assert.NotNull(second);
    }

    [Fact]
    public void ServerAccount_MayCreateInstances()
    {
        Assert.True(Allows(PipeServer.BuildPipeSecurity(TestAccount.User, elevated: false), TestAccount.User,
            PipeAccessRights.CreateNewInstance));
    }

    [Fact]
    public void ElevatedServer_KeepsItsPipeFromTheAccountsOtherPrograms()
    {
        // An administrator who runs the service from source also runs programs without elevation,
        // under the same account. Those could have answered on the service's own pipe.
        var security = PipeServer.BuildPipeSecurity(TestAccount.User, elevated: true);

        Assert.False(Allows(security, TestAccount.User, PipeAccessRights.CreateNewInstance));
        Assert.True(Allows(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.CreateNewInstance));
    }

    [Fact]
    public void ElevatedServer_OwnsItsPipeAsAnAdministrator_SoClientsTrustIt()
    {
        var owner = (SecurityIdentifier?)PipeServer.BuildPipeSecurity(TestAccount.User, elevated: true)
            .GetOwner(typeof(SecurityIdentifier));

        Assert.NotNull(owner);
        Assert.True(PipeServerCheck.IsServiceOwner(owner));
    }

    [Fact]
    public void OtherUsers_CanTalkButNotServe()
    {
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var security = PipeServer.BuildPipeSecurity();

        // ReadWrite holds ReadPermissions, which reading the pipe's owner takes.
        Assert.True(Allows(security, users, PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions));
        Assert.False(Allows(security, users, PipeAccessRights.CreateNewInstance));
    }

    private static bool Allows(PipeSecurity security, SecurityIdentifier who, PipeAccessRights rights) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                         rule.IdentityReference.Equals(who) &&
                         (rule.PipeAccessRights & rights) == rights);
}
