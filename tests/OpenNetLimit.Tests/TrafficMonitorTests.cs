using System.Diagnostics;
using System.Net;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using SharpDivert;
using Xunit;

namespace OpenNetLimit.Tests;

public class TrafficMonitorTests
{
    [Fact]
    public void ReadingASnapshot_LeavesTheSpeedForTheNextReader()
    {
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        monitor.RecordBytes(1, "curl", 5000, isUpload: false);
        monitor.RecordBytes(1, "curl", 700, isUpload: true);
        monitor.SampleRates();

        var app = monitor.TakeSnapshot();
        var api = monitor.TakeSnapshot();

        foreach (var snapshot in new[] { app, api })
        {
            var curl = Assert.Single(snapshot.Processes);
            Assert.Equal(5000, curl.CurrentDownloadBytesPerSecond);
            Assert.Equal(700, curl.CurrentUploadBytesPerSecond);
            Assert.Equal(5000, snapshot.TotalDownloadBytesPerSecond);
            Assert.Equal(700, snapshot.TotalUploadBytesPerSecond);
        }
    }

    [Fact]
    public void ASampleThatRunsLate_ShowsTheSpeedOverTheTimeThatPassed()
    {
        long tick = 50_000;
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, tickMs: () => tick);

        tick += 1000;
        monitor.RecordBytes(1, "curl", 500_000, isUpload: false);
        monitor.RecordBytes(1, "curl", 20_000, isUpload: true);
        monitor.SampleRates();
        var onTime = Assert.Single(monitor.TakeSnapshot().Processes);
        Assert.Equal(500_000, onTime.CurrentDownloadBytesPerSecond);
        Assert.Equal(20_000, onTime.CurrentUploadBytesPerSecond);

        // A busy PC runs the next tick a second late: two seconds of bytes at the same speed.
        tick += 2000;
        monitor.RecordBytes(1, "curl", 1_000_000, isUpload: false);
        monitor.RecordBytes(1, "curl", 40_000, isUpload: true);
        monitor.SampleRates();
        var late = Assert.Single(monitor.TakeSnapshot().Processes);
        Assert.Equal(500_000, late.CurrentDownloadBytesPerSecond);
        Assert.Equal(20_000, late.CurrentUploadBytesPerSecond);

        // A sample sooner than the interval still counts as one interval.
        tick += 100;
        monitor.RecordBytes(1, "curl", 300_000, isUpload: false);
        monitor.SampleRates();
        Assert.Equal(300_000, Assert.Single(monitor.TakeSnapshot().Processes).CurrentDownloadBytesPerSecond);
    }

    [Fact]
    public void Snapshot_SaysWhichAppsAreCutOff_AndAtWhatPriority()
    {
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "curl", Action = RuleAction.Block });
        // Only some of its connections: the app isn't cut off.
        rules.AddRule(new BandwidthRule { ProcessName = "wget", Action = RuleAction.Block, RemotePortFilter = 443 });
        // Rules match in order, and the first one for git lets it through.
        rules.AddRule(new BandwidthRule { ProcessName = "git", Action = RuleAction.Allow, Priority = 10 });
        rules.AddRule(new BandwidthRule { ProcessName = "git", Action = RuleAction.Block, Priority = 1 });
        var limiter = new ProcessRateLimiter();
        limiter.Block(4);
        limiter.SetPriority(5, TrafficPriority.High);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), limiter, sampleOnTimer: false, ruleEngine: rules);
        monitor.RecordBytes(1, "curl", 0, isUpload: false);
        monitor.RecordBytes(2, "wget", 100, isUpload: false);
        monitor.RecordBytes(3, "git", 100, isUpload: false);
        monitor.RecordBytes(4, "steam", 0, isUpload: false);
        monitor.RecordBytes(5, "zoom", 100, isUpload: false);
        monitor.RecordBytes(6, "lsass", 0, isUpload: false);
        rules.AddRule(new BandwidthRule { ProcessName = "lsass", Action = RuleAction.Block });

        monitor.SampleRates();
        var apps = monitor.TakeSnapshot().Processes.ToDictionary(p => p.ProcessName);

        Assert.True(apps["curl"].IsBlocked);
        Assert.False(apps["wget"].IsBlocked);
        Assert.False(apps["git"].IsBlocked);
        Assert.True(apps["steam"].IsBlocked);
        Assert.False(apps["zoom"].IsBlocked);
        Assert.False(apps["lsass"].IsBlocked);
        Assert.Equal(TrafficPriority.High, apps["zoom"].TrafficPriority);
        Assert.Equal(TrafficPriority.Normal, apps["curl"].TrafficPriority);
    }

    [Fact]
    public void Snapshot_ShowsTheLimitAProcessIsHeldTo()
    {
        var limiter = new ProcessRateLimiter();
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), limiter, sampleOnTimer: false);
        monitor.RecordBytes(1, "curl", 5000, isUpload: false);
        monitor.RecordBytes(2, "git", 5000, isUpload: false);
        limiter.SetLimit(1, 262_144, 0);
        monitor.SampleRates();

        var snapshot = monitor.TakeSnapshot();
        var curl = snapshot.Processes.Single(p => p.ProcessId == 1);
        var git = snapshot.Processes.Single(p => p.ProcessId == 2);
        Assert.Equal(262_144, curl.DownloadLimitBytesPerSecond);
        Assert.Null(curl.UploadLimitBytesPerSecond);
        Assert.Null(git.DownloadLimitBytesPerSecond);

        limiter.RemoveLimit(1);
        monitor.SampleRates();
        Assert.Null(monitor.TakeSnapshot().Processes.Single(p => p.ProcessId == 1).DownloadLimitBytesPerSecond);
    }

    [Fact]
    public void Usage_CountsEveryByteOnce_WhoeverElseReadsTheMonitor()
    {
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        monitor.RecordBytes(1, "curl", 1000, isUpload: false);
        monitor.RecordBytes(1, "curl", 300, isUpload: true);
        monitor.SampleRates();
        monitor.TakeSnapshot();

        var first = Assert.Single(monitor.TakeUsage().Processes);
        Assert.Equal(1000, first.BytesReceived);
        Assert.Equal(300, first.BytesSent);

        monitor.RecordBytes(1, "curl", 500, isUpload: false);
        monitor.SampleRates();
        monitor.TakeSnapshot();

        var second = Assert.Single(monitor.TakeUsage().Processes);
        Assert.Equal(500, second.BytesReceived);
        Assert.Equal(0, second.BytesSent);

        var idle = monitor.TakeUsage();
        Assert.Equal(0, idle.TotalBytesReceived);
        Assert.Equal(0, idle.TotalBytesSent);
    }

    [Fact]
    public void ACopyToTheLocalNetwork_StaysOutOfTheInternetsShare()
    {
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        monitor.RecordBytes(1, "robocopy", 1000, isUpload: true, scope: TrafficScope.Local);
        monitor.RecordBytes(1, "robocopy", 30, isUpload: true, scope: TrafficScope.Internet);
        monitor.RecordBytes(1, "robocopy", 5, isUpload: true, scope: TrafficScope.All);
        monitor.SampleRates();

        var snapshot = monitor.TakeSnapshot();
        Assert.Equal((1035, 30L), (snapshot.TotalUploadBytesPerSecond, snapshot.InternetUploadBytesPerSecond));
        var app = Assert.Single(snapshot.Processes);
        Assert.Equal((1030, 1000), (app.TotalBytesSent, app.LocalBytesSent));
        var usage = Assert.Single(monitor.TakeUsage().Processes);
        Assert.Equal((1030, 1000), (usage.BytesSent, usage.LocalBytesSent));
        Assert.Equal(0, Assert.Single(monitor.TakeUsage().Processes).LocalBytesSent);
    }

    private const string SvchostPath = @"C:\Windows\System32\svchost.exe";
    private const string ChromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";

    private sealed class FakeProcess : IHeldProcess
    {
        public bool HasExited { get; set; }
        public DateTime? IdFreeSince { get; init; }
        public long? IdFreeSinceTickMs { get; init; }
        public DateTime? StartedUtc { get; init; }
        public long? StartedTickMs { get; init; }
        public bool LetGo { get; private set; }
        public Action? OnLetGo { get; init; }

        public void Dispose()
        {
            LetGo = true;
            OnLetGo?.Invoke();
        }
    }

    /// <summary>What <see cref="HoldProcess"/> hands out for each ID; an ID with nothing is gone.</summary>
    private readonly Dictionary<uint, IHeldProcess> _running = new();

    /// <summary>When the process with each ID started, for IDs a test gives one.</summary>
    private readonly Dictionary<uint, DateTime> _startedAt = new();

    /// <summary>The same start by the tick count, for IDs a test gives one.</summary>
    private readonly Dictionary<uint, long> _startedAtMs = new();
    private DateTime _now = new(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);

    private TrafficMonitor Held(IServiceHosts? hosts = null, IFlowTracker? flows = null, Func<long>? tickMs = null) =>
        new(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, hosts, Hold, () => _now, flows, tickMs: tickMs);

    /// <summary>Like <see cref="HeldProcess.Hold"/>: a process that started after the entry was seen isn't the one seen.</summary>
    private IHeldProcess? Hold(uint processId, DateTime firstSeenUtc, long? firstSeenTickMs)
    {
        if (_startedAt.TryGetValue(processId, out var started)
            && HeldProcess.StartedSince(started, _startedAtMs.TryGetValue(processId, out var startedMs) ? startedMs : null,
                firstSeenUtc, firstSeenTickMs, _now))
            return new FakeProcess { HasExited = true, IdFreeSince = started + TimeSpan.FromMilliseconds(16) };
        return _running.GetValueOrDefault(processId);
    }

    private static FlowKey Flow(ushort localPort) =>
        new(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), localPort, IPAddress.Parse("93.184.216.34"), 443);

    [Fact]
    public void AProcessThatExits_TakesItsFlowsWithIt_SoALatePacketCantNameTheNextOneWithItsId()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath);
        flows.RegisterFlow(Flow(2), 200, "svchost", SvchostPath);
        flows.UnregisterFlow(Flow(2));
        flows.RegisterFlow(Flow(3), 300, "curl", null);
        uint? ownerWhenLetGo = 0;
        var svchost = new FakeProcess { OnLetGo = () => ownerWhenLetGo = flows.LookupProcessId(Flow(1)) };
        _running[200] = svchost;
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();

        svchost.HasExited = true;
        monitor.SampleRates();

        // Gone before the ID is free: a late packet on either flow has no owner, and the flow's
        // own deleted event finds nothing to close.
        Assert.True(svchost.LetGo);
        Assert.Null(ownerWhenLetGo);
        Assert.Null(flows.LookupProcessId(Flow(2)));
        flows.UnregisterFlow(Flow(1));
        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal(300u, flows.LookupProcessId(Flow(3)));
    }

    [Fact]
    public void AProcessWhoseIdAlreadyWentToANewerOne_LeavesThatOnesFlowsAlone()
    {
        var clock = _now;
        var flows = new FlowTracker(() => clock, () => 0);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath);
        clock += TimeSpan.FromSeconds(1);
        // Chrome got the ID and connected before the next sample.
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        _running[200] = new FakeProcess { HasExited = true, IdFreeSince = clock };
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();

        Assert.Empty(monitor.GetAllProcesses());
        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    [Fact]
    public void AnExitedProcessesSocket_CantAdoptALatePacketBackToIt_AndItsIdIsNamedAfresh()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var names = new Dictionary<uint, string> { [200] = "svchost" };
        var local = Flow(1).LocalAddress;
        var sockets = new List<OpenSocket> { new(TransportProtocol.Tcp, local, 1, 200) };
        var owners = new SocketOwners(flows, () => sockets.ToList(), processId => new ProcessIdentity(names[processId], null),
            _ => 1, utcNow: () => _now);
        owners.Refresh();
        Assert.True(owners.TryAdopt(Flow(1), isOutbound: true));
        var svchost = new FakeProcess();
        _running[200] = svchost;
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();

        svchost.HasExited = true;
        monitor.SampleRates();

        // A late packet on its connection, before the socket tables are read again.
        Assert.False(owners.TryAdopt(Flow(1), isOutbound: true));
        Assert.Null(flows.LookupProcessId(Flow(1)));

        // Windows gives the ID to chrome, which opens a socket of its own.
        names[200] = "chrome";
        sockets[0] = new OpenSocket(TransportProtocol.Tcp, local, 2, 200);
        owners.Refresh();
        Assert.True(owners.TryAdopt(Flow(2), isOutbound: true));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    [Fact]
    public void AProcessThatStartedWhileTheSocketTablesWereRead_IsKept()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var local = Flow(1).LocalAddress;
        var readAt = _now;
        // It started just after the read did, and its socket made it into the tables.
        var started = readAt + TimeSpan.FromMilliseconds(5);
        _startedAt[200] = started;
        _running[200] = new FakeProcess();
        var sockets = new List<OpenSocket> { new(TransportProtocol.Tcp, local, 1, 200) };
        var owners = new SocketOwners(flows, () => sockets.ToList(), _ => new ProcessIdentity("chrome", null),
            _ => started.ToFileTimeUtc(), utcNow: () => readAt);
        owners.Refresh();
        using var monitor = Held(flows: flows);

        _now += TimeSpan.FromSeconds(1);
        Assert.True(owners.TryAdopt(Flow(1), isOutbound: true));
        var flow = flows.LookupConnection(Flow(1))!;
        monitor.RecordBytes(200, flow.ProcessName, 100, isUpload: false, flow.ProcessPath, flow.IdentifiedAt);
        monitor.SampleRates();

        Assert.Equal("chrome", Assert.Single(monitor.GetAllProcesses()).ProcessName);
        Assert.NotNull(flows.LookupConnection(Flow(1)));
    }

    [Fact]
    public void ALatePacketOnASocketWhoseProgramClosedSinceTheRead_IsntItsAnymore_AndTheIdsNewProgramGetsItsOwn()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var local = Flow(1).LocalAddress;
        var names = new Dictionary<uint, string> { [200] = "svchost" };
        var started = new Dictionary<uint, long?> { [200] = 1 };
        var sockets = new List<OpenSocket> { new(TransportProtocol.Tcp, local, 1, 200) };
        var owners = new SocketOwners(flows, () => sockets.ToList(), processId => new ProcessIdentity(names[processId], null),
            processId => started[processId], utcNow: () => _now);
        var readAt = _now;
        owners.Refresh();
        using var monitor = Held(flows: flows);

        // svchost exits before the monitor ever sees it, and Windows gives its ID to chrome.
        _now += TimeSpan.FromSeconds(1);
        names[200] = "chrome";
        started[200] = 2;
        _startedAt[200] = _now;
        _running[200] = new FakeProcess();
        _now += TimeSpan.FromSeconds(1);
        // A packet on svchost's old port, before the socket tables are read again. The port can be
        // another program's by now, so the read's dead owner doesn't claim it.
        Assert.False(owners.TryAdopt(Flow(1), isOutbound: true));
        Assert.Null(flows.LookupConnection(Flow(1)));
        // Bytes named svchost by that read still don't count for chrome, which started after it.
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, null, readAt);
        // Chrome opens a connection of its own, found by the next read.
        sockets[0] = new OpenSocket(TransportProtocol.Tcp, local, 2, 200);
        owners.Refresh();
        Assert.True(owners.TryAdopt(Flow(2), isOutbound: true));
        monitor.SampleRates();

        // svchost's entry and flow go. Chrome's flow and socket stay.
        Assert.Empty(monitor.GetAllProcesses());
        Assert.Null(flows.LookupConnection(Flow(1)));
        var chrome = flows.LookupConnection(Flow(2))!;
        Assert.Equal("chrome", chrome.ProcessName);
        Assert.True(owners.TryAdopt(new FlowKey(TransportProtocol.Tcp, local, 2, IPAddress.Parse("1.1.1.1"), 443), isOutbound: true));

        // Chrome's own bytes start an entry of its own, which is held.
        monitor.RecordBytes(200, chrome.ProcessName, 100, isUpload: false, chrome.ProcessPath, chrome.IdentifiedAt);
        monitor.SampleRates();
        Assert.Equal("chrome", Assert.Single(monitor.GetAllProcesses()).ProcessName);
    }

    [Fact]
    public void AFlowNamedBeforeAHeldProcessExited_IsTurnedAwayWhenItArrivesLate()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var svchost = new FakeProcess();
        _running[200] = svchost;
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();
        var namedEarlier = _now;

        // It's held until it's let go, so the ID is its own until then.
        _now += TimeSpan.FromSeconds(1);
        svchost.HasExited = true;
        monitor.SampleRates();
        // A socket owner looked up before the exit, registering after it.
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath, namedEarlier);
        // The next process with the ID is named after it was let go.
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);

        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    [Fact]
    public void AHeldProcessThatExitsAfterTheClockWentBack_StillTakesItsFlowsWithIt()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath);
        var svchost = new FakeProcess();
        _running[200] = svchost;
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();

        _now -= TimeSpan.FromHours(1);
        svchost.HasExited = true;
        monitor.SampleRates();

        Assert.True(svchost.LetGo);
        Assert.Null(flows.LookupConnection(Flow(1)));
    }

    [Fact]
    public void AnUnheldExit_GoesByTheTickCount_WhenTheClockWentBackSinceItsFlowsWereNamed()
    {
        long tick = 0;
        var flows = new FlowTracker(() => _now, () => tick);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath);

        // The clock goes back an hour, and the process is found gone before it could be held.
        tick += 1_000;
        _now -= TimeSpan.FromHours(1);
        _running[200] = new FakeProcess { HasExited = true, IdFreeSince = _now, IdFreeSinceTickMs = tick };
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        // The next process with the ID connects before the old one leaves the list.
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();

        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    [Fact]
    public void ANameOlderThanTheHeldProcess_ComingInAfterTheHold_TakesTheOldProcessesFlowAway()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var chromeStarted = _now;
        var chrome = new FakeProcess { StartedUtc = chromeStarted };
        _running[200] = chrome;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "chrome", 100, isUpload: false, ChromePath, flows.LookupConnection(Flow(2))!.IdentifiedAt);
        monitor.SampleRates();

        // A late packet on a connection of the svchost that had the ID before chrome, named by a
        // read of the socket tables from before chrome started.
        _now += TimeSpan.FromSeconds(1);
        var namedForSvchost = chromeStarted - TimeSpan.FromSeconds(5);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath, namedForSvchost);
        monitor.RecordBytes(200, "svchost", 40, isUpload: false, SvchostPath, namedForSvchost);
        monitor.SampleRates();

        // svchost's flow goes, chrome's stays, and chrome's next bytes start a row of its own.
        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
        Assert.True(chrome.LetGo);
        _running[200] = new FakeProcess { StartedUtc = chromeStarted };
        monitor.RecordBytes(200, "chrome", 60, isUpload: false, ChromePath, flows.LookupConnection(Flow(2))!.IdentifiedAt);
        monitor.SampleRates();
        Assert.Equal(60, Assert.Single(monitor.GetAllProcesses()).TotalBytesReceived);
    }

    [Fact]
    public void ANameOlderThanTheHeldProcess_TakesTheOldProcessesFlowsAwayByTheTickCount()
    {
        long tick = 5_000;
        var flows = new FlowTracker(() => _now, () => tick);
        var chromeStarted = _now;
        // With the clock an hour fast, the svchost that had the ID before chrome opened a
        // connection. The clock was put right before chrome started five seconds later.
        _now = chromeStarted - TimeSpan.FromSeconds(5) + TimeSpan.FromHours(1);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath);
        tick = 10_000;
        _now = chromeStarted;
        var chrome = new FakeProcess { StartedUtc = chromeStarted, StartedTickMs = tick };
        _running[200] = chrome;
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "chrome", 100, isUpload: false, ChromePath, flows.LookupConnection(Flow(2))!.IdentifiedAt);
        monitor.SampleRates();

        // A late packet on another svchost connection, named by a read of the socket tables from
        // before chrome started, shows the ID changed hands.
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        var namedForSvchost = chromeStarted - TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(3), 200, "svchost", SvchostPath, namedForSvchost, 9_000);
        monitor.RecordBytes(200, "svchost", 40, isUpload: false, SvchostPath, namedForSvchost);
        monitor.SampleRates();

        // Every svchost flow goes, the one named while the clock was fast too, and chrome's stays.
        Assert.True(chrome.LetGo);
        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Null(flows.LookupConnection(Flow(3)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    [Fact]
    public void ALateNameReadWhileTheClockWasFast_IsStillOlderThanTheHeldProcess_ByTheTickCount()
    {
        long tick = 9_000;
        var flows = new FlowTracker(() => _now, () => tick);
        var chromeStarted = _now;
        // With the clock an hour fast, a read of the socket tables named the svchost that had the
        // ID before chrome. The clock was put right, svchost exited and chrome got its ID.
        var namedForSvchost = chromeStarted - TimeSpan.FromSeconds(1) + TimeSpan.FromHours(1);
        long namedForSvchostMs = tick;
        tick = 10_000;
        var chrome = new FakeProcess { StartedUtc = chromeStarted, StartedTickMs = tick };
        _running[200] = chrome;
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        using var monitor = Held(flows: flows, tickMs: () => tick);
        var chromeFlow = flows.LookupConnection(Flow(2))!;
        monitor.RecordBytes(200, "chrome", 100, isUpload: false, ChromePath, chromeFlow.IdentifiedAt,
            FlowTracker.IdentifiedAtTickMs(chromeFlow));
        monitor.SampleRates();
        Assert.False(chrome.LetGo);

        // A late packet on svchost's connection, named by that read. By the clock it's an hour
        // newer than chrome, by the tick count a second older.
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath, namedForSvchost, namedForSvchostMs);
        monitor.RecordBytes(200, "svchost", 40, isUpload: false, SvchostPath, namedForSvchost, namedForSvchostMs);
        monitor.SampleRates();

        // The ID changed hands: the row goes with svchost's flow, and chrome's flow stays.
        Assert.True(chrome.LetGo);
        Assert.Empty(monitor.GetAllProcesses());
        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    [Fact]
    public void ALateNameReadWhileTheClockWasBack_IsStillNewerThanTheHeldProcess_ByTheTickCount()
    {
        long tick = 10_000;
        var flows = new FlowTracker(() => _now, () => tick);
        var chrome = new FakeProcess { StartedUtc = _now, StartedTickMs = tick };
        _running[200] = chrome;
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        using var monitor = Held(flows: flows, tickMs: () => tick);
        var first = flows.LookupConnection(Flow(2))!;
        monitor.RecordBytes(200, "chrome", 100, isUpload: false, ChromePath, first.IdentifiedAt,
            FlowTracker.IdentifiedAtTickMs(first));
        monitor.SampleRates();

        // The clock goes back an hour, a read of the socket tables names chrome for another
        // connection, and the clock is put right again before a packet on it comes in. By the
        // clock the name is an hour older than chrome, by the tick count a second newer.
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1) - TimeSpan.FromHours(1);
        flows.RegisterFlow(Flow(3), 200, "chrome", ChromePath);
        tick += 1_000;
        _now += TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);
        var late = flows.LookupConnection(Flow(3))!;
        monitor.RecordBytes(200, "chrome", 40, isUpload: false, ChromePath, late.IdentifiedAt,
            FlowTracker.IdentifiedAtTickMs(late));
        monitor.SampleRates();

        // Chrome had the ID all along: its row, its hold and its connections stay.
        Assert.False(chrome.LetGo);
        Assert.Equal(140, Assert.Single(monitor.GetAllProcesses()).TotalBytesReceived);
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
        Assert.Equal("chrome", flows.LookupConnection(Flow(3))?.ProcessName);
    }

    [Fact]
    public void ALatePacketOnAFlowNamedWhileTheClockWasFast_TellsTheMonitorItsTickCount()
    {
        long tick = 9_000;
        var flows = new FlowTracker(() => _now, () => tick);
        var chromeStarted = _now;
        // With the clock an hour fast, the updater that had the ID before chrome was named for a
        // connection. The clock was put right, the updater exited and chrome got its ID.
        var namedForUpdater = chromeStarted - TimeSpan.FromSeconds(1) + TimeSpan.FromHours(1);
        long namedForUpdaterMs = tick;
        tick = 10_000;
        var chrome = new FakeProcess { StartedUtc = chromeStarted, StartedTickMs = tick };
        _running[200] = chrome;
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(2), 200, "chrome", ChromePath);
        using var monitor = Held(flows: flows, tickMs: () => tick);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), new RuleEngine(), monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        interceptor.ProcessNetworkPacket(Sent(Flow(2)), Outbound());
        monitor.SampleRates();
        Assert.Equal("chrome", Assert.Single(monitor.GetAllProcesses()).ProcessName);

        // A late packet on the updater's connection, before the socket tables are read again.
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        flows.RegisterFlow(Flow(1), 200, "updater", null, namedForUpdater, namedForUpdaterMs);
        interceptor.ProcessNetworkPacket(Sent(Flow(1)), Outbound());
        monitor.SampleRates();

        Assert.True(chrome.LetGo);
        Assert.Empty(monitor.GetAllProcesses());
        Assert.Null(flows.LookupConnection(Flow(1)));
        Assert.Equal("chrome", flows.LookupConnection(Flow(2))?.ProcessName);
    }

    private static byte[] Sent(FlowKey flow) =>
        WinDivertInterceptorTests.Ipv4Tcp(flow.LocalAddress, flow.LocalPort, flow.RemoteAddress, flow.RemotePort, 100);

    private static WinDivertAddress Outbound() => new() { Layer = WinDivert.Layer.Network, Outbound = true };

    [Fact]
    public void AProcessGoneBeforeItCouldBeHeld_LeavesNoCutoffBehind()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        using var monitor = Held(flows: flows);
        var namedEarlier = _now;
        monitor.RecordBytes(300, "curl", 700, isUpload: true);
        _now += TimeSpan.FromSeconds(1);
        monitor.SampleRates();
        Assert.Empty(monitor.GetAllProcesses());

        // Nothing is known about who has the ID since, so a flow named before may be the next one's.
        flows.RegisterFlow(Flow(1), 300, "chrome", ChromePath, namedEarlier);

        Assert.Equal("chrome", flows.LookupConnection(Flow(1))?.ProcessName);
    }

    [Fact]
    public void ForgettingAnExitedProcess_DoesntHoldUpTheNextSample()
    {
        var flows = new FlowTracker();
        var svchost = new FakeProcess();
        _running[200] = svchost;
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();
        svchost.HasExited = true;
        bool? sampledMeanwhile = null;
        // The socket owners can be in the middle of reading the socket tables when told to forget.
        flows.ForgettingProcess += (_, _, _) =>
        {
            var other = new Thread(monitor.SampleRates);
            other.Start();
            sampledMeanwhile = other.Join(TimeSpan.FromSeconds(5));
        };

        monitor.SampleRates();

        Assert.True(sampledMeanwhile);
        Assert.True(svchost.LetGo);
    }

    [Fact]
    public void SamplingAfterDispose_HoldsNothing()
    {
        var handedOut = new List<FakeProcess>();
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, null,
            (_, _, _) =>
            {
                var process = new FakeProcess();
                handedOut.Add(process);
                return process;
            });
        monitor.RecordBytes(200, "curl", 100, isUpload: false);
        int heldBeforeTheStop = handedOut.Count;

        // A timer tick that was already on its way when the service stopped, and a late packet.
        monitor.Dispose();
        monitor.SampleRates();
        monitor.RecordBytes(201, "git", 100, isUpload: false);

        Assert.Equal(heldBeforeTheStop, handedOut.Count);
        Assert.All(handedOut, process => Assert.True(process.LetGo));
    }

    [Fact]
    public void AProcessIsHeldFromItsFirstPacket_SoItsIdCantGoToAnotherBeforeTheFirstSample()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var svchost = new FakeProcess();
        _running[200] = svchost;
        using var monitor = Held(flows: flows);
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath);
        var namedBeforeTheExit = _now;
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath, namedBeforeTheExit);

        // It exits before the first sample. Held since its first packet, its ID stays its own
        // until it's let go, so no other program can get it and add to its row meanwhile.
        _now += TimeSpan.FromMilliseconds(500);
        svchost.HasExited = true;
        _running.Remove(200);
        monitor.SampleRates();

        Assert.True(svchost.LetGo);
        Assert.Empty(monitor.GetAllProcesses());
        Assert.Null(flows.LookupConnection(Flow(1)));
        // A name of it read before the exit, coming in late, is turned away.
        flows.RegisterFlow(Flow(2), 200, "svchost", SvchostPath, namedBeforeTheExit);
        Assert.Null(flows.LookupConnection(Flow(2)));
    }

    [Fact]
    public void AProcessWhoseIdWentToAnotherBeforeItsFirstPacketWasCounted_LeavesAtTheFirstSample()
    {
        var flows = new FlowTracker(() => _now, () => 0);
        var namedEarlier = _now;
        flows.RegisterFlow(Flow(1), 200, "svchost", SvchostPath, namedEarlier);
        // svchost exited and Windows gave its ID to chrome before svchost's last packet was counted.
        _now += TimeSpan.FromMilliseconds(200);
        _startedAt[200] = _now;
        _running[200] = new FakeProcess();
        _now += TimeSpan.FromMilliseconds(200);
        using var monitor = Held(flows: flows);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath, namedEarlier);

        monitor.SampleRates();

        // svchost's row and flow go, and chrome's first bytes start a row of its own.
        Assert.Empty(monitor.GetAllProcesses());
        Assert.Null(flows.LookupConnection(Flow(1)));
        monitor.RecordBytes(200, "chrome", 50, isUpload: false, ChromePath);
        monitor.SampleRates();
        var chrome = Assert.Single(monitor.GetAllProcesses());
        Assert.Equal(("chrome", 50L), (chrome.ProcessName, chrome.TotalBytesReceived));
    }

    [Fact]
    public void AProcessThatExits_LeavesTheList_AndTheNextOneWithItsIdStartsItsOwn()
    {
        var hosts = new FakeServiceHosts();
        hosts.Set(200, "DoSvc");
        var svchost = new FakeProcess();
        _running[200] = svchost;
        using var monitor = Held(hosts);
        monitor.RecordBytes(200, "svchost", 100, isUpload: false, SvchostPath);
        monitor.SampleRates();
        Assert.False(svchost.LetGo);

        svchost.HasExited = true;
        hosts.Remove(200);
        monitor.SampleRates();
        Assert.True(svchost.LetGo);
        Assert.Empty(monitor.TakeSnapshot().Processes);
        Assert.Null(monitor.GetProcessInfo(200));

        // Windows gives the ID to chrome only once the svchost is let go.
        _running[200] = new FakeProcess();
        monitor.RecordBytes(200, "chrome", 50, isUpload: false, ChromePath);
        monitor.SampleRates();

        var chrome = Assert.Single(monitor.TakeSnapshot().Processes);
        Assert.Equal(("chrome", ChromePath, 50L), (chrome.ProcessName, chrome.ProcessPath, chrome.TotalBytesReceived));
        Assert.Null(chrome.Services);

        // A quota on DoSvc keeps the svchost's bytes and never gets chrome's.
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule
        {
            ServiceName = "DoSvc",
            Quota = new QuotaConfig { LimitBytes = 1_000_000, Period = QuotaPeriod.Daily }
        });
        var quotas = new QuotaTracker(rules, monitor);
        quotas.Update();
        Assert.Equal(100, quotas.GetQuotaState("DoSvc")!.UsedBytes);
    }

    [Fact]
    public void AProcessGoneBeforeItCouldBeHeld_LeavesTheList_ButKeepsItsBytes()
    {
        using var monitor = Held();
        monitor.RecordBytes(300, "curl", 700, isUpload: true);
        monitor.SampleRates();

        Assert.Empty(monitor.GetAllProcesses());
        var curl = Assert.Single(monitor.GetUsageTotals());
        Assert.Equal(700, curl.TotalBytesSent);
    }

    [Fact]
    public void AProcessThatCantBeHeld_StaysListed()
    {
        _running[4] = HeldProcess.Unheld;
        using var monitor = Held();
        monitor.RecordBytes(4, "System", 100, isUpload: false);
        monitor.SampleRates();
        monitor.SampleRates();

        Assert.Equal(100, Assert.Single(monitor.GetAllProcesses()).TotalBytesReceived);
    }

    [Fact]
    public void AProcessThatCouldntBeHeld_IsTriedAgainAboutEveryMinute()
    {
        var asked = 0;
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, null,
            (processId, firstSeen, firstSeenMs) =>
            {
                asked++;
                return Hold(processId, firstSeen, firstSeenMs);
            }, () => _now);
        // Opening it failed for a moment (a security product had it, say).
        _running[300] = HeldProcess.Unheld;
        monitor.RecordBytes(300, "curl", 100, isUpload: false);
        monitor.SampleRates();
        int askedAtFirst = asked;

        // Still failing a minute on, so it stays listed and is tried again the minute after.
        _now += TimeSpan.FromSeconds(30);
        monitor.SampleRates();
        Assert.Equal(askedAtFirst, asked);
        _now += TimeSpan.FromSeconds(30);
        monitor.SampleRates();
        Assert.Equal(askedAtFirst + 1, asked);
        Assert.Single(monitor.GetAllProcesses());

        // It exited meanwhile, which the next try finds.
        _running.Remove(300);
        _now += TimeSpan.FromMinutes(1);
        monitor.SampleRates();

        Assert.Empty(monitor.GetAllProcesses());
        Assert.Equal(100, Assert.Single(monitor.GetUsageTotals()).TotalBytesReceived);
    }

    [Fact]
    public void AProcessThatCouldntBeHeld_IsTriedAgain_WhenTheClockIsSetBack()
    {
        using var monitor = Held();
        _running[300] = HeldProcess.Unheld;
        monitor.RecordBytes(300, "curl", 100, isUpload: false);
        monitor.SampleRates();

        // Its next try would otherwise wait an hour for the clock to catch up.
        _running.Remove(300);
        _now -= TimeSpan.FromHours(1);
        monitor.SampleRates();

        Assert.Empty(monitor.GetAllProcesses());
    }

    [Fact]
    public void AProcessTriedAgainAfterTheClockWentBack_IsToldFromTheNextOneWithItsId_ByTheTickCount()
    {
        long tick = 1_000;
        using var monitor = Held(tickMs: () => tick);
        // Opening curl failed for a moment, so it's taken to be running and tried again.
        _running[300] = HeldProcess.Unheld;
        monitor.RecordBytes(300, "curl", 100, isUpload: false);
        monitor.SampleRates();

        // The clock goes back an hour, curl exits, and Windows gives its ID to chrome. By the clock
        // chrome started an hour before curl was first seen, by the tick count 29 seconds after.
        tick += 29_000;
        _now += TimeSpan.FromSeconds(29) - TimeSpan.FromHours(1);
        _startedAt[300] = _now;
        _startedAtMs[300] = tick;
        _running[300] = new FakeProcess { StartedUtc = _now, StartedTickMs = tick };
        tick += 1_000;
        _now += TimeSpan.FromSeconds(1);
        monitor.SampleRates();

        // curl's row is done, and chrome's bytes won't join it.
        Assert.Empty(monitor.GetAllProcesses());
        Assert.Equal(100, Assert.Single(monitor.GetUsageTotals()).TotalBytesReceived);
    }

    [Fact]
    public void TheIdleProcessAndTheKernel_AreNeverTriedAgain()
    {
        var asked = new List<uint>();
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false, null,
            (processId, _, _) =>
            {
                asked.Add(processId);
                return HeldProcess.Unheld;
            }, () => _now);
        monitor.RecordBytes(0, "Idle", 100, isUpload: false);
        monitor.RecordBytes(4, "System", 100, isUpload: false);
        monitor.SampleRates();

        _now += TimeSpan.FromMinutes(5);
        monitor.SampleRates();

        Assert.Equal([0u, 4u], asked.Order().ToList());
        Assert.Equal(2, monitor.GetAllProcesses().Count);
    }

    [Fact]
    public void ExitedProcesses_GiveTheHistoryTheirLastBytes_ThenJoinTheirProgramsTotal()
    {
        var first = new FakeProcess();
        var second = new FakeProcess();
        _running[300] = first;
        _running[304] = second;
        using var monitor = Held();
        monitor.RecordBytes(300, "curl", 100, isUpload: false);
        monitor.RecordBytes(304, "curl", 200, isUpload: false);
        monitor.SampleRates();
        Assert.Equal(300, monitor.TakeUsage().TotalBytesReceived);

        // In flight when it exited.
        monitor.RecordBytes(300, "curl", 40, isUpload: false);
        first.HasExited = true;
        second.HasExited = true;
        monitor.SampleRates();
        Assert.Equal(40, monitor.TakeUsage().TotalBytesReceived);

        _now += TimeSpan.FromMinutes(10);
        monitor.SampleRates();

        var curl = Assert.Single(monitor.GetUsageTotals());
        Assert.Equal(("curl", 340L), (curl.ProcessName, curl.TotalBytesReceived));
        // Already in the history, so not again.
        Assert.Empty(monitor.TakeUsage().Processes);
    }

    [Fact]
    public void HeldProcess_HoldsARealProcessUntilItExits_AndRefusesOneNewerThanFirstSeen()
    {
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        })!;
        uint processId = (uint)child.Id;

        // Seen before it started, so whatever was seen then was another process, and it's gone.
        using var replaced = HeldProcess.Hold(processId, child.StartTime.ToUniversalTime().AddSeconds(-5));
        Assert.NotNull(replaced);
        Assert.True(replaced.HasExited);
        // A tick past its start stamp, which can be up to 15.6 ms behind when it really started.
        Assert.InRange(replaced.IdFreeSince!.Value - child.StartTime.ToUniversalTime(),
            TimeSpan.FromMilliseconds(15.625), TimeSpan.FromMilliseconds(20));
        // The same moment on the tick count, as far as the clock hasn't been set since.
        var sinceFree = DateTime.UtcNow - replaced.IdFreeSince!.Value;
        Assert.InRange(Environment.TickCount64 - replaced.IdFreeSinceTickMs!.Value,
            (long)sinceFree.TotalMilliseconds - 100, (long)sinceFree.TotalMilliseconds + 100);

        using var held = HeldProcess.Hold(processId, DateTime.UtcNow);
        Assert.NotNull(held);
        Assert.NotSame(HeldProcess.Unheld, held);
        Assert.False(held.HasExited);
        Assert.Equal(child.StartTime.ToUniversalTime(), held.StartedUtc);
        var sinceStarted = DateTime.UtcNow - held.StartedUtc!.Value;
        Assert.InRange(Environment.TickCount64 - held.StartedTickMs!.Value,
            (long)sinceStarted.TotalMilliseconds - 100, (long)sinceStarted.TotalMilliseconds + 100);

        child.Kill();
        child.WaitForExit();
        Assert.True(held.HasExited);
    }

    [Fact]
    public void HeldProcess_TellsTheProcessFirstSeenFromANewerOne_ByTheTickCount()
    {
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        })!;
        uint processId = (uint)child.Id;
        var started = child.StartTime.ToUniversalTime();
        long startedMs = Environment.TickCount64 - (long)(DateTime.UtcNow - started).TotalMilliseconds;

        // First seen just now, with the clock set back since it started, so the clock read five
        // seconds before its start: it's still the process seen.
        using var held = HeldProcess.Hold(processId, started.AddSeconds(-5), Environment.TickCount64);
        Assert.NotNull(held);
        Assert.NotSame(HeldProcess.Unheld, held);
        Assert.False(held.HasExited);

        // First seen five seconds before it started, with the clock set back between the two, so
        // the clock read after its start: what was seen then had the ID before it, and is gone.
        using var replaced = HeldProcess.Hold(processId, DateTime.UtcNow, startedMs - 5_000);
        Assert.NotNull(replaced);
        Assert.True(replaced.HasExited);
        Assert.Equal(started + HeldProcess.StartStampLag, replaced.IdFreeSince);

        child.Kill();
        child.WaitForExit();
    }

    [Fact]
    public void HeldProcess_AStartTheClockWentBackPast_HasNoTickCount()
    {
        var started = new DateTime(2026, 11, 15, 22, 0, 0, DateTimeKind.Utc);

        // Held a minute after it started, its start is a minute back on the tick count.
        Assert.Equal(40_000, HeldProcess.TickCountAt(started, started.AddMinutes(1), 100_000));
        // It started at boot with the clock five hours fast, which Windows Time then put right.
        // Counted back, it would have started hours after it was held, so the tick count can't
        // say whether a name came before it, and the clock decides.
        Assert.Null(HeldProcess.TickCountAt(started, started.AddMinutes(1).AddHours(-5), 100_000));
    }

    [Fact]
    public void HeldProcess_ForAnIdNoProcessHas_SaysSinceWhenItWasFree()
    {
        var before = DateTime.UtcNow;
        long beforeMs = Environment.TickCount64;
        using var gone = HeldProcess.Hold(uint.MaxValue - 3, before.AddMinutes(-1));
        var after = DateTime.UtcNow;
        long afterMs = Environment.TickCount64;

        Assert.NotNull(gone);
        Assert.True(gone.HasExited);
        Assert.InRange(gone.IdFreeSince!.Value, before, after);
        Assert.InRange(gone.IdFreeSinceTickMs!.Value, beforeMs, afterMs);
        Assert.Null(gone.StartedUtc);
    }

    [Fact]
    public void HeldProcess_StartedAt_ReadsWhenARealProcessStarted()
    {
        using var self = Process.GetCurrentProcess();

        Assert.Equal(self.StartTime.ToUniversalTime().ToFileTimeUtc(), HeldProcess.StartedAt((uint)self.Id));
        Assert.Equal(0, HeldProcess.StartedAt(4));
        Assert.Null(HeldProcess.StartedAt(uint.MaxValue - 3));
    }
}
