using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenNetLimit.Tests;

/// <summary>
/// A new folder for tests that check who can read or change a folder and every folder above it.
/// %TEMP% won't do on a PC where a sandbox tool gave its own users' group the right to change it,
/// and the same tool can give that group reading across the whole profile. So these go in
/// %LOCALAPPDATA%, which only the user, administrators and the system can change, and each one
/// gets its own rights for just those three, the way a profile folder normally has them.
/// </summary>
internal static class PrivateTestFolder
{
    public static string Create(string prefix)
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenNetLimit.Tests");
        var folder = Directory.CreateDirectory(Path.Combine(parent, prefix + Guid.NewGuid().ToString("N")));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in new[]
                 {
                     WindowsIdentity.GetCurrent().User!,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        folder.SetAccessControl(security);
        return folder.FullName;
    }
}
