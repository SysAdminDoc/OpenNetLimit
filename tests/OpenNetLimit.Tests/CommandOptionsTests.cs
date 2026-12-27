using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

/// <summary>
/// What onl does with something it wasn't meant to be given. A dropped option used to leave a rule
/// on all of an app's traffic with nothing said.
/// </summary>
public sealed class CommandOptionsTests
{
    [Theory]
    [InlineData("--process game --action Block --prot Udp", "--prot")]
    [InlineData("--process game --action Block --ip", "--ip")]
    [InlineData("--process game --action Block --port --metered-only", "--port")]
    [InlineData("--process game --action Block --protocol", "--protocol")]
    [InlineData("--process game --action Block 443", "443")]
    [InlineData("--process game --action Block --port 80 --port 443", "--port")]
    [InlineData("--process game --action Block --name", "--name")]
    [InlineData("--process game --action Block --ip=10.0.0.1", "--ip=10.0.0.1")]
    public void RulesAdd_WithAnArgumentItCantUse_AddsNothingAndNamesIt(string commandLine, string named)
    {
        var error = new StringWriter();

        Assert.Null(Cli.BuildAddRuleBody(commandLine.Split(' '), error));
        Assert.Contains(named, error.ToString());
    }

    [Theory]
    [InlineData("pc-limit off --download", "--download")]
    [InlineData("rules export --group Games", "--group")]
    [InlineData("rules list chrome", "chrome")]
    [InlineData("rules missing chrome", "chrome")]
    [InlineData("connections log --pid 4", "--pid")]
    [InlineData("status --json", "--json")]
    [InlineData("resume --stay-paused", "--stay-paused")]
    [InlineData("ask off now", "now")]
    [InlineData("AUTO-PAUSE List all", "all")]
    [InlineData("profile list Work", "Work")]
    [InlineData("groups list Work", "Work")]
    [InlineData("data remove rules", "rules")]
    public async Task ACommandThatTakesNothingMore_StopsAtAnExtraWordAndNamesIt(string commandLine, string named)
    {
        var error = new StringWriter();
        var args = commandLine.Split(' ');

        var words = Assert.IsType<int>(Cli.WordsOfPlainCommand(args));

        Assert.Null(OpenNetLimit.CLI.CommandOptions.Parse(args[words..], error));
        Assert.Contains(named, error.ToString());
        // Before anything is sent to the service.
        Assert.Equal(1, await Cli.Main(args));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("pc-limit off")]
    [InlineData("ask on")]
    [InlineData("data remove")]
    public void ACommandThatTakesNothingMore_GoesAheadWithNothingMore(string commandLine)
    {
        var args = commandLine.Split(' ');
        Assert.Equal(args.Length, Cli.WordsOfPlainCommand(args));
    }

    [Theory]
    [InlineData("pc-limit set --download 100")]
    [InlineData("connections open --pid 4")]
    [InlineData("groups Work")]
    [InlineData("rules")]
    [InlineData("profile use Work")]
    public void ACommandThatReadsItsOwnArguments_IsLeftToIt(string commandLine) =>
        Assert.Null(Cli.WordsOfPlainCommand(commandLine.Split(' ')));

    [Theory]
    [InlineData("--ip", "")]
    [InlineData("--ip", "ten")]
    [InlineData("--ip", "10.0.0.0/99")]
    [InlineData("--protocol", "tpc")]
    [InlineData("--domain", "https://example.com/")]
    [InlineData("--domain", "cdn*.example.com")]
    [InlineData("--group", " ")]
    public void RulesAdd_WithAValueThatCouldNeverMatch_AddsNothing(string option, string value)
    {
        var error = new StringWriter();

        var body = Cli.BuildAddRuleBody(["--process", "game", "--action", "Block", option, value], error);

        Assert.Null(body);
        Assert.Contains(option, error.ToString());
    }

    [Fact]
    public void RulesAdd_WithEveryOption_SendsThemAll()
    {
        var error = new StringWriter();

        var body = Cli.BuildAddRuleBody(
            ["--process", "game", "--DOWNLOAD", "10", "--upload", "20", "--action", "Limit", "--priority", "high", "--group", "Games",
             "--profile", "Evening", "--name", "Game cap", "--protocol", "udp", "--ip", "10.0.0.0/8", "--port", "443", "--domain", "*.example.com",
             "--country", "us", "--publisher", "Contoso Ltd.", "--duration", "1h", "--metered-only", "--network", "Home", "--network", "Work"], error);

        Assert.Empty(error.ToString());
        Assert.NotNull(body);
        Assert.Equal(17, body.Count);
        Assert.Equal(10_240L, body["downloadBytesPerSecond"]);
        Assert.Equal("10.0.0.0/8", body["remoteAddressFilter"]);
        Assert.Equal(new[] { "Home", "Work" }, body["networkNames"]);
    }

    [Theory]
    [InlineData("top", "--days", "all")]
    [InlineData("top", "--limit", "0")]
    [InlineData("daily", "--days", "-3")]
    [InlineData("daily", "--hours", "5")]
    [InlineData("hourly", "--proces", "steam")]
    [InlineData("weekly", "--days", "7")]
    public void Stats_WithAnOptionItCantUse_AsksForNothing(string period, string option, string value)
    {
        var error = new StringWriter();

        Assert.Null(Cli.StatsPath([period, option, value], error));
        Assert.StartsWith("Error: ", error.ToString());
    }

    [Fact]
    public void Stats_PassesItsSpanOn()
    {
        Assert.Equal("/api/v1/stats/daily?processName=steam&days=90&format=csv",
            Cli.StatsPath(["daily", "--process", "steam", "--days", "90", "--csv"], TextWriter.Null));
        Assert.Equal("/api/v1/stats/top?days=7&limit=5", Cli.StatsPath(["top", "--limit", "5"], TextWriter.Null));
    }

    [Theory]
    [InlineData("block", "--download", "5")]
    [InlineData("allow", "--uplod", "5")]
    [InlineData("limit", "--download")]
    public void AnAnswer_WithAnOptionItCantUse_IsntSent(string choice, params string[] options)
    {
        var error = new StringWriter();

        Assert.Null(Cli.AskAnswerBody(["1b4e28ba-2fa1-11d2-883f-0016d3cca427", choice, .. options], error));
        Assert.StartsWith("Error: ", error.ToString());
    }

    [Fact]
    public void PcLimit_WithATypo_IsntSet()
    {
        var error = new StringWriter();

        Assert.Null(Cli.PcLimitBody(["--download", "500", "--uplod", "100"], error));
        Assert.Contains("--uplod", error.ToString());
    }

    [Fact]
    public async Task Import_FromAFileThatIsntThere_SaysSoInsteadOfWaitingForInput()
    {
        var error = new StringWriter();

        var rules = await Cli.ReadImportAsync(@"C:\no\such\rules.json", new ThrowingReader(), inputRedirected: true, error);

        Assert.Null(rules);
        Assert.Contains(@"C:\no\such\rules.json", error.ToString());
    }

    [Fact]
    public async Task Import_WithNoFileAndNothingPipedIn_SaysWhatItNeeds()
    {
        var error = new StringWriter();

        Assert.Null(await Cli.ReadImportAsync(null, new ThrowingReader(), inputRedirected: false, error));
        Assert.Contains("file", error.ToString());
    }

    [Theory]
    [InlineData(false, false, "Error: import file exceeds 1024KB limit")]
    [InlineData(false, true, "Error: stdin input exceeds 1024KB limit")]
    [InlineData(true, false, "Error: the setup file is too big for a restore, which takes up to 1024KB")]
    [InlineData(true, true, "Error: the setup file is too big for a restore, which takes up to 1024KB")]
    public async Task AFileOverTheLimit_IsRefused_InTheWordsOfTheCommand(bool restore, bool piped, string expected)
    {
        var tooBig = new string(' ', 1024 * 1024 + 1);
        var file = Path.Combine(Path.GetTempPath(), $"onl-too-big-{Guid.NewGuid():N}.json");
        if (!piped)
            await File.WriteAllTextAsync(file, tooBig);
        var error = new StringWriter();
        try
        {
            Assert.Null(await Cli.ReadImportAsync(piped ? null : file, new StringReader(tooBig), inputRedirected: true, error, restore));
        }
        finally
        {
            File.Delete(file);
        }

        Assert.Equal(expected + Environment.NewLine, error.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-")]
    public async Task Import_ReadsWhatsPipedIn(string? file)
    {
        var rules = await Cli.ReadImportAsync(file, new StringReader("[]"), inputRedirected: true, TextWriter.Null);

        Assert.Equal("[]", rules);
    }

    [Theory]
    [InlineData(null, "http://127.0.0.1:47719")]
    [InlineData("  ", "http://127.0.0.1:47719")]
    [InlineData("http://10.0.0.5:47719/", "http://10.0.0.5:47719")]
    [InlineData("10.0.0.5:47719", null)]
    [InlineData("ftp://10.0.0.5", null)]
    public void TheServiceAddress_IsAnHttpOneOrAnError(string? configured, string? expected)
    {
        var error = new StringWriter();

        Assert.Equal(expected, Cli.ServiceUrl(configured, error));
        Assert.Equal(expected is null, error.ToString().Length > 0);
    }

    [Theory]
    [InlineData("add", "My", "Game")]
    [InlineData("set", "game,bad*name")]
    [InlineData("on", "game")]
    public void AutoPause_WithANameItCantUse_LeavesTheListAlone(params string[] args)
    {
        var error = new StringWriter();

        Assert.Null(Cli.ApplyAutoPauseArgs(new() { Processes = ["cod"] }, args, error));
        Assert.StartsWith("Error: ", error.ToString());
    }

    private sealed class ThrowingReader : TextReader
    {
        public override int Read(char[] buffer, int index, int count) => throw new InvalidOperationException("read the input");
        public override Task<int> ReadBlockAsync(char[] buffer, int index, int count) => throw new InvalidOperationException("read the input");
    }
}
