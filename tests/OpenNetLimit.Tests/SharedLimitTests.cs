using System.Net;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// One limit for all the processes of a program. A browser or a game launcher downloads in several
/// at once, and each used to get the whole limit.
/// </summary>
public sealed class SharedLimitTests
{
    private const long Limit = 1024 * 1024;
    private const int Packet = 1460;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(2);

    private long _nowMs = 1_000_000;
    private readonly RuleEngine _rules = new();
    private readonly FlowTracker _flows = new();
    private readonly ProcessRateLimiter _limiter;
    private readonly RuleReconciler _reconciler;

    public SharedLimitTests()
    {
        _limiter = new ProcessRateLimiter(() => _nowMs);
        _reconciler = new RuleReconciler(_rules, _limiter, _flows);
        _rules.OnRulesChanged += _reconciler.ReconcileAfterRuleChange;
    }

    private void Open(uint processId, string name, string? path) =>
        _flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), (ushort)(40_000 + processId),
            IPAddress.Parse("93.184.216.34"), 443), processId, name, path);

    private void OpenFour(string path = @"C:\Apps\browser.exe")
    {
        for (uint processId = 1; processId <= 4; processId++)
            Open(processId, "browser", path);
    }

    /// <summary>
    /// Every process asks for all it can get for <paramref name="seconds"/>, and gets counted what
    /// leaves in the last <paramref name="counted"/> of them, past the burst a new limit lets through.
    /// </summary>
    private Dictionary<uint, long> Download(uint[] processes, bool wholePc = false, int seconds = 14, int counted = 10)
    {
        var got = processes.ToDictionary(p => p, _ => 0L);
        long start = _nowMs, from = start + (seconds - counted) * 1000, end = start + seconds * 1000;
        while (_nowMs < end)
        {
            foreach (var processId in processes)
            {
                // Up to 4 MB/s each, so any one of them could fill the limit alone.
                for (int i = 0; i < 29; i++)
                {
                    if (!_limiter.TryReserve(processId, Packet, isUpload: false, wholePc, MaxDelay, out var delay))
                        break;
                    var leaves = _nowMs + delay.TotalMilliseconds;
                    if (leaves >= from && leaves < end)
                        got[processId] += Packet;
                }
            }
            _nowMs += 10;
        }
        return got;
    }

    [Fact]
    public void FourProcessesOfAProgram_GetTheLimitOnceBetweenThem()
    {
        OpenFour();
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit });

        var got = Download([1, 2, 3, 4]);

        Assert.InRange(got.Values.Sum() / 10.0, Limit * 0.9, Limit * 1.1);
    }

    [Fact]
    public void LimitEachProcess_GivesEveryOneTheWholeLimit()
    {
        OpenFour();
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit, LimitEachProcess = true });

        var got = Download([1, 2, 3, 4]);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, Limit * 0.9, Limit * 1.1));
    }

    [Fact]
    public void AProcessStartedLater_JoinsTheLimitInsteadOfAddingOne()
    {
        _rules.AddRule(new BandwidthRule { ProcessPath = @"C:\Apps\browser.exe", DownloadBytesPerSecond = Limit });
        Open(1, "browser", @"C:\Apps\browser.exe");
        Assert.True(_limiter.TryReserve(1, (int)Limit * 2, isUpload: false, MaxDelay, out _));

        // Windows writes the same path in another case now and then.
        Open(2, "browser", @"c:\apps\Browser.exe");

        Assert.True(_limiter.TryReserve(2, Packet, isUpload: false, MaxDelay, out var delay));
        Assert.True(delay > TimeSpan.FromMilliseconds(900), $"It waited {delay} behind a second's worth from the other process.");
    }

    [Fact]
    public void ARuleOnAFolder_GivesEachProgramInItTheLimit()
    {
        Open(1, "one", @"C:\Games\one.exe");
        Open(2, "two", @"C:\Games\two.exe");
        _rules.AddRule(new BandwidthRule { ProcessPath = @"C:\Games\*", DownloadBytesPerSecond = Limit });

        var got = Download([1, 2]);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, Limit * 0.9, Limit * 1.1));
    }

    [Fact]
    public void AProcessThatExits_LeavesTheOthersTheirDebt()
    {
        OpenFour();
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit });
        Assert.True(_limiter.TryReserve(1, (int)Limit * 2, isUpload: false, MaxDelay, out _));

        _flows.ForgetHeldProcess(1);

        Assert.True(_limiter.TryReserve(2, Packet, isUpload: false, MaxDelay, out var delay));
        Assert.True(delay > TimeSpan.FromMilliseconds(900), $"The others started over: {delay}.");
    }

    [Fact]
    public void ANewRate_ReachesEveryProcessOnce()
    {
        OpenFour();
        var rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit };
        _rules.AddRule(rule);
        Download([1, 2, 3, 4], seconds: 2, counted: 1);

        var faster = rule.Clone();
        faster.DownloadBytesPerSecond = Limit * 2;
        _rules.UpdateRule(faster);
        var got = Download([1, 2, 3, 4]);

        Assert.InRange(got.Values.Sum() / 10.0, Limit * 1.8, Limit * 2.2);
    }

    [Fact]
    public void TurningOnLimitEachProcess_SplitsTheLimitWithoutABurst()
    {
        OpenFour();
        var rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit };
        _rules.AddRule(rule);
        Assert.True(_limiter.TryReserve(1, (int)Limit * 2, isUpload: false, MaxDelay, out _));

        var each = rule.Clone();
        each.LimitEachProcess = true;
        _rules.UpdateRule(each);

        // The debt stays, and from here what one sends is no longer the others' to wait for.
        Assert.True(_limiter.TryReserve(1, (int)Limit / 2, isUpload: false, MaxDelay, out var first));
        Assert.True(_limiter.TryReserve(2, Packet, isUpload: false, MaxDelay, out var second));
        Assert.True(first > TimeSpan.FromMilliseconds(1400), $"Process 1 waits {first}.");
        Assert.InRange(second, TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(1100));
    }

    [Fact]
    public void AUsedUpDataCap_SlowsTheProgramAsAWhole()
    {
        const long slow = 100 * 1024;
        _limiter.SetQuotaThrottle(1, slow, "cap");
        _limiter.SetQuotaThrottle(2, slow, "cap");

        var got = Download([1, 2]);

        Assert.InRange(got.Values.Sum() / 10.0, slow * 0.9, slow * 1.1);
    }

    [Fact]
    public void UnderAFullWholePcLimit_AProgramTakesOneShareHoweverManyProcessesItHas()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        OpenFour();
        Open(9, "game", @"C:\Games\game.exe");

        var got = Download([1, 2, 3, 4, 9], wholePc: true);

        Assert.InRange(got[9] / 10.0, Limit * 0.45, Limit * 0.55);
        Assert.InRange(got.Values.Sum() / 10.0, Limit * 0.9, Limit * 1.1);
    }

    [Fact]
    public void UnderAFullWholePcLimit_LimitEachProcessTakesAShareForEach()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", Action = RuleAction.Allow, LimitEachProcess = true });
        OpenFour();
        Open(9, "game", @"C:\Games\game.exe");

        var got = Download([1, 2, 3, 4, 9], wholePc: true);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, Limit * 0.17, Limit * 0.23));
    }

    [Fact]
    public void AHighPriority_CountsForTheProgramsOneShare()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", Action = RuleAction.Allow, TrafficPriority = TrafficPriority.High });
        OpenFour();
        Open(9, "game", @"C:\Games\game.exe");

        var got = Download([1, 2, 3, 4, 9], wholePc: true);

        Assert.InRange((got.Values.Sum() - got[9]) / (double)got[9], 3, 5);
    }

    [Fact]
    public void AReusedProcessId_TakesNoShareOfTheOldProgram()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        OpenFour();
        _flows.ForgetHeldProcess(4);
        Open(4, "game", @"C:\Games\game.exe");

        var got = Download([1, 2, 3, 4], wholePc: true);

        Assert.InRange(got[4] / 10.0, Limit * 0.45, Limit * 0.55);
    }

    [Fact]
    public void AnEachProcessDataCap_UnderASharedLimit_SlowsEachProcessOnItsOwn()
    {
        const long slow = 100 * 1024;
        // What the reconciler sets: the rule's limit for all of them, the slowdown for each.
        foreach (uint processId in new uint[] { 1, 2 })
        {
            _limiter.SetLimit(processId, Limit, 0, "rule");
            _limiter.SetQuotaThrottle(processId, slow, sharedBy: null);
        }

        var got = Download([1, 2]);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, slow * 0.9, slow * 1.1));
        Assert.True(_limiter.TryGetLimit(1, out var shown, out _));
        Assert.Equal(slow, shown);
    }

    [Fact]
    public void RulesAdd_EachProcess_SetsIt()
    {
        var with = OpenNetLimit.CLI.Program.BuildAddRuleBody(["--process", "browser", "--download", "512", "--each-process"], TextWriter.Null)!;
        var without = OpenNetLimit.CLI.Program.BuildAddRuleBody(["--process", "browser", "--download", "512"], TextWriter.Null)!;

        Assert.Equal(true, with["limitEachProcess"]);
        Assert.False(without.ContainsKey("limitEachProcess"));
    }

    [Fact]
    public void ARuleSavedBeforeTheOption_LoadsAndShares()
    {
        var rule = JsonSerializer.Deserialize<BandwidthRule>(
            """{"processName":"browser","action":0,"downloadBytesPerSecond":1048576}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.False(rule.LimitEachProcess);
        rule.LimitEachProcess = true;
        Assert.True(rule.Clone().LimitEachProcess);
    }
}
