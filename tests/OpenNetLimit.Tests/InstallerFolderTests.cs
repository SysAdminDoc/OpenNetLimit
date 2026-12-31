using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// What setup does with the install folder. The rules in installer\FolderRights.iss are built into
/// a small setup that installs one text file into a temp folder and nothing else. It runs hidden,
/// without administrator rights, so it takes the account running the tests for an administrator.
/// The real setup is only compiled. All of it needs Inno Setup 7.1.1.
/// </summary>
public sealed class InstallerFolderTests(InstallerFolderTests.FolderSetup setup)
    : IClassFixture<InstallerFolderTests.FolderSetup>, IDisposable
{
    private const string Locked = "(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";

    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier SignedIn = new(WellKnownSidType.AuthenticatedUserSid, null);

    private readonly string _root = PrivateTestFolder.Create("onl-setup-");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Rights_AreReadTheWayWindowsMeansThem()
    {
        (string Rights, bool Open)[] cases =
        [
            ("O:BAD:P" + Locked, false),
            // Program Files, as Windows sets it up.
            ("O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464D:PAI(A;OICIIO;GA;;;CO)(A;OICIIO;GA;;;SY)(A;;0x1301bf;;;SY)(A;OICIIO;GA;;;BA)(A;;0x1301bf;;;BA)(A;OICIIO;GXGR;;;BU)(A;;0x1200a9;;;BU)(A;CIIO;GA;;;S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464)(A;;0x1200a9;;;AC)", false),
            // C:\ lets everyone add folders, and a data drive lets them change everything.
            ("O:BAD:PAI(A;;LC;;;AU)" + Locked, true),
            ("O:BAD:PAI(A;;0x1301bf;;;AU)" + Locked, true),
            // These don't count for the folder itself, only for what goes in it.
            ("O:BAD:PAI(A;OICIIO;SDGXGWGR;;;AU)" + Locked, true),
            ("O:BAD:PAI(A;OICIIO;GA;;;BU)" + Locked, true),
            ("O:BAD:PAI(A;;DT;;;WD)" + Locked, true),
            ("O:BAD:PAI(A;;WO;;;WD)" + Locked, true),
            ("O:BAD:PAI(A;;FR;;;WD)(A;;CCSWWPLORC;;;WD)" + Locked, false),
            ("O:BAD:PAI(D;OICI;FA;;;WD)" + Locked, false),
            ("O:BAD:PAI(XA;OICI;FA;;;WD;(Member_of {SID(BA)}))" + Locked, true),
            // An owner can change the list.
            ("O:S-1-5-21-1-2-3-1001D:P" + Locked, true),
            ("O:BAD:P(A;OICI;FA;;;S-1-5-21-1-2-3-1001)", true),
            ("O:BAD:NO_ACCESS_CONTROL", true),
            ("O:BA", true),
            ("", true)
        ];

        var answers = setup.Ask(cases.Select(c => "rights " + c.Rights));

        Assert.Equal(cases.Select(c => (c.Rights, c.Open ? "open" : "safe")), cases.Zip(answers, (c, answer) => (c.Rights, answer)));
    }

    [Fact]
    public void ANewFolder_IsLockedBeforeAnythingIsCopied()
    {
        // Like D:\Apps\OpenNetLimit on a data drive, where neither folder is there yet.
        MakeDataDrive(_root);
        var apps = Path.Combine(_root, "Apps");
        var folder = Path.Combine(apps, "OpenNetLimit");

        Assert.Equal(0, setup.Install(folder));

        AssertLocked(apps);
        AssertLocked(folder);
        var file = Path.Combine(folder, "installed.txt");
        Assert.False(OthersCanWrite(file));
        // Rights that came down from the folder, which had them when the file was copied.
        Assert.All(RulesOf(file), rule => Assert.True(rule.IsInherited));
    }

    [Fact]
    public void AnEmptyFolder_IsReplacedByALockedOne()
    {
        MakeDataDrive(_root);
        var folder = Directory.CreateDirectory(Path.Combine(_root, "OpenNetLimit")).FullName;
        Assert.True(OthersCanWrite(folder));

        Assert.Equal(0, setup.Install(folder));

        AssertLocked(folder);
        Assert.True(File.Exists(Path.Combine(folder, "installed.txt")));
    }

    [Fact]
    public void AFolderWithFilesOthersCanChange_IsRefusedAndLeftAlone()
    {
        OpenToEveryone(_root);
        var folder = Directory.CreateDirectory(Path.Combine(_root, "OpenNetLimit")).FullName;
        File.WriteAllText(Path.Combine(folder, "theirs.txt"), "keep");

        Assert.Equal(["Others can change " + folder], setup.Ask(["problem " + folder]));
        Assert.NotEqual(0, setup.Install(folder));

        Assert.Equal(["theirs.txt"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
        Assert.True(OthersCanWrite(folder));
    }

    [Fact]
    public void AFolderAboveThatOthersCanRename_IsRefusedWithWhoAndWhere()
    {
        // Like D:\Apps made by hand, which everyone can change, with a locked folder in it.
        MakeDataDrive(_root);
        var apps = Directory.CreateDirectory(Path.Combine(_root, "Apps")).FullName;
        var folder = LockedFolder(Path.Combine("Apps", "OpenNetLimit"));
        var above = $"{SignedIn.Translate(typeof(NTAccount)).Value} can replace what's in {apps}";

        Assert.Equal([above, above, ""], setup.Ask([
            "problem " + folder,
            "problem " + Path.Combine(apps, "New", "OpenNetLimit"),
            "problem " + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Not there", "OpenNetLimit")]));
        Assert.NotEqual(0, setup.Install(Path.Combine(apps, "New")));

        Assert.Equal([folder], Directory.GetFileSystemEntries(apps));
    }

    [Fact]
    public void ADrive_CountsOnlyWhenOthersCanReplaceWhatsInIt()
    {
        // C:\ and D:\ as Windows sets them up. A drive's own folder can't be renamed or deleted.
        Assert.Equal(["", "", "AU", "BU", "WD", "?"], setup.Ask([
            "drive O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464D:PAI(A;;LC;;;AU)(A;OICIIO;SDGXGWGR;;;AU)" + Locked,
            "drive O:BAD:PAI(A;;0x1301bf;;;AU)(A;OICIIO;SDGXGWGR;;;AU)" + Locked,
            "drive O:BAD:PAI(A;;DT;;;AU)" + Locked,
            "drive O:BAD:PAI(A;OICI;FA;;;BU)" + Locked,
            "drive O:BAD:NO_ACCESS_CONTROL",
            "drive "]));
    }

    [Fact]
    public void OneOpenFileDeepInside_IsEnoughToRefuse()
    {
        var folder = LockedFolder("OpenNetLimit");
        var service = Directory.CreateDirectory(Path.Combine(folder, "service")).FullName;
        var file = Path.Combine(service, "OpenNetLimit.Service.exe");
        File.WriteAllText(file, "");
        Assert.Equal([""], setup.Ask(["problem " + folder]));

        Allow(file, SignedIn, FileSystemRights.Write);

        Assert.Equal(["Others can change " + folder], setup.Ask(["problem " + folder]));
    }

    [Fact]
    public void AnUpdateInAFolderOnlyAdministratorsCanChange_GoesAhead()
    {
        var folder = LockedFolder("OpenNetLimit");
        File.WriteAllText(Path.Combine(folder, "installed.txt"), "old");
        var before = new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All & ~AccessControlSections.Audit);

        Assert.Equal(0, setup.Install(folder));

        Assert.Equal("new", File.ReadAllText(Path.Combine(folder, "installed.txt")).Trim());
        Assert.Equal(before, new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All & ~AccessControlSections.Audit));
    }

    [Fact]
    public void UnderAFolderLikeProgramFiles_TheNewOneTakesItsRights()
    {
        var parent = LockedFolder("Program Files");
        var folder = Path.Combine(parent, "OpenNetLimit");

        Assert.Equal(0, setup.Install(folder));

        Assert.False(new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected);
        Assert.False(OthersCanWrite(folder));
    }

    [Fact]
    public void ALinkToAFolderOthersCanChange_IsRefused()
    {
        // The link's own rights are fine, and so are those of the file in there. The folder's aren't.
        var target = LockedFolder("elsewhere");
        File.WriteAllText(Path.Combine(target, "ours.txt"), "");
        new DirectoryInfo(target).SetAccessControl(WithRights($"D:P{Locked}(A;;FA;;;{Me})(A;;0x1301bf;;;AU)"));
        var safe = LockedFolder("Program Files");
        var link = Path.Combine(safe, "OpenNetLimit");
        CreateJunction(link, target);

        string[] answers;
        try
        {
            answers = setup.Ask(["problem " + link]);
        }
        finally
        {
            // Also when the test is skipped: deleting the temp folder stops at the link.
            Directory.Delete(link);
        }
        Assert.Equal(["Others can change " + link], answers);
    }

    [Fact]
    public void AServiceNamedOpenNetLimitThatRunsAnotherProgram_IsNamed_AndOursIsnt()
    {
        var (ours, other, unversioned) = ScriptTests.ServiceFiles(_root);
        string[] images = [$"\"{ours}\"", $"{ours} --service", $"\"{other}\" --service", unversioned, $"\"{Path.Combine(_root, "gone.exe")}\""];

        var answers = setup.Ask(images.Select(image => "service " + image));

        Assert.Equal(["=", "=", "=" + other, "=" + unversioned, "="], answers);
    }

    [Fact]
    public void TheRealSetup_Compiles()
    {
        var files = Directory.CreateDirectory(Path.Combine(_root, "package")).FullName;
        File.WriteAllText(Path.Combine(files, "OpenNetLimit.UI.exe"), "");

        var output = setup.Compile(Path.Combine(RepoFiles.Root, "installer", "OpenNetLimit.iss"),
            "/O-", "/DAppVersion=9.9.9", "/DSourceDir=" + files);

        Assert.DoesNotContain("Warning", output, StringComparison.Ordinal);
        Assert.Contains("FolderRights.iss", output, StringComparison.Ordinal);
        Assert.Contains("UninstallData.iss", output, StringComparison.Ordinal);
    }

    private string LockedFolder(string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        new DirectoryInfo(folder).SetAccessControl(WithRights($"D:P{Locked}(A;OICI;FA;;;{Me})"));
        return folder;
    }

    private static DirectorySecurity WithRights(string rights)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(rights, AccessControlSections.Access);
        return security;
    }

    private static void OpenToEveryone(string folder) => Allow(folder, SignedIn, FileSystemRights.Modify);

    /// <summary>Gives a folder what a data drive has: everyone can add to it and change what they added.
    /// A drive can't be renamed, so here that right is left out.</summary>
    private static void MakeDataDrive(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(SignedIn, FileSystemRights.Modify & ~FileSystemRights.Delete, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(SignedIn, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
    }

    private static void Allow(string path, SecurityIdentifier account, FileSystemRights rights)
    {
        if (Directory.Exists(path))
        {
            var security = new DirectoryInfo(path).GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(account, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            var security = new FileInfo(path).GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(account, rights, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
    }

    private static List<FileSystemAccessRule> RulesOf(string path) =>
        (Directory.Exists(path) ? (FileSystemSecurity)new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl())
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();

    private static bool OthersCanWrite(string path) => RulesOf(path).Any(rule =>
        rule.IdentityReference != Me
        && !((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.LocalSystemSid)
        && !((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
        && (rule.FileSystemRights & (FileSystemRights.Write | FileSystemRights.Delete)) != 0);

    private static void AssertLocked(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        Assert.False(OthersCanWrite(folder));
        Assert.Contains(RulesOf(folder), rule => rule.IdentityReference == Users
            && rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
    }

    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Builds the small setup once and runs it.</summary>
    public sealed class FolderSetup : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("onl-setup-build-").FullName;
        private readonly string? _compiler = InnoSetup.Find();
        private readonly string? _setup;

        public FolderSetup()
        {
            if (_compiler is null)
                return;
            File.WriteAllText(Path.Combine(_folder, "installed.txt"), "new");
            var script = Path.Combine(_folder, "folder-rule-check.iss");
            File.WriteAllText(script, $$"""
                #define TestAccount "{{Me}}"
                [Setup]
                AppName=Folder rule check
                AppVersion=1
                DefaultDirName={tmp}\none
                DisableDirPage=no
                Uninstallable=no
                PrivilegesRequired=lowest
                Compression=none
                OutputDir=.
                OutputBaseFilename=folder-rule-check
                [CustomMessages]
                FolderOpenToOthers=Others can change %1
                FolderAboveOpen=%2 can replace what's in %1
                FolderNotLocked=Not locked %1
                [Files]
                Source: "installed.txt"; DestDir: "{app}"; Flags: ignoreversion
                #include "{{Path.Combine(RepoFiles.Root, "installer", "FolderRights.iss")}}"
                #include "{{Path.Combine(RepoFiles.Root, "installer", "ServiceFile.iss")}}"
                [Code]
                { With questions, answers them and installs nothing. }
                function InitializeSetup: Boolean;
                var
                  Lines: TArrayOfString;
                  Value: String;
                  I: Integer;
                begin
                  Result := not LoadStringsFromFile(ExpandConstant('{param:questions}'), Lines);
                  if Result then
                    Exit;
                  for I := 0 to GetArrayLength(Lines) - 1 do
                  begin
                    Value := Copy(Lines[I], Pos(' ', Lines[I]) + 1, Length(Lines[I]));
                    if Pos('rights ', Lines[I]) = 1 then
                    begin
                      if OthersCanChange(Value) then
                        Lines[I] := 'open'
                      else
                        Lines[I] := 'safe';
                    end
                    else if Pos('drive ', Lines[I]) = 1 then
                      Lines[I] := OtherWhoCanReplace(Value, True)
                    else if Pos('service ', Lines[I]) = 1 then
                      Lines[I] := '=' + ForeignProgram(Value)
                    else
                      Lines[I] := FolderProblem(Value);
                  end;
                  SaveStringsToUTF8FileWithoutBOM(ExpandConstant('{param:answers}'), Lines, False);
                end;
                """, new UTF8Encoding(true));
            Compile(script);
            _setup = Path.Combine(_folder, "folder-rule-check.exe");
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);

        public string Compile(string script, params string[] options)
        {
            Assert.SkipWhen(_compiler is null, InnoSetup.Missing);
            var (exitCode, output) = InnoSetup.Run(_compiler!, [.. options, script]);
            Assert.True(exitCode == 0, output);
            return output;
        }

        /// <summary>One answer for each question: "rights (SDDL)", "drive (SDDL)", "problem (folder)" or
        /// "service (ImagePath)".</summary>
        public string[] Ask(IEnumerable<string> questions)
        {
            Assert.SkipWhen(_setup is null, InnoSetup.Missing);
            var asked = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllLines(asked, questions, new UTF8Encoding(true));
            // A setup doesn't follow a link that a standard user made. The tests' links are that kind and
            // stand in for an administrator's, which it does follow.
            InnoSetup.Run(_setup!, ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NOREDIRECTIONGUARD", "/questions=" + asked, "/answers=" + asked + ".answers"]);
            return File.ReadAllLines(asked + ".answers");
        }

        /// <summary>Installs the text file into <paramref name="folder"/> and returns the exit code.</summary>
        public int Install(string folder)
        {
            Assert.SkipWhen(_setup is null, InnoSetup.Missing);
            return InnoSetup.Run(_setup!, ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOICONS", "/DIR=" + folder]).ExitCode;
        }
    }
}
