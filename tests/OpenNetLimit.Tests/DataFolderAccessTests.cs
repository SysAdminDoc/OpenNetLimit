using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class DataFolderAccessTests : IDisposable
{
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Stranger = new("S-1-5-21-1-2-3-1001");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "onl-access-" + Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> _strangersFiles = new(StringComparer.OrdinalIgnoreCase);
    private string Folder => Path.Combine(_root, "OpenNetLimit");

    public DataFolderAccessTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ANewFolder_IsReadOnlyForOrdinaryUsers()
    {
        Assert.Empty(Secure());

        AssertLocked(Folder);
        // Made up front, so a manifest put there is never in a folder everyone can read.
        AssertPrivate(Path.Combine(Folder, "plugins"));
    }

    [Fact]
    public void AFolderWhereUsersCanCreateFiles_IsLockedWithEverythingInIt()
    {
        CreateOpenFolder();
        var rules = Write("rules.json", "mine");
        var plugin = Write(@"plugins\hook.json", "{}");
        Assert.True(UsersCanWrite(Folder));
        Assert.True(UsersCanWrite(Path.GetDirectoryName(plugin)!));

        Assert.Empty(Secure());

        AssertLocked(Folder);
        AssertPrivate(Path.GetDirectoryName(plugin)!);
        Assert.False(UsersCanWrite(rules));
        Assert.True(UsersCanRead(rules));
        Assert.False(UsersCanWrite(plugin));
        Assert.False(UsersCanRead(plugin));
        Assert.Equal("mine", File.ReadAllText(rules));
    }

    [Fact]
    public void AStateFileFromAnotherAccount_IsSetAsideInsteadOfRead()
    {
        CreateOpenFolder();
        var key = WriteAsStranger("apikey.protected", "planted");
        var paused = WriteAsStranger("paused", "");
        Directory.CreateDirectory(Path.Combine(Folder, "profiles.json"));
        _strangersFiles.Add(Path.Combine(Folder, "profiles.json"));

        var warnings = Secure();

        Assert.Equal(3, warnings.Count);
        Assert.False(File.Exists(key));
        Assert.False(File.Exists(paused));
        Assert.False(Directory.Exists(Path.Combine(Folder, "profiles.json")));
        Assert.Equal("planted", File.ReadAllText(key + ".untrusted"));
        Assert.False(UsersCanWrite(key + ".untrusted"));
    }

    [Fact]
    public void FilesPeoplePutThereThemselves_StayButCantBeChangedAnymore()
    {
        CreateOpenFolder();
        var database = WriteAsStranger("dbip-country-lite.mmdb", "db");
        var plugin = WriteAsStranger(@"plugins\hook.json", "{}");
        AllowWriting(database, Users);

        Secure();

        Assert.Equal("db", File.ReadAllText(database));
        Assert.Equal("{}", File.ReadAllText(plugin));
        Assert.False(UsersCanWrite(database));
        Assert.True(UsersCanRead(database));
        Assert.False(UsersCanWrite(plugin));
        Assert.False(UsersCanRead(plugin));
    }

    [Fact]
    public void APluginFolderEveryoneCanRead_IsHiddenAtTheNextStart()
    {
        // As a version that let everyone read the whole data folder left it, with one manifest that
        // inherits the folder's rights and one moved in with rights of its own.
        Assert.Empty(Secure());
        var plugins = new DirectoryInfo(Path.Combine(Folder, "plugins"));
        var readable = plugins.GetAccessControl();
        readable.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        plugins.SetAccessControl(readable);
        var inherits = Write(@"plugins\hook.json", "{}");
        var moved = Write(@"plugins\moved.json", "{ }");
        var nested = Write(@"plugins\old\hook.json", "{  }");
        var own = new FileInfo(moved).GetAccessControl();
        own.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        own.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Read, AccessControlType.Allow));
        new FileInfo(moved).SetAccessControl(own);
        var rules = Write("rules.json", "mine");
        Assert.All([inherits, moved, nested], file => Assert.True(UsersCanRead(file)));
        Assert.True(DataFolderAccess.OthersCanReadIn(plugins.FullName));

        Assert.Empty(Secure());

        AssertPrivate(plugins.FullName);
        Assert.All([inherits, moved, nested], file => Assert.False(UsersCanRead(file)));
        Assert.False(DataFolderAccess.OthersCanReadIn(plugins.FullName));
        Assert.Equal("{}", File.ReadAllText(inherits));
        Assert.Equal("{ }", File.ReadAllText(moved));
        // The rest of the data folder stays readable.
        AssertLocked(Folder);
        Assert.True(UsersCanRead(rules));
    }

    [Fact]
    public void AnAdministratorsLinkForThePluginFolder_LeavesTheRightsOfWhatItPointsAtAlone()
    {
        Secure();
        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        AllowWriting(target, Users);
        Directory.Delete(Path.Combine(Folder, "plugins"));
        CreateJunction(Path.Combine(Folder, "plugins"), target);

        Assert.Empty(Secure());

        Assert.True(UsersCanRead(target));
        Assert.True(DataFolderAccess.OthersCanReadIn(target));
        Directory.Delete(Path.Combine(Folder, "plugins"));
    }

    [Fact]
    public void ALinkFromAnotherAccount_IsRemovedAndItsTargetIsLeftAlone()
    {
        CreateOpenFolder();
        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        AllowWriting(target, Users);
        var link = Path.Combine(Folder, "plugins");
        CreateJunction(link, target);
        _strangersFiles.Add(link);

        var warnings = Secure();

        Assert.Single(warnings);
        // A folder of the service's own took its place.
        Assert.False(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        AssertPrivate(link);
        Assert.Empty(Directory.GetFileSystemEntries(link));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
        Assert.True(UsersCanWrite(target));
    }

    [Fact]
    public void AFolderThatIsALinkFromAnotherAccount_IsReplacedWithARealOne()
    {
        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        AllowWriting(target, Users);
        CreateJunction(Folder, target);
        _strangersFiles.Add(Folder);
        var access = new DataFolderAccess(Folder, Me, Me, path =>
            _strangersFiles.Contains(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ? Stranger : Me);

        Assert.Single(access.Run().Warnings);

        Assert.False(File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint));
        AssertLocked(Folder);
        Assert.True(UsersCanWrite(target));
        Directory.Delete(Folder + ".untrusted");
    }

    [Fact]
    public void AFolderThatTurnsIntoALinkBeforeItsLocked_LeavesWhatItPointsAtAlone()
    {
        CreateOpenFolder();
        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        AllowWriting(target, Users);
        // The third look at the owner is the last step before the folder's rights are changed.
        int looks = 0;
        var access = new DataFolderAccess(Folder, Me, Me, path =>
        {
            if (path == Folder && ++looks == 3)
            {
                Directory.Delete(Folder);
                CreateJunction(Folder, target);
            }
            return Me;
        });

        access.Run();

        Assert.True(looks >= 3);
        Assert.False(File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint));
        AssertLocked(Folder);
        Assert.True(UsersCanWrite(target));
        Assert.Equal(["keep.txt"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
        Directory.Delete(Folder + ".untrusted");
    }

    [Fact]
    public void AFolderAnotherAccountMade_IsReplaced()
    {
        // Whoever made it can still have it open with the right to unlock it.
        CreateOpenFolder();
        Write("theirs.txt", "theirs");
        var access = new DataFolderAccess(Folder, Me, Me, path =>
            path == Folder && File.Exists(Path.Combine(Folder, "theirs.txt")) ? Stranger : Me);

        var state = access.Run();

        Assert.Single(state.Warnings);
        AssertLocked(Folder);
        Assert.Equal(["plugins"], Directory.GetFileSystemEntries(Folder).Select(Path.GetFileName));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(Folder + ".untrusted", "theirs.txt")));
    }

    [Fact]
    public void AFolderAnotherAccountMade_ThatCantBeMovedYet_IsntTrustedAsAWhole()
    {
        // Whoever owns a folder can always unlock it again, so what turns up in it later isn't the service's.
        CreateOpenFolder();
        _strangersFiles.Add(Folder);
        var mine = Write("alerts.json", "mine");

        using (new FileStream(mine, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var state = Access().Run();
            AssertLocked(Folder);

            var planted = WriteAsStranger("profiles.json", "planted");
            Assert.False(state.MayLoad(planted));
            Assert.True(state.MayLoad(mine));
        }
    }

    [Fact]
    public void AFileOtherAccountsCanChange_IsSetAsideWhoeverOwnsIt()
    {
        // Moving a file keeps its owner, so one of Windows' own that anyone can change passed for the service's.
        CreateOpenFolder();
        var rules = Write("rules.json", "changed by someone");
        AllowWriting(rules, Users);
        var alerts = Write("alerts.json", "mine");

        Assert.Single(Secure());

        Assert.False(File.Exists(rules));
        Assert.True(File.Exists(rules + ".untrusted"));
        Assert.Equal("mine", File.ReadAllText(alerts));
    }

    [Fact]
    public void AFileHeldOpen_IsntUsed_AndIsSetAsideAtTheNextStart()
    {
        CreateOpenFolder();
        var planted = WriteAsStranger("profiles.json", "planted");
        var moved = Write("rules.json", "changed by someone");
        AllowWriting(moved, Users);
        var mine = Write("alerts.json", "mine");

        using (new FileStream(planted, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (new FileStream(moved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var held = Access().Run();
            Assert.Equal(2, held.Warnings.Count);
            Assert.False(UsersCanWrite(Folder));
            Assert.False(held.MayLoad(planted));
            Assert.False(held.MayLoad(moved));
            Assert.True(held.MayLoad(mine));
        }

        var next = Access().Run();

        Assert.Equal(2, next.Warnings.Count);
        Assert.False(File.Exists(planted));
        Assert.False(File.Exists(moved));
        Assert.True(next.MayLoad(mine));
        AssertLocked(Folder);
        // All dealt with, so a start after that leaves the folder as it is.
        var restored = WriteAsStranger("profiles.json", "restored");
        Assert.Empty(Secure());
        Assert.True(File.Exists(restored));
    }

    [Fact]
    public void ALockedFolder_IsLeftAsItIs()
    {
        Secure();
        // An administrator took reading away as well, and moved a backup in that they still own.
        var info = new DirectoryInfo(Folder);
        var narrower = info.GetAccessControl();
        narrower.PurgeAccessRules(Users);
        info.SetAccessControl(narrower);
        var rules = WriteAsStranger("rules.json", "restored");

        Assert.Empty(Secure());

        Assert.Equal("restored", File.ReadAllText(rules));
        Assert.DoesNotContain(Rules(Folder), rule => rule.IdentityReference == Users);
    }

    [Fact]
    public void AnApiKeyFileFromAnotherAccount_IsNeverLoaded()
    {
        var file = Path.Combine(_root, "apikey.protected");
        File.WriteAllBytes(file, ProtectedData.Protect(
            Encoding.UTF8.GetBytes("a-key-someone-picked"), null, DataProtectionScope.LocalMachine));

        Assert.Null(ProtectedKeyStore.LoadFromDpapiLegacy(file, _ => false));
        Assert.Equal("a-key-someone-picked", ProtectedKeyStore.LoadFromDpapiLegacy(file, _ => true));
        Assert.False(DataFolderAccess.IsTrustedFile(file + ".missing"));
        Assert.True(DataFolderAccess.IsTrustedFile(file));
        AllowWriting(file, Users);
        Assert.False(DataFolderAccess.IsTrustedFile(file));
    }

    /// <summary>The account running the tests stands in for the service, so it keeps its access.</summary>
    private IReadOnlyList<string> Secure() => Access().Run().Warnings;

    private DataFolderAccess Access() => new(Folder, Me, Me, path => _strangersFiles.Contains(path) ? Stranger : Me);

    /// <summary>With the rights a folder gets from ProgramData: every user can add to it, and read what others added.</summary>
    private void CreateOpenFolder()
    {
        var folder = Directory.CreateDirectory(Folder);
        var security = folder.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Write,
            InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(Folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string WriteAsStranger(string name, string text)
    {
        var path = Write(name, text);
        _strangersFiles.Add(path);
        return path;
    }

    private static void AllowWriting(string path, SecurityIdentifier account)
    {
        if (File.Exists(path))
        {
            var file = new FileInfo(path);
            var fileSecurity = file.GetAccessControl();
            fileSecurity.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Modify, AccessControlType.Allow));
            file.SetAccessControl(fileSecurity);
            return;
        }
        var folder = new DirectoryInfo(path);
        var security = folder.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    private static List<FileSystemAccessRule> Rules(string path)
    {
        FileSystemSecurity security = File.Exists(path)
            ? new FileInfo(path).GetAccessControl()
            : new DirectoryInfo(path).GetAccessControl();
        return security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
    }

    private static bool UsersCanWrite(string path) => Rules(path).Any(rule =>
        rule.IdentityReference == Users && rule.FileSystemRights.HasFlag(FileSystemRights.WriteData));

    private static bool UsersCanRead(string path) => Rules(path).Any(rule =>
        rule.IdentityReference == Users && rule.FileSystemRights.HasFlag(FileSystemRights.ReadData));

    /// <summary>Locked, and nobody but the service, SYSTEM and administrators has any right to it.</summary>
    private static void AssertPrivate(string folder)
    {
        Assert.True(new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected);
        var allowed = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null), Me
        };
        Assert.Equal(allowed.Distinct().Order(),
            Rules(folder).Select(rule => (SecurityIdentifier)rule.IdentityReference).Distinct().Order());
    }

    private static void AssertLocked(string folder)
    {
        Assert.True(new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected);
        var full = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null), Me
        };
        var rules = Rules(folder);
        Assert.Equal(full.Distinct().Order(), rules.Where(rule => rule.FileSystemRights.HasFlag(FileSystemRights.WriteData))
            .Select(rule => (SecurityIdentifier)rule.IdentityReference).Distinct().Order());
        Assert.Contains(rules, rule => rule.IdentityReference == Users && rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
    }

    internal static void CreateJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
