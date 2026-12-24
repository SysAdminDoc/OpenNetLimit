using System.Security.AccessControl;
using System.Security.Principal;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>Which rules are on a program that's gone. Only a file missing from a fixed drive that's there counts.</summary>
public sealed class MissingProgramsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"onl-gone-{Guid.NewGuid():N}");
    private string Program => Path.Combine(_folder, "app-1.2.3", "chat.exe");

    public MissingProgramsTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Program)!);
        File.WriteAllText(Program, "");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static bool IsGone(BandwidthRule rule) => MissingPrograms.IsGone(rule, _ => DriveType.Fixed);

    [Fact]
    public void AFileThatWasThere_IsGoneOnceItOrItsFolderIs()
    {
        var rule = new BandwidthRule { ProcessPath = Program };
        Assert.False(IsGone(rule));
        // A name beside the path doesn't keep it: the path decides which program the rule is on.
        rule.ProcessName = "chat";

        File.Delete(Program);
        Assert.True(IsGone(rule));

        Directory.Delete(Path.GetDirectoryName(Program)!);
        Assert.True(IsGone(rule));
    }

    [Fact]
    public void ARuleThatCanCoverAnotherFile_IsNeverGone()
    {
        File.Delete(Program);

        Assert.False(IsGone(new BandwidthRule { ProcessName = "chat" }));
        Assert.False(IsGone(new BandwidthRule { ServiceName = "BITS" }));
        Assert.False(IsGone(new BandwidthRule { ProcessPath = Path.Combine(_folder, "app-*", "chat.exe") }));
        Assert.False(IsGone(new BandwidthRule { ProcessPath = Path.Combine(_folder, "app-1.2.3", "ch?t.exe") }));
        Assert.False(IsGone(new BandwidthRule { ProcessPath = Path.Combine(_folder, "nothing", "*") }));
        Assert.False(IsGone(new BandwidthRule { ProcessPath = Program, PublisherFilter = "Chat Inc." }));
        // The folder is there, so it isn't gone. It just isn't a program.
        Assert.False(IsGone(new BandwidthRule { ProcessPath = _folder }));
    }

    [Theory]
    [InlineData(@"\\server\share\chat.exe")]
    [InlineData(@"\\?\C:\nowhere\chat.exe")]
    [InlineData(@"\\.\C:\nowhere\chat.exe")]
    [InlineData(@"\Device\HarddiskVolume9\chat.exe")]
    [InlineData("\"C:\\nowhere\\chat.exe\"")]
    [InlineData("C:/nowhere/chat.exe")]
    [InlineData(@"C:\nowhere\..\nowhere\chat.exe")]
    [InlineData(@"C:nowhere\chat.exe")]
    [InlineData(@"nowhere\chat.exe")]
    [InlineData(@"%ProgramFiles%\chat.exe")]
    [InlineData("chat.exe")]
    public void APathThatIsntOneOnALocalDriveAsWritten_IsNeverLookedFor(string path)
    {
        Assert.False(MissingPrograms.IsGone(new BandwidthRule { ProcessPath = path },
            root => throw new InvalidOperationException($"Looked at {root}")));
    }

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.NoRootDirectory)]
    [InlineData(DriveType.Unknown)]
    public void AFileMissingFromAnyOtherDrive_CouldBeBackWithIt(DriveType type)
    {
        File.Delete(Program);
        Assert.False(MissingPrograms.IsGone(new BandwidthRule { ProcessPath = Program }, _ => type));
    }

    [Fact]
    public void ADriveThatIsntPluggedIn_SaysNothing()
    {
        var used = DriveInfo.GetDrives().Select(drive => drive.Name[0]).ToHashSet();
        var unplugged = Enumerable.Range('D', 23).Select(letter => (char)letter).First(letter => !used.Contains(letter));

        Assert.False(MissingPrograms.IsGone(new BandwidthRule { ProcessPath = $@"{unplugged}:\Games\game.exe" }));
    }

    [Fact]
    public void AFolderThisUserCantLookInto_SaysNothing()
    {
        // Another user's own folder, where their programs often are.
        var folder = new DirectoryInfo(Path.GetDirectoryName(Program)!);
        var access = folder.GetAccessControl();
        var closed = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.ReadData | FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        access.AddAccessRule(closed);
        folder.SetAccessControl(access);
        try
        {
            Assert.False(File.Exists(Program));
            Assert.False(IsGone(new BandwidthRule { ProcessPath = Program }));
        }
        finally
        {
            access.RemoveAccessRule(closed);
            folder.SetAccessControl(access);
        }
    }

    [Fact]
    public void AProgramReachedThroughALink_IsLookedForWhereTheLinkGoes()
    {
        var link = Path.Combine(_folder, "current");
        DataFolderAccessTests.CreateJunction(link, Path.GetDirectoryName(Program)!);
        var rule = new BandwidthRule { ProcessPath = Path.Combine(link, "chat.exe") };
        try
        {
            Assert.False(IsGone(rule));
            File.Delete(Program);
            Assert.True(IsGone(rule));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private const string TwoRules = """
        [{"id":"11111111-1111-1111-1111-111111111111","processPath":"C:\\Old\\chat.exe","action":"Limit","quota":null},
         {"id":"22222222-2222-2222-2222-222222222222","processName":"steam","action":"Block","quota":null}]
        """;

    private readonly List<string> _sent = [];
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    private MissingRules.Send Service(string rules, bool deletes = true) => (method, path, _) =>
    {
        _sent.Add($"{method} {path}");
        return Task.FromResult(method == HttpMethod.Get ? (true, rules) : (deletes, deletes ? """{"ok":true}""" : "needs a key"));
    };

    [Fact]
    public async Task RulesMissing_ListsOnlyThose_AsTheServiceSentThem()
    {
        string? printed = null;

        Assert.Equal(0, await MissingRules.ListAsync(true, Service(TwoRules), json => printed = json, _error, rule => rule.ProcessPath is not null));

        Assert.Equal("""[{"id":"11111111-1111-1111-1111-111111111111","processPath":"C:\\Old\\chat.exe","action":"Limit","quota":null}]""", printed);
        Assert.Equal(["GET /api/v1/rules"], _sent);
    }

    [Fact]
    public async Task RemoveMissing_RemovesEachOne_AndNoOther()
    {
        Assert.Equal(0, await MissingRules.RemoveAsync(true, Service(TwoRules), _out, _error, rule => rule.ProcessPath is not null));

        Assert.Equal(["GET /api/v1/rules", "DELETE /api/v1/rules/11111111-1111-1111-1111-111111111111"], _sent);
        Assert.Contains(@"C:\Old\chat.exe", _out.ToString());

        _sent.Clear();
        Assert.Equal(0, await MissingRules.RemoveAsync(true, Service(TwoRules), _out, _error, _ => false));
        Assert.Equal(["GET /api/v1/rules"], _sent);
    }

    [Fact]
    public async Task RemoveMissing_StopsAndSaysWhy_WhenTheServiceRefuses()
    {
        Assert.Equal(1, await MissingRules.RemoveAsync(true, Service(TwoRules, deletes: false), _out, _error, _ => true));

        Assert.Equal(2, _sent.Count);
        Assert.Contains("needs a key", _error.ToString());
        Assert.Empty(_out.ToString());
    }

    [Fact]
    public async Task AnotherPcsRules_ArentComparedWithThisPcsDrives()
    {
        Assert.Equal(1, await MissingRules.ListAsync(false, Service(TwoRules), _ => Assert.Fail("Printed a list."), _error, _ => true));
        Assert.Equal(1, await MissingRules.RemoveAsync(false, Service(TwoRules), _out, _error, _ => true));

        Assert.Empty(_sent);
        Assert.Contains("OPENNETLIMIT_API_URL", _error.ToString());
        Assert.True(LocalPipeTransport.IsThisPc("http://127.0.0.1:47719"));
        Assert.True(LocalPipeTransport.IsThisPc("http://localhost:47719"));
        Assert.False(LocalPipeTransport.IsThisPc("http://192.168.1.20:47719"));
    }

    [Theory]
    [InlineData("rules remove")]
    [InlineData("rules remove 11111111-1111-1111-1111-111111111111 --missing")]
    public async Task TheCommandLine_TakesAnIdOrMissing_NeverBothOrNeither(string commandLine) =>
        Assert.Equal(1, await OpenNetLimit.CLI.Program.Main(commandLine.Split(' ')));
}
