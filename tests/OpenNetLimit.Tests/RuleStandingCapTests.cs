using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.CLI;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>What a used-up data cap does to the answer about which rule decides, checked against the engine.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class RuleStandingCapTests
{
    private const string ChromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    private const string OldChromePath = @"C:\Old\chrome.exe";
    private const string SvchostPath = @"C:\Windows\System32\svchost.exe";
    private const long Fast = 1_000_000;
    private const long Slow = 10_240;
    private static readonly NetworkState Home = new() { NetworkNames = ["Home WiFi"] };

    private static BandwidthRule Rule(string name, RuleAction action = RuleAction.Allow, long download = 0, long upload = 0,
        QuotaConfig? cap = null, int? port = null, bool eachProcess = false, string process = "chrome") => new()
    {
        Name = name, ProcessName = process, Action = action, DownloadBytesPerSecond = download, UploadBytesPerSecond = upload,
        Quota = cap, RemotePortFilter = port, LimitEachProcess = eachProcess
    };

    private static QuotaConfig Blocks() => new() { LimitBytes = 1, OnExceeded = QuotaAction.Block };

    private static QuotaConfig SlowsTo(long bytesPerSecond) =>
        new() { LimitBytes = 1, OnExceeded = QuotaAction.Throttle, ThrottleBytesPerSecond = bytesPerSecond };

    /// <summary>The answer for chrome with every cap in the rules used up.</summary>
    private static RuleExplanation Explain(params BandwidthRule[] rules) =>
        RuleStandings.Explain(rules, WithEveryCapUsedUp(rules), "chrome", ChromePath);

    private static RuleMoment WithEveryCapUsedUp(BandwidthRule[] rules) =>
        new(DateTime.UtcNow, null, "Default", rules.Where(r => r.Quota is not null).Select(r => r.Id).ToHashSet());

    /// <summary>Asserts which rule decides and each one's state, for one program and for the list on its own.</summary>
    private static void AssertDecides(BandwidthRule decides, BandwidthRule[] rules, params RuleState[] states)
    {
        var answer = Explain(rules);
        Assert.Equal(decides.Name, rules.Single(r => r.Id == answer.DecidingRule).Name);
        Assert.Equal(states, answer.Rules.Select(s => s.State));
        Assert.Equal(states, RuleStandings.Of(rules, WithEveryCapUsedUp(rules)).Select(s => s.State));
    }

    [Fact]
    public void AUsedUpCapThatBlocks_DecidesFromTheBottomOfTheList()
    {
        var fast = Rule("Fast", RuleAction.Limit, Fast);
        var web = Rule("Web", RuleAction.Limit, Fast, port: 443);
        var cap = Rule("Cap", cap: Blocks());

        AssertDecides(cap, [web, fast, cap], RuleState.Overridden, RuleState.Overridden, RuleState.DataCapBlocks);
        Assert.All(Explain(web, fast, cap).Rules.Take(2), s => Assert.Equal(cap.Id, s.OverriddenBy));

        // It counts for everything the program does, not only the port its rule names.
        var webCap = Rule("Web cap", cap: Blocks(), port: 443);
        AssertDecides(webCap, [fast, webCap], RuleState.Overridden, RuleState.DataCapBlocks);
        // Of two, the first is the one the engine stops at.
        var second = Rule("Second", cap: Blocks());
        AssertDecides(cap, [cap, second], RuleState.DataCapBlocks, RuleState.Overridden);
    }

    [Fact]
    public void AUsedUpCapThatSlows_DecidesOnlyWhenItIsLowerBothWays()
    {
        var both = Rule("Both", RuleAction.Limit, Fast, Fast);
        var downOnly = Rule("Down only", RuleAction.Limit, Fast);
        var slow = Rule("Slow", cap: SlowsTo(Slow));
        var mild = Rule("Mild", cap: SlowsTo(Fast * 2));

        AssertDecides(slow, [both, slow], RuleState.Overridden, RuleState.DataCapSlows);
        AssertDecides(slow, [downOnly, slow], RuleState.Overridden, RuleState.DataCapSlows);
        AssertDecides(slow, [Rule("Allow"), slow], RuleState.Overridden, RuleState.DataCapSlows);
        // Downloads stay at the rule's limit, and the cap holds the uploads it says nothing about.
        AssertDecides(downOnly, [downOnly, mild], RuleState.Applies, RuleState.DataCapSlows);
        AssertDecides(both, [both, mild], RuleState.Applies, RuleState.DataCapSlows);
        // The tightest of two is the one in force.
        AssertDecides(slow, [both, mild, slow], RuleState.Overridden, RuleState.Overridden, RuleState.DataCapSlows);
        Assert.All(Explain(both, mild, slow).Rules.Take(2), s => Assert.Equal(slow.Id, s.OverriddenBy));
    }

    [Fact]
    public void ALimitTheProcessesShare_StillCountsNextToASlowdownEachOneGets()
    {
        var shared = Rule("Shared", RuleAction.Limit, Fast);
        var eachCap = Rule("Each", cap: SlowsTo(Slow), eachProcess: true);

        AssertDecides(eachCap, [shared, eachCap], RuleState.Applies, RuleState.DataCapSlows);
        AssertDecides(eachCap, [Rule("Each too", RuleAction.Limit, Fast, eachProcess: true), eachCap],
            RuleState.Overridden, RuleState.DataCapSlows);
        // A second cap that's shared holds all of them to one slowdown.
        AssertDecides(eachCap, [shared, eachCap, Rule("Shared cap", cap: SlowsTo(Slow * 2))],
            RuleState.Overridden, RuleState.DataCapSlows, RuleState.Overridden);
    }

    [Fact]
    public void ABlockRule_LeavesASlowdownNothingToDo_ButForWhatAnEarlierRuleLetsThrough()
    {
        var block = Rule("Block", RuleAction.Block);
        var slow = Rule("Slow", cap: SlowsTo(Slow));
        var web = Rule("Web", port: 443);
        var firefox = Rule("Firefox", RuleAction.Limit, Fast, process: "firefox");

        AssertDecides(block, [block, slow], RuleState.Applies, RuleState.Overridden);
        AssertDecides(block, [web, block, slow], RuleState.Applies, RuleState.Applies, RuleState.DataCapSlows);
        // Its own cap changes nothing about a Block rule either.
        var capped = Rule("Capped block", RuleAction.Block, cap: SlowsTo(Slow));
        AssertDecides(capped, [capped], RuleState.Applies);
        // A rule for another program lets nothing of this one through.
        var listed = RuleStandings.Of([firefox, block, slow], WithEveryCapUsedUp([firefox, block, slow]));
        Assert.Equal([RuleState.Applies, RuleState.Applies, RuleState.Overridden], listed.Select(s => s.State));
    }

    [Fact]
    public void ACapThatOnlyWarnsOrIsNotInForce_ChangesNothing()
    {
        var fast = Rule("Fast", RuleAction.Limit, Fast);
        var warns = Rule("Warns", cap: new QuotaConfig { LimitBytes = 1, OnExceeded = QuotaAction.WarnOnly });
        var noSlowdown = Rule("Without a speed", cap: SlowsTo(0));
        var night = Rule("Later", cap: Blocks());
        night.ActiveFrom = DateTime.UtcNow.AddHours(1);
        var off = Rule("Off", cap: Blocks());
        off.Enabled = false;

        AssertDecides(fast, [fast, warns, noSlowdown, night, off],
            RuleState.Applies, RuleState.Overridden, RuleState.Overridden, RuleState.Waiting, RuleState.Off);
        var cap = Rule("Cap", cap: Blocks());
        var notUsedUp = RuleStandings.Explain([fast, cap], new RuleMoment(DateTime.UtcNow, null, "Default", new HashSet<Guid>()),
            "chrome", ChromePath);
        Assert.Equal(fast.Id, notUsedUp.DecidingRule);
        Assert.Equal(RuleState.Overridden, notUsedUp.Rules[1].State);
    }

    [Fact]
    public void ACapOnOneCopy_DoesNotSpeakForTheOthersInTheList()
    {
        var everyChrome = Rule("Every chrome", RuleAction.Limit, Fast);
        var oneCopy = Rule("One copy", cap: Blocks());
        (oneCopy.ProcessName, oneCopy.ProcessPath) = (null, ChromePath);

        var listed = RuleStandings.Of([everyChrome, oneCopy], WithEveryCapUsedUp([everyChrome, oneCopy]));

        Assert.Equal([RuleState.Applies, RuleState.DataCapBlocks], listed.Select(s => s.State));
        AssertDecidesFor(ChromePath, oneCopy);
        AssertDecidesFor(OldChromePath, everyChrome);

        void AssertDecidesFor(string path, BandwidthRule decides) => Assert.Equal(decides.Id, RuleStandings.Explain(
            [everyChrome, oneCopy], WithEveryCapUsedUp([everyChrome, oneCopy]), "chrome", path).DecidingRule);
    }

    /// <summary>The real limiter, and what the reconciler asked it for.</summary>
    private sealed class PolicyRecorder : ProcessRateLimiter, IRateLimiter
    {
        public Dictionary<uint, (long Download, long Upload, string? SharedBy)> Limits { get; } = [];
        public Dictionary<uint, (long Rate, string? SharedBy)> Slowdowns { get; } = [];

        void IRateLimiter.SetLimit(uint processId, long downloadBytesPerSecond, long uploadBytesPerSecond, string? sharedBy)
        {
            Limits[processId] = (downloadBytesPerSecond, uploadBytesPerSecond, sharedBy);
            SetLimit(processId, downloadBytesPerSecond, uploadBytesPerSecond, sharedBy);
        }

        void IRateLimiter.SetQuotaThrottle(uint processId, long bytesPerSecond, string? sharedBy)
        {
            Slowdowns[processId] = (bytesPerSecond, sharedBy);
            SetQuotaThrottle(processId, bytesPerSecond, sharedBy);
        }
    }

    private enum When { Always, Off, Expired, Later, InHours, OnThisNetwork, OnAnotherNetwork, OnMetered, OtherProfile, ThisProfile }
    private enum Cap { None, NotUsedUp, Blocks, Slows, SlowsLittle, Warns }

    /// <summary>One of everything a rule can say, every combination once.</summary>
    private static IEnumerable<BandwidthRule> EveryKindOfRule() =>
        from action in Enum.GetValues<RuleAction>()
        from when in Enum.GetValues<When>()
        from cap in Enum.GetValues<Cap>()
        from port in new int?[] { null, 443 }
        from eachProcess in new[] { false, true }
        from direction in new[] { RuleDirection.Both, RuleDirection.Download }
        select Make(action, when, cap, port, eachProcess, direction);

    private static BandwidthRule Make(RuleAction action, When when, Cap cap, int? port, bool eachProcess, RuleDirection direction)
    {
        var rule = new BandwidthRule
        {
            Action = action, RemotePortFilter = port, LimitEachProcess = eachProcess, Direction = direction,
            Enabled = when != When.Off,
            ActiveUntil = when == When.Expired ? DateTime.UtcNow.AddHours(-1) : null,
            ActiveFrom = when == When.Later ? DateTime.UtcNow.AddHours(1) : null,
            Schedule = when == When.InHours ? new RuleSchedule { ActiveDays = Enum.GetValues<DayOfWeek>() } : null,
            NetworkNames = when switch { When.OnThisNetwork => ["Home WiFi"], When.OnAnotherNetwork => ["Office"], _ => null },
            MeteredOnly = when == When.OnMetered,
            ProfileName = when switch { When.OtherProfile => "Gaming", When.ThisProfile => "Default", _ => null },
            Quota = cap switch
            {
                Cap.None => null,
                Cap.NotUsedUp => new QuotaConfig { LimitBytes = 1_000_000, OnExceeded = QuotaAction.Block },
                Cap.Blocks => new QuotaConfig { LimitBytes = 500, OnExceeded = QuotaAction.Block },
                Cap.Warns => new QuotaConfig { LimitBytes = 500, OnExceeded = QuotaAction.WarnOnly },
                _ => new QuotaConfig
                {
                    LimitBytes = 500, OnExceeded = QuotaAction.Throttle, ThrottleBytesPerSecond = cap == Cap.Slows ? Slow : Slow * 20
                }
            }
        };
        return rule;
    }

    /// <summary>
    /// The answer against <c>RuleReconciler.PolicyFor</c>, the one place that sets limits: every kind
    /// of rule, first and last among others, with real caps used up by real traffic. What the answer
    /// says is in force has to add up to exactly what each process got.
    /// </summary>
    [Fact]
    public void TheAnswer_IsWhatTheReconcilerEnforces_WithCapsUsedUp()
    {
        var random = new Random(20261224);
        T Pick<T>(params T[] choices) => choices[random.Next(choices.Length)];
        string? Publisher(string path) => path == ChromePath ? "Google LLC" : null;
        (uint Id, string Name, string Path, string[]? Services)[] programs =
        [
            (1, "chrome", ChromePath, null), (2, "chrome", OldChromePath, null),
            (3, "steam", @"C:\Program Files\Steam\steam.exe", null), (4, "svchost", SvchostPath, ["DoSvc", "BITS"])
        ];
        var kinds = EveryKindOfRule().ToList();
        var seen = new Dictionary<string, int>();
        void Count(string what) => seen[what] = seen.GetValueOrDefault(what) + 1;

        BandwidthRule On(BandwidthRule rule)
        {
            switch (random.Next(8))
            {
                case 0: rule.ProcessPath = ChromePath; break;
                case 1: rule.ProcessPath = @"C:\Program Files\*"; break;
                case 2: rule.ServiceName = Pick("DoSvc", "BITS"); break;
                case 3: rule.ProcessName = "steam"; break;
                case 4: rule.ProcessName = "chrome"; rule.PublisherFilter = "Google LLC"; break;
                default: rule.ProcessName = "chrome"; break;
            }
            // Some above the slowdowns, some below, and some of them equal.
            rule.DownloadBytesPerSecond = Pick(0, Slow / 2, Slow, Slow * 5, Slow * 100);
            rule.UploadBytesPerSecond = Pick(0, Slow / 2, Slow, Slow * 5, Slow * 100);
            rule.Priority = random.Next(4);
            return rule;
        }

        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var hosts = new FakeServiceHosts();
        var flows = new FlowTracker();
        foreach (var (id, name, path, services) in programs)
        {
            if (services is not null)
                hosts.Set(id, services);
            flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), (ushort)(40_000 + id),
                IPAddress.Parse("93.184.216.34"), 443), id, name, path);
        }
        // The caps count by the same services the rules match on.
        using var counted = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, hosts);
        foreach (var (id, name, path, _) in programs)
            counted.RecordBytes(id, name, 1_000, isUpload: false, path);

        foreach (var kind in kinds)
        for (int round = 0; round < 9; round++)
        {
            var engine = new RuleEngine { Network = Home, PublisherResolver = Publisher };
            var focus = On(kind.Clone());
            focus.Id = Guid.NewGuid();
            // Above the others, below them, then anywhere.
            focus.Priority = (round % 3) switch { 0 => 9, 1 => -1, _ => focus.Priority };
            engine.AddRule(focus);
            for (int i = random.Next(1, 5); i > 0; i--)
            {
                // Most of the others are in force, so they do meet.
                var other = Make(Pick(Enum.GetValues<RuleAction>()), random.Next(4) == 0 ? Pick(Enum.GetValues<When>()) : When.Always,
                    Pick(Enum.GetValues<Cap>()), Pick<int?>(null, null, 443), random.Next(2) == 0, Pick(RuleDirection.Both, RuleDirection.Upload));
                engine.AddRule(On(other));
            }

            var quotas = new QuotaTracker(engine, counted);
            quotas.Update();
            var limiter = new PolicyRecorder();
            new RuleReconciler(engine, limiter, flows, quotas, hosts).Reconcile();

            var rules = engine.GetAllRules();
            var now = new RuleMoment(DateTime.UtcNow, engine.Network, engine.ActiveProfile, quotas.UsedUpCaps(rules));
            var listed = RuleStandings.Of(rules, now);
            foreach (var (id, name, path, services) in programs)
            {
                var answer = RuleStandings.Explain(rules, now, name, path, services, publisherResolver: Publisher);
                var first = engine.FindProcessWideRule(name, path, services);
                var problem = Check(id, answer, first, limiter) ?? CheckList(listed, answer, limiter, id);
                Assert.True(problem is null, $"{problem} for {name} at {path}:{Environment.NewLine}" + string.Join(Environment.NewLine,
                    answer.Rules.Select(s => $"  {s.State} {(s.Rule.Id == answer.DecidingRule ? "(decides) " : "")}"
                        + JsonSerializer.Serialize(s.Rule))));
            }
        }

        // Every way it can come out did come up.
        foreach (var what in new[] { "cap blocks", "block rule", "cap decides", "rule decides", "each way", "shared limit too", "nothing" })
            Assert.True(seen.GetValueOrDefault(what) >= 20, string.Join(", ", seen));

        string? Check(uint id, RuleExplanation answer, BandwidthRule? first, PolicyRecorder limiter)
        {
            var states = answer.Rules.ToDictionary(s => s.Rule.Id);
            var decides = answer.DecidingRule is { } deciding ? states[deciding] : null;
            var blocking = answer.Rules.Where(s => s.State == RuleState.DataCapBlocks).ToList();
            var cap = answer.Rules.SingleOrDefault(s => s.State == RuleState.DataCapSlows);
            var wide = answer.Rules.SingleOrDefault(s => s.State == RuleState.Applies && !s.Rule.HasConnectionFilters);

            if (limiter.IsBlocked(id) != blocking.Count > 0)
                return "a cap blocks in one and not in the other";
            if (blocking.Count > 0)
            {
                Count("cap blocks");
                return blocking.Count == 1 && decides == blocking[0] && cap is null && wide is null ? null : "the cap that blocks doesn't decide";
            }
            if (wide is not null && wide.Rule.Id != first?.Id)
                return "the rule that applies isn't the engine's";
            if (first is not null && wide is null && cap?.Rule.Id != first.Id && states[first.Id].OverriddenBy != cap?.Rule.Id)
                return "the engine's rule isn't there and no cap took over from it";

            var slowdown = limiter.Slowdowns.GetValueOrDefault(id);
            if (first?.Action == RuleAction.Block)
            {
                // The packet loop drops by the rule, whatever slowdown is set next to it.
                Count("block rule");
                if (decides != wide || wide is null)
                    return "the Block rule doesn't decide";
                return cap is null || cap.Rule.Quota!.ThrottleBytesPerSecond == slowdown.Rate ? null : "the slowdown isn't the engine's";
            }
            if (slowdown.Rate != (cap?.Rule.Quota!.ThrottleBytesPerSecond ?? 0))
                return $"the slowdown is {slowdown.Rate}";

            // What the rules it says are in force come to, each way.
            var ownSpeeds = SpeedsOf((wide ?? (cap?.Rule.Id == first?.Id ? cap : null))?.Rule);
            limiter.TryGetLimit(id, out var download, out var upload);
            if (download != Lower(ownSpeeds.Download, slowdown.Rate) || upload != Lower(ownSpeeds.Upload, slowdown.Rate))
                return $"the speeds are {download} and {upload}";

            if (decides is null)
            {
                Count("nothing");
                return first is null && download == 0 && upload == 0 ? null : "something holds it and nothing decides";
            }
            if (decides == cap)
            {
                Count("cap decides");
                if (cap!.Rule.Id != first?.Id && (download != slowdown.Rate || upload != slowdown.Rate))
                    return "the cap decides, and something else is lower";
            }
            else
            {
                Count("rule decides");
                if (decides != wide)
                    return "a rule that doesn't cover all of it decides";
                if (cap is not null && download == slowdown.Rate != (upload == slowdown.Rate))
                    Count("each way");
                if (cap is not null && !(ownSpeeds.Download > 0 && download == ownSpeeds.Download) && !(ownSpeeds.Upload > 0 && upload == ownSpeeds.Upload))
                    return "the rule decides, and the cap is lower both ways";
            }
            // A limit's own speeds stay in force under a lower slowdown only as one for all of the processes.
            if (cap is not null && cap.Rule.Id != first?.Id && first is not null && SpeedsOf(first) is not (0, 0)
                && download == slowdown.Rate && upload == slowdown.Rate && Lower(ownSpeeds.Download, long.MaxValue) != download
                && Lower(ownSpeeds.Upload, long.MaxValue) != upload)
            {
                bool limitIsShared = limiter.Limits[id].SharedBy is not null && slowdown.SharedBy is null;
                if (limitIsShared)
                    Count("shared limit too");
                if (limitIsShared != wide is not null)
                    return limitIsShared ? "the limit still holds the processes together" : "nothing of the limit is left";
            }
            return null;
        }

        // The Rules tab, which has no program to go by, can't say anything the answer for one denies.
        string? CheckList(IReadOnlyList<RuleStanding> listed, RuleExplanation answer, PolicyRecorder limiter, uint id)
        {
            foreach (var (row, standing) in listed.Zip(answer.Rules))
            {
                if (standing.State is RuleState.OtherProgram or RuleState.OtherPublisher)
                    continue;
                if (row.State == RuleState.Overridden && standing.State != RuleState.Overridden)
                    return $"the list says {row.State} and the answer {standing.State}";
                if (row.State == RuleState.DataCapBlocks && !limiter.IsBlocked(id))
                    return "the list says the cap blocks";
                if (row.State == RuleState.DataCapSlows && !limiter.IsBlocked(id)
                    && !(limiter.Slowdowns[id].Rate > 0 && limiter.Slowdowns[id].Rate <= row.Rule.Quota!.ThrottleBytesPerSecond))
                    return "the list says the cap slows it";
                if (row.State != standing.State && row.State is not (RuleState.Applies or RuleState.DataCapSlows or RuleState.DataCapBlocks))
                    return $"the list says {row.State} and the answer {standing.State}";
            }
            return null;
        }

        static long Lower(long speed, long slowdown) => speed <= 0 ? slowdown == long.MaxValue ? 0 : slowdown
            : slowdown <= 0 ? speed : Math.Min(speed, slowdown);

        static (long Download, long Upload) SpeedsOf(BandwidthRule? rule) => rule is not { Action: RuleAction.Limit } ? (0, 0)
            : (rule.Direction == RuleDirection.Upload ? 0 : rule.DownloadBytesPerSecond,
                rule.Direction == RuleDirection.Download ? 0 : rule.UploadBytesPerSecond);
    }

    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public async Task TheApiThePipeTheCommandLineAndTheTab_AllNameTheUsedUpCap()
    {
        ControlPlaneState? controlPlane = null;
        var (monitor, rules, router) = RestApiRouterTests.CreateRouter(configure: state => controlPlane = state);
        var fast = Rule("Fast", RuleAction.Limit, Fast);
        fast.Priority = 5;
        var cap = Rule("Daily cap", cap: SlowsTo(Slow));
        rules.AddRule(fast);
        rules.AddRule(cap);
        monitor.RecordBytes(100, "chrome", 1_000, false, ChromePath);
        var quotas = new QuotaTracker(rules, monitor);
        controlPlane!.QuotaTracker = quotas;
        var server = new PipeServer(monitor, rules, new BandwidthAlertTracker(monitor), controlPlane,
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
        async Task<string> Ask()
        {
            var reply = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/rules/explain", "?process=chrome", string.Empty, IsLoopback: true, ApiKey: null));
            Assert.Equal(200, reply.StatusCode);
            Assert.Equal(reply.Body, await server.ProcessCommandAsync("EXPLAIN_RULES", "chrome", CancellationToken.None));
            return reply.Body;
        }
        Assert.Contains("Decided by \"Fast\" (limit)", RuleExplanationText.OfReply(await Ask()));

        quotas.Update();
        var body = await Ask();

        using var json = JsonDocument.Parse(body);
        Assert.Equal(cap.Id, json.RootElement[0].GetProperty("decidingRule").GetGuid());
        Assert.Equal(["Overridden", "DataCapSlows"], json.RootElement[0].GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("state").GetString()!));
        Assert.Equal(
            [$"chrome  {ChromePath}", "  Decided by \"Daily cap\" (allow): At most 10.0 KB/s, data cap used up", "  \"Fast\" (limit): Overridden by \"Daily cap\" (allow)"],
            RuleExplanationText.OfReply(body).TrimEnd().Split(Environment.NewLine));

        var vm = new RulesViewModel(async command => await server.ProcessCommandAsync(command, string.Empty, CancellationToken.None));
        await vm.RefreshAsync();
        string StateOf(BandwidthRule rule) => vm.Rules.Single(r => r.Rule.Id == rule.Id).StateDisplay;
        Assert.Equal(LocalizationManager.Format("Rules_CapSlows", ProcessViewModel.FormatBytes(Slow)), StateOf(cap));
        Assert.Equal(LocalizationManager.Format("Rules_OverriddenBy", "Daily cap"), StateOf(fast));

        // A cap that blocks says so, in the same three places.
        cap.Quota = Blocks();
        rules.UpdateRule(cap);
        await vm.RefreshAsync();
        Assert.Contains("Decided by \"Daily cap\" (allow): Blocked, data cap used up", RuleExplanationText.OfReply(await Ask()));
        Assert.Equal(LocalizationManager.Text("Rules_CapBlocks"), StateOf(cap));
    }

    [Fact]
    public void TheCommandLine_SaysWhenALimitStillHoldsTheProcessesTogether()
    {
        var answer = Explain(Rule("Shared", RuleAction.Limit, Fast), Rule("Each", cap: SlowsTo(Slow), eachProcess: true));

        var text = RuleExplanationText.OfReply(JsonSerializer.Serialize(new[] { answer }, Camel));

        Assert.Contains("Decided by \"Each\" (allow): At most 10.0 KB/s, data cap used up", text);
        Assert.Contains("\"Shared\" (limit): On, for all of the program's processes together", text);
    }

    [Fact]
    public async Task TheStateColumn_FollowsACapThatRunsOutWhileTheTabIsOpen()
    {
        var fast = Rule("Fast", RuleAction.Limit, Fast);
        var cap = Rule("Cap", cap: Blocks());
        var vm = new RulesViewModel(command => Task.FromResult<string?>(
            command == "RULES" ? JsonSerializer.Serialize(new[] { fast, cap }, Camel) : "[]"));
        await vm.RefreshAsync();
        string StateOf(BandwidthRule rule) => vm.Rules.Single(r => r.Rule.Id == rule.Id).StateDisplay;
        Assert.Equal(LocalizationManager.Text("Rules_On"), StateOf(fast));
        Assert.Equal(LocalizationManager.Format("Rules_OverriddenBy", "Fast"), StateOf(cap));
        string Quotas(bool usedUp) => $$"""[{"ruleId":"{{cap.Id}}","usedBytes":2,"isExceeded":{{(usedUp ? "true" : "false")}}}]""";

        vm.QuotasReported(Quotas(usedUp: true));
        vm.ShowRulesThatRanOut();
        Assert.Equal(LocalizationManager.Format("Rules_OverriddenBy", "Cap"), StateOf(fast));
        Assert.Equal(LocalizationManager.Text("Rules_CapBlocks"), StateOf(cap));

        // A reply that didn't come says nothing about the caps.
        vm.QuotasReported(null);
        vm.QuotasReported("""{"error":"busy"}""");
        vm.ShowRulesThatRanOut();
        Assert.Equal(LocalizationManager.Text("Rules_CapBlocks"), StateOf(cap));

        vm.QuotasReported(Quotas(usedUp: false));
        vm.ShowRulesThatRanOut();
        Assert.Equal(LocalizationManager.Text("Rules_On"), StateOf(fast));
    }

    [Fact]
    public void UsedUpCaps_LeavesOutARulePointedAtAnotherAppSince()
    {
        var rules = new RuleEngine();
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var cap = Rule("Cap", cap: Blocks());
        rules.AddRule(cap);
        rules.AddRule(Rule("No cap"));
        monitor.RecordBytes(1, "chrome", 1_000, isUpload: false);
        var quotas = new QuotaTracker(rules, monitor);
        Assert.Empty(quotas.UsedUpCaps(rules.GetAllRules()));
        quotas.Update();
        Assert.Equal([cap.Id], quotas.UsedUpCaps(rules.GetAllRules()));

        cap.ProcessName = "steam";
        rules.UpdateRule(cap);

        Assert.Empty(quotas.UsedUpCaps(rules.GetAllRules()));
    }
}
