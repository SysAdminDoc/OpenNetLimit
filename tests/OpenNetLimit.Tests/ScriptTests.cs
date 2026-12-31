using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The decisions in Install-Service.ps1 and build-release.ps1. The scripts themselves never run
/// here: only the functions in them do, in Windows PowerShell and, where it's installed, PowerShell 7.
/// </summary>
public sealed class ScriptTests : IDisposable
{
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier SignedIn = new(WellKnownSidType.AuthenticatedUserSid, null);
    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);

    private readonly string _root = PrivateTestFolder.Create("onl-scripts-");
    private string Service => Path.Combine(_root, "service");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    public static TheoryData<string> Shells() => ["powershell.exe", "pwsh.exe"];

    [Theory]
    [MemberData(nameof(Shells))]
    public void AServiceFolderOnlyAdministratorsCanChange_IsAccepted(string shell)
    {
        LockServiceFolder();

        Assert.Equal("", OtherWriter(shell));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void AServiceFolderOthersCanChange_IsRefusedWithWhoAndWhere(string shell)
    {
        // What a folder made on a data drive, or straight under C:\, gets from Windows.
        LockServiceFolder();
        Allow(Service, SignedIn, FileSystemRights.Modify);

        Assert.Equal($"{NameOf(SignedIn)} can change {Service}", OtherWriter(shell));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void OneOpenFileInALockedFolder_IsFound(string shell)
    {
        LockServiceFolder();
        var file = Path.Combine(Service, "runtimes", "WinDivert.dll");
        Allow(file, Users, FileSystemRights.Write);

        Assert.Equal($"{NameOf(Users)} can change {file}", OtherWriter(shell));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void AFolderAboveThatOthersCanRename_IsRefusedWithWhoAndWhere(string shell)
    {
        // Like C:\Tools, which everyone can change, with a locked folder in it.
        LockServiceFolder();
        Allow(_root, SignedIn, FileSystemRights.Modify);

        Assert.Equal($"{NameOf(SignedIn)} can change {_root}", OtherWriter(shell));
    }

    [Fact]
    public void RightsThatOnlyCountForNewFiles_AreFound()
    {
        LockServiceFolder();
        // Inherit-only and generic, the way C:\ hands them down.
        var security = new DirectoryInfo(Service).GetAccessControl();
        security.SetSecurityDescriptorSddlForm(
            security.GetSecurityDescriptorSddlForm(AccessControlSections.Access) + "(A;OICIIO;GA;;;AU)", AccessControlSections.Access);
        new DirectoryInfo(Service).SetAccessControl(security);

        // The folder itself, not only what's in it already.
        Assert.Equal($"{NameOf(SignedIn)} can change {Service}", OtherWriter("powershell.exe"));
    }

    [Fact]
    public void AnOwnerWhoIsntAnAdministrator_IsFound()
    {
        // This account owns the folder. With another one running the script, it's a stranger.
        LockServiceFolder(nameMe: false);

        Assert.Equal($"{NameOf(Me)} can change {Service}", OtherWriter("powershell.exe", administrator: "S-1-5-21-1-2-3-1001"));
    }

    [Fact]
    public void TheInstallScript_ChecksTheFolderBeforeItChangesAnything()
    {
        var commands = Run("powershell.exe", $$"""
            $tree = [Management.Automation.Language.Parser]::ParseFile('{{Script("Install-Service.ps1")}}', [ref] $null, [ref] $null)
            $tree.EndBlock.Statements | Where-Object { $_ -isnot [Management.Automation.Language.FunctionDefinitionAst] } | ForEach-Object {
                $_.FindAll({ $args[0] -is [Management.Automation.Language.CommandAst] }, $true) | ForEach-Object { $_.GetCommandName() }
            }
            """).Split('\n', StringSplitOptions.TrimEntries).ToList();

        var firstCheck = commands.IndexOf("Get-OtherWriter");
        var copy = commands.IndexOf("Copy-Item");
        Assert.InRange(firstCheck, 0, copy);
        // And what was copied, before there's a service that runs it.
        Assert.InRange(commands.IndexOf("Get-OtherWriter", copy), copy, commands.IndexOf("New-Service"));
        foreach (var command in new[] { "Remove-Item", "Stop-Service", "Stop-DriverFrom", "Move-Folder", "Invoke-CimMethod", "Start-Service" })
            Assert.True(commands.IndexOf(command) > firstCheck, command);
        // And whose service is there, before any of that.
        Assert.InRange(commands.IndexOf("Get-ForeignProgram"), 0, firstCheck);
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void AServiceNamedOpenNetLimitThatRunsAnotherProgram_IsNamed_AndOursIsnt(string shell)
    {
        var (ours, other, unversioned) = ServiceFiles(_root);
        string[] images = [$"\"{ours}\"", $"{ours} --service", $"\"{other}\" --service", unversioned, $"\"{Path.Combine(_root, "gone.exe")}\"", ""];

        foreach (var script in new[] { "Install-Service.ps1", "Uninstall-Service.ps1" })
        {
            var answers = Run(shell, Functions(script) + "\n"
                + string.Join("\n", images.Select(image => $"'=' + (Get-ForeignProgram '{image.Replace("'", "''")}')")));

            Assert.Equal(["=", "=", "=" + other, "=" + unversioned, "=", "="], answers.Split('\n', StringSplitOptions.TrimEntries));
        }
    }

    /// <summary>OpenNetLimit's service file in a folder with a quote in its name, another program's, and
    /// one with no version resource at all.</summary>
    internal static (string Ours, string Other, string Unversioned) ServiceFiles(string root)
    {
        string CopyAs(string built, string folder, string name)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, name);
            File.Copy(Path.Combine(AppContext.BaseDirectory, built), file);
            return file;
        }

        var unversioned = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "no version")).FullName, "plain.exe");
        File.WriteAllText(unversioned, "MZ");
        return (CopyAs("OpenNetLimit.Service.dll", "it's ours", "OpenNetLimit.Service.exe"),
            CopyAs("OpenNetLimit.Engine.dll", "other", "other.exe"), unversioned);
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void TheReleaseBuild_TakesTheFirstCompilerThatsNewEnough(string shell)
    {
        var old = FakeCompiler("old", "Compiler engine version: Inno Setup 6.7.1");
        var good = FakeCompiler("good", "Compiler engine version: Inno Setup 7.1.1");
        var newer = FakeCompiler("newer", "Compiler engine version: Inno Setup 7.10.0");

        Assert.Equal(good, InnoSetupFrom(shell, old, good, newer));
        Assert.Equal(newer, InnoSetupFrom(shell, newer, good));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void TheReleaseBuild_FailsWhenTheCompilerIsTooOld(string shell)
    {
        var six = FakeCompiler("six", "Compiler engine version: Inno Setup 6.7.1");
        var almost = FakeCompiler("almost", "Compiler engine version: Inno Setup 7.1.0");
        var other = FakeCompiler("other", "Some other program 9.9.9");

        var message = InnoSetupFrom(shell, six, almost, other);

        Assert.StartsWith("Inno Setup is too old: ", message);
        Assert.Contains(six + " is 6.7.1", message);
        Assert.Contains(almost + " is 7.1.0", message);
        Assert.Contains("Install Inno Setup 7.1.1 or newer", message);
        Assert.StartsWith("Inno Setup wasn't found. Install Inno Setup 7.1.1 or newer", InnoSetupFrom(shell));
    }

    [Fact]
    public void TheReleaseBuild_ReadsTheRealCompilersVersion()
    {
        var compiler = InnoSetup.Find();
        Assert.SkipWhen(compiler is null, InnoSetup.Missing);

        Assert.Equal(compiler, InnoSetupFrom("powershell.exe", compiler!));
    }

    [Theory]
    [MemberData(nameof(Shells))]
    public void TheReleaseBuild_KeepsTheDesktopCopyOfAFileTwoProgramsShare(string shell)
    {
        // The tests run on the desktop runtime, and next to it is the one the service and onl come with.
        var desktop = typeof(System.Windows.DependencyObject).Assembly.Location;
        var standIn = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "WindowsBase.dll");
        var app = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var service = Directory.CreateDirectory(Path.Combine(_root, "service", "es")).Parent!.FullName;
        File.Copy(desktop, Path.Combine(app, "WindowsBase.dll"));
        File.Copy(standIn, Path.Combine(service, "WindowsBase.dll"));
        File.WriteAllText(Path.Combine(service, "es", "OpenNetLimit.Service.resources.dll"), "texts");

        foreach (var order in new[] { new[] { app, service }, [service, app] })
        {
            var package = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
            Run(shell, $"{Functions("build-release.ps1")}\nAdd-Publish '{order[0]}' '{package}'\nAdd-Publish '{order[1]}' '{package}'");

            Assert.Equal(["OpenNetLimit.Service.resources.dll", "WindowsBase.dll"],
                Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order());
            Assert.Equal(new FileInfo(desktop).Length, new FileInfo(Path.Combine(package, "WindowsBase.dll")).Length);
            Assert.True(File.Exists(Path.Combine(package, "es", "OpenNetLimit.Service.resources.dll")));
        }
    }

    private string OtherWriter(string shell, string? administrator = null) =>
        Run(shell, $"{Functions("Install-Service.ps1")}\nGet-OtherWriter '{Service}' '{administrator ?? Me.Value}'");

    private string InnoSetupFrom(string shell, params string[] compilers) => Run(shell, $$"""
        {{Functions("build-release.ps1")}}
        try { Find-InnoSetup @({{string.Join(", ", compilers.Select(path => $"'{path}'"))}}) } catch { $_.Exception.Message }
        """);

    private string FakeCompiler(string name, string says)
    {
        var path = Path.Combine(_root, name + ".cmd");
        File.WriteAllText(path, $"@echo off\r\necho {says}\r\nexit /b 2\r\n");
        return path;
    }

    private void LockServiceFolder(bool nameMe = true)
    {
        Directory.CreateDirectory(Path.Combine(Service, "runtimes"));
        File.WriteAllText(Path.Combine(Service, "OpenNetLimit.Service.exe"), "");
        File.WriteAllText(Path.Combine(Service, "runtimes", "WinDivert.dll"), "");
        const InheritanceFlags Everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in nameMe ? [LocalSystem, Administrators, Me] : new[] { LocalSystem, Administrators })
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, Everything, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(CreatorOwner, FileSystemRights.FullControl, Everything, PropagationFlags.InheritOnly, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, Everything, PropagationFlags.None, AccessControlType.Allow));
        // An elevated account's new folders belong to Administrators, so say who owns it.
        security.SetOwner(Me);
        new DirectoryInfo(Service).SetAccessControl(security);
    }

    private static void Allow(string path, SecurityIdentifier account, FileSystemRights rights)
    {
        if (Directory.Exists(path))
        {
            var security = new DirectoryInfo(path).GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(account, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
            return;
        }
        var file = new FileInfo(path).GetAccessControl();
        file.AddAccessRule(new FileSystemAccessRule(account, rights, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(file);
    }

    private static string NameOf(SecurityIdentifier account) => account.Translate(typeof(NTAccount)).Value;

    private static string Script(string name) => Path.Combine(RepoFiles.Root, "scripts", name);

    /// <summary>PowerShell that defines the functions of one of the scripts without running the rest of it.</summary>
    private static string Functions(string script) => $$"""
        $tree = [Management.Automation.Language.Parser]::ParseFile('{{Script(script)}}', [ref] $null, [ref] $null)
        $tree.FindAll({ $args[0] -is [Management.Automation.Language.FunctionDefinitionAst] }, $false) | ForEach-Object { . ([scriptblock]::Create($_.Extent.Text)) }
        """;

    private string Run(string shell, string script)
    {
        if (shell == "pwsh.exe")
            Assert.SkipUnless((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Any(folder => File.Exists(Path.Combine(folder, shell))), "Needs PowerShell 7.");
        var file = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(file, "$ErrorActionPreference = 'Stop'\n[Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + script, new UTF8Encoding(true));
        var start = new ProcessStartInfo(shell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        // Windows PowerShell can't load PowerShell 7's modules, which a test run started from there puts on its path.
        start.Environment.Remove("PSModulePath");
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output + errors.GetAwaiter().GetResult());
        return output.Trim('\r', '\n', '\uFEFF');
    }
}
