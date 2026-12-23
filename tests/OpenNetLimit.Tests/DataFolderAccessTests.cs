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
        AssertLocked(Path.GetDirectoryName(plugin)!);
        Assert.False(UsersCanWrite(rules));
        Assert.False(UsersCanWrite(plugin));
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
        Assert.False(UsersCanWrite(plugin));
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
        Assert.False(Directory.Exists(link));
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

        Assert.Single(access.Run());

        Assert.False(File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint));
        AssertLocked(Folder);
        Assert.True(UsersCanWrite(target));
        Directory.Delete(Folder + ".untrusted");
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
        Assert.True(DataFolderAccess.HasTrustedOwner(file));
        Assert.False(DataFolderAccess.HasTrustedOwner(file + ".missing"));
    }

    /// <summary>The account running the tests stands in for the service, so it keeps its access.</summary>
    private IReadOnlyList<string> Secure() =>
        new DataFolderAccess(Folder, Me, Me, path => _strangersFiles.Contains(path) ? Stranger : Me).Run();

    private void CreateOpenFolder()
    {
        Directory.CreateDirectory(Folder);
        AllowWriting(Folder, Users);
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

    private static void CreateJunction(string link, string target)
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
