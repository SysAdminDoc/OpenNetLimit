using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Service.Storage;

/// <summary>
/// Locks the data folder so that only SYSTEM and administrators can add or change files in it.
/// A folder made under ProgramData otherwise inherits the right for every user to create files,
/// and the service trusts what it finds there: rules, profiles, the stay-paused marker, a saved
/// API key. Everyone can still read it.
/// </summary>
internal sealed class DataFolderAccess
{
    private const string SetAsideSuffix = ".untrusted";

    private const FileSystemRights AnyWrite =
        FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes |
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private readonly string _folder;
    private readonly SecurityIdentifier _account;
    private readonly SecurityIdentifier _newOwner;
    private readonly Func<string, SecurityIdentifier?> _ownerOf;
    private readonly List<string> _warnings = [];

    /// <param name="folder">The data folder.</param>
    /// <param name="account">The account the service runs as.</param>
    /// <param name="newOwner">Who owns files taken over from another account.</param>
    /// <param name="ownerOf">Reads the owner of a file, folder or link. Tests stand in for other accounts here.</param>
    internal DataFolderAccess(string folder, SecurityIdentifier account, SecurityIdentifier newOwner,
        Func<string, SecurityIdentifier?>? ownerOf = null)
    {
        _folder = folder;
        _account = account;
        _newOwner = newOwner;
        _ownerOf = ownerOf ?? ReadOwner;
    }

    /// <summary>
    /// Creates or locks <paramref name="folder"/>. Returns what it had to set aside or couldn't
    /// do, for the log. Does nothing without administrator rights: a service started from an
    /// ordinary prompt can't change the folder, and doesn't filter traffic either.
    /// </summary>
    public static IReadOnlyList<string> Secure(string folder)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } account || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return [];
            return new DataFolderAccess(folder, account, Administrators).Run();
        }
        catch (Exception ex)
        {
            return [$"Couldn't lock {folder}: {ex.Message}"];
        }
    }

    /// <summary>Whether <paramref name="path"/> was written by the service or an administrator.</summary>
    public static bool HasTrustedOwner(string path)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return IsTrusted(ReadOwner(path), identity.User);
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    internal IReadOnlyList<string> Run()
    {
        // More than one try, because someone can put the folder back between two steps until it's locked.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!Exists(_folder))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_folder)!);
                new DirectoryInfo(_folder).Create(LockedSecurity());
            }

            var attributes = File.GetAttributes(_folder);
            var isPlainFolder = (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
            if (!isPlainFolder && !IsTrustedPath(_folder))
            {
                SetAside(_folder);
                continue;
            }
            if (IsLocked(_folder))
                return _warnings;
            if (LockTree(_folder, isTop: true))
                return _warnings;
            SetAside(_folder);
        }
        _warnings.Add($"Couldn't lock {_folder}, so any user of this PC can still add files to it.");
        return _warnings;
    }

    /// <summary>
    /// Locks one folder, deals with what other accounts left in it, then hands the locked rights
    /// down to everything inside. False when the folder's own rights can't be changed.
    /// </summary>
    private bool LockTree(string folder, bool isTop)
    {
        try
        {
            // The folder alone first, without passing anything down: passing rights down could
            // follow a link another user left inside.
            LockFolderOnly(folder);
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
        {
            return false;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToList())
        {
            try
            {
                LockEntry(entry, isTop);
            }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
            {
                _warnings.Add($"Couldn't lock {entry}: {ex.Message}");
            }
        }

        new DirectoryInfo(folder).SetAccessControl(LockedSecurity());
        return true;
    }

    private void LockEntry(string entry, bool isTop)
    {
        var attributes = File.GetAttributes(entry);
        var isFolder = (attributes & FileAttributes.Directory) != 0;
        var isTrusted = IsTrustedPath(entry);

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if (isTrusted)
                return;
            // Deleting a link leaves what it points at alone.
            if (isFolder)
                Directory.Delete(entry);
            else
                File.Delete(entry);
            _warnings.Add($"Removed {entry}: another account made this link in the data folder.");
            return;
        }

        if (!isTrusted && isTop && !IsPlacedByHand(entry, isFolder))
        {
            var moved = SetAside(entry);
            if (Directory.Exists(moved))
                LockTree(moved, isTop: false);
            else
                TakeOver(moved);
            return;
        }

        if (isFolder)
        {
            if (!LockTree(entry, isTop: false))
                SetAside(entry);
        }
        else if (!isTrusted)
        {
            TakeOver(entry);
        }
    }

    /// <summary>
    /// The files people are told to put in the folder themselves: the country database and the
    /// webhook manifests. The rest is only ever written by the service.
    /// </summary>
    private static bool IsPlacedByHand(string entry, bool isFolder) => isFolder
        ? Path.GetFileName(entry).Equals("plugins", StringComparison.OrdinalIgnoreCase)
        : Path.GetExtension(entry).Equals(".mmdb", StringComparison.OrdinalIgnoreCase);

    private string SetAside(string path)
    {
        var target = path + SetAsideSuffix;
        for (var number = 2; Exists(target); number++)
            target = path + SetAsideSuffix + number;
        // Moves a link itself, not what it points at.
        Directory.Move(path, target);
        _warnings.Add($"Renamed {path} to {Path.GetFileName(target)}: another account made it, and only the service writes it.");
        return target;
    }

    private void TakeOver(string file)
    {
        var security = new FileSecurity();
        security.SetOwner(_newOwner);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        new FileInfo(file).SetAccessControl(security);
    }

    private void LockFolderOnly(string folder)
    {
        const uint OwnerInformation = 1, DaclInformation = 4;
        var security = LockedSecurity();
        var information = DaclInformation;
        if (!IsTrustedPath(folder))
        {
            security.SetOwner(_newOwner);
            information |= OwnerInformation;
        }
        using var handle = OpenItself(folder, FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions |
            ((information & OwnerInformation) != 0 ? FileSystemRights.TakeOwnership : 0));
        if (!SetKernelObjectSecurity(handle, information, security.GetSecurityDescriptorBinaryForm()))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private DirectorySecurity LockedSecurity()
    {
        const InheritanceFlags Everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { LocalSystem, Administrators, _account }.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, Everything,
                PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, Everything,
            PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// Whether only trusted accounts can write here already. Then everything inside was put there
    /// by one of them, and rights an administrator narrowed further stay as they are.
    /// </summary>
    private bool IsLocked(string folder)
    {
        if (!IsTrustedPath(folder))
            return false;
        return !new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow
                && (rule.FileSystemRights & AnyWrite) != 0
                && !IsTrusted((SecurityIdentifier)rule.IdentityReference, _account));
    }

    private bool IsTrustedPath(string path)
    {
        try
        {
            return IsTrusted(_ownerOf(path), _account);
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
        {
            // The service can read the owner of anything it or an administrator made.
            return false;
        }
    }

    private static bool IsTrusted(SecurityIdentifier? sid, SecurityIdentifier? account) => sid is not null
        && (sid == LocalSystem || sid == Administrators || sid == TrustedInstaller || sid == account);

    /// <summary>True for a link whose target is gone as well, which Directory.Exists calls missing.</summary>
    private static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static SecurityIdentifier? ReadOwner(string path)
    {
        using var handle = OpenItself(path, FileSystemRights.ReadPermissions);
        return new OwnerReader(handle).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
    }

    /// <summary>Opens a file or folder, or a link itself rather than what it points at.</summary>
    private static SafeFileHandle OpenItself(string path, FileSystemRights rights)
    {
        const uint OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        var handle = CreateFile(path, (uint)rights, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    private sealed class OwnerReader(SafeFileHandle handle)
        : ObjectSecurity<FileSystemRights>(isContainer: false, ResourceType.FileObject, handle, AccessControlSections.Owner);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
}
