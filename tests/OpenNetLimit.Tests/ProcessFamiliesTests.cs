using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>A rule that includes the programs a program starts: who follows whom, and that a reused process ID never does.</summary>
public sealed class ProcessFamiliesTests : IDisposable
{
    private const long Limit = 1024 * 1024;

    private long _nowMs = 1_000_000;
    private readonly RuleEngine _rules = new();
    private readonly FlowTracker _flows = new();
    private readonly ProcessRateLimiter _limiter;
    private readonly RuleReconciler _reconciler;
    private readonly ProcessFamilies _families;
    private readonly Dictionary<uint, RunningProcess> _running = [];
    private readonly HashSet<uint> _held = [];
    private long _started = DateTime.UtcNow.ToFileTimeUtc();

    /// <summary>Tells of each start. It can't open unless a test says so, which leaves the looks to find who started whom.</summary>
    private EtwDnsWatcherTests.FakeEtwSession _session = new(EtwSessionStartResult.Failed(WindowsEtwNative.ErrorAccessDenied));

    public ProcessFamiliesTests()
    {
        _families = new ProcessFamilies(_rules, () => [.. _running.Values], id => $@"C:\Apps\{_running[id].Name}.exe", Hold,
            Timeout.InfiniteTimeSpan, () => _session);
        _limiter = new ProcessRateLimiter(() => _nowMs);
        _reconciler = new RuleReconciler(_rules, _limiter, _flows, families: _families);
        _families.Changed += _reconciler.Reconcile;
        _rules.OnRulesChanged += _reconciler.ReconcileAfterRuleChange;
    }

    public void Dispose() => _families.Dispose();

    private IHeldProcess? Hold(uint processId, DateTime firstSeenUtc, long? firstSeenTickMs)
    {
        Assert.True(_held.Add(processId), $"{processId} is held twice.");
        return new Held(DateTime.FromFileTimeUtc(_running[processId].StartedAt), () => _held.Remove(processId));
    }

    private sealed class Held(DateTime started, Action letGo) : IHeldProcess
    {
        public bool HasExited => false;
        public DateTime? StartedUtc => started;
        public void Dispose() => letGo();
    }

    /// <summary>Starts a process with a connection open. Its ID has to be free, as Windows would have it.</summary>
    private void Start(uint processId, string name, uint by)
    {
        Assert.DoesNotContain(processId, _held);
        _running.Add(processId, new RunningProcess(processId, by, _started += 10_000, name));
        _flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), (ushort)(40_000 + processId),
            IPAddress.Parse("93.184.216.34"), 443), processId, name, $@"C:\Apps\{name}.exe");
    }

    private void Exit(uint processId)
    {
        _running.Remove(processId);
        _flows.ForgetProcess(processId);
    }

    private string? HeadOf(uint processId) => ((IProcessFamilies)_families).HeadOf(processId)?.Name;

    /// <summary>What the processes move a second together, when each asks for all it can get.</summary>
    private double Together(params uint[] processes)
    {
        long got = 0, start = _nowMs, from = start + 4_000, end = start + 14_000;
        for (; _nowMs < end; _nowMs += 10)
        {
            foreach (var processId in processes)
            {
                for (int i = 0; i < 29 && _limiter.TryReserve(processId, 1460, isUpload: false, TimeSpan.FromSeconds(2), out var delay); i++)
                {
                    if (_nowMs + delay.TotalMilliseconds is var leaves && leaves >= from && leaves < end)
                        got += 1460;
                }
            }
        }
        return got / 10.0;
    }

    [Theory]
    [InlineData("launcher")]
    // Each of these has the limit to itself, and shares it with what it started.
    [InlineData("python")]
    public void WhatAProgramStarts_SharesItsLimit_AndKeepsItAfterItExits(string launcher)
    {
        Start(10, launcher, by: 1);
        Start(11, "helper", by: 10);
        var rule = new BandwidthRule { ProcessName = launcher, DownloadBytesPerSecond = Limit };
        _rules.AddRule(rule);
        Assert.False(_limiter.HasLimit(11));

        var including = rule.Clone();
        including.IncludeChildren = true;
        _rules.UpdateRule(including);
        Start(12, "unpacker", by: 11);
        _families.Refresh();
        Assert.InRange(Together(10, 11, 12), Limit * 0.9, Limit * 1.1);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), _limiter, sampleOnTimer: false, families: _families);
        monitor.RecordBytes(10, launcher, 1, isUpload: false);
        monitor.SampleRates();
        Assert.Equal(launcher == "python", monitor.GetProcessInfo(10)!.HasOwnLimit);

        // The launcher starts one more on its way out, and no look sees the two together.
        Start(13, "updater", by: 10);
        Exit(10);
        _families.Refresh();
        Assert.All((uint[])[11, 12, 13], id => Assert.Equal(launcher, HeadOf(id)));
        Assert.InRange(Together(11, 12, 13), Limit * 0.9, Limit * 1.1);

        // Its ID goes to a program that has nothing to do with it, and so does a helper's.
        Exit(11);
        _families.Refresh();
        Start(10, "game", by: 1);
        Start(14, "patcher", by: 10);
        Start(11, "browser", by: 1);
        _families.Refresh();
        Assert.All((uint[])[10, 11, 14], id =>
        {
            Assert.Null(HeadOf(id));
            Assert.False(_limiter.HasLimit(id));
        });
        Assert.Equal(launcher, HeadOf(12));

        // With no rule asking for it, nothing is limited or held.
        _rules.RemoveRule(rule.Id);
        Assert.All((uint[])[12, 13], id => Assert.False(_limiter.HasLimit(id)));
        Assert.Empty(_held);
    }

    /// <summary>What Windows sends when a process starts, in one of the event's layouts.</summary>
    private static byte[] StartEvent(RunningProcess process, byte version)
    {
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload, Encoding.Unicode);
        writer.Write(process.ProcessId);
        if (version >= 3)
            writer.Write(7UL); // Its sequence number.
        writer.Write(process.StartedAt);
        writer.Write(process.ParentId);
        if (version >= 3)
            writer.Write(5UL);
        writer.Write(1u); // The session it's in.
        if (version >= 1)
            writer.Write(0u);
        if (version >= 3)
        {
            writer.Write(1u);
            writer.Write(1u);
            writer.Write([1, 1, 0, 0, 0, 0, 0, 16, 0, 0x20, 0, 0]); // S-1-16-8192, medium integrity.
        }
        writer.Write($@"\Device\Mup\server\{process.Name}.exe".ToCharArray());
        writer.Write('\0');
        return payload.ToArray();
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    [InlineData((byte)4)]
    public void AStarterNoLookSaw_StillLinksWhatItStarted(byte version)
    {
        _session = new(EtwSessionStartResult.Ok());
        var late = new List<byte[]>();
        void ComeAndGo(uint processId, string name, uint by) =>
            late.Add(StartEvent(new RunningProcess(processId, by, _started += 10_000, name), version));
        void HearOfThem()
        {
            foreach (var payload in late)
            {
                // One that's cut short says nothing, and does no harm.
                for (int length = 0; length < payload.Length; length++)
                    _session.Emit(EtwProcessWatcher.EventIdProcessStart, payload.AsSpan(0, length), version);
                _session.Emit(EtwProcessWatcher.EventIdProcessStart, payload, version);
            }
            late.Clear();
            _families.Refresh();
        }

        Start(10, "launcher", by: 1);
        var rule = new BandwidthRule { ProcessName = "launcher", DownloadBytesPerSecond = Limit, IncludeChildren = true };
        _rules.AddRule(rule);

        // It starts a helper through two others that are gone before the next look, and closes too.
        // Windows tells of them only after that look has found the helper.
        ComeAndGo(11, "stub", by: 10);
        ComeAndGo(12, "setup", by: 11);
        Start(13, "helper", by: 12);
        Exit(10);
        _families.Refresh();
        Assert.Null(HeadOf(13));
        HearOfThem();
        Assert.Equal("launcher", HeadOf(13));
        Assert.True(_limiter.HasLimit(13));

        // The IDs go to programs that have nothing to do with it, one of which no look sees either.
        ComeAndGo(10, "shell", by: 1);
        Start(14, "editor", by: 10);
        Start(12, "game", by: 1);
        Start(15, "patcher", by: 12);
        _families.Refresh();
        Assert.All((uint[])[12, 14, 15], id => Assert.Null(HeadOf(id)));
        HearOfThem();
        Assert.All((uint[])[12, 14, 15], id => Assert.Null(HeadOf(id)));
        Assert.Equal("launcher", HeadOf(13));

        _rules.RemoveRule(rule.Id);
        Assert.True(_session.Stopped);
        Assert.Empty(_held);
    }

    [Fact]
    public void AStarterKnownOnlyFromItsEvent_PassesNothingOnThroughItsIdOnceAnotherProgramHasIt()
    {
        _session = new(EtwSessionStartResult.Ok());
        Start(10, "launcher", by: 1);
        _rules.AddRule(new BandwidthRule { ProcessName = "launcher", DownloadBytesPerSecond = Limit, IncludeChildren = true });

        // A stub the launcher starts is gone before any look, and its ID goes to a program that has
        // nothing to do with it, which a look sees.
        _session.Emit(EtwProcessWatcher.EventIdProcessStart, StartEvent(new RunningProcess(11, 10, _started += 10_000, "stub"), 4), 4);
        Start(11, "chat", by: 1);
        _families.Refresh();
        // That program starts another and exits before the next look, and its own event never comes.
        Start(12, "tool", by: 11);
        Exit(11);
        _families.Refresh();

        Assert.Null(HeadOf(12));
        Assert.False(_limiter.HasLimit(12));
    }

    [Fact]
    public void ARuleOfItsOwn_AndWindowsDesktop_EndTheFamily()
    {
        Start(10, "launcher", by: 1);
        Start(11, "helper", by: 10);
        Start(12, "game", by: 10);
        Start(13, "explorer", by: 10);
        Start(14, "editor", by: 13);
        _rules.AddRule(new BandwidthRule { ProcessName = "launcher", Action = RuleAction.Block, IncludeChildren = true });
        var own = new BandwidthRule { ProcessName = "game", DownloadBytesPerSecond = Limit };
        _rules.AddRule(own);

        BandwidthRule? RuleOn(uint processId, string name) => _rules.FindMatchingRuleReadOnly(name, $@"C:\Apps\{name}.exe",
            IPAddress.Parse("93.184.216.34"), 443, "Tcp", head: ((IProcessFamilies)_families).HeadOf(processId));
        Assert.Equal(RuleAction.Block, RuleOn(11, "helper")?.Action);
        Assert.Equal(own.Id, RuleOn(12, "game")?.Id);
        Assert.Null(RuleOn(14, "editor"));

        // Saved, sent and imported rules carry it, and one on Windows' desktop can't ask for it.
        Assert.True(_rules.GetAllRules()[0].IncludeChildren);
        Assert.Throws<ArgumentException>(() => _rules.AddRule(
            new BandwidthRule { ProcessPath = @"C:\Windows\explorer.exe", DownloadBytesPerSecond = Limit, IncludeChildren = true }));
    }

    [Fact]
    public void RulesExplain_GoesByTheRuleOfTheProgramThatStartedIt()
    {
        var body = OpenNetLimit.CLI.Program.BuildAddRuleBody(
            ["--process", "launcher", "--download", "512", "--include-children"], TextWriter.Null)!;
        Assert.Equal(true, body["includeChildren"]);

        Start(10, "launcher", by: 1);
        Start(11, "helper", by: 10);
        var rule = new BandwidthRule { ProcessName = "launcher", DownloadBytesPerSecond = Limit, IncludeChildren = true };
        _rules.AddRule(rule);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), _limiter, sampleOnTimer: false, families: _families);
        monitor.RecordBytes(11, "helper", 1, isUpload: false, @"C:\Apps\helper.exe");
        monitor.SampleRates();
        string Explain() => RuleExplanationText.OfReply(JsonSerializer.Serialize(
            ProgramRules.Explain(_rules, monitor, new ControlPlaneState(), "helper"), JsonSerializerOptions.Web));

        var follows = Explain();
        Assert.Contains("Follows the rule for launcher, which started it", follows);
        Assert.Contains("Decided by \"launcher\" (limit)", follows);

        // With a rule of its own, the launcher's is just another program's.
        _rules.AddRule(new BandwidthRule { ProcessName = "helper", Action = RuleAction.Block });
        monitor.SampleRates();
        var own = Explain();
        Assert.DoesNotContain("which started it", own);
        Assert.Contains("Decided by \"helper\" (block)", own);
    }

    [Fact]
    public void ADataCap_CountsWhatAStartedProgramMovesFromWhenItFollowsTheRule()
    {
        Start(10, "launcher", by: 1);
        Start(11, "helper", by: 10);
        long tickMs = 1_000_000;
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), _limiter, sampleOnTimer: false,
            ruleEngine: _rules, tickMs: () => tickMs, families: _families);
        var quotas = new QuotaTracker(_rules, monitor);
        monitor.RecordBytes(11, "helper", 5_000, isUpload: false, @"C:\Apps\helper.exe");
        tickMs += 60_000;
        var rule = new BandwidthRule
        {
            ProcessName = "launcher", Action = RuleAction.Allow, IncludeChildren = true,
            Quota = new QuotaConfig { LimitBytes = 1_000_000 }
        };
        _rules.AddRule(rule);
        monitor.SampleRates();
        quotas.Update();

        monitor.RecordBytes(11, "helper", 700, isUpload: false, @"C:\Apps\helper.exe");
        // One that's new counts from its first byte, looked at or not.
        Start(12, "unpacker", by: 11);
        monitor.RecordBytes(12, "unpacker", 40, isUpload: true, @"C:\Apps\unpacker.exe");
        _families.Refresh();
        monitor.SampleRates();
        quotas.Update();

        Assert.Equal(740, quotas.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal("launcher", monitor.TakeSnapshot().Processes.Single(p => p.ProcessId == 11).StartedBy);
    }

    [Fact]
    public void TheListOfRunningProcesses_SaysWhoStartedEach_AndDropsOneHeldAfterItExits()
    {
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
        })!;
        try
        {
            uint id = (uint)child.Id;
            var listed = RunningProcesses.Read().Single(p => p.ProcessId == id);
            Assert.Equal((uint)Environment.ProcessId, listed.ParentId);
            Assert.Equal("ping", listed.Name, ignoreCase: true);
            Assert.Equal(HeldProcess.StartedAt(id), listed.StartedAt);
            Assert.Equal(DateTime.FromFileTimeUtc(listed.StartedAt),
                HeldProcess.Hold(id, DateTime.FromFileTimeUtc(listed.StartedAt))?.StartedUtc);

            child.Kill();
            child.WaitForExit();
            // The handles here keep its ID taken, and it still has to leave the list.
            Assert.DoesNotContain(RunningProcesses.Read(), p => p.ProcessId == id);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }
}
