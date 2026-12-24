using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Service.Storage;

/// <summary>How locking the data folder went.</summary>
/// <param name="Warnings">What had to be set aside or couldn't be done, for the log.</param>
/// <param name="MayLoad">
/// Whether a file in the folder is one the service or an administrator wrote. Always true once the
/// folder is locked and the service's own. Until then each file is judged by itself, since another
/// account can hold one open, which keeps it from being set aside, or unlock a folder it still owns.
/// </param>
internal sealed record DataFolderState(IReadOnlyList<string> Warnings, Func<string, bool> MayLoad);

/// <summary>
/// Locks the data folder so that only SYSTEM and administrators can add or change files in it.
/// A folder made under ProgramData otherwise inherits the right for every user to create files,
/// and the service trusts what it finds there: rules, profiles, the stay-paused marker, a saved
/// API key. Everyone can still read it, apart from the plugin folder: a webhook's address works like
/// a password, so only SYSTEM and administrators can read the manifests.
/// </summary>
internal sealed class DataFolderAccess
{
    private const string SetAsideSuffix = ".untrusted";
    private const string PluginsName = "plugins";

    private const FileSystemRights AnyWrite =
        FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes |
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>
    /// ReadData, and GENERIC_ALL and GENERIC_READ, which an entry for what's made in a folder later
    /// can hold as they are.
    /// </summary>
    private const FileSystemRights AnyRead =
        FileSystemRights.ReadData | (FileSystemRights)0x1000_0000 | unchecked((FileSystemRights)0x8000_0000);

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    /// <summary>
    /// Nobody. An entry for it on the locked folder says what's inside hasn't all been dealt with
    /// yet, so the next start goes on with it. It goes on in the same step as the lock, so
    /// stopping halfway can't leave a file another account made looking like one of the service's.
    /// </summary>
    private static readonly SecurityIdentifier Unfinished = new(WellKnownSidType.NullSid, null);

    private readonly string _folder;
    private readonly SecurityIdentifier _account;
    private readonly SecurityIdentifier _newOwner;
    private readonly Func<string, SecurityIdentifier?> _ownerOf;
    private readonly List<string> _warnings = [];
    private bool _unfinished;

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
    /// Creates or locks <paramref name="folder"/>. Does nothing without administrator rights: a service started from an
    /// ordinary prompt can't change the folder, and doesn't filter traffic either.
    /// </summary>
    public static DataFolderState Secure(string folder)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } account || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return new DataFolderState([], _ => true);
            return new DataFolderAccess(folder, account, Administrators).Run();
        }
        catch (Exception ex)
        {
            return new DataFolderState([$"Couldn't lock {folder}: {ex.Message}"], IsTrustedFile);
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> was written by the service or an administrator. The owner
    /// alone doesn't say so: a file other accounts may change keeps its owner when they do, and
    /// when they move it here.
    /// </summary>
    public static bool IsTrustedFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User is { } account && new DataFolderAccess(path, account, account).IsTrustedPath(path) && !OthersCanChange(path, account);
    }

    /// <summary>
    /// Whether an account besides the service's own, SYSTEM and administrators can read
    /// <paramref name="folder"/> or a plugin manifest in it.
    /// </summary>
    public static bool OthersCanReadIn(string folder)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.User;
        return OthersCanRead(new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access), account)
            || Directory.EnumerateFiles(folder, "*.json").Any(file => OthersCanRead(file, account));
    }

    internal DataFolderState Run()
    {
        // More than one try, because someone can put the folder back between two steps until it's locked.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!Exists(_folder))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_folder)!);
                new DirectoryInfo(_folder).Create(LockedSecurity(_folder));
            }

            // Whoever made the folder may still have it open with the right to unlock it again, so
            // it's replaced. One that can't be moved, because something in it is open, is locked
            // as it is and replaced at the next start.
            if (!IsTrustedPath(_folder) && (TrySetAside(_folder) || !IsPlainFolder(_folder)))
                continue;
            if (IsLocked(_folder))
            {
                LockPlugins();
                return new DataFolderState(_warnings, _ => true);
            }
            if (LockTree(_folder, isTop: true))
            {
                if (_unfinished || !IsTrustedPath(_folder))
                    return new DataFolderState(_warnings, MayLoadNow);
                LockPlugins();
                return new DataFolderState(_warnings, _ => true);
            }
            TrySetAside(_folder);
        }
        _warnings.Add($"Couldn't lock {_folder}, so any user of this PC can still add files to it.");
        return new DataFolderState(_warnings, MayLoadNow);
    }

    /// <summary>
    /// Makes the plugin folder, or takes reading it away from other accounts. That's at every start,
    /// since the data folder may have been locked before this was done, and a manifest that's moved
    /// in keeps the rights it had. It's made up front so a manifest is never put in a readable one.
    /// </summary>
    private void LockPlugins()
    {
        var plugins = Path.Combine(_folder, PluginsName);
        try
        {
            if (!Exists(plugins))
                new DirectoryInfo(plugins).Create(LockedSecurity(plugins));
            // What a link points at keeps its rights. Only an administrator can have made one here.
            else if (IsPlainFolder(plugins) && !LockTree(plugins, isTop: false))
                _warnings.Add($"Couldn't lock {plugins}, so other accounts on this PC may be able to read the webhook addresses in it.");
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
        {
            _warnings.Add($"Couldn't lock {plugins}, so other accounts on this PC may be able to read the webhook addresses in it: {ex.Message}");
        }
    }

    /// <summary>Whether a path is the plugin folder or something in it.</summary>
    private bool IsInPlugins(string path)
    {
        var plugins = Path.Combine(_folder, PluginsName);
        return path.Equals(plugins, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(plugins + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlainFolder(string path) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private bool MayLoadNow(string file) => IsTrustedPath(file) && !OthersCanChange(file, _account);

    /// <summary>
    /// Locks one folder, deals with what other accounts left in it, then hands the locked rights
    /// down to everything inside. False when the folder's own rights can't be changed.
    /// </summary>
    private bool LockTree(string folder, bool isTop)
    {
        FileStream pin;
        try
        {
            // The folder alone first, without passing anything down: passing rights down could
            // follow a link another user left inside.
            LockFolderOnly(folder);
            pin = Pin(folder);
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
        {
            return false;
        }

        using var pinned = pin;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).Where(entry => Path.GetFileName(entry) != Path.GetFileName(pin.Name)).ToList())
        {
            try
            {
                LockEntry(entry, isTop);
            }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
            {
                _unfinished = true;
                _warnings.Add($"Couldn't lock {entry}, so it isn't used: {ex.Message}");
            }
        }

        // With something left to do, the mark stays on the folder. The rights aren't handed down
        // then: they'd take away what shows that others could change the file left behind.
        if (!_unfinished)
            new DirectoryInfo(folder).SetAccessControl(LockedSecurity(folder));
        return true;
    }

    /// <summary>
    /// Puts a file in the folder until it's disposed. Someone who opened an empty folder before it
    /// was locked could still turn it into a link, and everything here would then happen to what
    /// it points at. A folder with a file in it can't become one. Throws when it already has.
    /// </summary>
    private static FileStream Pin(string folder)
    {
        var pin = new FileStream(Path.Combine(folder, Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            using var itself = OpenItself(folder, FileSystemRights.ReadAttributes);
            if (!string.Equals(Path.GetDirectoryName(FinalPath(pin.SafeFileHandle)), FinalPath(itself), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{folder} is a link.");
            return pin;
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    private void LockEntry(string entry, bool isTop)
    {
        var attributes = File.GetAttributes(entry);
        var isFolder = (attributes & FileAttributes.Directory) != 0;
        var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
        var isTrusted = IsTrustedPath(entry) && (isFolder || isLink || !OthersCanChange(entry, _account));

        if (isLink)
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
        else if (!isTrusted || (IsInPlugins(entry) && OthersCanRead(entry, _account)))
        {
            TakeOver(entry);
        }
    }

    /// <summary>
    /// The files people are told to put in the folder themselves: the country database and the
    /// webhook manifests. The rest is only ever written by the service.
    /// </summary>
    private static bool IsPlacedByHand(string entry, bool isFolder) => isFolder
        ? Path.GetFileName(entry).Equals(PluginsName, StringComparison.OrdinalIgnoreCase)
        : Path.GetExtension(entry).Equals(".mmdb", StringComparison.OrdinalIgnoreCase);

    private string SetAside(string path)
    {
        var target = path + SetAsideSuffix;
        for (var number = 2; Exists(target); number++)
            target = path + SetAsideSuffix + number;
        // Moves a link itself, not what it points at.
        Directory.Move(path, target);
        _warnings.Add($"Renamed {path} to {Path.GetFileName(target)}: another account made it or could change it, and only the service writes it.");
        return target;
    }

    private bool TrySetAside(string path)
    {
        try
        {
            SetAside(path);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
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
        var security = LockedSecurity(folder, unfinished: true);
        var information = DaclInformation;
        // The data folder itself keeps its owner, which is how the next start knows to replace it.
        if (!IsTrustedPath(folder) && folder != _folder)
        {
            security.SetOwner(_newOwner);
            information |= OwnerInformation;
        }
        using var handle = OpenItself(folder, FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions |
            ((information & OwnerInformation) != 0 ? FileSystemRights.TakeOwnership : 0));
        if (!SetKernelObjectSecurity(handle, information, security.GetSecurityDescriptorBinaryForm()))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    /// <param name="folder">The folder they're for. Every user can read it unless it's in the plugin folder.</param>
    /// <param name="unfinished">Marks the folder as not all dealt with yet, see <see cref="Unfinished"/>.</param>
    private DirectorySecurity LockedSecurity(string folder, bool unfinished = false)
    {
        const InheritanceFlags Everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { LocalSystem, Administrators, _account }.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, Everything,
                PropagationFlags.None, AccessControlType.Allow));
        if (!IsInPlugins(folder))
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, Everything,
                PropagationFlags.None, AccessControlType.Allow));
        if (unfinished)
            security.AddAccessRule(new FileSystemAccessRule(Unfinished, FileSystemRights.ReadAttributes, AccessControlType.Allow));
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
        var security = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access);
        return !OthersCanChange(security, _account) && RulesOf(security).All(rule => rule.IdentityReference != Unfinished);
    }

    private static bool OthersCanChange(string file, SecurityIdentifier account)
    {
        try
        {
            return OthersCanChange(new FileInfo(file).GetAccessControl(AccessControlSections.Access), account);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    private static bool OthersCanChange(FileSystemSecurity security, SecurityIdentifier account) =>
        RulesOf(security).Any(rule => rule.AccessControlType == AccessControlType.Allow
            && (rule.FileSystemRights & AnyWrite) != 0
            && !IsTrusted((SecurityIdentifier)rule.IdentityReference, account));

    private static bool OthersCanRead(string file, SecurityIdentifier? account) =>
        OthersCanRead(new FileInfo(file).GetAccessControl(AccessControlSections.Access), account);

    private static bool OthersCanRead(FileSystemSecurity security, SecurityIdentifier? account) =>
        RulesOf(security).Any(rule => rule.AccessControlType == AccessControlType.Allow
            && (rule.FileSystemRights & AnyRead) != 0
            // Stands for whoever makes a file there later, which gets an entry of its own then.
            && rule.IdentityReference != CreatorOwner
            && !IsTrusted((SecurityIdentifier)rule.IdentityReference, account));

    private static IEnumerable<FileSystemAccessRule> RulesOf(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();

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

    private static string FinalPath(SafeFileHandle handle)
    {
        var path = new char[1024];
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Length, 0);
        if (length == 0 || length >= path.Length)
            throw new Win32Exception(length == 0 ? Marshal.GetLastPInvokeError() : 206);
        return new string(path, 0, (int)length);
    }

    private sealed class OwnerReader(SafeFileHandle handle)
        : ObjectSecurity<FileSystemRights>(isContainer: false, ResourceType.FileObject, handle, AccessControlSections.Owner);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
}
