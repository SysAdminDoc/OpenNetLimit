using System.Net;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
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
    private Dictionary<uint, long> Transfer(uint[] processes, bool wholePc = false, int seconds = 14, int counted = 10,
        bool upload = false)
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
                    if (!_limiter.TryReserve(processId, Packet, upload, wholePc, MaxDelay, out var delay))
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

    /// <summary>Uses up a new limit and a second more, which the next packet waits for.</summary>
    private void OweASecond(uint processId) =>
        Assert.True(_limiter.TryReserve(processId, (int)(new TokenBucket(Limit).CapacityBytes + Limit), isUpload: false, MaxDelay, out _));

    private TimeSpan NextWait(uint processId)
    {
        Assert.True(_limiter.TryReserve(processId, Packet, isUpload: false, MaxDelay, out var delay));
        return delay;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FourProcessesOfAProgram_GetTheLimitOnceBetweenThem(bool upload)
    {
        OpenFour();
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit, UploadBytesPerSecond = Limit });

        var got = Transfer([1, 2, 3, 4], upload: upload);

        Assert.InRange(got.Values.Sum() / 10.0, Limit * 0.9, Limit * 1.1);
    }

    [Fact]
    public void LimitEachProcess_GivesEveryOneTheWholeLimit()
    {
        OpenFour();
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit, LimitEachProcess = true });

        var got = Transfer([1, 2, 3, 4]);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, Limit * 0.9, Limit * 1.1));
    }

    [Fact]
    public void AProcessStartedLater_JoinsTheLimitInsteadOfAddingOne()
    {
        _rules.AddRule(new BandwidthRule { ProcessPath = @"C:\Apps\browser.exe", DownloadBytesPerSecond = Limit });
        Open(1, "browser", @"C:\Apps\browser.exe");
        OweASecond(1);

        // Windows writes the same path in another case now and then.
        Open(2, "browser", @"c:\apps\Browser.exe");

        var wait = NextWait(2);
        Assert.True(wait > TimeSpan.FromMilliseconds(900), $"It waited {wait} behind a second's worth from the other process.");
    }

    [Theory]
    [InlineData("one", @"C:\Games\one.exe", "two", @"C:\Games\two.exe")]
    // Two games that both come with a launcher.exe.
    [InlineData("launcher", @"C:\Games\A\launcher.exe", "launcher", @"C:\Games\B\launcher.exe")]
    public void ARuleOnAFolder_GivesEachProgramInItTheLimit(string first, string firstPath, string second, string secondPath)
    {
        Open(1, first, firstPath);
        Open(2, second, secondPath);
        _rules.AddRule(new BandwidthRule { ProcessPath = @"C:\Games\*", DownloadBytesPerSecond = Limit });

        var got = Transfer([1, 2]);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, Limit * 0.9, Limit * 1.1));
    }

    [Fact]
    public void AProcessThatExits_LeavesTheOthersTheirDebt()
    {
        OpenFour();
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit });
        OweASecond(1);

        _flows.ForgetHeldProcess(1);

        var wait = NextWait(2);
        Assert.True(wait > TimeSpan.FromMilliseconds(900), $"The others started over: {wait}.");
    }

    [Fact]
    public void ANewRate_ReachesEveryProcessOnce()
    {
        OpenFour();
        var rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit };
        _rules.AddRule(rule);
        Transfer([1, 2, 3, 4], seconds: 2, counted: 1);

        var faster = rule.Clone();
        faster.DownloadBytesPerSecond = Limit * 2;
        _rules.UpdateRule(faster);
        var got = Transfer([1, 2, 3, 4]);

        Assert.InRange(got.Values.Sum() / 10.0, Limit * 1.8, Limit * 2.2);
    }

    [Fact]
    public void TurningOnLimitEachProcess_SplitsTheLimitWithoutABurst()
    {
        OpenFour();
        var rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit };
        _rules.AddRule(rule);
        OweASecond(1);

        var each = rule.Clone();
        each.LimitEachProcess = true;
        _rules.UpdateRule(each);

        // The debt stays, and from here what one sends is no longer the others' to wait for.
        Assert.True(_limiter.TryReserve(1, (int)Limit / 2, isUpload: false, MaxDelay, out _));
        Assert.InRange(NextWait(1), TimeSpan.FromMilliseconds(1450), TimeSpan.FromMilliseconds(1550));
        Assert.InRange(NextWait(2), TimeSpan.FromMilliseconds(950), TimeSpan.FromMilliseconds(1050));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(4u)]
    public void TurningOffLimitEachProcess_KeepsTheLongestWait(uint owes)
    {
        // Whichever process came first gave its limit to the others, so one that had sent nothing
        // let the rest start over at full speed.
        OpenFour();
        var rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit, LimitEachProcess = true };
        _rules.AddRule(rule);
        OweASecond(owes);

        var shared = rule.Clone();
        shared.LimitEachProcess = false;
        _rules.UpdateRule(shared);

        Assert.InRange(NextWait(2), TimeSpan.FromMilliseconds(950), TimeSpan.FromMilliseconds(1050));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangingTheOptionWhileNothingIsConnected_CountsOnceTheyConnectAgain(bool turnsOn)
    {
        var rule = new BandwidthRule { ProcessName = "browser", DownloadBytesPerSecond = Limit, LimitEachProcess = !turnsOn };
        _rules.AddRule(rule);
        OpenFour();
        Assert.Equal(!turnsOn, _limiter.ShareOf(1) != _limiter.ShareOf(2));

        // Pausing the engine forgets every connection but no process.
        _flows.Clear();
        var changed = rule.Clone();
        changed.LimitEachProcess = turnsOn;
        _rules.UpdateRule(changed);
        OpenFour();

        Assert.Equal(turnsOn, _limiter.ShareOf(1) != _limiter.ShareOf(2));
    }

    [Fact]
    public void EachSvchost_HasAShareOfItsOwn()
    {
        const string svchost = @"C:\Windows\System32\svchost.exe";
        Open(1, "svchost", svchost);
        Open(2, "svchost", svchost);
        Open(3, "browser", @"C:\Apps\browser.exe");
        Open(4, "browser", @"C:\Apps\browser.exe");
        _reconciler.Reconcile();

        Assert.NotEqual(_limiter.ShareOf(1), _limiter.ShareOf(2));
        Assert.Equal(_limiter.ShareOf(3), _limiter.ShareOf(4));
    }

    private const long Slow = 100 * 1024;

    private static BandwidthRule Cap(long slow = Slow, bool eachProcess = false, int priority = 0, int? port = null) => new()
    {
        ProcessName = "browser",
        Action = RuleAction.Allow,
        Priority = priority,
        LimitEachProcess = eachProcess,
        RemotePortFilter = port,
        Quota = new QuotaConfig { LimitBytes = 1, OnExceeded = QuotaAction.Throttle, ThrottleBytesPerSecond = slow }
    };

    /// <summary>Uses up the rules' data caps, and returns what two processes of the program get then.</summary>
    private double SlowedTotal(params BandwidthRule[] caps)
    {
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var quotas = new QuotaTracker(_rules, monitor);
        var reconciler = new RuleReconciler(_rules, _limiter, _flows, quotas);
        foreach (var cap in caps)
            _rules.AddRule(cap);
        Open(1, "browser", @"C:\Apps\browser.exe");
        Open(2, "browser", @"C:\Apps\browser.exe");
        monitor.RecordBytes(1, "browser", 5_000, isUpload: false);
        quotas.Update();
        reconciler.Reconcile();
        Assert.All(new uint[] { 1, 2 }, processId => Assert.True(_limiter.HasQuotaThrottle(processId)));

        return Transfer([1, 2]).Values.Sum() / 10.0;
    }

    [Fact]
    public void AUsedUpDataCap_SlowsTheProgramAsAWhole() =>
        Assert.InRange(SlowedTotal(Cap()), Slow * 0.9, Slow * 1.1);

    [Fact]
    public void AUsedUpDataCapForEachProcess_SlowsEachOne() =>
        Assert.InRange(SlowedTotal(Cap(eachProcess: true)), Slow * 1.8, Slow * 2.2);

    [Fact]
    public void AUsedUpDataCapOnAPort_IsOneForAllItMatches() =>
        Assert.InRange(SlowedTotal(Cap(eachProcess: true, port: 443)), Slow * 0.9, Slow * 1.1);

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void OfTwoUsedUpDataCaps_TheSharedOneHolds(int eachPriority, int sharedPriority)
    {
        double total = SlowedTotal(Cap(eachProcess: true, priority: eachPriority), Cap(Slow * 3 / 2, priority: sharedPriority));

        Assert.True(total <= Slow * 3 / 2 * 1.1, $"Together they got {total:F0} B/s past a cap of {Slow * 3 / 2}.");
    }

    [Fact]
    public void UnderAFullWholePcLimit_AProgramTakesOneShareHoweverManyProcessesItHas()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        OpenFour();
        Open(9, "game", @"C:\Games\game.exe");

        var got = Transfer([1, 2, 3, 4, 9], wholePc: true);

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

        var got = Transfer([1, 2, 3, 4, 9], wholePc: true);

        Assert.All(got.Values, bytes => Assert.InRange(bytes / 10.0, Limit * 0.17, Limit * 0.23));
    }

    [Fact]
    public void AHighPriority_CountsForTheProgramsOneShare()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        _rules.AddRule(new BandwidthRule { ProcessName = "browser", Action = RuleAction.Allow, TrafficPriority = TrafficPriority.High });
        OpenFour();
        Open(9, "game", @"C:\Games\game.exe");

        var got = Transfer([1, 2, 3, 4, 9], wholePc: true);

        Assert.InRange((got.Values.Sum() - got[9]) / (double)got[9], 3, 5);
    }

    [Fact]
    public void AReusedProcessId_TakesNoShareOfTheOldProgram()
    {
        _limiter.SetPcLimit(new WholePcLimit { DownloadBytesPerSecond = Limit });
        OpenFour();
        _flows.ForgetHeldProcess(4);
        Open(4, "game", @"C:\Games\game.exe");

        var got = Transfer([1, 2, 3, 4], wholePc: true);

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

        var got = Transfer([1, 2]);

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
