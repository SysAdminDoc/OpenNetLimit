using System.Diagnostics;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.Diagnostics;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// <c>onl data remove</c> on a temp folder and a service that isn't real. Nothing here may touch
/// this PC's own ProgramData folder or service.
/// </summary>
public sealed class DataCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("onl-data-").FullName;
    private readonly string _folder;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly List<string> _steps = [];
    private readonly List<string> _links = [];
    private bool _running = true;
    private bool _stops = true;
    private bool _serviceAnswers = true;
    private string? _refused;

    public DataCommandTests()
    {
        _folder = Path.Combine(_root, "OpenNetLimit");
        Directory.CreateDirectory(Path.Combine(_folder, "plugins"));
        File.WriteAllText(Path.Combine(_folder, "rules.json"), "[]");
        File.WriteAllText(Path.Combine(_folder, "traffic.db"), "history");
        File.WriteAllText(Path.Combine(_folder, "plugins", "hook.json"), "{}");
    }

    [Fact]
    public async Task Remove_DeletesTheFolder_AndNothingBesideIt()
    {
        var other = Path.Combine(_root, "Other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "keep.txt"), "keep");
        File.SetAttributes(Path.Combine(_folder, "rules.json"), FileAttributes.ReadOnly);

        Assert.Equal(0, await RunAsync(["remove"]));

        Assert.False(Directory.Exists(_folder));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(other, "keep.txt")));
        Assert.Contains(_folder, _output.ToString());
        Assert.Empty(_error.ToString());
    }

    [Fact]
    public async Task Remove_AsksForBothSavedKeysWhileTheServiceRuns_ThenStopsIt()
    {
        await RunAsync(["remove"]);

        Assert.Equal(["CLEAR_API_KEY, files there: True", "CLEAR_VIRUSTOTAL_KEY, files there: True", "stop, files there: True"], _steps);
        Assert.Contains("no saved keys", _output.ToString());
    }

    [Theory]
    [InlineData("CLEAR_API_KEY", "an API key with `onl api-key set`", "VirusTotal")]
    [InlineData("CLEAR_VIRUSTOTAL_KEY", "a VirusTotal key with `onl virustotal-key set`", "api-key")]
    public async Task Remove_WhenTheServiceKeepsOneKey_RemovesTheRestAndNamesThatOne(string refused, string named, string notNamed)
    {
        _refused = refused;

        Assert.Equal(2, await RunAsync(["remove"]));

        Assert.False(Directory.Exists(_folder));
        Assert.Contains(named, _error.ToString());
        Assert.DoesNotContain(notNamed, _error.ToString());
        Assert.Contains("it didn't", _error.ToString());
    }

    [Fact]
    public async Task Remove_WithoutAdministratorRights_SaysSoAndTouchesNothing()
    {
        Assert.Equal(1, await RunAsync(["remove"], administrator: false));

        AssertUntouched();
        Assert.Contains("Administrator terminal", _error.ToString());
    }

    [Theory]
    [InlineData]
    [InlineData("wipe")]
    [InlineData("remove", "rules")]
    public async Task AnythingButRemove_ShowsTheUsage_AndTouchesNothing(params string[] args)
    {
        Assert.Equal(1, await RunAsync(args));

        AssertUntouched();
        Assert.Contains(DataCommand.Usage, _error.ToString());
    }

    [Fact]
    public async Task Remove_WhenTheFolderIsALink_RefusesAndLeavesWhatItPointsAt()
    {
        var target = Path.Combine(_root, "Elsewhere");
        Directory.Move(_folder, target);
        Link(_folder, target);

        Assert.Equal(1, await RunAsync(["remove"]));

        Assert.True(File.Exists(Path.Combine(target, "rules.json")));
        Assert.True(Directory.Exists(_folder));
        Assert.Empty(_steps);
        Assert.Contains("is a link", _error.ToString());
    }

    [Fact]
    public async Task Remove_WithALinkInsideTheFolder_TakesTheLinkAndLeavesWhatItPointsAt()
    {
        var target = Path.Combine(_root, "Elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        Link(Path.Combine(_folder, "plugins", "linked"), target);

        Assert.Equal(0, await RunAsync(["remove"]));

        Assert.False(Directory.Exists(_folder));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
    }

    [Theory]
    [InlineData("OpenNetLimit")]
    [InlineData("")]
    [InlineData(@"{root}")]
    [InlineData(@"{root}\OpenNetLimit\..")]
    [InlineData(@"{root}\OpenNetLimit\")]
    [InlineData(@"{root}\OpenNetLimit\plugins")]
    [InlineData(@"\OpenNetLimit")]
    public async Task Remove_WhenThePathIsntTheDataFolder_Refuses(string folder)
    {
        Assert.Equal(1, await RunAsync(["remove"], folder: folder.Replace("{root}", _root)));

        AssertUntouched();
        Assert.Contains("isn't where OpenNetLimit keeps its data", _error.ToString());
    }

    [Fact]
    public async Task Remove_WhenTheServiceDoesntStop_DeletesNothing()
    {
        _stops = false;

        Assert.Equal(1, await RunAsync(["remove"]));

        Assert.True(File.Exists(Path.Combine(_folder, "rules.json")));
        Assert.Contains("didn't stop", _error.ToString());
    }

    [Theory]
    [InlineData(false, false, "isn't running")]
    [InlineData(true, false, "it didn't")]
    public async Task Remove_WhenTheKeyMayStillBeThere_RemovesTheRestAndSaysSo(bool running, bool answers, string reason)
    {
        (_running, _serviceAnswers) = (running, answers);

        Assert.Equal(2, await RunAsync(["remove"]));

        Assert.False(Directory.Exists(_folder));
        Assert.Contains("an API key with `onl api-key set` or a VirusTotal key with `onl virustotal-key set`", _error.ToString());
        Assert.Contains(reason, _error.ToString());
    }

    [Fact]
    public async Task Remove_WithAFileStillOpen_NamesItAndFails()
    {
        using var open = new FileStream(Path.Combine(_folder, "traffic.db"), FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Equal(1, await RunAsync(["remove"]));

        Assert.Contains("traffic.db", _error.ToString());
        Assert.DoesNotContain("Removed", _output.ToString());
    }

    [Fact]
    public async Task Remove_WaitsForAFileThatComesFree()
    {
        var open = new FileStream(Path.Combine(_folder, "traffic.db"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var removing = RunAsync(["remove"], patience: TimeSpan.FromSeconds(60));
        Assert.False(removing.IsCompleted);
        open.Dispose();

        Assert.Equal(0, await removing);
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public async Task Remove_WithNothingThere_SaysSo()
    {
        Directory.Delete(_folder, recursive: true);

        Assert.Equal(0, await RunAsync(["remove"]));

        Assert.Contains("doesn't exist", _output.ToString());
    }

    [Fact]
    public void ItWorksOnTheFolderTheServiceUses()
    {
        var folder = DataCommand.Target.ThisPc().DataFolder;

        Assert.Equal(DiagnoseBundle.ServiceDataFolder, folder);
        Assert.Null(DataCommand.Problem(folder));
    }

    private Task<int> RunAsync(string[] args, bool administrator = true, string? folder = null, TimeSpan patience = default) =>
        DataCommand.RunAsync(args, new DataCommand.Target
        {
            DataFolder = folder ?? _folder,
            IsAdministrator = administrator,
            ServiceIsRunning = () => _running,
            StopService = () =>
            {
                Note("stop");
                _running = !_stops;
            },
            Patience = patience
        }, _output, _error, (command, _) =>
        {
            Note(command);
            return _serviceAnswers ? Task.FromResult((command != _refused, "")) : throw new TimeoutException();
        }, TestContext.Current.CancellationToken);

    private void Note(string step) =>
        _steps.Add($"{step}, files there: {File.Exists(Path.Combine(_folder, "rules.json"))}");

    private void AssertUntouched()
    {
        Assert.Empty(_steps);
        Assert.Empty(_output.ToString());
        Assert.Equal(3, Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>A junction, which unlike a symbolic link needs no administrator rights to make.</summary>
    private void Link(string link, string target)
    {
        _links.Add(link);
        using var cmd = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;
        cmd.WaitForExit();
        Assert.Equal(0, cmd.ExitCode);
    }

    public void Dispose()
    {
        // Directory.Delete with recursive stops at a link.
        foreach (var link in _links.Where(Directory.Exists))
            Directory.Delete(link);
        Directory.Delete(_root, recursive: true);
    }
}
