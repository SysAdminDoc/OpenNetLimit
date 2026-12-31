using System.Net;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

public sealed class AskModeTests
{
    private static readonly IPAddress Remote = IPAddress.Parse("93.184.216.34");
    private const string AppPath = @"C:\Program Files\Tool\tool.exe";
    private DateTime _now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private AskGate NewGate(FlowTracker? flows = null, string? ownFolder = null)
    {
        var gate = new AskGate(flows, () => _now, ownFolder);
        gate.SetEnabled(true);
        return gate;
    }

    private static AskGate.Verdict Check(AskGate gate, uint pid = 100, string name = "tool", string? path = AppPath,
        ProcessProtection protection = ProcessProtection.None, bool loopback = false, IPAddress? remote = null,
        bool hasRule = false) =>
        gate.Check(pid, name, path, protection, loopback, remote ?? Remote, 443, "Tcp", "example.com", () => hasRule);

    [Fact]
    public void AProgramNoRuleNames_IsHeldAndAskedAboutOnce()
    {
        var gate = NewGate();

        Assert.Equal(AskGate.Verdict.HoldAndAsk, Check(gate));
        Assert.Equal(AskGate.Verdict.Hold, Check(gate));
        Assert.Equal(AskGate.Verdict.Hold, Check(gate, pid: 101));

        var prompt = Assert.Single(gate.Pending());
        Assert.Equal("tool", prompt.ProcessName);
        Assert.Equal(AppPath, prompt.ProcessPath);
        Assert.Equal(new uint[] { 100, 101 }, prompt.ProcessIds);
        Assert.Equal("example.com", prompt.RemoteHost);
        Assert.Equal(443, prompt.RemotePort);
        Assert.Equal(3, prompt.HeldPackets);
    }

    [Fact]
    public void WithAskModeOff_NothingIsHeld()
    {
        var gate = new AskGate(utcNow: () => _now);

        Assert.Equal(AskGate.Verdict.Pass, Check(gate));
        Assert.Empty(gate.Pending());
    }

    [Theory]
    [InlineData(ProcessProtection.Windows, false, "93.184.216.34", "tool", AppPath)]
    [InlineData(ProcessProtection.None, true, "93.184.216.34", "tool", AppPath)]
    [InlineData(ProcessProtection.None, false, "127.0.0.1", "tool", AppPath)]
    [InlineData(ProcessProtection.None, false, "::1", "tool", AppPath)]
    [InlineData(ProcessProtection.None, false, "93.184.216.34", "svchost", @"C:\Windows\System32\svchost.exe")]
    [InlineData(ProcessProtection.None, false, "93.184.216.34", "OpenNetLimit.UI", @"C:\Program Files\OpenNetLimit\OpenNetLimit.UI.exe")]
    public void WhatCouldTakeThePcOfflineOrNeverLeavesIt_IsNeverHeld(ProcessProtection protection, bool loopback,
        string remote, string name, string path)
    {
        var gate = NewGate(ownFolder: @"C:\Program Files\OpenNetLimit\");

        Assert.Equal(AskGate.Verdict.Pass,
            Check(gate, name: name, path: path, protection: protection, loopback: loopback, remote: IPAddress.Parse(remote)));
    }

    [Fact]
    public void TheKernel_IsNeverHeld()
    {
        var gate = NewGate();

        Assert.Equal(AskGate.Verdict.Pass, Check(gate, pid: 4, name: "System", path: null));
        Assert.Equal(AskGate.Verdict.Pass, Check(gate, pid: 0, name: "Idle", path: null));
    }

    [Fact]
    public void AProgramARuleNames_IsLetThrough_EvenWhenTheRuleCoversOtherConnections()
    {
        var gate = NewGate();

        Assert.Equal(AskGate.Verdict.Pass, Check(gate, hasRule: true));
        Assert.Empty(gate.Pending());
    }

    [Fact]
    public void AllowOnce_LetsItsRunningCopiesThroughUntilTheyExit()
    {
        var flows = new FlowTracker();
        var gate = NewGate(flows);
        Check(gate);
        Check(gate, pid: 101);
        var prompt = Assert.Single(gate.Pending());

        Assert.True(gate.Resolve(prompt.Id, allowOnce: true));
        Assert.Equal(AskGate.Verdict.Pass, Check(gate));
        Assert.Equal(AskGate.Verdict.Pass, Check(gate, pid: 101));
        Assert.Empty(gate.Pending());

        // It exited, and Windows can hand its ID to the next program, or the same one started again.
        flows.ForgetProcess(100);
        Assert.Equal(AskGate.Verdict.HoldAndAsk, Check(gate));
        Assert.Equal(AskGate.Verdict.Pass, Check(gate, pid: 101));
    }

    [Fact]
    public void APromptWhoseLastCopyExits_LeavesTheQueue_AndTheNextTryAsksAgain()
    {
        var flows = new FlowTracker();
        var gate = NewGate(flows);
        Check(gate);
        Check(gate, pid: 101);
        Check(gate, pid: 200, name: "other", path: @"C:\Tools\other.exe");

        flows.ForgetProcess(100);
        Assert.Equal(2, gate.Pending().Count);
        flows.ForgetProcess(101);
        Assert.Equal("other", Assert.Single(gate.Pending()).ProcessName);

        Assert.Equal(AskGate.Verdict.HoldAndAsk, Check(gate, pid: 102));
        Assert.Equal(2, gate.Pending().Count);
    }

    [Fact]
    public void AnAnswerToAPromptThatsGone_ChangesNothing()
    {
        var gate = NewGate();

        Assert.False(gate.Resolve(Guid.NewGuid(), allowOnce: true));
        Assert.Null(gate.Find(Guid.NewGuid()));
    }

    [Fact]
    public void APromptWithNoTryForHalfAnHour_IsDropped_AndAskedAgainOnTheNextTry()
    {
        var gate = NewGate();
        Check(gate);
        var first = Assert.Single(gate.Pending()).Id;

        _now += AskGate.Expiry;

        Assert.Empty(gate.Pending());
        Assert.Equal(AskGate.Verdict.HoldAndAsk, Check(gate));
        Assert.NotEqual(first, Assert.Single(gate.Pending()).Id);
    }

    [Fact]
    public void PastTheMostPrompts_TheOneIdleLongestGoes()
    {
        var gate = NewGate();
        for (int i = 0; i < AskGate.MaxPending; i++)
        {
            Check(gate, pid: (uint)(1000 + i), name: $"app{i}", path: $@"C:\Apps\app{i}.exe");
            _now += TimeSpan.FromSeconds(1);
        }
        // app0 tried again, so app1 has waited longest without a try.
        Check(gate, pid: 1000, name: "app0", path: @"C:\Apps\app0.exe");

        Check(gate, pid: 5000, name: "late", path: @"C:\Apps\late.exe");

        var names = gate.Pending().Select(p => p.ProcessName).ToList();
        Assert.Equal(AskGate.MaxPending, names.Count);
        Assert.Contains("app0", names);
        Assert.Contains("late", names);
        Assert.DoesNotContain("app1", names);
    }

    [Fact]
    public void TurningAskModeOff_LetsEverythingThroughAndForgetsWhatWasWaiting()
    {
        var gate = NewGate();
        Check(gate);

        gate.SetEnabled(false);
        gate.SetEnabled(true);

        Assert.Empty(gate.Pending());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectionsOpenWhenAskModeComesOn_KeepGoingUntilTheyClose(bool forAMeteredNetwork)
    {
        var flows = new FlowTracker();
        var gate = new AskGate(flows, () => _now);
        var open = new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.10"), 50_000, Remote, 443);
        var next = open with { LocalPort = 50_001 };
        flows.RegisterFlow(open, 100, "tool", AppPath);
        AskGate.Verdict Packet(FlowKey flow) => gate.Check(100, "tool", AppPath, ProcessProtection.None, loopback: false,
            Remote, 443, "Tcp", "example.com", () => false, connection: flows.LookupConnection(flow));

        if (forAMeteredNetwork)
        {
            gate.SetAskWhenMetered(true);
            gate.SetMetered(true);
        }
        else
        {
            gate.SetEnabled(true);
        }
        flows.RegisterFlow(next, 100, "tool", AppPath);

        Assert.Equal(AskGate.Verdict.Pass, Packet(open));
        Assert.Equal(AskGate.Verdict.HoldAndAsk, Packet(next));
        // Saying it's on again while it's on lets nothing more through.
        gate.SetEnabled(true);
        gate.SetMetered(true);
        Assert.Equal(AskGate.Verdict.Hold, Packet(next));
        // A pause doesn't make it a new connection.
        flows.Clear();
        flows.RegisterFlow(open, 100, "tool", AppPath);
        Assert.Equal(AskGate.Verdict.Pass, Packet(open));

        flows.UnregisterFlow(open);
        Assert.Equal(AskGate.Verdict.Hold, Packet(open));
    }

    [Fact]
    public void APromptCopy_DoesntChangeWithTheOneKept()
    {
        var gate = NewGate();
        Check(gate);
        var copy = Assert.Single(gate.Pending());

        Check(gate, pid: 101);

        Assert.Equal(new uint[] { 100 }, copy.ProcessIds);
    }

    [Theory]
    [InlineData(AskChoice.Allow, RuleAction.Allow, 0, 0)]
    [InlineData(AskChoice.Block, RuleAction.Block, 0, 0)]
    [InlineData(AskChoice.Limit, RuleAction.Limit, 262_144, 0)]
    public void AnAnswer_AddsARuleOnTheProgramByNameAndPath(AskChoice choice, RuleAction action, long download, long upload)
    {
        var prompt = new AskPrompt { ProcessName = "tool", ProcessPath = AppPath };

        var rule = AskRules.RuleFor(prompt, new AskAnswer
        {
            Id = prompt.Id, Choice = choice, DownloadBytesPerSecond = download, UploadBytesPerSecond = upload
        });

        Assert.Equal(action, rule.Action);
        Assert.Equal("tool", rule.ProcessName);
        Assert.Equal(AppPath, rule.ProcessPath);
        Assert.Equal(RuleDirection.Both, rule.Direction);
        Assert.Equal(download, rule.DownloadBytesPerSecond);
        Assert.Equal(upload, rule.UploadBytesPerSecond);
        Assert.True(rule.MatchesProcess("tool", AppPath));
        Assert.False(rule.MatchesProcess("tool", @"C:\Users\me\Downloads\tool.exe"));
    }

    [Fact]
    public void AnAnswer_ReplacesOnlyItsOwnEarlierAnswerThatRanOut()
    {
        var prompt = new AskPrompt { ProcessName = "tool", ProcessPath = AppPath };
        BandwidthRule Answer(Action<BandwidthRule>? change = null)
        {
            var rule = AskRules.RuleFor(prompt, new AskAnswer { Id = prompt.Id, Choice = AskChoice.Allow });
            rule.ActiveUntil = DateTime.UtcNow.AddHours(-1);
            change?.Invoke(rule);
            return rule;
        }
        var answer = AskRules.RuleFor(prompt, new AskAnswer { Id = prompt.Id, Choice = AskChoice.Allow });

        Assert.True(AskRules.Replaces(answer, Answer()));
        Assert.False(AskRules.Replaces(answer, answer));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.ActiveUntil = DateTime.UtcNow.AddHours(1))));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.ActiveUntil = null)));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.ProcessPath = @"C:\Other\tool.exe")));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.Name = "Evenings")));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.Enabled = false)));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.RemotePortFilter = 443)));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.Quota = new QuotaConfig { LimitBytes = 1 << 30 })));
        Assert.False(AskRules.Replaces(answer, Answer(r => r.ProfileName = "Travel")));
    }

    [Fact]
    public void ALimitWithNoRate_IsRefused()
    {
        var prompt = new AskPrompt { ProcessName = "tool" };

        var ex = Assert.Throws<ArgumentException>(() =>
            AskRules.RuleFor(prompt, new AskAnswer { Id = prompt.Id, Choice = AskChoice.Limit }));
        Assert.Contains("Allow", ex.Message);
    }

    [Fact]
    public void OpenConnections_ListsTheOpenOnesNewestFirst_WithTheNameTheHostWasLookedUpBy()
    {
        var dns = new DnsDomainCache();
        dns.RecordMapping(Remote, "example.com", TimeSpan.FromMinutes(5));
        var older = Connection(50_000, DateTime.UtcNow.AddMinutes(-2));
        var newer = Connection(50_001, DateTime.UtcNow.AddMinutes(-1));
        newer.AddBytesReceived(4096);
        var closed = Connection(50_002, DateTime.UtcNow);
        closed.ClosedAt = DateTime.UtcNow;

        var open = WinDivertInterceptor.OpenConnections([older, newer, closed], dns);

        Assert.Equal(new[] { 50_001, 50_000 }, open.Select(c => c.LocalPort));
        Assert.Equal("example.com", open[0].RemoteHost);
        Assert.Equal(4096, open[0].BytesReceived);
        Assert.Equal("Tcp", open[0].Protocol);
    }

    private static ConnectionInfo Connection(ushort localPort, DateTime established) => new()
    {
        FlowKey = new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.10"), localPort, Remote, 443),
        ProcessId = 100,
        ProcessName = "tool",
        EstablishedAt = established
    };

    [Theory]
    [InlineData("allow", "Allow")]
    [InlineData("once", "AllowOnce")]
    [InlineData("BLOCK", "Block")]
    public void Cli_Answer_SaysWhichPromptAndWhat(string typed, string choice)
    {
        var id = Guid.NewGuid();

        var body = Cli.AskAnswerBody([id.ToString(), typed], TextWriter.Null);

        Assert.NotNull(body);
        Assert.Equal(id, body["id"]);
        Assert.Equal(choice, body["choice"]);
        Assert.False(body.ContainsKey("downloadBytesPerSecond"));
    }

    [Fact]
    public void Cli_Limit_SendsTheRatesInBytes()
    {
        var body = Cli.AskAnswerBody([Guid.NewGuid().ToString(), "limit", "--download", "256"], TextWriter.Null);

        Assert.NotNull(body);
        Assert.Equal(262_144L, body["downloadBytesPerSecond"]);
        Assert.Equal(0L, body["uploadBytesPerSecond"]);
    }

    [Theory]
    [InlineData(new string[0], "id")]
    [InlineData(new[] { "not-a-guid", "allow" }, "id")]
    [InlineData(new[] { "1b4e28ba-2fa1-11d2-883f-0016d3cca427", "maybe" }, "isn't an answer")]
    [InlineData(new[] { "1b4e28ba-2fa1-11d2-883f-0016d3cca427", "limit" }, "--download")]
    public void Cli_AnAnswerThatIsntOne_SaysWhy(string[] args, string why)
    {
        var error = new StringWriter();

        Assert.Null(Cli.AskAnswerBody(args, error));
        Assert.Contains(why, error.ToString());
    }

    [Fact]
    public async Task Rest_ReadingAskMode_NeedsNoKey_ButChangingItDoes()
    {
        bool? set = null;
        var (_, _, router) = RestApiRouterTests.CreateRouter("secret", configure: control =>
        {
            control.AskStatusProvider = () => new AskStatus { Enabled = set ?? false };
            control.AskModeHandler = enabled => new AskStatus { Enabled = (set = enabled).Value };
        });

        var read = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/ask", string.Empty, string.Empty,
            IsLoopback: true, ApiKey: null));
        var noKey = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/ask", string.Empty,
            """{"enabled":true}""", IsLoopback: true, ApiKey: null));
        var withKey = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/ask", string.Empty,
            """{"Enabled":true}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, read.StatusCode);
        Assert.Contains("\"enabled\":false", read.Body);
        Assert.Equal(401, noKey.StatusCode);
        Assert.Equal(200, withKey.StatusCode);
        Assert.True(set);
    }

    [Theory]
    [InlineData("{}", 400)]
    [InlineData("""{"enabled":""", 400)]
    public async Task Rest_AskModeWithoutOnOrOff_IsABadRequest(string body, int status)
    {
        var (_, _, router) = RestApiRouterTests.CreateRouter("secret", configure: control =>
            control.AskModeHandler = _ => throw new InvalidOperationException("shouldn't be called"));

        var response = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/ask", string.Empty, body,
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(status, response.StatusCode);
    }

    [Fact]
    public async Task Rest_AnAnswer_ReachesTheService_AndOneForAPromptThatsGoneIsNotFound()
    {
        AskAnswer? received = null;
        var waiting = Guid.NewGuid();
        var (_, _, router) = RestApiRouterTests.CreateRouter("secret", configure: control =>
            control.AskAnswerHandler = answer =>
            {
                if (answer.Id != waiting)
                    throw new KeyNotFoundException("That program isn't waiting for an answer anymore.");
                received = answer;
                return new AskStatus { Enabled = true };
            });

        var answered = await router.HandleAsync(new RestApiRequest("POST", "/api/v1/ask/answer", string.Empty,
            $$"""{"id":"{{waiting}}","choice":"Limit","downloadBytesPerSecond":65536}""", IsLoopback: true, ApiKey: "secret"));
        var gone = await router.HandleAsync(new RestApiRequest("POST", "/api/v1/ask/answer", string.Empty,
            $$"""{"id":"{{Guid.NewGuid()}}","choice":"Allow"}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, answered.StatusCode);
        Assert.Equal(AskChoice.Limit, received!.Choice);
        Assert.Equal(65_536, received.DownloadBytesPerSecond);
        Assert.Equal(404, gone.StatusCode);
        Assert.Contains("isn't waiting", JsonDocument.Parse(gone.Body).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void DisablingAskModeDuringRuleCheck_DoesNotHoldOrAddPrompt()
    {
        var gate = NewGate();

        var verdict = gate.Check(100, "tool", AppPath, ProcessProtection.None, loopback: false, Remote, 443, "Tcp",
            "example.com", () =>
            {
                gate.SetEnabled(false);
                return false;
            });

        Assert.Equal(AskGate.Verdict.Pass, verdict);
        Assert.Empty(gate.Pending());
    }

    /// <summary>
    /// The signature of a program that just started (or just updated) is checked in the
    /// background, and until it's known no rule for its publisher matches.
    /// </summary>
    [Fact]
    public void AProgramWithARuleForItsPublisher_IsntAskedAboutWhileItsSignatureIsChecked()
    {
        var gate = NewGate();
        string? publisher = null;
        bool isChecked = false;
        var rules = new RuleEngine { PublisherResolver = _ => publisher, PublisherUnchecked = _ => !isChecked };
        rules.AddRule(new BandwidthRule { ProcessName = "tool", PublisherFilter = "Contoso Ltd.", Action = RuleAction.Allow });
        AskGate.Verdict Packet() => gate.Check(100, "tool", AppPath, ProcessProtection.None, loopback: false, Remote, 443, "Tcp",
            "example.com", () => rules.HasRuleFor("tool", AppPath), () => rules.AwaitsPublisherOf("tool", AppPath));

        var before = Packet();
        var askedBefore = gate.Pending().Count;
        publisher = "Contoso Ltd.";
        isChecked = true;
        var after = Packet();

        Assert.Equal(AskGate.Verdict.Hold, before);
        Assert.Equal(0, askedBefore);
        Assert.Equal(AskGate.Verdict.Pass, after);
        Assert.Empty(gate.Pending());
    }

    [Fact]
    public void AProgramSignedBySomeoneElse_IsAskedAboutOnceItsSignatureIsChecked()
    {
        var gate = NewGate();
        bool isChecked = false;
        var rules = new RuleEngine { PublisherResolver = _ => isChecked ? "Someone Else" : null, PublisherUnchecked = _ => !isChecked };
        rules.AddRule(new BandwidthRule { ProcessName = "tool", PublisherFilter = "Contoso Ltd.", Action = RuleAction.Allow });
        AskGate.Verdict Packet() => gate.Check(100, "tool", AppPath, ProcessProtection.None, loopback: false, Remote, 443, "Tcp",
            "example.com", () => rules.HasRuleFor("tool", AppPath), () => rules.AwaitsPublisherOf("tool", AppPath));

        Assert.Equal(AskGate.Verdict.Hold, Packet());
        isChecked = true;

        Assert.Equal(AskGate.Verdict.HoldAndAsk, Packet());
        Assert.Single(gate.Pending());
    }

    [Fact]
    public void AnAnswerLandingWhileARuleCheckRuns_DoesntAskAgain()
    {
        var gate = NewGate();
        Check(gate);
        var prompt = Assert.Single(gate.Pending());

        // The packet's rule lookup found nothing, then the answer's rule went in and the prompt
        // was resolved before the packet got the lock back.
        var verdict = gate.Check(100, "tool", AppPath, ProcessProtection.None, loopback: false, Remote, 443, "Tcp",
            "example.com", () =>
            {
                gate.Resolve(prompt.Id, allowOnce: false);
                return false;
            });
        var pendingAfter = gate.Pending();
        var next = Check(gate, hasRule: true);

        Assert.Equal(AskGate.Verdict.Hold, verdict);
        Assert.Empty(pendingAfter);
        Assert.Equal(AskGate.Verdict.Pass, next);
    }

    [Fact]
    public void AnAllowOnceLandingWhileARuleCheckRuns_LetsThePacketThrough()
    {
        var gate = NewGate();
        Check(gate);
        var prompt = Assert.Single(gate.Pending());

        var verdict = gate.Check(100, "tool", AppPath, ProcessProtection.None, loopback: false, Remote, 443, "Tcp",
            "example.com", () =>
            {
                gate.Resolve(prompt.Id, allowOnce: true);
                return false;
            });

        Assert.Equal(AskGate.Verdict.Pass, verdict);
        Assert.Empty(gate.Pending());
    }

    [Fact]
    public async Task Rest_OpenConnections_ForOneProcessOrAll()
    {
        uint? asked = 0;
        var (_, _, router) = RestApiRouterTests.CreateRouter(configure: control =>
            control.OpenConnectionsProvider = pid =>
            {
                asked = pid;
                return [new OpenConnection { ProcessId = 7, RemoteAddress = "93.184.216.34", RemotePort = 443 }];
            });

        var one = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/connections/open", "?pid=7", string.Empty,
            IsLoopback: true, ApiKey: null));
        Assert.Equal(7u, asked);
        var all = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/connections/open", string.Empty, string.Empty,
            IsLoopback: true, ApiKey: null));
        Assert.Null(asked);
        var bad = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/connections/open", "?pid=chrome", string.Empty,
            IsLoopback: true, ApiKey: null));

        Assert.Equal(200, one.StatusCode);
        Assert.Contains("\"remotePort\":443", one.Body);
        Assert.Equal(200, all.StatusCode);
        Assert.Equal(400, bad.StatusCode);
        Assert.Equal(JsonValueKind.Array, JsonDocument.Parse(all.Body).RootElement.ValueKind);
    }
}
