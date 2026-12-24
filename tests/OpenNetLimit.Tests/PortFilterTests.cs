using System.Net;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

/// <summary>A rule's remote ports: one, a range, or a list of both, written the same way everywhere.</summary>
public sealed class PortFilterTests
{
    [Theory]
    [InlineData("443", "443", new[] { 443 }, new[] { 1, 442, 444, 65535 })]
    [InlineData("27015-27050", "27015-27050", new[] { 27015, 27030, 27050 }, new[] { 27014, 27051 })]
    [InlineData("80,443,8000-8100", "80, 443, 8000-8100", new[] { 80, 443, 8000, 8050, 8100 }, new[] { 79, 81, 442, 7999, 8101 })]
    [InlineData(" 8000 - 8100 , 80 ", "8000-8100, 80", new[] { 80, 8000, 8100 }, new[] { 81, 7999 })]
    [InlineData("1-65535", "1-65535", new[] { 1, 65535 }, new[] { 0 })]
    [InlineData("10-100, 20-30, 40-41", "10-100, 20-30, 40-41", new[] { 10, 25, 35, 41, 50, 100 }, new[] { 9, 101 })]
    [InlineData("80-80", "80", new[] { 80 }, new[] { 79, 81 })]
    // Out of order, overlapping, next to each other and one inside another.
    [InlineData("500-600, 10-20, 15-30, 31, 520-530, 90", "500-600, 10-20, 15-30, 31, 520-530, 90", new[] { 10, 20, 25, 30, 31, 90, 500, 525, 600 }, new[] { 9, 32, 89, 91, 499, 601 })]
    public void Ports_AreReadAsWritten_AndCoverWhatTheySay(string text, string shown, int[] covered, int[] not)
    {
        var ports = PortFilter.Parse(text);

        Assert.Null(ports.Error);
        Assert.Equal(shown, ports.Text);
        Assert.All(covered, port => Assert.True(ports.Contains(port), $"{port} isn't covered"));
        Assert.All(not, port => Assert.False(ports.Contains(port), $"{port} is covered"));
    }

    [Theory]
    [InlineData("", PortFilterProblem.Missing, "")]
    [InlineData("  ", PortFilterProblem.Missing, "")]
    [InlineData("80,,443", PortFilterProblem.Missing, "")]
    [InlineData("80, 443,", PortFilterProblem.Missing, "")]
    [InlineData("http", PortFilterProblem.NotAPort, "http")]
    [InlineData("80;443", PortFilterProblem.NotAPort, "80;443")]
    [InlineData("80 443", PortFilterProblem.NotAPort, "80 443")]
    [InlineData("80, 8000-", PortFilterProblem.NotAPort, "8000-")]
    [InlineData("-5", PortFilterProblem.NotAPort, "-5")]
    [InlineData("1-2-3", PortFilterProblem.NotAPort, "1-2-3")]
    [InlineData("+80", PortFilterProblem.NotAPort, "+80")]
    [InlineData("0", PortFilterProblem.OutOfRange, "0")]
    [InlineData("443, 65536", PortFilterProblem.OutOfRange, "65536")]
    [InlineData("8000-70000", PortFilterProblem.OutOfRange, "70000")]
    [InlineData("99999999999999", PortFilterProblem.OutOfRange, "99999999999999")]
    [InlineData("80, 8100-8000", PortFilterProblem.Backwards, "8100-8000")]
    public void PortsThatCantBeRight_SayWhichPartAndWhy_AndCoverNothing(string text, PortFilterProblem problem, string part)
    {
        var ports = PortFilter.Parse(text);

        Assert.Equal((problem, part), (ports.Problem, ports.WrongPart));
        Assert.Contains(part, ports.Error);
        Assert.Equal(text, ports.Text);
        Assert.DoesNotContain(Enumerable.Range(0, 65536), ports.Contains);
    }

    [Fact]
    public void EachMistake_HasItsOwnMessage() =>
        Assert.Equal(5, new[] { "", "80,,443", "http", "70000", "8100-8000" }.Select(text => PortFilter.Parse(text).Error).Distinct().Count());

    [Theory]
    [InlineData("443", "443", true)]
    [InlineData("80, 443", "443", true)]
    [InlineData("443", "80, 443", false)]
    [InlineData("8000-8100", "8010-8020, 8100", true)]
    [InlineData("8000-8100", "8010-8101", false)]
    [InlineData("8000-8050, 8051-8100", "8040-8060", true)]
    [InlineData("80", "http", false)]
    [InlineData("http", "80", false)]
    [InlineData("http", "http", true)]
    public void Covers_IsTrueOnlyWhenEveryPortIsInIt(string wider, string narrower, bool covers) =>
        Assert.Equal(covers, PortFilter.Parse(wider).Covers(PortFilter.Parse(narrower)));

    [Fact]
    public void AnOldRulesFile_LoadsAndSavesItsPortsAsNumbers_AndAListAsText()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-ports-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {"version":1,"rules":[
                {"processName":"a","remotePortFilter":443},
                {"processName":"b","remotePortFilter":"80, 443, 8000-8100"},
                {"processName":"c","remotePortFilter":"8443"},
                {"processName":"d","remotePortFilter":70000},
                {"processName":"e","remotePortFilter":"8100-8000"},
                {"processName":"f","remotePortFilter":null},
                {"processName":"g"}]}
                """);
            var engine = new RuleEngine();
            engine.LoadRules(path);
            engine.SaveRules(path);

            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(["443", "\"80, 443, 8000-8100\"", "8443", "70000", "\"8100-8000\"", "null", "null"],
                saved.RootElement.GetProperty("rules").EnumerateArray().Select(rule => rule.GetProperty("remotePortFilter").GetRawText()));

            // One saved wrong covers nothing and can still be turned off, and it isn't taken on a new rule.
            var wrong = engine.GetAllRules()[4].Clone();
            Assert.False(wrong.MatchesConnection(null, 8050, "Tcp"));
            wrong.Enabled = false;
            engine.UpdateRule(wrong);
            wrong.Id = Guid.NewGuid();
            Assert.Contains("8100-8000", Assert.Throws<ArgumentException>(() => engine.AddRule(wrong)).Message);
        }
        finally
        {
            File.Delete(path);
            File.Delete(RuleEngine.RemovedRulesPath(path));
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("443.5")]
    [InlineData("[80,443]")]
    [InlineData("""{"from":80}""")]
    public void AnythingButANumberOrText_IsntReadAsPorts(string json) =>
        Assert.Throws<JsonException>(() => new RuleEngine().ImportRules($$"""[{"processName":"a","remotePortFilter":{{json}}}]"""));

    [Fact]
    public void ARuleOnAList_CoversItsPortsOnly_AndCostsAPacketNoMemory()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "game", RemotePortFilter = PortFilter.Parse("80, 443, 27015-27050"), DownloadBytesPerSecond = 1024 });
        var remote = IPAddress.Parse("93.184.216.34");
        BandwidthRule? On(int port) => engine.FindMatchingRuleReadOnly("game", null, remote, port, "Udp", null, null);

        Assert.All(new[] { 80, 443, 27015, 27032, 27050 }, port => Assert.NotNull(On(port)));
        Assert.All(new[] { 81, 27014, 27051 }, port => Assert.Null(On(port)));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int port = 27000; port < 27100; port++)
            engine.FindMatchingRuleReadOnly("game", null, remote, port, "Udp", null, null);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [InlineData("443", "443")]
    [InlineData("27015-27050", "\"27015-27050\"")]
    [InlineData("80,443,8000-8100", "\"80, 443, 8000-8100\"")]
    public void RulesAdd_SendsOnePortAsANumber_AndMoreAsText(string port, string sent)
    {
        var error = new StringWriter();
        var body = Cli.BuildAddRuleBody(["--process", "game", "--action", "Block", "--port", port], error, DateTime.UtcNow);

        Assert.Equal(string.Empty, error.ToString());
        Assert.Equal(sent, JsonSerializer.Serialize(body!["remotePortFilter"]));
    }

    [Theory]
    [InlineData("8100-8000", "backwards")]
    [InlineData("80,70000", "70000")]
    [InlineData("80,,443", "comma")]
    [InlineData("80,http", "\"http\" isn't a port")]
    public void RulesAdd_RefusesPortsThatCantBeRight_AndSaysWhy(string port, string why)
    {
        var error = new StringWriter();

        Assert.Null(Cli.BuildAddRuleBody(["--process", "game", "--action", "Block", "--port", port], error, DateTime.UtcNow));

        Assert.Contains("--port", error.ToString());
        Assert.Contains(why, error.ToString());
    }
}
