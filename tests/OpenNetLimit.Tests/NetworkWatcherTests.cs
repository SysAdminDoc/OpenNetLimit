using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Plugins;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>Joins and leaves networks as Windows would report them.</summary>
internal sealed class FakeNetworkWatcher(NetworkState? current = null) : INetworkWatcher
{
    public NetworkState? Current { get; private set; } = current;

    public event Action? Changed;

    public void Refresh()
    {
    }

    public void Set(NetworkState? network)
    {
        Current = network;
        Changed?.Invoke();
    }
}

public sealed class NetworkWatcherTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly NetworkState Hotspot = new() { Metered = true, NetworkNames = ["Phone hotspot"] };
    private static readonly NetworkState HomeWifi = new() { NetworkNames = ["Home WiFi"] };

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"onl-network-{Guid.NewGuid():N}");
    private readonly TrafficMonitor _monitor = new();
    private readonly RuleEngine _rules = new();
    private readonly ProcessRateLimiter _limiter = new();
    private readonly FlowTracker _flows = new();
    private readonly ControlPlaneState _controlPlane = new();

    [Fact]
    public void ANeighborOnThePcsOwnIPv6Network_IsLocal_ButNotOnePastAVpn()
    {
        static IPAddress A(string address) => IPAddress.Parse(address);
        try
        {
            NetworkWatcher.SetOwnNetworks(
            [
                (NetworkInterfaceType.Ethernet, "Intel(R) Ethernet Connection",
                    new[] { (A("2001:db8:77:2:1c2d:3e4f:5a6b:7c8d"), 64), (A("2001:db8:77:2:aaaa::5"), 64), (A("fe80::1"), 64) }),
                (NetworkInterfaceType.Ethernet, "TAP-Windows Adapter V9", new[] { (A("2001:db8:77:9::5"), 64) }),
                ((NetworkInterfaceType)53, "WireGuard Tunnel", new[] { (A("2001:db8:77:a::5"), 64) }),
                (NetworkInterfaceType.Tunnel, "Teredo Tunneling Pseudo-Interface", new[] { (A("2001:0:77::5"), 32) })
            ]);

            Assert.Equal(TrafficScope.Local, PcLimitScope.ScopeOf(A("2001:db8:77:2::99"), loopback: false, pastALink: false));
            Assert.False(PcLimitScope.Applies(new WholePcLimit { DownloadBytesPerSecond = 1000 }, isUpload: false,
                A("2001:db8:77:2::99"), loopback: false));
            foreach (var outside in new[] { "2001:db8:77:3::99", "2001:db8:77:9::99", "2001:db8:77:a::99", "2001:0:77::99" })
                Assert.Equal(TrafficScope.Internet, PcLimitScope.ScopeOf(A(outside), loopback: false, pastALink: false));
        }
        finally
        {
            PcLimitScope.SetOwnNetworks([]);
        }
    }

    [Fact]
    public async Task JoiningAMeteredNetwork_PutsAMeteredOnlyRuleInForce_AndLeavingLiftsIt()
    {
        var network = new FakeNetworkWatcher(HomeWifi);
        using var worker = CreateWorker(network);
        await worker.StartAsync(CancellationToken.None);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 });
        _flows.RegisterFlow(Flow(), 200, "steam", @"C:\Steam\steam.exe");
        bool before = _limiter.HasLimit(200);

        network.Set(Hotspot);
        bool joined = _limiter.HasLimit(200);
        network.Set(HomeWifi);
        bool left = _limiter.HasLimit(200);
        await worker.StopAsync(CancellationToken.None);

        Assert.False(before);
        Assert.True(joined);
        Assert.False(left);
    }

    [Fact]
    public async Task ANetworkTheUserSetAsMetered_TurnsMeteredRulesAndAskModeOn_ThroughARestart()
    {
        var gate = new AskGate();
        gate.SetAskWhenMetered(true);
        var network = new FakeNetworkWatcher(HomeWifi);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 });
        _flows.RegisterFlow(Flow(), 200, "steam", @"C:\Steam\steam.exe");
        var seen = new List<(bool Limit, bool Ask, string? SetByUser)>();
        void See(EngineWorker worker) =>
            seen.Add((_limiter.HasLimit(200), gate.Enabled, worker.GetDiagnosticInfo().Network?.MeteredByUser));
        using (var worker = CreateWorker(network, gate))
        {
            await worker.StartAsync(CancellationToken.None);
            See(worker);
            _controlPlane.MeteredNetworksHandler!(MeteredNetworks.Parse("""{"names": [" home wifi "]}"""));
            See(worker);
            network.Set(new NetworkState { NetworkNames = ["Network 2"] });
            See(worker);
            await worker.StopAsync(CancellationToken.None);
        }

        network.Set(HomeWifi);
        using var restarted = CreateWorker(network, gate);
        await restarted.StartAsync(CancellationToken.None);
        See(restarted);
        _controlPlane.MeteredNetworksHandler!(new MeteredNetworks());
        See(restarted);
        await restarted.StopAsync(CancellationToken.None);

        Assert.Equal([(false, false, null), (true, true, "home wifi"), (false, false, null), (true, true, "home wifi"), (false, false, null)], seen);
    }

    [Fact]
    public async Task ARuleOnANamedNetwork_FollowsThatNetworkWhateverTheCase()
    {
        var network = new FakeNetworkWatcher(Hotspot);
        using var worker = CreateWorker(network);
        await worker.StartAsync(CancellationToken.None);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", NetworkNames = ["home wifi"], DownloadBytesPerSecond = 65_536 });
        _flows.RegisterFlow(Flow(), 200, "steam", @"C:\Steam\steam.exe");
        bool before = _limiter.HasLimit(200);

        network.Set(HomeWifi);
        bool joined = _limiter.HasLimit(200);
        network.Set(new NetworkState { NetworkNames = ["Network 2"] });
        bool left = _limiter.HasLimit(200);
        await worker.StopAsync(CancellationToken.None);

        Assert.False(before);
        Assert.True(joined);
        Assert.False(left);
    }

    [Fact]
    public async Task MeteredOnlyOnANamedNetwork_AppliesOnlyWhenBothHold()
    {
        var network = new FakeNetworkWatcher(HomeWifi);
        using var worker = CreateWorker(network);
        await worker.StartAsync(CancellationToken.None);
        _rules.AddRule(new BandwidthRule
        {
            ProcessName = "steam",
            MeteredOnly = true,
            NetworkNames = ["Phone hotspot"],
            DownloadBytesPerSecond = 65_536
        });
        _flows.RegisterFlow(Flow(), 200, "steam", @"C:\Steam\steam.exe");
        var seen = new List<bool> { _limiter.HasLimit(200) };

        network.Set(new NetworkState { Metered = false, NetworkNames = ["Phone hotspot"] });
        seen.Add(_limiter.HasLimit(200));
        network.Set(new NetworkState { Metered = true, NetworkNames = ["Cafe"] });
        seen.Add(_limiter.HasLimit(200));
        network.Set(Hotspot);
        seen.Add(_limiter.HasLimit(200));
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(new[] { false, false, false, true }, seen);
    }

    [Fact]
    public async Task TheStatus_ShowsTheNetworkAndCountsOnlyTheRulesThatApplyOnIt()
    {
        var network = new FakeNetworkWatcher(HomeWifi);
        using var worker = CreateWorker(network);
        await worker.StartAsync(CancellationToken.None);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 });
        _rules.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 65_536 });
        var atHome = worker.GetDiagnosticInfo();

        network.Set(Hotspot);
        var onTheHotspot = worker.GetDiagnosticInfo();
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(HomeWifi, atHome.Network);
        Assert.Equal(1, atHome.ActiveRules);
        Assert.Equal(Hotspot, onTheHotspot.Network);
        Assert.Equal(2, onTheHotspot.ActiveRules);
    }

    [Fact]
    public async Task WithoutANoticeFromWindows_TheRuleStillFollowsTheNetworkWithinFiveSeconds()
    {
        var now = HomeWifi;
        using var network = new NetworkWatcher(() => now, watch: null, NetworkWatcher.PollEvery);
        using var worker = CreateWorker(network);
        await worker.StartAsync(CancellationToken.None);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 });
        _flows.RegisterFlow(Flow(), 200, "steam", @"C:\Steam\steam.exe");
        Assert.False(_limiter.HasLimit(200));

        now = Hotspot;
        bool joined = await WithinAsync(TimeSpan.FromSeconds(5), () => _limiter.HasLimit(200));
        now = HomeWifi;
        bool left = await WithinAsync(TimeSpan.FromSeconds(5), () => !_limiter.HasLimit(200));
        await worker.StopAsync(CancellationToken.None);

        Assert.True(joined);
        Assert.True(left);
    }

    [Fact]
    public async Task ANoticeFromWindows_ReadsTheNetworkAgainRightAway()
    {
        var now = HomeWifi;
        Action? notice = null;
        using var watcher = new NetworkWatcher(() => now, changed => { notice = changed; return null; }, TimeSpan.FromHours(1));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += () => changed.TrySetResult();
        Assert.Equal(HomeWifi, watcher.Current);

        now = Hotspot;
        notice!();
        await changed.Task.WaitAsync(Timeout);

        Assert.Equal(Hotspot, watcher.Current);
    }

    [Fact]
    public void TheSameNetworkReadAgain_IsNoChange()
    {
        int changes = 0;
        using var watcher = new NetworkWatcher(() => new NetworkState { NetworkNames = ["B", "A"] }, null, TimeSpan.FromHours(1));
        watcher.Changed += () => changes++;

        watcher.Refresh();
        watcher.Refresh();

        Assert.Equal(0, changes);
        Assert.Equal(new NetworkState { NetworkNames = ["A", "B"] }, watcher.Current);
    }

    [Fact]
    public void AReadThatFails_KeepsTheNetworkAsLastRead()
    {
        bool fail = false;
        int changes = 0;
        using var watcher = new NetworkWatcher(
            () => fail ? throw new System.Runtime.InteropServices.COMException("RPC server unavailable") : Hotspot,
            null, TimeSpan.FromHours(1));
        watcher.Changed += () => changes++;

        fail = true;
        watcher.Refresh();

        Assert.Equal(Hotspot, watcher.Current);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void ANetworkThatCouldNeverBeRead_IsUnknown()
    {
        using var watcher = new NetworkWatcher(() => throw new UnauthorizedAccessException(), null, TimeSpan.FromHours(1));

        Assert.Null(watcher.Current);
    }

    [Fact]
    public void TheWindowsNetworkList_TakesASubscriptionAndLetsItGo()
    {
        // Read only: it asks to be told of changes, then stops asking. A failure says what Windows
        // refused, which is the only way to see it on CI's Windows Server runner.
        var warnings = new WarningCollector();
        System.Diagnostics.Trace.Listeners.Add(warnings);
        IDisposable? subscription;
        try
        {
            subscription = NlmNetworks.Watch(() => { });
        }
        finally
        {
            System.Diagnostics.Trace.Listeners.Remove(warnings);
        }
        using (subscription)
            Assert.True(subscription is not null, string.Join(" | ", warnings.Lines));
    }

    private sealed class WarningCollector : System.Diagnostics.TraceListener
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public IEnumerable<string> Lines => _lines;
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (message is not null && message.Contains("network", StringComparison.OrdinalIgnoreCase))
                _lines.Enqueue(message);
        }
    }

    [Fact]
    public void ANetworkListWithoutCostEvents_StillHasItsNetworkEventsWatched()
    {
        // Windows Server's network list raises no cost events. Asking for them threw, and the
        // network events went unwatched with them (CI's runner, 2026-12-18).
        var list = new FakeNetworkList(raisesCostEvents: false);

        var subscription = NlmNetworks.Advise(list, () => { });

        Assert.NotNull(subscription);
        var point = Assert.Single(list.Points);
        Assert.Equal(NlmNetworks.NetworkEventsId, point.Iid);
        Assert.Equal(1, point.Advised);
        subscription.Dispose();
        Assert.Equal(1, point.Unadvised);
    }

    [Fact]
    public void ANetworkListWhoseCostPointRefusesTheSink_StillHasItsNetworkEventsWatched()
    {
        // The cost point is found but won't take the sink: that used to drop the whole
        // subscription, network events included (CI's Windows Server runner, 2026-12-19).
        var list = new FakeNetworkList(raisesCostEvents: true, costSinkRefused: true);

        var subscription = NlmNetworks.Advise(list, () => { });

        Assert.NotNull(subscription);
        var network = Assert.Single(list.Points, p => p.Iid == NlmNetworks.NetworkEventsId);
        Assert.Equal(1, network.Advised);
        var cost = Assert.Single(list.Points, p => p.Iid == NlmNetworks.CostEventsId);
        Assert.Equal(0, cost.Advised);
        subscription.Dispose();
        Assert.Equal(1, network.Unadvised);
        Assert.Equal(0, cost.Unadvised);
    }

    [Fact]
    public void ANetworkListWithBothKindsOfEvents_HasBothWatched()
    {
        var list = new FakeNetworkList(raisesCostEvents: true);

        using var subscription = NlmNetworks.Advise(list, () => { });

        Assert.NotNull(subscription);
        Assert.Equal(new[] { NlmNetworks.CostEventsId, NlmNetworks.NetworkEventsId }, list.Points.Select(p => p.Iid));
        Assert.All(list.Points, p => Assert.Equal(1, p.Advised));
    }

    [Fact]
    public void ANetworkListThatRaisesNoEvents_IsReadOnTheTimerInstead()
    {
        var list = new FakeNetworkList(raisesCostEvents: false, raisesNetworkEvents: false);

        Assert.Null(NlmNetworks.Advise(list, () => { }));
        Assert.Empty(list.Points);
    }

    [Fact]
    public async Task AMeteredConnection_TurnsAskModeOn_AndLeavingPutsItBack_UnlessItWasSetByHand()
    {
        var network = new FakeNetworkWatcher(HomeWifi);
        var gate = new AskGate();
        using var worker = CreateWorker(network, gate);
        await worker.StartAsync(CancellationToken.None);
        network.Set(Hotspot);
        Assert.False(gate.Enabled);

        // The option starts off, and turning it on counts for the hotspot the PC is on already.
        var status = _controlPlane.AskWhenMeteredHandler!(true);
        Assert.True(status is { Enabled: true, AskWhenMetered: true, OnForMetered: true });
        AskGate.Verdict Try() => gate.Check(300, "tool", null, ProcessProtection.None, loopback: false,
            IPAddress.Parse("93.184.216.34"), 443, "Tcp", null, () => false);
        Try();
        _controlPlane.AskAnswerHandler!(new AskAnswer
        {
            Id = Assert.Single(gate.Pending()).Id, Choice = AskChoice.AllowOnce
        });

        network.Set(null);
        Assert.True(gate.Enabled);
        network.Set(HomeWifi);
        Assert.False(gate.Enabled);
        // The hotspot dropped and came back, and the program that got Allow once is still running.
        network.Set(Hotspot);
        Assert.True(gate.Enabled);
        Assert.Equal(AskGate.Verdict.Pass, Try());

        // Turned off by hand, it stays off until the next metered connection.
        Assert.False(_controlPlane.AskModeHandler!(false).Enabled);
        network.Set(new NetworkState { Metered = true, NetworkNames = ["Phone hotspot", "VPN"] });
        Assert.False(gate.Enabled);
        network.Set(HomeWifi);
        network.Set(Hotspot);
        Assert.True(gate.Status().OnForMetered);

        // Turned on by hand, it's the user's and outlives the hotspot.
        Assert.False(_controlPlane.AskModeHandler!(true).OnForMetered);
        network.Set(HomeWifi);
        Assert.True(gate.Enabled);
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AMeteredConnection_LeavesAskModeOff_UntilThereAreRulesToGoBy()
    {
        // rules.json didn't load, so no rule names any app and Ask mode would hold every one.
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "rules.json"), "{ bad json");
        File.WriteAllText(Path.Combine(_dataDir, "ask-mode.json"), """{"enabled":false,"askWhenMetered":true}""");
        var network = new FakeNetworkWatcher(Hotspot);
        var gate = new AskGate();
        using var worker = CreateWorker(network, gate);
        await worker.StartAsync(CancellationToken.None);
        network.Set(HomeWifi);
        network.Set(Hotspot);
        var refused = gate.Status();

        _rules.AddRule(new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 131_072 });
        var withARule = gate.Status();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(refused is { Enabled: false, AskWhenMetered: true });
        Assert.True(withARule.OnForMetered);
    }

    [Fact]
    public void ANetworkListWithoutACostManager_IsNotMetered()
    {
        // Windows Server again: the cast to the cost manager threw, so the read failed whole and
        // no network name was ever known there.
        Assert.Null(NlmNetworks.CostOrNone(new FakeNetworkList(raisesCostEvents: false)));
    }

    /// <summary>A network list's connection points, as Windows Server's or a client's.</summary>
    /// <param name="costSinkRefused">The cost point is there but turns the sink away (E_NOINTERFACE).</param>
    private sealed class FakeNetworkList(bool raisesCostEvents, bool raisesNetworkEvents = true, bool costSinkRefused = false)
        : System.Runtime.InteropServices.ComTypes.IConnectionPointContainer
    {
        public List<FakeConnectionPoint> Points { get; } = [];

        public void EnumConnectionPoints(out System.Runtime.InteropServices.ComTypes.IEnumConnectionPoints ppEnum) =>
            throw new NotSupportedException();

        public void FindConnectionPoint(ref Guid riid, out System.Runtime.InteropServices.ComTypes.IConnectionPoint ppCP)
        {
            bool cost = riid == NlmNetworks.CostEventsId;
            bool raises = cost ? raisesCostEvents : raisesNetworkEvents;
            if (!raises)
                throw new System.Runtime.InteropServices.COMException("CONNECT_E_NOCONNECTION", unchecked((int)0x80040200));
            var point = new FakeConnectionPoint(riid, refusesSink: cost && costSinkRefused);
            Points.Add(point);
            ppCP = point;
        }
    }

    private sealed class FakeConnectionPoint(Guid iid, bool refusesSink = false) : System.Runtime.InteropServices.ComTypes.IConnectionPoint
    {
        public Guid Iid => iid;
        public int Advised { get; private set; }
        public int Unadvised { get; private set; }

        public void Advise(object pUnkSink, out int pdwCookie)
        {
            // E_NOINTERFACE comes back through COM interop as an InvalidCastException.
            if (refusesSink)
                throw new InvalidCastException("No such interface supported (0x80004002)");
            Advised++;
            pdwCookie = 7;
        }

        public void Unadvise(int dwCookie) => Unadvised++;
        public void GetConnectionInterface(out Guid pIID) => pIID = iid;

        public void GetConnectionPointContainer(out System.Runtime.InteropServices.ComTypes.IConnectionPointContainer ppCPC) =>
            throw new NotSupportedException();

        public void EnumConnections(out System.Runtime.InteropServices.ComTypes.IEnumConnections ppEnum) =>
            throw new NotSupportedException();
    }

    private static FlowKey Flow() =>
        new(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), 50_000, IPAddress.Parse("93.184.216.34"), 443);

    private static async Task<bool> WithinAsync(TimeSpan limit, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }
        return condition();
    }

    private EngineWorker CreateWorker(INetworkWatcher network, AskGate? askGate = null) => new(
        new IdleInterceptor(),
        _rules,
        _limiter,
        _flows,
        _monitor,
        ct => Task.Delay(System.Threading.Timeout.Infinite, ct),
        new BandwidthAlertTracker(_monitor),
        new PluginManager(new PluginOptions { Enabled = false, PluginDirectory = Path.Combine(_dataDir, "plugins") },
            NullLogger<PluginManager>.Instance),
        _controlPlane,
        NullLogger<EngineWorker>.Instance,
        _dataDir,
        () => true,
        new DriverUnloader(new DriverPreflightTests.FakeDriverService()),
        network: network,
        askGate: askGate);

    public void Dispose()
    {
        _monitor.Dispose();
        try
        {
            if (Directory.Exists(_dataDir))
                Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
            // SQLite can hold traffic.db for a moment after the worker stops.
        }
    }

    /// <summary>A packet engine that starts and stops and sees no packets.</summary>
    private sealed class IdleInterceptor : IPacketInterceptor
    {
        public bool IsRunning { get; private set; }
        public long TotalBlocked => 0;
        public long TotalDelayed => 0;
        public long TotalDropped => 0;
        public long TotalSent => 0;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public IReadOnlyList<object> GetRecentConnectionLog(int maxCount) => [];

        public void Dispose()
        {
        }
    }
}
