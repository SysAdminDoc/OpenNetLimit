using System.ComponentModel;
using System.Diagnostics;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Engine.Monitoring;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>Services by process, set by the test.</summary>
internal sealed class FakeServiceHosts : IServiceHosts
{
    private readonly Dictionary<uint, string[]> _hosts = new();

    public event Action? Changed;

    public void Set(uint processId, params string[] services)
    {
        lock (_hosts)
            _hosts[processId] = services;
    }

    public IReadOnlyList<string>? ServicesIn(uint processId)
    {
        lock (_hosts)
            return _hosts.TryGetValue(processId, out var services) ? services : null;
    }

    /// <summary>The process exited.</summary>
    public void Remove(uint processId)
    {
        lock (_hosts)
            _hosts.Remove(processId);
    }

    public IReadOnlyList<string>? Resolve(uint processId, string processName) => ServicesIn(processId);

    public void Refresh() => Changed?.Invoke();

    public bool FastRefreshActive { get; private set; }

    public void SetFastRefresh(bool active) => FastRefreshActive = active;
}

public class ServiceHostsTests
{
    private DateTime _now = new(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
    private readonly Dictionary<uint, string[]> _running = new();
    private int _reads;
    private Exception? _readFails;
    private readonly List<Action> _queued = [];

    /// <summary>Watches the test can end, by process id. Null leaves the process out, as if its id were reused.</summary>
    private readonly Dictionary<uint, FakeWatch> _watches = new();
    private readonly HashSet<uint> _newerThanTheRead = [];
    private readonly HashSet<uint> _unwatchable = [];
    private readonly HashSet<uint> _watchThrows = [];

    private sealed class FakeWatch(Action exited) : IDisposable
    {
        public Action Exit { get; } = exited;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private ServiceHosts Create() => new(() =>
    {
        _reads++;
        if (_readFails is { } failure)
            throw failure;
        return new Dictionary<uint, string[]>(_running);
    }, () => _now, Watch, _queued.Add);

    private IDisposable? Watch(uint processId, DateTime readStartedUtc, Action exited)
    {
        Assert.Equal(_now, readStartedUtc);
        if (_newerThanTheRead.Contains(processId))
            return null;
        if (_unwatchable.Contains(processId))
            return ServiceHosts.Unwatched;
        if (_watchThrows.Contains(processId))
            throw new InvalidOperationException("watch failed");
        return _watches[processId] = new FakeWatch(exited);
    }

    private void RunQueued()
    {
        var queued = _queued.ToList();
        _queued.Clear();
        foreach (var work in queued)
            work();
    }

    [Fact]
    public void Resolve_ASvchostTheLastReadDidNotHave_ReadsTheListAgainOffThreadAtMostOnceASecond()
    {
        var hosts = Create();
        int changes = 0;
        hosts.Changed += () => changes++;
        _running[200] = ["BITS"];

        // Never read on the caller's thread: the packet loop can get here through a new flow.
        Assert.Null(hosts.Resolve(200, "svchost"));
        Assert.Equal(0, _reads);
        Assert.Null(hosts.Resolve(200, "svchost"));
        Assert.Single(_queued);
        RunQueued();
        Assert.Equal(1, _reads);
        Assert.Equal(1, changes);
        Assert.Equal(new[] { "BITS" }, hosts.Resolve(200, "svchost"));

        // A svchost started since: the read a moment ago stands until a second has passed.
        _running[201] = ["DoSvc"];
        Assert.Null(hosts.Resolve(201, "svchost"));
        Assert.Empty(_queued);

        _now += ServiceHosts.MinReadGap;
        Assert.Null(hosts.Resolve(201, "SVCHOST"));
        RunQueued();
        Assert.Equal(new[] { "DoSvc" }, hosts.ServicesIn(201));
        Assert.Equal(2, _reads);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Resolve_AfterTheClockIsSetBack_StillReadsTheListForANewSvchost()
    {
        _running[200] = ["BITS"];
        var hosts = Create();
        hosts.Refresh();

        // The clock goes back an hour, and a svchost starts. The last read is stamped an hour
        // ahead of the clock, which doesn't make it recent.
        _now -= TimeSpan.FromHours(1);
        _running[201] = ["DoSvc"];
        Assert.Null(hosts.Resolve(201, "svchost"));
        RunQueued();

        Assert.Equal(new[] { "DoSvc" }, hosts.ServicesIn(201));
        Assert.Equal(2, _reads);
        // Still at most once a second by the clock as it reads now.
        _running[202] = ["Spooler"];
        Assert.Null(hosts.Resolve(202, "svchost"));
        Assert.Empty(_queued);
        _now += ServiceHosts.MinReadGap;
        Assert.Null(hosts.Resolve(202, "svchost"));
        RunQueued();
        Assert.Equal(new[] { "Spooler" }, hosts.ServicesIn(202));
    }

    [Fact]
    public void AWatchedSvchost_StaysWatchedAndExitsCleanly_AfterTheClockIsSetBack()
    {
        _running[200] = ["DoSvc"];
        var hosts = Create();
        hosts.Refresh();
        var watch = _watches[200];

        // Read again an hour earlier by the clock: the process is the one watched all along.
        _now -= TimeSpan.FromHours(1);
        hosts.Refresh();
        Assert.Same(watch, _watches[200]);
        Assert.False(watch.Disposed);
        Assert.Equal(new[] { "DoSvc" }, hosts.ServicesIn(200));

        watch.Exit();
        Assert.Null(hosts.ServicesIn(200));
        Assert.True(watch.Disposed);
    }

    [Fact]
    public void Resolve_AKnownSvchostOrAnotherApp_NeverReadsTheList()
    {
        _running[200] = ["BITS"];
        var hosts = Create();
        hosts.Refresh();
        _now += TimeSpan.FromMinutes(1);

        Assert.Equal(new[] { "BITS" }, hosts.Resolve(200, "svchost"));
        Assert.Null(hosts.Resolve(300, "chrome"));
        Assert.Empty(_queued);
        Assert.Equal(1, _reads);
    }

    [Fact]
    public void AProcessThatExits_LeavesTheListBeforeItsIdIsFree()
    {
        // A svchost that stopped for being idle kept its services until the next read, 30 s
        // later, so chrome or a DHCP svchost taking its id got its rule and its limit.
        _running[200] = ["DoSvc"];
        _running[201] = ["BITS"];
        var hosts = Create();
        hosts.Refresh();
        var watch = _watches[200];
        bool heldDuringChange = false;
        hosts.Changed += () => heldDuringChange = !watch.Disposed && hosts.ServicesIn(200) is null;

        watch.Exit();

        Assert.Null(hosts.ServicesIn(200));
        Assert.Equal(new[] { "BITS" }, hosts.ServicesIn(201));
        Assert.True(heldDuringChange);
        Assert.True(watch.Disposed);
        Assert.False(_watches[201].Disposed);
    }

    [Fact]
    public void AProcessStartedAfterTheReadBegan_IsLeftOut()
    {
        // Its id was taken between the read and the watch, so the services are another process's.
        _running[200] = ["DoSvc"];
        _running[201] = ["BITS"];
        _newerThanTheRead.Add(200);
        var hosts = Create();

        hosts.Refresh();

        Assert.Null(hosts.ServicesIn(200));
        Assert.Equal(new[] { "BITS" }, hosts.ServicesIn(201));
    }

    [Fact]
    public void AProcessThatCantBeWatched_KeepsWhatTheReadFound()
    {
        _running[200] = ["DoSvc"];
        _unwatchable.Add(200);
        var hosts = Create();

        hosts.Refresh();

        Assert.Equal(new[] { "DoSvc" }, hosts.ServicesIn(200));
    }

    [Fact]
    public void AProcessStillListed_IsWatchedOnce_AndOneThatLeftTheListIsLetGo()
    {
        _running[200] = ["DoSvc"];
        var hosts = Create();
        hosts.Refresh();
        var first = _watches[200];

        _running[200] = ["DoSvc", "BITS"];
        hosts.Refresh();
        Assert.Same(first, _watches[200]);
        Assert.False(first.Disposed);
        Assert.Equal(new[] { "BITS", "DoSvc" }, hosts.ServicesIn(200));

        // It may have exited without the exit being heard yet, so the rules hear first.
        bool heldDuringChange = false;
        hosts.Changed += () => heldDuringChange = !first.Disposed;
        _running.Remove(200);
        hosts.Refresh();
        Assert.True(heldDuringChange);
        Assert.True(first.Disposed);
    }

    [Fact]
    public void AnExitHeardAfterAReadDroppedIt_ChangesNothing()
    {
        _running[200] = ["DoSvc"];
        var hosts = Create();
        hosts.Refresh();
        var old = _watches[200];
        _running.Remove(200);
        hosts.Refresh();
        // A new svchost took the id, and the old one's exit is only heard now.
        _running[200] = ["Dhcp"];
        hosts.Refresh();
        int changes = 0;
        hosts.Changed += () => changes++;

        old.Exit();

        Assert.Equal(new[] { "Dhcp" }, hosts.ServicesIn(200));
        Assert.Equal(0, changes);
        Assert.False(_watches[200].Disposed);
    }

    [Fact]
    public void Dispose_LetsGoOfEveryProcess()
    {
        _running[200] = ["DoSvc"];
        _running[201] = ["BITS"];
        var hosts = Create();
        hosts.Refresh();

        hosts.Dispose();
        hosts.Refresh();

        Assert.All(_watches.Values, watch => Assert.True(watch.Disposed));
        Assert.Equal(1, _reads);
    }

    [Fact]
    public void AWatchThatThrows_KeepsTheProcessesTheReadHadAlreadyTakenOver()
    {
        _running[200] = ["DoSvc"];
        _running[201] = ["BITS"];
        var hosts = Create();
        hosts.Refresh();
        var doSvc = _watches[200];
        var bits = _watches[201];

        // The read takes over 200 and 201 from the last one, then fails on 202.
        _running[202] = ["wuauserv"];
        _watchThrows.Add(202);
        Assert.Throws<InvalidOperationException>(hosts.Refresh);

        Assert.Equal(new[] { "DoSvc" }, hosts.ServicesIn(200));
        doSvc.Exit();
        Assert.Null(hosts.ServicesIn(200));
        Assert.True(doSvc.Disposed);

        hosts.Dispose();
        Assert.True(bits.Disposed);
    }

    [Theory]
    [InlineData(-60, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(7200, false)]
    public void StartedSince_IsTrueOnlyForAProcessCreatedBetweenThenAndNow(int createdSecondsAfter, bool startedSince)
    {
        var seen = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var now = seen.AddHours(1);

        // 7200: created "after now", so the clock was set back since. That's no sign the id was reused.
        Assert.Equal(startedSince, HeldProcess.StartedSince(seen.AddSeconds(createdSecondsAfter), seen, now));
    }

    [Fact]
    public void WatchProcess_HearsARealProcessExit_AndRefusesOneNewerThanTheRead()
    {
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        })!;
        uint processId = (uint)child.Id;

        Assert.Null(ServiceHosts.WatchProcess(processId, child.StartTime.ToUniversalTime().AddSeconds(-5), () => { }));

        using var exited = new ManualResetEventSlim();
        using var watch = ServiceHosts.WatchProcess(processId, DateTime.UtcNow, exited.Set);
        Assert.NotNull(watch);
        Assert.NotSame(ServiceHosts.Unwatched, watch);
        Assert.False(exited.Wait(200));

        child.Kill();
        Assert.True(exited.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void WatchProcess_AProcessAlreadyGone_IsLeftOut()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        })!;
        uint processId = (uint)child.Id;
        child.WaitForExit();
        child.Dispose();

        // Once the last handle closes, the id names no process (or a newer one).
        Assert.Null(ServiceHosts.WatchProcess(processId, DateTime.UtcNow.AddSeconds(-30), () => { }));
    }

    [Fact]
    public void Refresh_SaysSoOnlyWhenAProcessServicesChanged()
    {
        var hosts = Create();
        int changes = 0;
        hosts.Changed += () => changes++;

        _running[200] = ["wuauserv", "BITS"];
        hosts.Refresh();
        Assert.Equal(1, changes);

        // Windows lists them in its own order, which isn't a change.
        _running[200] = ["bits", "WUAUSERV"];
        hosts.Refresh();
        Assert.Equal(1, changes);

        _running[200] = ["BITS"];
        hosts.Refresh();
        Assert.Equal(2, changes);

        // The service restarted in another svchost.
        _running.Remove(200);
        _running[201] = ["BITS"];
        hosts.Refresh();
        Assert.Equal(3, changes);
    }

    [Fact]
    public void AFailedRead_KeepsTheLastList()
    {
        _running[200] = ["BITS"];
        var hosts = Create();
        int changes = 0;
        hosts.Changed += () => changes++;
        hosts.Refresh();

        _readFails = new Win32Exception(5);
        hosts.Refresh();
        _now += ServiceHosts.MinReadGap;

        Assert.Equal(new[] { "BITS" }, hosts.ServicesIn(200));
        Assert.Null(hosts.Resolve(201, "svchost"));
        RunQueued();
        Assert.Equal(new[] { "BITS" }, hosts.ServicesIn(200));
        Assert.Equal(1, changes);
        Assert.Equal(3, _reads);
    }

    [Fact]
    public void ServicesIn_ListsThemByName()
    {
        _running[200] = ["wuauserv", "BITS", "Appinfo"];
        var hosts = Create();
        hosts.Refresh();

        Assert.Equal(new[] { "Appinfo", "BITS", "wuauserv" }, hosts.ServicesIn(200));
    }

    [Fact]
    public void TheServiceManager_ListsTheServicesInTheSvchostsRunningNow()
    {
        using var hosts = new ServiceHosts();
        hosts.Refresh();

        var services = Process.GetProcessesByName("svchost").SelectMany(process =>
        {
            using (process)
                return hosts.ServicesIn((uint)process.Id) ?? [];
        }).ToList();

        // RPC runs on every Windows, and a PC runs dozens of services in svchosts.
        Assert.Contains("RpcSs", services, StringComparer.OrdinalIgnoreCase);
        Assert.True(services.Count > 20, $"{services.Count} services");
    }

    [Theory]
    [InlineData("lsass", null, ProcessProtection.Windows)]
    [InlineData("services", null, ProcessProtection.Windows)]
    [InlineData("System", null, ProcessProtection.Windows)]
    [InlineData("csrss", null, ProcessProtection.Windows)]
    [InlineData("wininit", null, ProcessProtection.Windows)]
    [InlineData("smss", null, ProcessProtection.Windows)]
    [InlineData("ntoskrnl", null, ProcessProtection.Windows)]
    // Networking only from System32, so with no path these stay as protected as they always were.
    [InlineData("dns", null, ProcessProtection.Windows)]
    [InlineData("dnscache", null, ProcessProtection.Windows)]
    [InlineData("chrome", null, ProcessProtection.None)]
    [InlineData("spoolsv", "Spooler", ProcessProtection.None)]
    // A svchost whose services aren't known yet is kept safe until they are.
    [InlineData("svchost", null, ProcessProtection.Windows)]
    [InlineData("svchost", "", ProcessProtection.Windows)]
    [InlineData("svchost", "BITS", ProcessProtection.None)]
    [InlineData("svchost", "BITS,wuauserv", ProcessProtection.None)]
    [InlineData("svchost", "Dnscache", ProcessProtection.Networking)]
    [InlineData("SVCHOST", "dnscache,NlaSvc", ProcessProtection.Networking)]
    [InlineData("svchost", "SharedAccess", ProcessProtection.Networking)]
    [InlineData("svchost", "icssvc", ProcessProtection.Networking)]
    [InlineData("svchost", "hns", ProcessProtection.Networking)]
    [InlineData("svchost", "BITS,Dnscache", ProcessProtection.Windows)]
    [InlineData("svchost", "DcomLaunch,BrokerInfrastructure,Power", ProcessProtection.Windows)]
    public void Of_KeepsWindowsAndItsNetworkingOutOfRules(string name, string? services, ProcessProtection expected)
    {
        var list = services?.Split(',', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(expected, ProtectedProcesses.Of(name, list));
    }

    [Theory]
    // The Windows DNS Server only ever sends DNS, its replies from local port 53 included.
    [InlineData("dns", "System32", ProcessProtection.Networking)]
    [InlineData("DNS", "System32", ProcessProtection.Networking)]
    [InlineData("dhcp", "System32", ProcessProtection.Networking)]
    [InlineData("dnscache", "System32", ProcessProtection.Networking)]
    [InlineData("lsass", "System32", ProcessProtection.Windows)]
    [InlineData("csrss", "System32", ProcessProtection.Windows)]
    [InlineData("services", "System32", ProcessProtection.Windows)]
    [InlineData("wininit", "System32", ProcessProtection.Windows)]
    [InlineData("smss", "System32", ProcessProtection.Windows)]
    [InlineData("svchost", "System32", ProcessProtection.Windows)]
    [InlineData("svchost", "SysWOW64", ProcessProtection.Windows)]
    // Anyone can copy a program to one of these names somewhere else, no admin needed. Rules
    // reach it like the program it is.
    [InlineData("dns", "Temp", ProcessProtection.None)]
    [InlineData("dnscache", "Temp", ProcessProtection.None)]
    [InlineData("lsass", "Temp", ProcessProtection.None)]
    [InlineData("LSASS", "Temp", ProcessProtection.None)]
    [InlineData("csrss", "Temp", ProcessProtection.None)]
    [InlineData("services", "Temp", ProcessProtection.None)]
    [InlineData("wininit", "Temp", ProcessProtection.None)]
    [InlineData("smss", "Temp", ProcessProtection.None)]
    [InlineData("System", "Temp", ProcessProtection.None)]
    [InlineData("ntoskrnl", "Temp", ProcessProtection.None)]
    [InlineData("svchost", "Temp", ProcessProtection.None)]
    // Under System32 isn't in it, and Windows' own folder holds no programs of these names.
    [InlineData("lsass", @"System32\drivers", ProcessProtection.None)]
    [InlineData("lsass", "", ProcessProtection.None)]
    [InlineData("chrome", "System32", ProcessProtection.None)]
    public void Of_TrustsWindowsNamesOnlyFromWindowsFolders(string name, string folder, ProcessProtection expected)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var where = folder == "Temp" ? Path.Combine(Path.GetTempPath(), "x") : Path.Combine(windows, folder);
        var path = Path.Combine(where, name + ".exe");

        Assert.Equal(expected, ProtectedProcesses.Of(name, null, path));
    }

    [Fact]
    public void Of_ACopyNamedSvchost_IsAProgramEvenBeforeItsServicesAreRead()
    {
        // The service manager never lists services in it, so "not read yet" would last for good.
        var copy = Path.Combine(Path.GetTempPath(), "svchost.exe");

        Assert.Equal(ProcessProtection.None, ProtectedProcesses.Of("svchost", null, copy));
        Assert.Equal(ProcessProtection.Windows, ProtectedProcesses.Of("svchost", null, null));
    }

    [Fact]
    public void NetworkingIn_NamesTheServicesThatKeepASvchostOutOfRules()
    {
        Assert.Equal(new[] { "Dnscache" }, ProtectedProcesses.NetworkingIn(["BITS", "Dnscache"]));
        Assert.Empty(ProtectedProcesses.NetworkingIn(["BITS"]));
        Assert.Empty(ProtectedProcesses.NetworkingIn(null));
    }

    [Fact]
    public void FastRefresh_DetectsNetworkingServiceJoiningSharedSvchostQuickly()
    {
        var sync = new object();
        var running = new Dictionary<uint, string[]> { [200] = ["BITS"] };
        using var hosts = new ServiceHosts(
            () => { lock (sync) return new Dictionary<uint, string[]>(running); },
            () => DateTime.UtcNow,
            (_, _, _) => ServiceHosts.Unwatched,
            fastRefreshInterval: TimeSpan.FromMilliseconds(35));

        hosts.Refresh();
        Assert.Equal(new[] { "BITS" }, hosts.ServicesIn(200));
        Assert.False(hosts.FastRefreshActive);

        using var changed = new ManualResetEventSlim(false);
        hosts.Changed += () => changed.Set();

        hosts.SetFastRefresh(true);
        Assert.True(hosts.FastRefreshActive);

        lock (sync)
            running[200] = ["BITS", "Dnscache"];

        Assert.True(changed.Wait(TimeSpan.FromSeconds(2)), "Fast refresh should detect the new networking service promptly.");
        Assert.Contains("Dnscache", hosts.ServicesIn(200)!);

        hosts.SetFastRefresh(false);
        Assert.False(hosts.FastRefreshActive);
    }

    [Fact]
    public void RuleReconciler_KeepsFastRefreshOnWhileAServiceRuleIsActive()
    {
        var rules = new OpenNetLimit.Engine.Rules.RuleEngine();
        var limiter = new OpenNetLimit.Engine.RateLimiting.ProcessRateLimiter();
        var flows = new OpenNetLimit.Engine.Interception.FlowTracker();
        var hosts = new FakeServiceHosts();
        var reconciler = new OpenNetLimit.Engine.Rules.RuleReconciler(rules, limiter, flows, serviceHosts: hosts);

        hosts.Set(200, "BITS");
        var key = new OpenNetLimit.Core.Models.FlowKey(
            OpenNetLimit.Core.Models.TransportProtocol.Tcp,
            System.Net.IPAddress.Parse("192.168.1.2"), 50000,
            System.Net.IPAddress.Parse("93.184.216.34"), 443);
        flows.RegisterFlow(key, 200, "svchost", Path.Combine(Environment.SystemDirectory, "svchost.exe"));

        var rule = new OpenNetLimit.Core.Models.BandwidthRule
        {
            ServiceName = "BITS",
            Action = OpenNetLimit.Core.Models.RuleAction.Limit,
            DownloadBytesPerSecond = 500_000
        };
        rules.AddRule(rule);

        reconciler.Reconcile();
        Assert.True(limiter.HasLimit(200));
        Assert.True(hosts.FastRefreshActive);

        // Once Dnscache joins PID 200 the limit comes off, but the refresh stays quick: Dnscache
        // leaving again has to put the BITS limit back within seconds, not at the 30-second read.
        hosts.Set(200, "BITS", "Dnscache");
        reconciler.Reconcile();
        Assert.False(limiter.HasLimit(200));
        Assert.True(hosts.FastRefreshActive);

        rules.RemoveRule(rule.Id);
        reconciler.Reconcile();
        Assert.False(hosts.FastRefreshActive);
    }

    [Fact]
    public void RuleReconciler_ARuleOnAServiceThatHasntStarted_TurnsFastRefreshOn()
    {
        var rules = new OpenNetLimit.Engine.Rules.RuleEngine();
        var limiter = new OpenNetLimit.Engine.RateLimiting.ProcessRateLimiter();
        var flows = new OpenNetLimit.Engine.Interception.FlowTracker();
        var hosts = new FakeServiceHosts();
        var reconciler = new OpenNetLimit.Engine.Rules.RuleReconciler(rules, limiter, flows, serviceHosts: hosts);

        // BITS starts on demand inside a svchost that was read before it ran. Nothing is limited
        // yet, so only the rule itself can keep the list fresh enough to catch it starting.
        hosts.Set(200, "Schedule", "Themes");
        var key = new OpenNetLimit.Core.Models.FlowKey(
            OpenNetLimit.Core.Models.TransportProtocol.Tcp,
            System.Net.IPAddress.Parse("192.168.1.2"), 50002,
            System.Net.IPAddress.Parse("93.184.216.34"), 443);
        flows.RegisterFlow(key, 200, "svchost", Path.Combine(Environment.SystemDirectory, "svchost.exe"));
        rules.AddRule(new OpenNetLimit.Core.Models.BandwidthRule
        {
            ServiceName = "BITS",
            Action = OpenNetLimit.Core.Models.RuleAction.Limit,
            DownloadBytesPerSecond = 500_000
        });

        reconciler.Reconcile();
        Assert.False(limiter.HasLimit(200));
        Assert.True(hosts.FastRefreshActive);

        hosts.Set(200, "BITS", "Schedule", "Themes");
        reconciler.Reconcile();
        Assert.True(limiter.HasLimit(200));
    }

    [Fact]
    public void RuleReconciler_AServiceRuleThatsOff_LeavesFastRefreshOff()
    {
        var rules = new OpenNetLimit.Engine.Rules.RuleEngine();
        var limiter = new OpenNetLimit.Engine.RateLimiting.ProcessRateLimiter();
        var flows = new OpenNetLimit.Engine.Interception.FlowTracker();
        var hosts = new FakeServiceHosts();
        var reconciler = new OpenNetLimit.Engine.Rules.RuleReconciler(rules, limiter, flows, serviceHosts: hosts);
        rules.AddRule(new OpenNetLimit.Core.Models.BandwidthRule
        {
            ServiceName = "BITS",
            Enabled = false,
            Action = OpenNetLimit.Core.Models.RuleAction.Limit,
            DownloadBytesPerSecond = 500_000
        });

        reconciler.Reconcile();
        Assert.False(hosts.FastRefreshActive);
    }

    [Fact]
    public void RuleReconciler_ABlockOnAService_TurnsFastRefreshOnToo()
    {
        var rules = new OpenNetLimit.Engine.Rules.RuleEngine();
        var limiter = new OpenNetLimit.Engine.RateLimiting.ProcessRateLimiter();
        var flows = new OpenNetLimit.Engine.Interception.FlowTracker();
        var hosts = new FakeServiceHosts();
        var reconciler = new OpenNetLimit.Engine.Rules.RuleReconciler(rules, limiter, flows, serviceHosts: hosts);
        var block = new OpenNetLimit.Core.Models.BandwidthRule
        {
            ServiceName = "BITS",
            Action = OpenNetLimit.Core.Models.RuleAction.Block
        };

        // A blocked service's svchost is dropped packet by packet and never limited here, but a
        // networking service joining it still has to be seen quickly.
        rules.AddRule(block);
        reconciler.Reconcile();
        Assert.True(hosts.FastRefreshActive);

        rules.RemoveRule(block.Id);
        reconciler.Reconcile();
        Assert.False(hosts.FastRefreshActive);
    }

    [Fact]
    public void RuleReconciler_ALimitedCopyNamedSvchost_LeavesFastRefreshOff()
    {
        var rules = new OpenNetLimit.Engine.Rules.RuleEngine();
        var limiter = new OpenNetLimit.Engine.RateLimiting.ProcessRateLimiter();
        var flows = new OpenNetLimit.Engine.Interception.FlowTracker();
        var hosts = new FakeServiceHosts();
        var reconciler = new OpenNetLimit.Engine.Rules.RuleReconciler(rules, limiter, flows, serviceHosts: hosts);
        var copy = Path.Combine(Path.GetTempPath(), "tools", "svchost.exe");
        var key = new OpenNetLimit.Core.Models.FlowKey(
            OpenNetLimit.Core.Models.TransportProtocol.Tcp,
            System.Net.IPAddress.Parse("192.168.1.2"), 50001,
            System.Net.IPAddress.Parse("93.184.216.34"), 443);
        flows.RegisterFlow(key, 300, "svchost", copy);

        rules.AddRule(new OpenNetLimit.Core.Models.BandwidthRule
        {
            ProcessPath = copy,
            Action = OpenNetLimit.Core.Models.RuleAction.Limit,
            DownloadBytesPerSecond = 500_000
        });
        reconciler.Reconcile();

        // Someone's program under that name runs no services, so there's nothing to watch for.
        Assert.True(limiter.HasLimit(300));
        Assert.False(hosts.FastRefreshActive);
    }

    [Fact]
    public async Task SetFastRefresh_DoesntWaitForASlowServiceListRead()
    {
        using var reading = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var hosts = new ServiceHosts(() =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new Dictionary<uint, string[]>();
        }, () => DateTime.UtcNow, fastRefreshInterval: TimeSpan.FromHours(1));

        var refresh = Task.Run(() => hosts.Refresh());
        try
        {
            Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));
            // The packet loop asks on every flow while the list is being read. Neither the
            // change nor the far more common no-change call may wait for that read.
            var asked = Task.Run(() =>
            {
                hosts.SetFastRefresh(false);
                hosts.SetFastRefresh(true);
                hosts.SetFastRefresh(true);
            });
            await asked.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(hosts.FastRefreshActive);
        }
        finally
        {
            release.Set();
            await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
