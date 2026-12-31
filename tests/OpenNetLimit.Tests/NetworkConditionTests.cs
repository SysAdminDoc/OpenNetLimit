using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class NetworkConditionTests
{
    private static readonly NetworkState Hotspot = new() { Metered = true, NetworkNames = ["Phone hotspot"] };
    private static readonly NetworkState HomeWifi = new() { NetworkNames = ["Home WiFi"] };

    private static FlowKey Flow() =>
        new(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.100"), 50_000, IPAddress.Parse("93.184.216.34"), 443);

    [Fact]
    public void AMeteredOnlyRule_AppliesOnlyWhileTheConnectionIsMetered()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        engine.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 });

        Assert.Null(engine.FindMatchingRule("steam", null));
        engine.Network = Hotspot;
        Assert.NotNull(engine.FindMatchingRule("steam", null));
        engine.Network = HomeWifi;
        Assert.Null(engine.FindMatchingRule("steam", null));
    }

    [Theory]
    [InlineData("Home WiFi")]
    [InlineData("home wifi")]
    [InlineData(" HOME WIFI ")]
    public void ANetworkNameRule_MatchesTheNameWhateverItsCase(string typed)
    {
        var engine = new RuleEngine { Network = HomeWifi };
        engine.AddRule(new BandwidthRule { ProcessName = "steam", NetworkNames = [typed], DownloadBytesPerSecond = 65_536 });

        Assert.NotNull(engine.FindMatchingRule("steam", null));
        engine.Network = Hotspot;
        Assert.Null(engine.FindMatchingRule("steam", null));
    }

    [Fact]
    public void MeteredOnlyAndNetworkNames_BothHaveToHold()
    {
        var rule = new BandwidthRule { ProcessName = "steam", MeteredOnly = true, NetworkNames = ["Office", "Phone hotspot"] };

        Assert.True(rule.AppliesOn(new NetworkState { Metered = true, NetworkNames = ["Phone hotspot"] }));
        Assert.True(rule.AppliesOn(new NetworkState { Metered = true, NetworkNames = ["Network 2", "office"] }));
        Assert.False(rule.AppliesOn(new NetworkState { Metered = false, NetworkNames = ["Phone hotspot"] }));
        Assert.False(rule.AppliesOn(new NetworkState { Metered = true, NetworkNames = ["Cafe"] }));
        Assert.False(rule.AppliesOn(new NetworkState { Metered = true }));
    }

    [Fact]
    public void ARuleThatFollowsTheNetwork_WaitsWhileTheNetworkIsUnknown()
    {
        Assert.False(new BandwidthRule { ProcessName = "steam", MeteredOnly = true }.IsActiveNow(null));
        Assert.False(new BandwidthRule { ProcessName = "steam", NetworkNames = ["Home WiFi"] }.IsActiveNow(null));
        Assert.True(new BandwidthRule { ProcessName = "steam" }.IsActiveNow(null));
        Assert.True(new BandwidthRule { ProcessName = "steam", NetworkNames = [] }.IsActiveNow(HomeWifi));
        Assert.False(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, Enabled = false }.IsActiveNow(Hotspot));
    }

    [Fact]
    public void RulesSavedBeforeNetworkConditions_LoadAndApplyOnAnyNetwork()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"version":1,"rules":[{"id":"6f1d2c3b-0000-4000-8000-000000000001","processName":"steam","downloadBytesPerSecond":65536}]}""");
        try
        {
            var engine = new RuleEngine();
            engine.LoadRules(path);

            var rule = Assert.Single(engine.GetAllRules());
            Assert.False(rule.MeteredOnly);
            Assert.Null(rule.NetworkNames);
            Assert.NotNull(engine.FindMatchingRule("steam", null));
            engine.Network = Hotspot;
            Assert.NotNull(engine.FindMatchingRule("steam", null));
            engine.Network = HomeWifi;
            Assert.NotNull(engine.FindMatchingRule("steam", null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ARuleOffItsNetwork_StaysTurnedOn()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        var rule = new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 };
        engine.AddRule(rule);

        Assert.Null(engine.FindMatchingRule("steam", null));
        Assert.True(engine.GetRule(rule.Id)!.Enabled);
        Assert.Contains("\"enabled\": true", engine.ExportRules());
    }

    [Fact]
    public void TheCondition_SurvivesACopyAnExportAndAnImport()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, NetworkNames = ["Phone hotspot", "Office"] });

        var copy = Assert.Single(engine.GetAllRules());
        Assert.True(copy.MeteredOnly);
        Assert.Equal(new[] { "Phone hotspot", "Office" }, copy.NetworkNames);

        var exported = engine.ExportRules();
        Assert.Contains("\"meteredOnly\": true", exported);
        Assert.Contains("\"networkNames\"", exported);
        Assert.DoesNotContain("hasNetworkCondition", exported);

        var other = new RuleEngine();
        other.ImportRules(exported);
        var imported = Assert.Single(other.GetAllRules());
        Assert.True(imported.MeteredOnly);
        Assert.Equal(new[] { "Phone hotspot", "Office" }, imported.NetworkNames);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void AnEmptyNetworkName_IsRefused(string? name)
    {
        var engine = new RuleEngine();

        var ex = Assert.Throws<ArgumentException>(() =>
            engine.AddRule(new BandwidthRule { ProcessName = "steam", NetworkNames = ["Office", name!] }));

        Assert.Contains("network name", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(engine.GetAllRules());
    }

    [Fact]
    public void AnImportWithAnEmptyNetworkName_IsRefusedAndSaysWhichRule()
    {
        var engine = new RuleEngine();

        var ex = Assert.Throws<ArgumentException>(() => engine.ImportRules(
            """[{"processName":"steam","networkNames":["Office"]},{"processName":"chrome","networkNames":[""]}]"""));

        Assert.Contains("Rule 2", ex.Message);
        Assert.Contains("network name", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(engine.GetAllRules());
    }

    [Fact]
    public void TheReconciler_LimitsAMeteredOnlyRuleOnlyWhileMetered()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        var limiter = new ProcessRateLimiter();
        var flows = new FlowTracker();
        flows.RegisterFlow(Flow(), 100, "steam", @"C:\Steam\steam.exe");
        engine.AddRule(new BandwidthRule { ProcessName = "steam", MeteredOnly = true, DownloadBytesPerSecond = 65_536 });
        var reconciler = new RuleReconciler(engine, limiter, flows);

        reconciler.Reconcile();
        Assert.False(limiter.HasLimit(100));

        engine.Network = Hotspot;
        Assert.True(reconciler.ReconcileIfChanged());
        Assert.True(limiter.HasLimit(100));

        engine.Network = HomeWifi;
        Assert.True(reconciler.ReconcileIfChanged());
        Assert.False(limiter.HasLimit(100));
    }

    [Fact]
    public void AnAppStartedOffTheRulesNetwork_GetsNoLimit()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        var limiter = new ProcessRateLimiter();
        engine.AddRule(new BandwidthRule { ProcessName = "steam", NetworkNames = ["Phone hotspot"], DownloadBytesPerSecond = 65_536 });
        var reconciler = new RuleReconciler(engine, limiter, new FlowTracker());

        reconciler.EnsureLimit(100, "steam", @"C:\Steam\steam.exe");
        Assert.False(limiter.HasLimit(100));

        engine.Network = Hotspot;
        reconciler.EnsureLimit(101, "steam", @"C:\Steam\steam.exe");
        Assert.True(limiter.HasLimit(101));
    }

    [Fact]
    public void ABlockRuleOffItsNetwork_DoesNotShowTheAppAsBlocked()
    {
        var rules = new[] { new BandwidthRule { ProcessName = "steam", Action = RuleAction.Block, NetworkNames = ["Phone hotspot"] } };
        var app = new ProcessTrafficInfo { ProcessName = "steam" };

        Assert.False(TrafficMonitor.BlockedByRule(rules, app, HomeWifi));
        Assert.True(TrafficMonitor.BlockedByRule(rules, app, Hotspot));
    }

    [Fact]
    public void APortRuleOffItsNetwork_LetsThePacketsBy()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        engine.AddRule(new BandwidthRule { ProcessName = "steam", Action = RuleAction.Block, RemotePortFilter = 27015, MeteredOnly = true });
        var server = IPAddress.Parse("93.184.216.34");

        Assert.Null(engine.FindMatchingRuleReadOnly("steam", null, server, 27015, "Tcp"));
        engine.Network = Hotspot;
        Assert.NotNull(engine.FindMatchingRuleReadOnly("steam", null, server, 27015, "Tcp"));
    }

    [Fact]
    public void EditingTheRuleInTheApp_KeepsItsNetworkCondition()
    {
        var original = new BandwidthRule
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = 65_536,
            MeteredOnly = true,
            NetworkNames = ["Phone hotspot"]
        };

        var draft = RuleDraft.From(original);
        draft.DownloadKbps = "32";
        var rule = draft.Build(original).Rule!;

        Assert.True(rule.MeteredOnly);
        Assert.Equal(new[] { "Phone hotspot" }, rule.NetworkNames);
    }

    [Fact]
    public void ACapOnAMeteredOnlyRule_CountsOnlyWhatWasUsedWhileMetered()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        using var monitor = new TrafficMonitor();
        var rule = new BandwidthRule { ProcessName = "steam", MeteredOnly = true, Quota = new QuotaConfig { LimitBytes = 10_000_000 } };
        engine.AddRule(rule);
        var tracker = new QuotaTracker(engine, monitor);
        tracker.Update();

        // The service counts again as the network changes, which these updates stand in for.
        monitor.RecordBytes(1, "steam", 400_000, false);
        engine.Network = Hotspot;
        tracker.Update();
        long atHome = tracker.GetQuotaState(rule.Id)!.UsedBytes;

        monitor.RecordBytes(1, "steam", 300_000, false);
        engine.Network = HomeWifi;
        tracker.Update();
        long onTheHotspot = tracker.GetQuotaState(rule.Id)!.UsedBytes;

        monitor.RecordBytes(1, "steam", 500_000, false);
        tracker.Update();
        long homeAgain = tracker.GetQuotaState(rule.Id)!.UsedBytes;

        Assert.Equal(0, atHome);
        Assert.Equal(300_000, onTheHotspot);
        Assert.Equal(300_000, homeAgain);
    }

    [Fact]
    public void ACapOnARuleWithoutACondition_CountsOnEveryNetwork()
    {
        var engine = new RuleEngine { Network = HomeWifi };
        using var monitor = new TrafficMonitor();
        var rule = new BandwidthRule { ProcessName = "steam", Quota = new QuotaConfig { LimitBytes = 10_000_000 } };
        engine.AddRule(rule);
        var tracker = new QuotaTracker(engine, monitor);
        tracker.Update();

        monitor.RecordBytes(1, "steam", 400_000, false);
        engine.Network = Hotspot;
        tracker.Update();
        monitor.RecordBytes(1, "steam", 300_000, false);
        engine.Network = null;
        tracker.Update();

        Assert.Equal(700_000, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void AUsedUpCapOnAMeteredOnlyRule_BlocksOnlyWhileMeteredAndStaysUsedUp()
    {
        var engine = new RuleEngine { Network = Hotspot };
        using var monitor = new TrafficMonitor();
        var limiter = new ProcessRateLimiter();
        var flows = new FlowTracker();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "steam",
            MeteredOnly = true,
            Quota = new QuotaConfig { LimitBytes = 1_000, OnExceeded = QuotaAction.Block }
        });
        var tracker = new QuotaTracker(engine, monitor);
        tracker.Update();
        monitor.RecordBytes(100, "steam", 5_000, false);
        tracker.Update();
        flows.RegisterFlow(Flow(), 100, "steam", @"C:\Steam\steam.exe");
        var reconciler = new RuleReconciler(engine, limiter, flows, tracker);

        reconciler.Reconcile();
        bool metered = limiter.IsBlocked(100);
        engine.Network = HomeWifi;
        tracker.Update();
        reconciler.ReconcileIfChanged();
        bool home = limiter.IsBlocked(100);
        engine.Network = Hotspot;
        tracker.Update();
        reconciler.ReconcileIfChanged();
        bool meteredAgain = limiter.IsBlocked(100);

        Assert.True(metered);
        Assert.False(home);
        Assert.True(meteredAgain);
    }

    [Theory]
    [InlineData(0x0u, false)]
    [InlineData(0x1u, false)]
    [InlineData(0x1u | 0x20000u, false)]
    [InlineData(0x2u, true)]
    [InlineData(0x4u, true)]
    [InlineData(0x1u | 0x40000u, true)]
    [InlineData(0x1u | 0x10000u, true)]
    public void MeteredMeansAPlanWithACost_AsSettingsShowsIt(uint cost, bool metered)
    {
        // Unrestricted 0x1, fixed 0x2, variable 0x4, over the data limit 0x10000, congested
        // 0x20000, roaming 0x40000.
        Assert.Equal(metered, NlmNetworks.IsMetered(cost));
    }

    [Fact]
    public void TheWindowsNetworkList_IsReadWithoutAnError()
    {
        // Read only, and quick: the network names and the connection's cost on this PC.
        var network = NlmNetworks.Read();

        Assert.NotNull(network);
        Assert.All(network.NetworkNames, name => Assert.False(string.IsNullOrWhiteSpace(name)));
        Assert.All(network.InUseNames ?? [], name => Assert.Contains(name, network.NetworkNames));
        Assert.Equal(network.NetworkNames.Length > 0, network.InUse().Length > 0);
    }

    [Fact]
    public void TheNetworkInUse_IsTheOneWithTheDefaultRoute_NotAVpnOrASwitchBesideIt()
    {
        var wifi = new NlmNetworks.ConnectedNetwork("Home WiFi", Internet: true, DefaultRoute: true);
        var vpn = new NlmNetworks.ConnectedNetwork("Work VPN", Internet: false, DefaultRoute: false);
        var hyperV = new NlmNetworks.ConnectedNetwork("Unidentified network", Internet: false, DefaultRoute: false);
        var fullTunnel = new NlmNetworks.ConnectedNetwork("Work VPN", Internet: true, DefaultRoute: true);
        var lanNoInternet = new NlmNetworks.ConnectedNetwork("Lab", Internet: false, DefaultRoute: true);

        Assert.Equal(["Home WiFi"], NlmNetworks.InUse([vpn, wifi, hyperV]));
        // Two with the default route: the one with the internet.
        Assert.Equal(["Home WiFi"], NlmNetworks.InUse([lanNoInternet, wifi]));
        // A VPN that takes all traffic has both, so the user picks.
        Assert.Equal(["Work VPN", "Home WiFi"], NlmNetworks.InUse([fullTunnel, wifi, hyperV]));
        // No default route anywhere: still something to add.
        Assert.Equal(["Work VPN"], NlmNetworks.InUse([vpn]));
        Assert.Empty(NlmNetworks.InUse([]));
    }

    [Fact]
    public void OfTwoNetworksWithAGateway_OnlyTheOneWindowsSendsOnIsInUse_AndOnlyItsNameTurnsThingsOn()
    {
        Guid ethernet = Guid.NewGuid(), hotspot = Guid.NewGuid(), vpn = Guid.NewGuid(), second = Guid.NewGuid();
        var v4 = System.Net.Sockets.AddressFamily.InterNetwork;
        var v6 = System.Net.Sockets.AddressFamily.InterNetworkV6;
        NlmNetworks.AdapterRoute Route(Guid adapter, long metric, bool tunnel = false,
            System.Net.Sockets.AddressFamily? family = null) => new(adapter, family ?? v4, metric, tunnel);

        Assert.Equal([ethernet], NlmNetworks.InUseAdapters([Route(hotspot, 55), Route(ethernet, 25)]));
        // Ties are both in use, and each family picks its own.
        Assert.Equal([ethernet, second], NlmNetworks.InUseAdapters([Route(ethernet, 25), Route(second, 25)]));
        Assert.Equal([ethernet, hotspot], NlmNetworks.InUseAdapters([Route(ethernet, 25), Route(hotspot, 55, family: v6)]));
        // A VPN that takes all traffic still goes out over the network under it.
        Assert.Equal([vpn, ethernet], NlmNetworks.InUseAdapters([Route(hotspot, 55), Route(ethernet, 25), Route(vpn, 5, tunnel: true)]));

        var listed = new NetworkState { NetworkNames = ["Network", "Phone hotspot"], InUseNames = ["Network"] };
        var rule = new BandwidthRule { ProcessName = "steam", Action = RuleAction.Block, NetworkNames = ["Phone hotspot"] };
        var profiles = new ProfilesState
        {
            Profiles = [ProfilesState.DefaultProfileName, "Travel"],
            Automatic = true,
            Triggers = new() { ["Travel"] = new ProfileTriggers { Networks = ["Phone hotspot"] } }
        };
        var metered = new MeteredNetworks { Names = ["Phone hotspot"] };
        Assert.False(metered.ApplyTo(listed)!.Metered);
        Assert.False(rule.AppliesOn(listed));
        Assert.Null(profiles.FindTriggered(() => new HashSet<string>(), listed));
        // An older service that doesn't say which is in use: every connected one counts.
        var older = new NetworkState { NetworkNames = ["Network", "Phone hotspot"] };
        Assert.True(metered.ApplyTo(older)!.Metered);
        Assert.True(rule.AppliesOn(older));
        Assert.Equal("Travel", profiles.FindTriggered(() => new HashSet<string>(), older)?.Profile);
    }
}
