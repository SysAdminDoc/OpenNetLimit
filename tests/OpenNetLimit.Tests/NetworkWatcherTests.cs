using System.Net;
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
        // Read only: it asks to be told of changes, then stops asking.
        using var subscription = NlmNetworks.Watch(() => { });

        Assert.NotNull(subscription);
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

    private EngineWorker CreateWorker(INetworkWatcher network) => new(
        new IdleInterceptor(),
        _rules,
        _limiter,
        _flows,
        _monitor,
        ct => Task.Delay(System.Threading.Timeout.Infinite, ct),
        new BandwidthAlertTracker(_monitor),
        new PluginManager(new PluginOptions { Enabled = false, PluginDirectory = Path.Combine(_dataDir, "plugins") },
            NullLogger<PluginManager>.Instance),
        new ControlPlaneState(),
        NullLogger<EngineWorker>.Instance,
        _dataDir,
        () => true,
        new DriverUnloader(new DriverPreflightTests.FakeDriverService()),
        network: network);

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
