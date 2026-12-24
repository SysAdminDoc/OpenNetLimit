using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// Anyone on the PC may ask which rule decides, so asking over and over can't make the service check
/// signatures over and over. The signer cache here is the service's own, with the check counted.
/// </summary>
public sealed class RuleExplainCostTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("onl-explain-").FullName;
    private readonly ConcurrentQueue<string> _checked = new();
    private readonly ConcurrentQueue<string> _lookedUp = new();
    private readonly AuthenticodeSignerCache _signers;
    private readonly Core.Interfaces.ITrafficMonitor _monitor;
    private readonly RuleEngine _rules;
    private readonly RestApiRouter _router;
    private readonly PipeServer _pipe;

    public RuleExplainCostTests()
    {
        _signers = new AuthenticodeSignerCache(path =>
        {
            _checked.Enqueue(path);
            return Path.GetFileName(path).StartsWith("chrome", StringComparison.Ordinal) ? "Google LLC" : "Valve Corp.";
        });
        (_monitor, _rules, _router) = RestApiRouterTests.CreateRouter();
        _rules.PublisherResolver = path =>
        {
            _lookedUp.Enqueue(path);
            return _signers.GetCachedPublisher(path);
        };
        _rules.PublisherUnchecked = _signers.IsUnchecked;
        _pipe = new PipeServer(_monitor, _rules, new BandwidthAlertTracker(_monitor), new ControlPlaneState(),
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Program(string name)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, name);
        return path;
    }

    private BandwidthRule SignedBy(string publisher)
    {
        var rule = new BandwidthRule
        {
            Name = publisher, ProcessPath = Path.Combine(_folder, "*"), PublisherFilter = publisher, DownloadBytesPerSecond = 65_536
        };
        _rules.AddRule(rule);
        return rule;
    }

    private Task<RestApiResponse> AskRest(string program) => _router.HandleAsync(new RestApiRequest(
        "GET", "/api/v1/rules/explain", "?process=" + Uri.EscapeDataString(program), string.Empty, IsLoopback: true, ApiKey: null));

    /// <summary>The rule both ways of asking say decides, or null for none.</summary>
    private async Task<Guid?> Decides(string program)
    {
        var reply = await AskRest(program);
        Assert.Equal(200, reply.StatusCode);
        Assert.Equal(reply.Body, await _pipe.ProcessCommandAsync("EXPLAIN_RULES", program, CancellationToken.None));
        using var json = JsonDocument.Parse(reply.Body);
        var deciding = Assert.Single(json.RootElement.EnumerateArray()).GetProperty("decidingRule");
        return deciding.ValueKind == JsonValueKind.Null ? null : deciding.GetGuid();
    }

    [Fact]
    public async Task AskingOverAndOverAboutARunningProgram_ChecksItsSignatureOnce()
    {
        var (chrome, steam) = (Program("chrome.exe"), Program("steam.exe"));
        _monitor.RecordBytes(100, "chrome", 1_000, false, chrome);
        _monitor.RecordBytes(101, "steam", 1_000, false, steam);
        var (google, valve) = (SignedBy("Google LLC"), SignedBy("Valve Corp."));

        // The first answers come before the check in the background is done.
        for (int i = 0; i < 400 && (_signers.IsUnchecked(chrome) || _signers.IsUnchecked(steam)); i++)
        {
            await AskRest("chrome");
            await AskRest("steam");
            await Task.Delay(25);
        }
        for (int i = 0; i < 100; i++)
        {
            // Each gets its own answer, however they take turns.
            Assert.Equal(google.Id, await Decides("chrome"));
            Assert.Equal(valve.Id, await Decides("steam"));
            Assert.Equal(google.Id, await Decides(chrome));
        }

        Assert.Equal(new[] { chrome, steam }, _checked.Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AskingAboutFilesThatAreNotRunning_NeverStartsACheck()
    {
        var chrome = Program("chrome.exe");
        _monitor.RecordBytes(100, "chrome", 1_000, false, chrome);
        var google = SignedBy("Google LLC");
        Assert.Equal("Google LLC", _signers.GetVerifiedPublisher(chrome));

        for (int i = 0; i < 50; i++)
        {
            Assert.Null(await Decides(Program($"chrome{i}.exe")));
            Assert.Null(await Decides(Path.Combine(_folder, $"made-up{i}.exe")));
        }

        Assert.Empty(_lookedUp);
        Assert.Equal(chrome, Assert.Single(_checked));
        Assert.Equal(google.Id, await Decides(chrome));

        // One that ran before was checked then, and the answer goes by that.
        var ranBefore = Program("chrome-old.exe");
        _signers.GetVerifiedPublisher(ranBefore);
        Assert.Equal(google.Id, await Decides(ranBefore));
    }

    [Fact]
    public async Task AChangeToTheRules_IsInTheNextAnswer()
    {
        var chrome = Program("chrome.exe");
        _monitor.RecordBytes(100, "chrome", 1_000, false, chrome);
        _signers.GetVerifiedPublisher(chrome);
        var google = SignedBy("Google LLC");
        Assert.Equal(google.Id, await Decides("chrome"));

        var first = new BandwidthRule { Name = "First", ProcessName = "chrome", Priority = 5, Action = RuleAction.Block };
        _rules.AddRule(first);
        Assert.Equal(first.Id, await Decides("chrome"));

        first.Enabled = false;
        _rules.UpdateRule(first);
        Assert.Equal(google.Id, await Decides("chrome"));

        _rules.RemoveRule(google.Id);
        Assert.Null(await Decides("chrome"));
        first.Enabled = true;
        first.ProfileName = "Gaming";
        _rules.UpdateRule(first);
        Assert.Null(await Decides("chrome"));
        _rules.ActiveProfile = "Gaming";
        Assert.Equal(first.Id, await Decides("chrome"));
    }

    [Fact]
    public async Task ANameLongerThanAnyProgramHas_IsRefused()
    {
        var longest = @"C:\" + new string('a', 1021);
        Assert.Null(await Decides(longest));

        var reply = await AskRest(longest + "a");
        var piped = await _pipe.ProcessCommandAsync("EXPLAIN_RULES", longest + "a", CancellationToken.None);

        Assert.Equal(400, reply.StatusCode);
        Assert.Contains("1024", reply.Body);
        Assert.Contains("\"error\"", piped);
        Assert.Contains("1024", piped);
    }
}
