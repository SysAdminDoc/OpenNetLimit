using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using RuleAction = OpenNetLimit.Core.Models.RuleAction;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;

namespace OpenNetLimit.Engine.Interception;

public sealed class WinDivertInterceptor : IPacketInterceptor
{
    private readonly IFlowTracker _flowTracker;
    private readonly IRateLimiter _rateLimiter;
    private readonly IRuleEngine _ruleEngine;
    private readonly ITrafficMonitor _trafficMonitor;
    private readonly PacketScheduler _scheduler = new();

    /// <summary>
    /// Delays what the PC routes. A packet goes back out through the handle it came from, so
    /// these leave through the forward handle on a pacer of their own.
    /// </summary>
    private readonly PacketScheduler _forwardScheduler = new();
    private readonly ConnectionLogger _connectionLog = new();
    // Bounded per-tuple rate limiter for "Blocked" connection log rows (single-threaded on NetworkLoop).
    private readonly Dictionary<(uint Pid, IPAddress RemoteAddr, int RemotePort, TransportProtocol Protocol), long> _recentBlockedLogs = [];
    private const int MaxRecentBlockedLogs = 1024;
    private const long BlockedLogCooldownMs = 3_000;
    private readonly DnsDomainCache _dnsCache = new();

    /// <summary>What addresses were looked up by. Tests put names in.</summary>
    internal DnsDomainCache DnsCache => _dnsCache;
    private readonly EtwDnsWatcher _etwDns;
    private readonly TunnelAdapters _tunnelAdapters;
    private readonly LookupPortTunnels _lookupPortTunnels = new();
    private readonly UdpFragments _udpFragments = new();
    private readonly SocketOwners _socketOwners;
    private readonly IServiceHosts _serviceHosts;
    private readonly IProcessFamilies? _families;
    private readonly AskGate? _askGate;
    private readonly Func<IPAddress, string?>? _countryLookup;
    private Timer? _socketRefreshTimer;
    private long _totalBlocked;

    /// <summary>Held by the network loop while it handles a batch, and by whatever lets held first packets go.</summary>
    private readonly object _networkGate = new();
    private FirstPacketHold? _firstPackets;
    private readonly AutoResetEvent _firstPacketsWake = new(false);
    private Task? _firstPacketsTask;
    /// <summary>Set while held packets are judged again, so they aren't held twice.</summary>
    private bool _rejudging;

    // Each of these can come up for every packet or event, so each writes at most once a minute.
    private readonly ThrottledTrace _packetErrors = new(TimeSpan.FromMinutes(1));
    private readonly ThrottledTrace _flowErrors = new(TimeSpan.FromMinutes(1));
    private readonly ThrottledTrace _sendFailures = new(TimeSpan.FromMinutes(1));

    /// <summary>How often adopted flows are checked against the OS socket tables.</summary>
    private static readonly TimeSpan SocketRefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The Flow layer only reports events, so WinDivert requires it to be opened as a
    /// passive observer with both Sniff and RecvOnly. Any other combination makes
    /// WinDivertOpen fail with ERROR_INVALID_PARAMETER (87).
    /// </summary>
    internal const WinDivert.Flag FlowLayerFlags = WinDivert.Flag.Sniff | WinDivert.Flag.RecvOnly;

    /// <summary>
    /// The Network layer diverts packets so they can be delayed or dropped, then reinjected.
    /// </summary>
    internal const WinDivert.Flag NetworkLayerFlags = 0;

    /// <summary>The forward layer diverts what the PC routes for others, so it can be held to the whole-PC limit.</summary>
    internal const WinDivert.Flag ForwardLayerFlags = 0;

    /// <summary>
    /// What the network and forward handles take: everything but DHCP (UDP between 68 and 67, or
    /// 67 at both ends for a relay) and DHCPv6 (between 546 and 547). Taken and put back, even
    /// unchanged, those can fail to arrive, and then the PC can't get or renew its address
    /// (basil00/WinDivert#320). Anything else on one of those ports, such as a VPN server on UDP
    /// 67, is taken like the rest. A test on a port fails for a packet that isn't UDP, so those
    /// are let in by name first. WinDivert reads "not" only in front of a single test, so each
    /// pair is spelled out as either port being another one.
    /// </summary>
    internal const string PacketFilter =
        "not udp or ((udp.SrcPort != 68 or udp.DstPort != 67)"
        + " and (udp.SrcPort != 67 or (udp.DstPort != 68 and udp.DstPort != 67))"
        + " and (udp.SrcPort != 546 or udp.DstPort != 547) and (udp.SrcPort != 547 or udp.DstPort != 546))";

    /// <summary>The flow layer has no packets to look at, so it takes every event.</summary>
    private const string FlowFilter = "true";

    /// <summary>
    /// Watched, never blocked: a socket handle that blocks holds every new connection on the PC
    /// while its loop waits. The socket layer requires only RecvOnly.
    /// </summary>
    internal const WinDivert.Flag SocketLayerFlags = WinDivert.Flag.Sniff | WinDivert.Flag.RecvOnly;

    /// <summary>
    /// Windows authorizes an outgoing connection before its first packet goes, and the socket layer
    /// reports that with the process. The flow layer reports TCP only once it's set up, so without
    /// this a SYN was named only by a table read. Loopback is left to the flow layer, as it isn't held.
    /// </summary>
    internal const string SocketFilter = "event == CONNECT and not loopback and (tcp or udp)";

    /// <summary>
    /// What packets no process owns are charged as: what the PC routes or translates for WSL, a
    /// VM or another device, and what nothing here can read. No process has this ID, since
    /// Windows hands out multiples of four.
    /// </summary>
    internal const uint UnownedTrafficId = uint.MaxValue;

    /// <summary>
    /// The driver drops packets once more are waiting than its queue holds. The defaults are
    /// 4096 packets and 4 MB, which a fast download fills in a few milliseconds (with receive
    /// coalescing a 4 MB queue holds only about 64 packets of 64 KB). Those drops are silent, so
    /// TCP stalls on retransmits while the packet loop catches up. These are the largest values
    /// WinDivert allows; at the maximum a 12,000-datagram loopback burst arrives whole.
    /// </summary>
    internal const ulong NetworkQueueLength = WinDivert.QueueLengthMax;
    internal const ulong NetworkQueueBytes = WinDivert.QueueSizeMax;

    /// <summary>
    /// Number of packets/events received or injected in one WinDivert RecvEx/SendEx batch.
    /// Amortizes kernel transitions on high-throughput flows (up to WinDivert.BatchMax = 255).
    /// </summary>
    internal const int NetworkBatchSize = 64;
    internal const int FlowBatchSize = 64;
    internal const int NetworkBufferBytes = NetworkBatchSize * WinDivert.MTUMax;

    private WinDivert? _networkHandle;
    private WinDivert? _forwardHandle;
    private WinDivert? _flowHandle;
    private WinDivert? _socketHandle;
    private CancellationTokenSource? _cts;
    private readonly DriverPreflight _preflight;
    private Task? _networkTask;
    private Task? _forwardTask;
    private Task? _flowTask;
    private Task? _socketTask;

    private volatile bool _isRunning;
    public bool IsRunning => _isRunning;
    public bool HasDriverOpen => _opened;

    /// <summary>Whether the socket layer's connect reports are read. When it won't open, why is in the log.</summary>
    public bool SocketLayerOpen => _socketHandle is not null;

    /// <summary>The network and forward loops' watches, new with each start; see <see cref="CheckLoops"/>.</summary>
    private LoopWatch[] _loopWatches = [];
    private Timer? _watchdog;

    /// <summary>How often the watchdog looks at the loops.</summary>
    private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromMilliseconds(500);

    /// <inheritdoc/>
    public string? StalledLoop => Array.Find(_loopWatches, watch => watch.Stalled)?.Name;

    /// <inheritdoc/>
    public bool StalledLoopReturned =>
        Array.Exists(_loopWatches, watch => watch.Stalled) && Array.TrueForAll(_loopWatches, watch => !watch.Stalled || watch.Returned);

    /// <inheritdoc/>
    public string? ForwardLayerError { get; private set; }

    /// <summary>
    /// From a start until the stop that closes the handles. The packet loops clear
    /// <see cref="_isRunning"/> when they give up after repeated errors, but the handles stay
    /// open, and the driver loaded, until a stop closes them.
    /// </summary>
    private volatile bool _opened;
    public PacketScheduler Scheduler => _scheduler;

    public long TotalBlocked => Volatile.Read(ref _totalBlocked);
    public long TotalDelayed => _scheduler.TotalDelayed + _forwardScheduler.TotalDelayed;
    public long TotalDropped => _scheduler.TotalDropped + _forwardScheduler.TotalDropped;
    public long TotalSent => _scheduler.TotalSent + _forwardScheduler.TotalSent;
    public ConnectionLogger ConnectionLog => _connectionLog;
    public EtwDnsWatcher EtwDns => _etwDns;

    public IReadOnlyList<object> GetRecentConnectionLog(int maxCount) =>
        _connectionLog.GetRecent(maxCount).Cast<object>().ToList();

    public IReadOnlyList<OpenConnection> GetOpenConnections(uint? processId)
    {
        // Stopped by an error, nothing sees them close anymore.
        if (!_isRunning)
            return [];
        var connections = processId is { } id
            ? _flowTracker.GetConnectionsByProcess(id)
            : _flowTracker.GetActiveConnections();
        return OpenConnections(connections, _dnsCache);
    }

    /// <summary>The open ones, newest first, with the name each remote end was looked up by.</summary>
    internal static IReadOnlyList<OpenConnection> OpenConnections(IEnumerable<ConnectionInfo> connections,
        DnsDomainCache dnsCache) =>
        connections
            .Where(c => c.IsActive)
            .OrderByDescending(c => c.EstablishedAt)
            .Select(c => new OpenConnection
            {
                ProcessId = c.ProcessId,
                Protocol = c.FlowKey.Protocol.ToString(),
                LocalAddress = c.FlowKey.LocalAddress.ToString(),
                LocalPort = c.FlowKey.LocalPort,
                RemoteAddress = c.FlowKey.RemoteAddress.ToString(),
                RemotePort = c.FlowKey.RemotePort,
                RemoteHost = FlowTracker.HelloNamesOf(c)?[0] ?? dnsCache.LookupDomain(c.FlowKey.RemoteAddress),
                BytesReceived = c.BytesReceived,
                BytesSent = c.BytesSent,
                EstablishedAt = c.EstablishedAt
            })
            .ToList();

    /// <summary>
    /// Sends the resets, each a packet of its own: one in a batch the driver can't inject doesn't
    /// say which. Tests collect them.
    /// </summary>
    internal PacketBatchSender SendReset { get; set; }

    /// <summary>Has Windows close a connection whose numbers aren't known. Tests replace it.</summary>
    internal Action<FlowKey> CloseInWindows { get; set; } = TcpReset.CloseInWindows;

    /// <summary>
    /// A block drops the packets, so an app would sit on dead connections until its own timeout.
    /// This runs when what's blocked may have changed and closes the ones that are quiet. The rest
    /// are closed by their next packet, dropped or not; see <see cref="AnswerWithResets"/>.
    /// </summary>
    public void CloseBlocked()
    {
        if (!_isRunning)
            return;
        try
        {
            CloseBlockedConnections();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Closing the connections a block covers failed, so their next packets will: {ex.Message}");
        }
    }

    internal void CloseBlockedConnections()
    {
        foreach (var connection in _flowTracker.GetActiveConnections())
        {
            if (FlowTracker.TcpOf(connection) is not { } tcp)
                continue;
            var flow = connection.FlowKey;
            var side = tcp.Seen ? _tunnelAdapters.SideOf(tcp.InterfaceIndex) : TunnelAdapters.Side.Ordinary;
            var (rule, protection, _) = AttributionOf(connection, flow.RemoteAddress, flow.RemotePort,
                ProtocolName(flow.Protocol), tcp.Loopback, side);
            // With no packet seen on it, a private address could be past a VPN link, so a rule for
            // only one side of the network waits for the next one to tell.
            if (!tcp.Seen && rule is not null && rule.TrafficScope != TrafficScope.All)
                continue;
            // A domain block on an address several sites share waits for the hello, as its packets do.
            if (rule is { Action: RuleAction.Block, DnsDomainFilter: not null } && tcp.Hello is not null
                && _dnsCache.IsShared(flow.RemoteAddress))
                continue;
            if (Drops(protection, rule, _rateLimiter.IsBlocked(connection.ProcessId)))
                Close(flow, tcp);
        }
    }

    public bool CloseConnection(OpenConnection connection)
    {
        if (!_isRunning)
            return false;
        return CloseOpenConnection(connection);
    }

    internal bool CloseOpenConnection(OpenConnection connection)
    {
        if (!IPAddress.TryParse(connection.LocalAddress, out var local) || !IPAddress.TryParse(connection.RemoteAddress, out var remote))
            return false;
        var flow = new FlowKey(TransportProtocol.Tcp, local, (ushort)connection.LocalPort, remote, (ushort)connection.RemotePort);
        if (_flowTracker.LookupConnection(flow) is not { IsActive: true } open || open.ProcessId != connection.ProcessId
            || FlowTracker.TcpOf(open) is not { } tcp)
            return false;
        // Set first, so a packet that comes by meanwhile is answered and not let through.
        tcp.Closing = true;
        Close(open.FlowKey, tcp);
        return true;
    }

    /// <summary>
    /// Closes a connection now when it can be: with a reset each way once a packet has gone by on
    /// it, or by asking Windows. An IPv6 one that's been quiet since the engine started has to
    /// wait for its next packet, since Windows offers nothing for those.
    /// </summary>
    private void Close(in FlowKey flow, TcpState tcp)
    {
        if (!tcp.Seen)
        {
            CloseInWindows(flow);
            return;
        }
        var addr = new WinDivertAddress
        {
            Layer = WinDivert.Layer.Network,
            Loopback = tcp.Loopback,
            IPv6 = flow.LocalAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6,
            Network = new WinDivertDataNetwork { IfIdx = tcp.InterfaceIndex, SubIfIdx = tcp.SubInterfaceIndex }
        };
        SendResets(new PacketEndpoints(flow.LocalAddress, flow.LocalPort, flow.RemoteAddress, flow.RemotePort),
            tcp.LocalNext, tcp.RemoteNext, addr);
    }

    /// <summary>How long the far end has to stop before a packet it sends with nothing new in it gets another reset.</summary>
    private const long ResetAgainAfterMs = 100;

    /// <summary>
    /// Answers a packet on a connection that's being closed with a reset each way. The packet goes
    /// no further, so its own numbers are the ones both ends expect next, whatever was on its way
    /// before. The app stops at the first one. The far end can have a whole window of packets on
    /// its way, and one reset answers all that acknowledge the same data.
    /// </summary>
    private void AnswerWithResets(in TcpSegment segment, in PacketEndpoints ends, in WinDivertAddress addr, TcpState tcp)
    {
        if (!segment.CanBeAnswered)
            return;
        var (localNext, remoteNext) = addr.Outbound
            ? (segment.Sequence, segment.Acknowledgment)
            : (segment.Acknowledgment, segment.Sequence);
        long now = Environment.TickCount64;
        if (!addr.Outbound && localNext == tcp.AnsweredWith && now - tcp.AnsweredAtMs < ResetAgainAfterMs)
            return;
        tcp.AnsweredWith = localNext;
        tcp.AnsweredAtMs = now;
        SendResets(ends, localNext, remoteNext, addr);
    }

    /// <summary>
    /// Tells the app and the far end the connection is over, each with a reset that comes from the
    /// other. Only one of them hearing it would leave the other sending into nothing.
    /// </summary>
    private void SendResets(in PacketEndpoints ends, uint localNext, uint remoteNext, in WinDivertAddress addr)
    {
        SendResetToApp(ends, localNext, remoteNext, addr);
        SendOne(TcpReset.Packet(ends.LocalAddress, ends.LocalPort, ends.RemoteAddress, ends.RemotePort, localNext, remoteNext),
            addr, outbound: true);
    }

    /// <summary>A reset that comes from the far end. What never leaves the PC is outbound both ways.</summary>
    private void SendResetToApp(in PacketEndpoints ends, uint localNext, uint remoteNext, in WinDivertAddress addr) =>
        SendOne(TcpReset.Packet(ends.RemoteAddress, ends.RemotePort, ends.LocalAddress, ends.LocalPort, remoteNext, localNext),
            addr, outbound: addr.Loopback);

    private void SendOne(byte[] packet, WinDivertAddress addr, bool outbound)
    {
        addr.IPChecksum = true;
        addr.TCPChecksum = true;
        addr.Outbound = outbound;
        Exception? error = null;
        if (!TrySend(SendReset, packet, new ReadOnlySpan<WinDivertAddress>(in addr), ref error))
            _sendFailures.Warn($"Sending a reset to close a connection failed: {error?.Message}");
    }

    public WinDivertInterceptor(
        IFlowTracker flowTracker,
        IRateLimiter rateLimiter,
        IRuleEngine ruleEngine,
        ITrafficMonitor trafficMonitor,
        IDriverService driverService,
        IServiceHosts serviceHosts,
        AskGate? askGate = null,
        Func<IPAddress, string?>? countryLookup = null,
        IProcessFamilies? families = null)
        : this(flowTracker, rateLimiter, ruleEngine, trafficMonitor, driverService, serviceHosts, new TunnelAdapters(),
            askGate, countryLookup, families)
    {
    }

    internal WinDivertInterceptor(
        IFlowTracker flowTracker,
        IRateLimiter rateLimiter,
        IRuleEngine ruleEngine,
        ITrafficMonitor trafficMonitor,
        IDriverService driverService,
        IServiceHosts serviceHosts,
        TunnelAdapters tunnelAdapters,
        AskGate? askGate = null,
        Func<IPAddress, string?>? countryLookup = null,
        IProcessFamilies? families = null)
    {
        _tunnelAdapters = tunnelAdapters;
        _flowTracker = flowTracker;
        _askGate = askGate;
        _countryLookup = countryLookup;
        _rateLimiter = rateLimiter;
        _ruleEngine = ruleEngine;
        _trafficMonitor = trafficMonitor;
        _serviceHosts = serviceHosts;
        _families = families;
        _preflight = new DriverPreflight(driverService);
        _etwDns = new EtwDnsWatcher(_dnsCache);
        _socketOwners = new SocketOwners(flowTracker, OsSocketTable.Read,
            processId => new ProcessIdentity(ResolveProcessName(processId), ProcessImage.PathOf(processId)),
            HeldProcess.StartedAt);
        _flowTracker.ForgettingProcess += OnForgettingProcess;
        SendReset = (packets, addrs) => _networkHandle?.SendEx(packets, addrs);
        _scheduler.Leaving = CountDelayed;
    }

    private void OnForgettingProcess(uint processId, DateTime? identifiedBefore, long? identifiedBeforeTickMs)
    {
        if (identifiedBefore is null)
            _scheduler.RemoveProcess(processId);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_opened) return Task.CompletedTask;

        // Set before launching tasks to prevent a racing StopAsync from returning early
        // while tasks are starting
        _opened = true;
        _isRunning = true;

        // The last stop awaited both loops, so nothing still uses the previous source.
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            if (_preflight.WaitWhileDriverIsChanging(_cts.Token) is { } waited)
                Trace.TraceInformation(waited);
            _flowHandle = _preflight.OpenLoadingDriver(() => OpenHandle(FlowFilter, WinDivert.Layer.Flow, FlowLayerFlags), DriverFolder, _cts.Token);
            _networkHandle = OpenHandle(PacketFilter, WinDivert.Layer.Network, NetworkLayerFlags);
            _networkHandle.QueueLength = NetworkQueueLength;
            _networkHandle.QueueSize = NetworkQueueBytes;
            _forwardHandle = TryOpenForwardHandle();
            _socketHandle = TryOpenSocketHandle();
        }
        catch
        {
            _isRunning = false;
            _opened = false;
            _flowHandle?.Dispose();
            _flowHandle = null;
            _socketHandle?.Dispose();
            _socketHandle = null;
            _networkHandle?.Dispose();
            _networkHandle = null;
            _forwardHandle?.Dispose();
            _forwardHandle = null;
            throw;
        }

        _scheduler.SetHandle(_networkHandle);
        if (_forwardHandle is not null)
            _forwardScheduler.SetHandle(_forwardHandle);

        var flowHandle = _flowHandle!;
        _flowTask = Task.Factory.StartNew(
            () => EventLoop(flowHandle, "FlowLoop", givesUpAll: true, _cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        if (_socketHandle is { } socketHandle)
            _socketTask = Task.Factory.StartNew(
                () => EventLoop(socketHandle, "SocketLoop", givesUpAll: false, _cts.Token),
                _cts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

        var networkHandle = _networkHandle;
        var networkWatch = new LoopWatch("network loop");
        var forwardWatch = _forwardHandle is null ? null : new LoopWatch("forward loop");
        _loopWatches = forwardWatch is null ? [networkWatch] : [networkWatch, forwardWatch];
        var hold = _firstPackets = new FirstPacketHold();
        _firstPacketsTask = Task.Factory.StartNew(
            () => FirstPacketLoop(hold, networkHandle, _cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        _networkTask = Task.Factory.StartNew(
            () => PacketLoop(networkHandle, _scheduler, ProcessNetworkPacket, _networkGate, networkWatch, _cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        if (_forwardHandle is { } forwardHandle)
            _forwardTask = Task.Factory.StartNew(
                () => PacketLoop(forwardHandle, _forwardScheduler, ProcessForwardPacket, new object(), forwardWatch!, _cts.Token),
                _cts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

        var watched = forwardWatch is null ? new[] { (networkWatch, networkHandle) } : [(networkWatch, networkHandle), (forwardWatch, _forwardHandle!)];
        _watchdog = new Timer(_ => CheckLoops(watched), null, WatchdogPeriod, WatchdogPeriod);

        // The first read happens right away, after the flow handle is open, so every connection
        // is either reported by the flow layer or found in the tables. The service list is read
        // on the same beat, so a service that moved to another svchost is found within it.
        _socketRefreshTimer = new Timer(_ =>
        {
            RefreshSocketOwners();
            _serviceHosts.Refresh();
            // Blocks that were there before the engine started, and names learned since.
            CloseBlocked();
        }, null, TimeSpan.Zero, SocketRefreshInterval);

        // Start DoH-resilient Windows DNS-Client ETW watcher alongside port-53 packet sniffing.
        // Non-fatal: degrades cleanly to port-53 parsing if ETW session limits are hit.
        _ = _etwDns.Start();

        return Task.CompletedTask;
    }

    private void RefreshSocketOwners()
    {
        try
        {
            _socketOwners.Refresh();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Reading the socket tables failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The forward layer, which carries what the PC routes without NAT, such as a PC set up as a
    /// router. Windows' NAT, which WSL and Hyper-V's Default Switch go through, hands what it
    /// translates back to the network layer instead, where no process owns it. A PC that can't
    /// open this layer still limits everything else, so a failure costs only routed traffic.
    /// </summary>
    private WinDivert? TryOpenForwardHandle()
    {
        WinDivert? handle = null;
        ForwardLayerError = null;
        try
        {
            handle = OpenHandle(PacketFilter, WinDivert.Layer.NetworkForward, ForwardLayerFlags);
            handle.QueueLength = NetworkQueueLength;
            handle.QueueSize = NetworkQueueBytes;
            return handle;
        }
        catch (Exception ex) when (ex is WinDivertOpenException or WinDivertException)
        {
            handle?.Dispose();
            ForwardLayerError = ex is WinDivertOpenException open ? open.Reason : ex.Message;
            Trace.TraceWarning($"Opening WinDivert's forward layer failed, so routed traffic won't count toward the whole-PC limit: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The socket layer, which names a connection as the app opens it. Without it a SYN is named
    /// by the socket tables, as before, so a failure costs only how soon.
    /// </summary>
    private static WinDivert? TryOpenSocketHandle()
    {
        try
        {
            return OpenHandle(SocketFilter, WinDivert.Layer.Socket, SocketLayerFlags);
        }
        catch (Exception ex) when (ex is WinDivertOpenException or WinDivertException)
        {
            Trace.TraceWarning($"Opening WinDivert's socket layer failed, so new connections are named by the socket tables alone: {ex.Message}");
            return null;
        }
    }

    private static WinDivert OpenHandle(string filter, WinDivert.Layer layer, WinDivert.Flag flags)
    {
        try
        {
            return new WinDivert(filter, layer, 0, flags);
        }
        catch (WinDivertException ex)
        {
            throw new WinDivertOpenException(layer, flags, ex);
        }
    }

    /// <summary>
    /// The folder of the WinDivert.dll this process loaded. The DLL installs the driver from the
    /// driver file next to it, which in a framework-dependent build is under runtimes\.
    /// </summary>
    internal static string DriverFolder(IEnumerable<string> modulePaths) =>
        modulePaths
            .Where(path => Path.GetFileName(path).Equals("WinDivert.dll", StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetDirectoryName(path))
            .FirstOrDefault(folder => !string.IsNullOrEmpty(folder))
        ?? AppContext.BaseDirectory;

    public static string DriverFolder()
    {
        var paths = new List<string>();
        try
        {
            using var process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                using (module)
                    paths.Add(module.FileName);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // The open's own error matters more than this lookup, so it carries on with the app folder.
            Trace.TraceWarning($"Listing the loaded modules failed, so the driver is looked for in the app folder: {ex.Message}");
        }
        return DriverFolder(paths);
    }

    public async Task StopAsync()
    {
        if (!_opened) return;

        _cts?.Cancel();
        _etwDns.Stop();
        _socketRefreshTimer?.Dispose();
        _socketRefreshTimer = null;

        // The loops wait inside RecvEx, which never sees the cancellation. Without this a stop
        // waited for the next packet and the next flow event, often several seconds. Shutting
        // down receive makes a waiting RecvEx return once its queue is empty.
        ShutdownReceive(_networkHandle);
        ShutdownReceive(_forwardHandle);
        ShutdownReceive(_flowHandle);
        ShutdownReceive(_socketHandle);

        await EndOfLoop(_networkTask).ConfigureAwait(false);
        await EndOfLoop(_forwardTask).ConfigureAwait(false);
        await EndOfLoop(_flowTask).ConfigureAwait(false);
        await EndOfLoop(_socketTask).ConfigureAwait(false);
        _socketTask = null;
        // After the network loop, so nothing is held behind it, and before the handle closes,
        // so what's held still goes.
        _firstPacketsWake.Set();
        await EndOfLoop(_firstPacketsTask).ConfigureAwait(false);
        _firstPacketsTask = null;
        _firstPackets = null;
        _forwardTask = null;
        // Once its last look is done, so it never reaches a closed handle.
        if (_watchdog is { } watchdog)
            await watchdog.DisposeAsync().ConfigureAwait(false);
        _watchdog = null;
        _loopWatches = [];

        // Detached, not disposed, so a later start can attach the new handle.
        _scheduler.Detach();
        _forwardScheduler.Detach();
        _networkHandle?.Dispose();
        _forwardHandle?.Dispose();
        _flowHandle?.Dispose();
        _socketHandle?.Dispose();
        _networkHandle = null;
        _forwardHandle = null;
        _flowHandle = null;
        _socketHandle = null;
        _socketOwners.EndAll();

        _isRunning = false;
        _opened = false;
    }

    /// <summary>Waits for a loop, however it ended: the handles still have to be closed after it.</summary>
    private static async Task EndOfLoop(Task? loop)
    {
        try
        {
            if (loop is not null)
                await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceError($"A packet loop had ended with an error: {ex.Message}");
        }
    }

    /// <summary>
    /// Called by a loop that can't go on. A handle nobody reads from still takes every packet,
    /// which cuts the PC off, so all of them stop taking packets and traffic goes by unfiltered
    /// until the engine is started again.
    /// </summary>
    private void GiveUp(string name)
    {
        _isRunning = false;
        ShutdownReceive(_networkHandle);
        ShutdownReceive(_forwardHandle);
        ShutdownReceive(_flowHandle);
        ShutdownReceive(_socketHandle);
        Trace.TraceError($"{name}: too many consecutive errors, stopping");
    }

    /// <summary>
    /// Lets a loop's traffic go past it once it has spent <see cref="LoopWatch.StallMs"/> on one
    /// batch: its handle takes no more packets, so they go by unfiltered, while the other loop
    /// carries on. The engine is started again only once the loop is back (<see cref="StalledLoopReturned"/>),
    /// so a loop of this start never touches the handles of the next.
    /// </summary>
    private static void CheckLoops((LoopWatch Watch, WinDivert Handle)[] loops)
    {
        foreach (var (watch, handle) in loops)
        {
            if (!watch.CheckStalled())
                continue;
            ShutdownReceive(handle);
            Trace.TraceError($"The {watch.Name} spent {LoopWatch.StallMs / 1000} seconds on one batch, so its traffic goes by unfiltered");
        }
    }

    private static void ShutdownReceive(WinDivert? handle)
    {
        try
        {
            handle?.ShutdownRecv();
        }
        catch (WinDivertException ex)
        {
            Trace.TraceWarning($"Stopping WinDivert receive failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads the flow or the socket layer's events. The flow loop giving up stops the engine, as
    /// before; the socket loop only ends, since the tables still name what it would have.
    /// </summary>
    private void EventLoop(WinDivert handle, string name, bool givesUpAll, CancellationToken ct)
    {
        var addrBuffer = new WinDivertAddress[FlowBatchSize];
        int consecutiveErrors = 0;

        while (!ct.IsCancellationRequested && _isRunning)
        {
            try
            {
                var (_, addrCount) = handle.RecvEx(Span<byte>.Empty, addrBuffer);
                consecutiveErrors = 0;

                int count = Math.Min((int)addrCount, addrBuffer.Length);
                for (int i = 0; i < count; i++)
                {
                    // One event that can't be handled costs only itself, not the rest of the batch.
                    try
                    {
                        HandleFlowEvent(in addrBuffer[i]);
                    }
                    catch (Exception ex)
                    {
                        _flowErrors.Error($"Handling a flow event failed: {ex.Message}");
                    }
                }
                // One of them can name a flow whose first packets wait.
                if (count > 0 && _firstPackets is { Count: > 0 })
                    _firstPacketsWake.Set();
            }
            catch (Exception) when (ct.IsCancellationRequested || !_isRunning)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                Trace.TraceError($"{name} error ({consecutiveErrors}): {ex.Message}");
                if (consecutiveErrors >= 10)
                {
                    if (givesUpAll)
                    {
                        GiveUp(name);
                    }
                    else
                    {
                        // Nothing reads it now, so the driver stops queuing its events.
                        ShutdownReceive(handle);
                        Trace.TraceError($"{name}: too many consecutive errors, so new connections are named by the socket tables alone");
                    }
                    break;
                }
                Thread.Sleep(Math.Min(consecutiveErrors * 100, 1000));
            }
        }
    }

    internal void HandleFlowEvent(in WinDivertAddress addr)
    {
        if (addr.Event == WinDivert.Event.SocketConnect)
        {
            // Logged as established by the flow layer once it is.
            var connectKey = FlowAddress.ToFlowKey(addr.Socket);
            if (connectKey.LocalPort != 0 && !connectKey.LocalAddress.Equals(IPAddress.Any)
                && !connectKey.LocalAddress.Equals(IPAddress.IPv6Any))
                _socketOwners.RegisterConnect(connectKey, addr.Socket.ProcessId, addr.Timestamp);
            return;
        }
        var flowData = addr.Flow;
        var flowKey = FlowAddress.ToFlowKey(flowData);

        if (addr.Event == WinDivert.Event.FlowEstablished)
        {
            _socketOwners.Established(flowKey);
            if (!_socketOwners.RegisterEstablished(flowKey, flowData.ProcessId, addr.Timestamp,
                    out var processId, out var identity))
                return;
            _connectionLog.Log(new ConnectionLogEntry
            {
                ProcessId = processId,
                ProcessName = identity.Name,
                Action = "Established",
                Protocol = flowKey.Protocol.ToString(),
                LocalEndpoint = $"{flowKey.LocalAddress}:{flowData.LocalPort}",
                RemoteEndpoint = $"{flowKey.RemoteAddress}:{flowData.RemotePort}",
                RemoteDomain = _dnsCache.LookupDomain(flowKey.RemoteAddress)
            });
        }
        else if (addr.Event == WinDivert.Event.FlowDeleted)
        {
            _flowTracker.UnregisterFlow(flowKey);
        }
    }

    /// <summary>
    /// Receives a handle's packets in batches, handles each, and sends on the ones that go now.
    /// The network and forward layers each run one, with the pacer of their own handle. Its
    /// <paramref name="watch"/> sees how long each batch takes, and it ends once the watchdog let
    /// its traffic go.
    /// </summary>
    private void PacketLoop(WinDivert handle, PacketScheduler scheduler,
        Func<Memory<byte>, WinDivertAddress, bool> processPacket, object gate, LoopWatch watch, CancellationToken ct)
    {
        var buffer = new byte[NetworkBufferBytes];
        var addrBuffer = new WinDivertAddress[NetworkBatchSize];
        PacketBatchSender send = (packets, addrs) => handle.SendEx(packets, addrs);
        Action<Exception> onPacketError = ex => OnPacketError(scheduler, ex);
        int consecutiveErrors = 0;
        string name = watch.Name;

        while (!ct.IsCancellationRequested && _isRunning)
        {
            try
            {
                var (recvLen, addrCount) = handle.RecvEx(buffer, addrBuffer);
                consecutiveErrors = 0;

                int totalBytes = (int)recvLen;
                int totalPackets = Math.Min((int)addrCount, addrBuffer.Length);
                if (totalBytes <= 0 || totalPackets <= 0)
                    continue;

                int lost;
                Exception? sendError;
                bool watched;
                watch.Busy();
                try
                {
                    lock (gate)
                        lost = HandleBatch(buffer, totalBytes, addrBuffer, totalPackets, processPacket, onPacketError,
                            send, scheduler, out sendError);
                }
                finally
                {
                    watched = watch.Done();
                }
                ReportLost(scheduler, lost, sendError);
                if (!watched)
                    break;
            }
            catch (Exception) when (ct.IsCancellationRequested || !_isRunning || watch.Stalled)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                Trace.TraceError($"{name} error ({consecutiveErrors}): {ex.Message}");
                if (consecutiveErrors >= 10)
                {
                    GiveUp(name);
                    break;
                }
                Thread.Sleep(Math.Min(consecutiveErrors * 100, 1000));
            }
        }
    }

    private void ReportLost(PacketScheduler scheduler, int lost, Exception? sendError)
    {
        if (lost <= 0)
            return;
        scheduler.RecordDrops(lost);
        _sendFailures.Warn($"Reinjecting packets failed, {lost} or more lost: {sendError?.Message}");
    }

    /// <summary>
    /// Lets held first packets go once something names their flow or their wait ends, and reads
    /// the socket tables for them here, off the packet thread.
    /// </summary>
    private void FirstPacketLoop(FirstPacketHold hold, WinDivert handle, CancellationToken ct)
    {
        PacketBatchSender send = (packets, addrs) => handle.SendEx(packets, addrs);
        while (!ct.IsCancellationRequested && _isRunning)
        {
            int wait;
            lock (_networkGate)
                wait = hold.MillisecondsUntilDue();
            _firstPacketsWake.WaitOne(wait);
            try
            {
                bool read;
                lock (_networkGate)
                {
                    ReleaseHeldLocked(hold, send, all: false);
                    read = hold.TakeReadDue();
                }
                if (!read)
                    continue;
                RefreshSocketOwners();
                lock (_networkGate)
                    hold.ReadNamed(ReleaseHeldLocked(hold, send, all: false) > 0);
            }
            catch (Exception ex)
            {
                _packetErrors.Error($"Letting held packets go failed: {ex.Message}");
            }
        }
        // A stop judges what's still held as things stand, and lets go what passes.
        try
        {
            lock (_networkGate)
                ReleaseHeldLocked(hold, send, all: true);
        }
        catch (Exception ex)
        {
            _packetErrors.Error($"Letting held packets go failed: {ex.Message}");
        }
    }

    /// <summary>Starts holding first packets without the thread that lets them go, for tests to step.</summary>
    internal void HoldFirstPackets(Func<long> nowMs) => _firstPackets = new FirstPacketHold(nowMs);

    /// <summary>Judges the held packets that can go now and sends the ones that pass. Returns how many flows were named.</summary>
    internal int ReleaseHeld(PacketBatchSender send, bool all = false)
    {
        lock (_networkGate)
            return _firstPackets is { } hold ? ReleaseHeldLocked(hold, send, all) : 0;
    }

    private int ReleaseHeldLocked(FirstPacketHold hold, PacketBatchSender send, bool all)
    {
        var going = new List<FirstPacketHold.Held>();
        int named = 0;
        if (all)
            hold.TakeAll(going);
        else
            named = hold.TakeReleasable(IsNamed, going);
        if (going.Count == 0)
            return named;

        _rejudging = true;
        try
        {
            foreach (var batch in going.Chunk(NetworkBatchSize))
            {
                var buffer = new byte[batch.Sum(held => held.Packet.Length)];
                var addrs = new WinDivertAddress[batch.Length];
                int at = 0;
                for (int i = 0; i < batch.Length; i++)
                {
                    batch[i].Packet.CopyTo(buffer, at);
                    at += batch[i].Packet.Length;
                    addrs[i] = batch[i].Addr;
                }
                int lost = HandleBatch(buffer, buffer.Length, addrs, batch.Length, ProcessNetworkPacket,
                    ex => OnPacketError(_scheduler, ex), send, _scheduler, out var sendError);
                ReportLost(_scheduler, lost, sendError);
            }
        }
        finally
        {
            _rejudging = false;
        }
        return named;
    }

    private bool IsNamed(FlowKey packetKey) =>
        (_flowTracker.LookupConnection(packetKey) is { } connection && !FlowTracker.EndedQuiet(connection))
        || _socketOwners.TryAdopt(packetKey, isOutbound: true);

    /// <summary>
    /// One received batch: each packet is handled, the ones that go now are reinjected together,
    /// and only then does the pacer get the ones it delayed, so none of those can leave ahead of a
    /// packet this batch sends. Returns how many packets are counted lost to a failed send.
    /// </summary>
    internal static int HandleBatch(byte[] buffer, int totalBytes, WinDivertAddress[] addrBuffer, int totalPackets,
        Func<Memory<byte>, WinDivertAddress, bool> shouldSendNow, Action<Exception> onPacketError,
        PacketBatchSender send, PacketScheduler scheduler, out Exception? sendError)
    {
        try
        {
            var kept = FilterBatch(buffer, totalBytes, addrBuffer, totalPackets, shouldSendNow, onPacketError);
            return SendKept(send, buffer, addrBuffer, kept, out sendError);
        }
        finally
        {
            // Even when the batch failed partway, what it delayed was charged for and still goes.
            scheduler.CommitStaged();
        }
    }

    /// <summary>
    /// What a batch reinjects: <c>Count</c> cleanly split packets in its first <c>Bytes</c>
    /// bytes, then a remainder the slicer couldn't split, which goes through
    /// untouched in a send of its own.
    /// </summary>
    internal readonly record struct KeptPackets(int Bytes, int Count, int RemainderBytes, int RemainderCount);

    /// <summary>
    /// Walks a concatenated WinDivert batch, invokes <paramref name="shouldSendNow"/> on each packet,
    /// and compacts packets that should be reinjected immediately in-place (zero-copy when all pass).
    /// A packet whose handling throws is dropped on its own and reported to <paramref name="onError"/>.
    /// </summary>
    internal static KeptPackets FilterBatch(
        byte[] buffer,
        int totalBytes,
        WinDivertAddress[] addrBuffer,
        int totalPackets,
        Func<Memory<byte>, WinDivertAddress, bool> shouldSendNow,
        Action<Exception> onError)
    {
        var bufferMem = new Memory<byte>(buffer, 0, totalBytes);
        int offset = 0;
        int sendBytes = 0;
        int sendCount = 0;
        bool compacting = false;

        for (int i = 0; i < totalPackets && offset < totalBytes; i++)
        {
            var remaining = buffer.AsSpan(offset, totalBytes - offset);
            int pktLen = SlicePacketLength(remaining);
            // The last packet has to end where the batch does, or it isn't one whole packet either.
            if (pktLen <= 0 || (i == totalPackets - 1 && pktLen != remaining.Length))
            {
                // Cannot split remaining bytes cleanly; pass the entire remainder through unchanged.
                int remBytes = totalBytes - offset;
                int remPackets = totalPackets - i;
                if (compacting)
                {
                    buffer.AsSpan(offset, remBytes).CopyTo(buffer.AsSpan(sendBytes, remBytes));
                    addrBuffer.AsSpan(i, remPackets).CopyTo(addrBuffer.AsSpan(sendCount, remPackets));
                }
                return new KeptPackets(sendBytes, sendCount, remBytes, remPackets);
            }

            var packetMem = bufferMem.Slice(offset, pktLen);
            var addr = addrBuffer[i];
            bool sendNow;
            try
            {
                sendNow = shouldSendNow(packetMem, addr);
            }
            catch (Exception ex)
            {
                // One packet that can't be handled is dropped alone, not with the rest of the batch.
                onError(ex);
                sendNow = false;
            }

            if (sendNow)
            {
                if (compacting)
                {
                    buffer.AsSpan(offset, pktLen).CopyTo(buffer.AsSpan(sendBytes, pktLen));
                    addrBuffer[sendCount] = addr;
                }
                sendBytes += pktLen;
                sendCount++;
            }
            else
            {
                compacting = true;
            }

            offset += pktLen;
        }

        return new KeptPackets(sendBytes, sendCount, 0, 0);
    }

    /// <summary>
    /// Reinjects what <see cref="FilterBatch"/> kept: the cleanly split packets in one SendEx, then
    /// any remainder that couldn't be split in a call of its own, so it can't fail the others. A
    /// failed call is never retried. The driver injects every packet of a batch it can and fails
    /// the call for the ones it couldn't, so a retry put the rest on the wire twice. Returns how
    /// many packets are counted lost: one for a failed batch, since the driver doesn't say how
    /// many, and the whole remainder for a failed remainder, which the driver rejects at its first.
    /// </summary>
    internal static int SendKept(PacketBatchSender send, ReadOnlySpan<byte> buffer, ReadOnlySpan<WinDivertAddress> addrs,
        KeptPackets kept, out Exception? error)
    {
        error = null;
        int lost = 0;
        if (kept.Count > 0 && !TrySend(send, buffer[..kept.Bytes], addrs[..kept.Count], ref error))
            lost++;
        if (kept.RemainderCount > 0 && !TrySend(send, buffer.Slice(kept.Bytes, kept.RemainderBytes),
                addrs.Slice(kept.Count, kept.RemainderCount), ref error))
            lost += kept.RemainderCount;
        return lost;
    }

    private static bool TrySend(PacketBatchSender send, ReadOnlySpan<byte> packets, ReadOnlySpan<WinDivertAddress> addrs,
        ref Exception? error)
    {
        try
        {
            send(packets, addrs);
            return true;
        }
        catch (Exception ex)
        {
            // Counted and reported by the caller; a throw would cost the packet loop a batch more.
            error = ex;
            return false;
        }
    }

    private void OnPacketError(PacketScheduler scheduler, Exception ex)
    {
        scheduler.RecordDrop();
        _packetErrors.Error($"Handling a packet failed, so it was dropped: {ex.Message}");
    }

    /// <summary>
    /// Processes one captured network packet. Returns true if the packet should be reinjected
    /// immediately in the current SendEx batch, or false if it was dropped or queued for delay.
    /// </summary>
    internal bool ProcessNetworkPacket(Memory<byte> packet, WinDivertAddress addr)
    {
        var parsed = ParsePacket(packet);
        if (parsed is { } readable)
            _udpFragments.Saw(packet.Span, readable.flowKey);
        else if (_udpFragments.TryFind(packet.Span, out var datagram, out int partLength))
            parsed = (datagram, partLength, Memory<byte>.Empty, false);
        if (parsed is null)
        {
            // ESP, GRE or IP in IP sent on a real adapter is a VPN's encrypted side, which
            // nothing here counts. What crosses its tunnel has to count there instead.
            _tunnelAdapters.SawUnparsed(packet.Span, addr.Network.IfIdx, addr.Outbound);
            return ChargeUnparsed(_scheduler, packet, addr, forwarded: false);
        }

        var (flowKey, payloadLength, payloadData, closesFlow) = parsed.Value;
        int headerBytes = HeaderBytes(packet.Length, payloadLength);
        bool isOutbound = addr.Outbound;

        // Lookups and their answers are read before attribution: lookups usually go out from
        // the DNS Client service, not the app, and domain rules need them either way.
        TryCacheDnsResponse(_dnsCache, flowKey, isOutbound, payloadData.Span);

        var endpoints = PacketEndpoints.From(flowKey, isOutbound);
        var connection = _flowTracker.LookupConnection(flowKey);
        if ((connection is null || FlowTracker.EndedQuiet(connection)) && _socketOwners.TryAdopt(flowKey, isOutbound))
            connection = _flowTracker.LookupConnection(flowKey);
        // Named while its first packet still waits: this one goes after it, not ahead of it.
        if (connection is not null && _firstPackets is { } waiting && !_rejudging && waiting.IsHolding(flowKey)
            && waiting.TryHold(flowKey, packet.Span, addr, opensFlow: false))
        {
            _firstPacketsWake.Set();
            return false;
        }
        if (connection is null)
        {
            // A flow's first packet can beat the flow layer's report of it and the socket table's
            // last read, so it waits a moment for one of them to say whose it is.
            if (_firstPackets is { } hold && !_rejudging && isOutbound && !addr.Loopback
                && flowKey.Protocol is TransportProtocol.Tcp or TransportProtocol.Udp
                && hold.TryHold(flowKey, packet.Span, addr, opensFlow: flowKey.Protocol == TransportProtocol.Udp
                    || TcpSegment.Read(packet.Span, payloadLength).AsksToConnect))
            {
                _firstPacketsWake.Set();
                return false;
            }
            // What Windows' NAT translates for WSL or a VM comes back with no socket behind it.
            var unownedLine = UnownedLine(isOutbound, FlowIdOf(flowKey));
            var unowned = ChargeUnowned(_rateLimiter, _scheduler, endpoints.RemotePort, payloadLength, closesFlow,
                isOutbound, endpoints.RemoteAddress, addr.Loopback, _tunnelAdapters.SideOf(addr.Network.IfIdx),
                out var wait, carriesAWindowsVpn: _tunnelAdapters.IsWindowsVpnServer(endpoints.RemoteAddress),
                tunnelOnLookupPort: _lookupPortTunnels.Saw(flowKey.Protocol, endpoints, payloadLength),
                flow: unownedLine.Flow, headerBytes: headerBytes);
            return Apply(unowned, unownedLine, packet, addr, wait, _scheduler, payloadLength > 0 || closesFlow,
                new PacketTraffic(payloadLength));
        }

        uint processId = connection.ProcessId;
        string processName = connection.ProcessName;
        // The name's read by the tick count too, so the monitor can tell it from the next
        // process's with the clock set since.
        long? namedAtMs = FlowTracker.IdentifiedAtTickMs(connection);

        var tcp = FlowTracker.TcpOf(connection);
        var segment = tcp is null ? default : TcpSegment.Read(packet.Span, payloadLength);
        if (tcp is { Closing: true })
        {
            if (segment.IsReset)
                return true;
            if (segment.CanBeAnswered)
            {
                AnswerWithResets(segment, endpoints, addr, tcp);
                return false;
            }
            // A new connection on the same ports.
            tcp.Closing = false;
        }

        var remoteAddr = endpoints.RemoteAddress;
        var remotePort = endpoints.RemotePort;
        var protocolStr = ProtocolName(flowKey.Protocol);
        var side = _tunnelAdapters.SideOf(addr.Network.IfIdx);
        // Before the rule's looked up, so one on a domain covers the packet that says the name. A
        // lookup that named the address settles it, unless lookups gave it more than one name: many
        // sites can share an address, and the hello says which one the connection is for.
        if (tcp?.Hello is { } hello && payloadLength > 0 && connection.FlowKey == flowKey)
        {
            string? asked = null;
            if (((_flowTracker as FlowTracker)?.NamesOf(connection, _dnsCache, remoteAddr) is not null
                    && !_dnsCache.IsShared(remoteAddr))
                || hello.Read(segment, payloadData.Span, out asked))
                tcp.Hello = null;
            if (asked is not null && !KeepsLookupNames(hello.Encrypted, asked, connection.ProcessId, remoteAddr))
                tcp.HelloNames = [asked];
        }
        // HTTP/3 sends the same hello in its first QUIC packets, on the same terms.
        var quic = FlowTracker.QuicOf(connection);
        if (quic?.Hello is { } initial && !payloadData.IsEmpty && connection.FlowKey == flowKey)
        {
            string? asked = null;
            if (((_flowTracker as FlowTracker)?.NamesOf(connection, _dnsCache, remoteAddr) is not null
                    && !_dnsCache.IsShared(remoteAddr))
                || initial.Read(payloadData.Span, out asked))
                quic.Hello = null;
            if (asked is not null && !KeepsLookupNames(initial.Encrypted, asked, connection.ProcessId, remoteAddr))
                quic.HelloNames = [asked];
        }
        var (matchingRule, protection, resolvedDomain) = AttributionOf(connection, remoteAddr, remotePort, protocolStr,
            addr.Loopback, side);
        // On an address several sites share, a rule that blocks a domain waits for the hello, which
        // says which site the connection is for, and the handshake and a hello in several pieces go
        // ahead meanwhile. One that sends no hello is judged by every name as soon as other data crosses.
        // Over QUIC the server's first answers go by too, while the hello is still in pieces.
        bool waitsForHello = matchingRule is { Action: RuleAction.Block, DnsDomainFilter: not null }
            && ((tcp is { Hello: not null } && (payloadLength == 0 || connection.FlowKey == flowKey)) || quic is { Hello: not null })
            && _dnsCache.IsShared(remoteAddr);
        if (waitsForHello)
            matchingRule = null;
        if (matchingRule is not null && protection == ProcessProtection.None && FlowTracker.IsFirstUnder(connection, matchingRule))
            (_ruleEngine as RuleEngine)?.CountMatch(matchingRule.Id);
        // Only one seen opening: the lookup for one that was open before the engine started went by unseen.
        if (tcp is not null && segment.AsksToConnect && connection.FlowKey == flowKey)
            tcp.NameUnchecked = true;
        else if (tcp is { NameUnchecked: true } && (_flowTracker as FlowTracker)?.NamesSettled(connection) == true)
        {
            tcp.NameUnchecked = false;
            if (resolvedDomain is null && protection == ProcessProtection.None && PcLimitScope.ScopeOf(remoteAddr,
                addr.Loopback, side == TunnelAdapters.Side.PastALink) == TrafficScope.Internet)
                (_ruleEngine as RuleEngine)?.CountUnnamed(processName, connection.ProcessPath, remoteAddr, remotePort,
                    protocolStr, _countryLookup?.Invoke(remoteAddr), _serviceHosts.ServicesIn(processId),
                    side == TunnelAdapters.Side.PastALink);
        }
        bool blockedByRule = matchingRule?.Action == RuleAction.Block;
        if (matchingRule is null && !waitsForHello && _askGate is { Enabled: true } askGate)
        {
            var verdict = askGate.Check(processId, processName, connection.ProcessPath, protection,
                addr.Loopback, remoteAddr, remotePort, protocolStr, resolvedDomain,
                () => _families?.HeadOf(processId) is not null || _ruleEngine.HasRuleFor(processName, connection.ProcessPath,
                    _serviceHosts.ServicesIn(processId)),
                () => (_ruleEngine as RuleEngine)?.AwaitsPublisherOf(processName, connection.ProcessPath,
                    _serviceHosts.ServicesIn(processId)) == true,
                connection);
            if (verdict != AskGate.Verdict.Pass)
            {
                // Held, not blocked: nothing counts, and the app still shows in the list.
                _trafficMonitor.RecordBytes(processId, processName, 0, isOutbound, connection.ProcessPath,
                    connection.IdentifiedAt, namedAtMs);
                if (verdict == AskGate.Verdict.HoldAndAsk)
                    _connectionLog.Log(new ConnectionLogEntry
                    {
                        ProcessId = processId,
                        ProcessName = processName,
                        Action = "Waiting",
                        Protocol = protocolStr,
                        LocalEndpoint = $"{endpoints.LocalAddress}:{endpoints.LocalPort}",
                        RemoteEndpoint = $"{endpoints.RemoteAddress}:{endpoints.RemotePort}",
                        RemoteDomain = resolvedDomain,
                        RuleName = "Ask mode"
                    });
                return false;
            }
        }
        if (Drops(protection, matchingRule, _rateLimiter.IsBlocked(processId)))
        {
            // It carries nothing and says the connection is over, so the end it's for gets to hear it.
            if (segment.IsReset)
                return true;
            Interlocked.Increment(ref _totalBlocked);
            // Dropped bytes never reached the app, so they don't count as its traffic or
            // fill its quota. Recording zero still lists the app.
            _trafficMonitor.RecordBytes(processId, processName, 0, isOutbound, connection.ProcessPath,
                connection.IdentifiedAt, namedAtMs);
            if (ShouldLogBlockedEvent(_recentBlockedLogs, processId, remoteAddr, remotePort, flowKey.Protocol, Environment.TickCount64))
            {
                _connectionLog.Log(new ConnectionLogEntry
                {
                    ProcessId = processId,
                    ProcessName = processName,
                    Action = "Blocked",
                    Protocol = protocolStr,
                    LocalEndpoint = $"{endpoints.LocalAddress}:{endpoints.LocalPort}",
                    RemoteEndpoint = $"{endpoints.RemoteAddress}:{endpoints.RemotePort}",
                    RemoteDomain = resolvedDomain,
                    RuleName = blockedByRule ? matchingRule!.Name : "Quota used up"
                });
            }
            // One the app opens itself (a packet's key runs from its sender) gets what a closed
            // port answers, or it waits about 21 seconds for nothing. One from outside gets no
            // answer, so a port scan learns nothing.
            if (segment.AsksToConnect && connection.FlowKey == flowKey)
                SendResetToApp(endpoints, segment.Next, remoteNext: 0, addr);
            // It was open before the block, or its first packet would have been dropped.
            else if (tcp is not null)
                AnswerWithResets(segment, endpoints, addr, tcp);
            return false;
        }

        bool kernel = processId == SocketOwners.SystemProcessId;
        var line = LineOf(_rateLimiter, processId, matchingRule, isOutbound, FlowIdOf(flowKey));
        bool carriesAWindowsVpn = protection == ProcessProtection.Windows
            && (CarriesAWindowsVpn(processId, remoteAddr)
                || CarriesATransitionTunnel(processId, flowKey.Protocol, endpoints.LocalPort, remoteAddr));
        var fate = Charge(_rateLimiter, _scheduler, processId, protection, flowKey.Protocol, remotePort,
            payloadLength, closesFlow, isOutbound, remoteAddr, addr.Loopback, side, out var delay,
            carriesAWindowsVpn: carriesAWindowsVpn,
            tunnelOnLookupPort: kernel && _lookupPortTunnels.Saw(flowKey.Protocol, endpoints, payloadLength),
            matchingRule: matchingRule, waitsIn: line, headerBytes: headerBytes);

        if (fate != PacketFate.Drop)
            tcp?.Saw(segment, addr);
        // What the whole-PC limit would count, so the highest speed is in the limit's own terms.
        var scope = PcLimitScope.ScopeOf(remoteAddr, addr.Loopback, side == TunnelAdapters.Side.PastALink);
        // A VPN's traffic crosses twice, and the PC's totals count the side the whole-PC limit does.
        bool repeated = side == TunnelAdapters.Side.CountedOnItsCarrier || carriesAWindowsVpn;
        bool isInternet = !repeated && scope == TrafficScope.Internet;
        var traffic = new PacketTraffic(payloadLength, connection, scope, isInternet, repeated, payloadLength + headerBytes);
        if (Apply(fate, line, packet, addr, delay, _scheduler, payloadLength > 0 || closesFlow, traffic))
        {
            Count(connection, traffic, isOutbound);
            return true;
        }
        // One the limit drops isn't traffic either: the app sends or gets it again, and that one
        // counts. One that waits can still be dropped, so it counts when it leaves (CountDelayed).
        _trafficMonitor.RecordBytes(processId, processName, 0, isOutbound, connection.ProcessPath,
            connection.IdentifiedAt, namedAtMs);
        return false;
    }

    /// <summary>
    /// Counts a packet that waited for a limit as it leaves. Its flow has a new entry if it closed
    /// or was named again meanwhile, and that one carries on from what the old one moved.
    /// </summary>
    private void CountDelayed(PacketTraffic traffic, bool isOutbound)
    {
        if (traffic.Connection is { } connection)
            Count(_flowTracker.LookupConnection(connection.FlowKey) ?? connection, traffic, isOutbound);
    }

    /// <summary>Counts a packet that's sent on for its app, and on its flow's <paramref name="entry"/>.</summary>
    private void Count(ConnectionInfo entry, PacketTraffic traffic, bool isOutbound)
    {
        var connection = traffic.Connection!;
        if (isOutbound)
            entry.AddBytesSent(traffic.Bytes);
        else
            entry.AddBytesReceived(traffic.Bytes);
        _trafficMonitor.RecordBytes(connection.ProcessId, connection.ProcessName, traffic.Bytes, isOutbound,
            connection.ProcessPath, connection.IdentifiedAt, FlowTracker.IdentifiedAtTickMs(connection), traffic.Scope,
            traffic.Repeated);
        if (traffic.IsInternet)
            _trafficMonitor.RecordInternetBytes(traffic.WireBytes, traffic.Bytes, isOutbound);
    }

    /// <summary>An Ethernet frame's header, and the most TCP data one frame carries.</summary>
    private const int FrameHeader = 14;
    private const int FrameData = 1460;

    /// <summary>
    /// What a packet takes on the line besides its data: its IP and TCP or UDP headers and the
    /// frame's. One bigger than a frame is several the network card splits or has joined, each with
    /// its own headers.
    /// </summary>
    internal static int HeaderBytes(int packetLength, int payloadLength) =>
        (packetLength - payloadLength + FrameHeader) * Math.Max((payloadLength + FrameData - 1) / FrameData, 1);

    /// <summary>
    /// The rule a connection's packets fall under, how far rules may touch its process, and the name
    /// its far end was looked up by.
    /// </summary>
    private (BandwidthRule? Rule, ProcessProtection Protection, string? ResolvedDomain) AttributionOf(
        ConnectionInfo connection, IPAddress remote, int remotePort, string protocol, bool loopback, TunnelAdapters.Side side)
    {
        var resolvedDomains = _flowTracker is FlowTracker tracker
            ? tracker.NamesOf(connection, _dnsCache, remote)
            : _dnsCache.LookupDomains(remote);
        var resolvedDomain = resolvedDomains is { Count: > 0 } ? resolvedDomains[0] : null;
        var countryCode = _countryLookup is not null && (_ruleEngine as RuleEngine)?.HasCountryRules != false
            ? _countryLookup(remote)
            : null;
        var tokenCheck = ProtectedProcesses.MayBeProtected(connection.ProcessName)
            ? ProcessToken.CheckCached(connection.ProcessId)
            : TokenCheck.NotChecked;
        var (rule, protection) = Attribute(_ruleEngine, _serviceHosts, connection.ProcessId, connection.ProcessName,
            connection.ProcessPath, remote, remotePort, protocol, resolvedDomain, countryCode, tokenCheck,
            resolvedDomains, loopback, pastALink: side == TunnelAdapters.Side.PastALink, _families?.HeadOf(connection.ProcessId));
        return (rule, protection, resolvedDomain);
    }

    /// <summary>
    /// Whether a packet of the kernel's, or of a svchost running one of the services behind
    /// Windows' own VPNs, goes to or comes from the server of a VPN Windows dialed: that VPN's
    /// encrypted side. Its PPP link counts what it carries, so this side mustn't count as well.
    /// Grouped with BITS or another ordinary service, as Windows does under 3.5 GB of RAM, the
    /// svchost's other traffic still counts.
    /// </summary>
    private bool CarriesAWindowsVpn(uint processId, IPAddress remote) =>
        _tunnelAdapters.IsWindowsVpnServer(remote)
        && (processId == SocketOwners.SystemProcessId || WindowsVpnServers.HostedIn(_serviceHosts.ServicesIn(processId)));

    /// <summary>
    /// Whether a packet of the kernel's, or of a svchost running IP Helper, carries one of
    /// Windows' IPv6 transition tunnels: it goes to or comes from the Teredo or IP-HTTPS server,
    /// or it's UDP on the Teredo client's local port, which Teredo's data to relays and peers at
    /// any address goes through. What crosses the tunnel counts on its own interface, so this
    /// side mustn't count as well. Grouped with other services, the svchost's other traffic still
    /// counts: nothing else in it can have the Teredo client's port.
    /// </summary>
    private bool CarriesATransitionTunnel(uint processId, TransportProtocol protocol, int localPort, IPAddress remote) =>
        (_tunnelAdapters.IsTransitionServer(remote)
            || (protocol == TransportProtocol.Udp && _tunnelAdapters.IsTeredoPort(localPort)))
        && (processId == SocketOwners.SystemProcessId || TransitionServers.HostedIn(_serviceHosts.ServicesIn(processId)));

    /// <summary>
    /// Carries out what <see cref="Charge"/> decided: true when the packet goes in this batch,
    /// false when it was dropped or staged to leave later. <paramref name="holdsItsPlace"/> says it
    /// carries data or closes its connection, so it mustn't pass what that connection has waiting.
    /// </summary>
    private static bool Apply(PacketFate fate, in PacketLine line, Memory<byte> packet, in WinDivertAddress addr,
        TimeSpan delay, PacketScheduler scheduler, bool holdsItsPlace, PacketTraffic traffic)
    {
        if (fate == PacketFate.Drop)
        {
            scheduler.RecordDrop();
            return false;
        }
        if (fate == PacketFate.Delay)
        {
            // Held until this batch's own packets are out; see HandleBatch.
            scheduler.Stage(line, packet.Span, addr, delay, traffic);
            return false;
        }
        return !holdsItsPlace || !scheduler.StageBehindItsOwn(line, packet.Span, addr, traffic);
    }

    /// <summary>
    /// A number for a packet's connection and direction, never 0. Two connections can get the same
    /// one, and then they share a turn.
    /// </summary>
    private static int FlowIdOf(in FlowKey packetKey) => packetKey.GetHashCode() is not 0 and var id ? id : 1;

    /// <summary>
    /// Where a packet waits. Processes that share a limit share its line, so their connections take
    /// turns. A connection-filtered rule has a line of its own, which every process it matches
    /// shares unless the packet also waits for something that isn't the rule's: the process's
    /// used-up quota, or its app's part of the whole-PC limit.
    /// </summary>
    internal static PacketLine LineOf(IRateLimiter limiter, uint processId, BandwidthRule? matchingRule, bool isOutbound,
        int flow)
    {
        if (matchingRule is not { HasConnectionFilters: true })
            return new PacketLine(limiter.ShareOf(processId), Guid.Empty, isOutbound, flow);
        bool ruleOnly = CapsDirection(matchingRule, isOutbound)
            && !limiter.HasQuotaThrottle(processId)
            && (isOutbound ? limiter.PcLimit?.UploadBytesPerSecond : limiter.PcLimit?.DownloadBytesPerSecond) is not > 0;
        return new PacketLine(ruleOnly ? 0 : limiter.ShareOf(processId), matchingRule.Id, isOutbound, flow);
    }

    private static PacketLine UnownedLine(bool isOutbound, int flow) =>
        new(UnownedTrafficId, Guid.Empty, isOutbound, flow);

    /// <summary>
    /// Whether a hello's name gives way to what a lookup named. An encrypted hello may carry only its
    /// provider's name, which no lookup for the site gave, so the lookup's names stay. Chrome, Edge and
    /// Firefox put a dummy ECH extension in every ordinary hello, whose name is the real one and so one
    /// the lookup gave: that name counts. With no lookup the hello's name is still the best there is,
    /// and so it is when the last lookup was another program's: a browser with secure DNS on looks
    /// its names up privately, and another program's lookup of the address was for another site.
    /// </summary>
    private bool KeepsLookupNames(bool encrypted, string asked, uint processId, IPAddress remote)
    {
        if (!encrypted || _dnsCache.LookupDomains(remote, out uint lookedUpBy) is not { } looked
            || (lookedUpBy != 0 && lookedUpBy != processId))
            return false;
        foreach (var name in looked)
        {
            if (string.Equals(name, asked, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>Whether a rule limits speed in this direction.</summary>
    private static bool CapsDirection(BandwidthRule rule, bool isOutbound) =>
        rule.Action == RuleAction.Limit
        && (isOutbound
            ? rule.Direction is RuleDirection.Both or RuleDirection.Upload && rule.UploadBytesPerSecond > 0
            : rule.Direction is RuleDirection.Both or RuleDirection.Download && rule.DownloadBytesPerSecond > 0);

    /// <summary>
    /// One packet the PC routes for someone else. No process owns it and no app limit applies,
    /// but it counts toward the whole-PC limit in the direction its far end gives it: from outside
    /// the local network it's a download, and on its way out of it an upload. The forward layer
    /// marks no direction.
    /// </summary>
    internal bool ProcessForwardPacket(Memory<byte> packet, WinDivertAddress addr)
    {
        var parsed = ParsePacket(packet);
        if (parsed is null)
            return ChargeUnparsed(_forwardScheduler, packet, addr, forwarded: true);

        var (flowKey, payloadLength, _, closesFlow) = parsed.Value;
        // A packet's key runs from its source to its destination.
        bool upload = IsRoutedUpload(flowKey.LocalAddress, flowKey.RemoteAddress);
        var endpoints = PacketEndpoints.From(flowKey, upload);
        var line = UnownedLine(upload, FlowIdOf(flowKey));
        var fate = ChargeUnowned(_rateLimiter, _forwardScheduler, endpoints.RemotePort, payloadLength, closesFlow,
            upload, endpoints.RemoteAddress, loopback: false, _tunnelAdapters.SideOf(addr.Network.IfIdx), out var delay,
            tunnelOnLookupPort: _lookupPortTunnels.Saw(flowKey.Protocol, endpoints, payloadLength), flow: line.Flow,
            headerBytes: HeaderBytes(packet.Length, payloadLength));
        return Apply(fate, line, packet, addr, delay, _forwardScheduler, payloadLength > 0 || closesFlow,
            new PacketTraffic(payloadLength));
    }

    private static bool IsRoutedUpload(IPAddress source, IPAddress destination) =>
        PcLimitScope.IsLocalNetwork(source) && !PcLimitScope.IsLocalNetwork(destination);

    private const int Icmp = 1;
    private const int IcmpV6 = 58;

    /// <summary>
    /// Charges a packet the parser can't read (a fragment whose first one wasn't seen, or a
    /// protocol other than TCP and UDP) by its size, as one no process owns. ICMP never waits: it carries the
    /// path MTU and unreachable messages connections depend on. On the network layer a VPN's
    /// encrypted side doesn't count either, since what crosses its tunnel counts there. Routed,
    /// it's all there is of a VPN inside a VM.
    /// </summary>
    private bool ChargeUnparsed(PacketScheduler scheduler, Memory<byte> packet, in WinDivertAddress addr, bool forwarded)
    {
        if (!TryReadIpHeader(packet.Span, out var source, out var destination, out int protocol, out int payloadLength)
            || protocol is Icmp or IcmpV6
            || (!forwarded && TunnelAdapters.IsCarrier(protocol)))
            return true;

        bool isOutbound = forwarded ? IsRoutedUpload(source, destination) : addr.Outbound;
        var fate = ChargeUnowned(_rateLimiter, scheduler, remotePort: 0, payloadLength, closesFlow: false, isOutbound,
            isOutbound ? destination : source, addr.Loopback, _tunnelAdapters.SideOf(addr.Network.IfIdx), out var delay,
            headerBytes: HeaderBytes(packet.Length, payloadLength));
        return Apply(fate, UnownedLine(isOutbound, flow: 0), packet, addr, delay, scheduler, holdsItsPlace: true,
            new PacketTraffic(payloadLength));
    }

    /// <summary>
    /// Where an IP packet is from and to, the protocol it carries past IPv6's extension headers,
    /// and how many bytes follow its fixed header. False for anything but IPv4 or IPv6.
    /// </summary>
    internal static bool TryReadIpHeader(ReadOnlySpan<byte> packet, out IPAddress source, out IPAddress destination,
        out int protocol, out int payloadLength)
    {
        source = destination = IPAddress.None;
        payloadLength = 0;
        if (!TunnelAdapters.TryReadCarried(packet, out protocol, out _))
            return false;
        if (packet[0] >> 4 == 4)
        {
            int headerLength = (packet[0] & 0x0F) * 4;
            int totalLength = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(packet[2..]), packet.Length);
            if (headerLength < 20 || totalLength < headerLength)
                return false;
            source = new IPAddress(packet.Slice(12, 4));
            destination = new IPAddress(packet.Slice(16, 4));
            payloadLength = totalLength - headerLength;
            return true;
        }
        source = new IPAddress(packet.Slice(8, 16));
        destination = new IPAddress(packet.Slice(24, 16));
        payloadLength = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(packet[4..]), packet.Length - 40);
        return true;
    }

    /// <summary>
    /// Charges a packet no process owns: what the PC routes or translates for WSL, a VM or another
    /// device, and what the parser can't read. It counts toward the whole-PC limit as the kernel's
    /// own traffic does (lookups, address renewals and time checks stay free) and never toward an
    /// app limit. It counts only when its far end is outside the local network, even with the
    /// local network included: a VM's packets also cross between the PC and the VM, and chatter
    /// on the local network that no program takes shouldn't use the limit up. The two flags,
    /// <paramref name="flow"/> and <paramref name="headerBytes"/> are as for <see cref="Charge"/>.
    /// </summary>
    internal static PacketFate ChargeUnowned(IRateLimiter limiter, PacketScheduler scheduler, int remotePort,
        int payloadLength, bool closesFlow, bool isOutbound, IPAddress remote, bool loopback, TunnelAdapters.Side side,
        out TimeSpan delay, bool carriesAWindowsVpn = false, bool tunnelOnLookupPort = false, int flow = 0,
        int headerBytes = 0)
    {
        bool pastALink = side == TunnelAdapters.Side.PastALink;
        bool pcLimitCounts = side != TunnelAdapters.Side.CountedOnItsCarrier && !carriesAWindowsVpn
            && (pastALink || !PcLimitScope.IsLocalNetwork(remote))
            && PcLimitScope.Applies(limiter.PcLimit, isOutbound, remote, loopback, pastALink);
        var limits = LimitsFor(ProcessProtection.Windows, TransportProtocol.Other, remotePort, payloadLength, closesFlow,
            pcLimitCounts, hasAppLimit: false, kernel: true, tunnelOnLookupPort);
        return Reserve(limiter, scheduler, UnownedTrafficId, limits, payloadLength, headerBytes,
            UnownedLine(isOutbound, flow), out delay);
    }

    /// <summary>
    /// The byte length of the next IPv4/IPv6 packet inside a concatenated WinDivert batch buffer,
    /// read from its IP header the way the driver splits a batch, or -1 if it can't be split there.
    /// </summary>
    internal static int SlicePacketLength(ReadOnlySpan<byte> remaining)
    {
        if (remaining.IsEmpty)
            return 0;

        int version = remaining[0] >> 4;
        if (version == 4 && remaining.Length >= 20)
        {
            int totalLen = BinaryPrimitives.ReadUInt16BigEndian(remaining.Slice(2, 2));
            return totalLen >= 20 && totalLen <= remaining.Length ? totalLen : -1;
        }
        if (version == 6 && remaining.Length >= 40)
        {
            int totalLen = 40 + BinaryPrimitives.ReadUInt16BigEndian(remaining.Slice(4, 2));
            return totalLen >= 40 && totalLen <= remaining.Length ? totalLen : -1;
        }
        return -1;
    }

    /// <summary>
    /// Which limits a packet waits for: the whole-PC limit, its app's own, both or neither.
    /// <paramref name="UsesWholePc"/> is one that waits for neither and still counts toward the
    /// whole-PC limit.
    /// </summary>
    internal readonly record struct PacketLimits(bool WholePc, bool App, bool UsesWholePc = false)
    {
        public bool Any => WholePc || App;
    }

    /// <summary>
    /// Which limits a packet waits for. <paramref name="pcLimitCounts"/> says the whole-PC limit
    /// covers its direction and remote end, <paramref name="hasAppLimit"/> that its app has a
    /// limit of its own. <paramref name="kernel"/> says the kernel (System) sent it or gets it,
    /// and <paramref name="tunnelOnLookupPort"/> that its flow has sent more than a lookup on a
    /// DNS or NTP port (see <see cref="LookupPortTunnels"/>).
    /// </summary>
    internal static PacketLimits LimitsFor(ProcessProtection protection, TransportProtocol protocol, int remotePort,
        int payloadLength, bool closesFlow, bool pcLimitCounts, bool hasAppLimit, bool kernel = false,
        bool tunnelOnLookupPort = false)
    {
        // Windows' own processes carry Windows Update, BITS, Delivery Optimization and SMB file
        // copies when they share a process with networking services, so that counts toward the
        // whole-PC limit. So do VPN tunnels the kernel sends (WireGuard over UDP, OpenVPN's DCO
        // over UDP or TCP), which go out as System's: the tunnel's own side doesn't count. DNS,
        // DHCP and NTP don't count, DNS that falls back to TCP for a big answer included. Those
        // come from svchost, but the flow layer pins plenty of short-lived flows on System when
        // the socket tables miss them, and DNS opens a socket per lookup. So System keeps the
        // pass on those ports for packets a lookup's size, and its full packets there count:
        // a VPN server on port 53 or 123 gets past firewalls that only let lookups out. Once one
        // has, the rest of its flow counts too, the small packets carrying its keepalives and
        // the ACKs inside it included. A big DNS answer
        // over TCP that lands on System counts too, which costs it a short wait at most.
        // A svchost running only networking services (DNS over HTTPS included, and IKEEXT,
        // which carries Windows' own IKEv2 VPN) counts for nothing, and no app limit applies to
        // any of them.
        bool counts = protection switch
        {
            ProcessProtection.None => true,
            ProcessProtection.Windows => remotePort is not (DnsPort or 67 or 68 or 123 or 546 or 547)
                || (kernel && (payloadLength > LookupPayloadMax || tunnelOnLookupPort)),
            _ => false
        };
        // A pure ACK or SYN carries no data, so it never waits behind the debt data ran up.
        // Holding an upload's ACKs behind a download cap's queue slowed the upload too. It's still
        // charged, so the data after it leaves it room. FIN and RST wait, or they'd get there
        // before the data queued ahead of them.
        if (payloadLength == 0 && !closesFlow)
            return new PacketLimits(WholePc: false, App: false, UsesWholePc: pcLimitCounts && counts);
        return new PacketLimits(
            WholePc: pcLimitCounts && counts,
            App: hasAppLimit && protection == ProcessProtection.None);
    }

    private const int DnsPort = 53;

    /// <summary>
    /// The biggest DNS answer sent over UDP without fragmenting, the size resolvers have kept to
    /// since DNS Flag Day 2020. NTP and DHCP are smaller.
    /// </summary>
    internal const int LookupPayloadMax = 1232;

    private static string ProtocolName(TransportProtocol protocol) => protocol switch
    {
        TransportProtocol.Tcp => "Tcp",
        TransportProtocol.Udp => "Udp",
        _ => "Other"
    };

    /// <summary>
    /// The rule a packet falls under and how far rules may touch its process. Both go by the
    /// services the last read found in it, so a rule on DoSvc reaches a svchost running only
    /// DoSvc, and a svchost that also runs DNS or DHCP stays out of reach.
    /// </summary>
    internal static (BandwidthRule? Rule, ProcessProtection Protection) Attribute(IRuleEngine ruleEngine,
        IServiceHosts serviceHosts, uint processId, string processName, string? processPath,
        IPAddress remoteAddress, int remotePort, string protocol, string? resolvedDomain, string? countryCode = null,
        TokenCheck tokenCheck = TokenCheck.NotChecked, IReadOnlyList<string>? resolvedDomains = null,
        bool loopback = false, bool pastALink = false, FamilyHead? head = null)
    {
        // From the last read of the service list. Reading it here would stall every packet.
        var services = serviceHosts.ServicesIn(processId);
        var rule = ruleEngine is RuleEngine concrete
            ? concrete.FindMatchingRuleReadOnly(processName, processPath, remoteAddress, remotePort, protocol,
                countryCode: countryCode, resolvedDomain: resolvedDomain, services: services,
                resolvedDomains: resolvedDomains, loopback: loopback, pastALink: pastALink, head: head)
            : ruleEngine.FindMatchingRule(processName, processPath, remoteAddress, remotePort, protocol,
                countryCode: countryCode, resolvedDomain: resolvedDomain, services: services);
        return (rule, ProtectedProcesses.Of(processName, services, processPath, tokenCheck));
    }

    /// <summary>
    /// Whether a packet is dropped: a Block rule or a used-up quota that blocks, on a process
    /// rules may touch. Dropping what a protected process sends could take the PC offline.
    /// </summary>
    internal static bool Drops(ProcessProtection protection, BandwidthRule? matchingRule, bool quotaBlocked) =>
        protection == ProcessProtection.None && (matchingRule?.Action == RuleAction.Block || quotaBlocked);

    /// <summary>What happens to a packet once it's charged to its limits.</summary>
    internal enum PacketFate { Send, Delay, Drop }

    /// <summary>
    /// Charges a packet to the limits it waits for: it goes now, waits <paramref name="delay"/>,
    /// or is dropped. Every packet is charged, the delayed ones too, so a burst queues behind its
    /// own debt and leaves at the limit. A packet with nowhere to wait is dropped. One that may go
    /// now still waits its turn when its connection has packets queued, so it can't overtake
    /// them: a bucket can have room again before the packets charged ahead of it have left.
    /// <paramref name="loopback"/> is WinDivert saying the packet never leaves the PC.
    /// <paramref name="side"/> says what crossing its interface means for the whole-PC limit: a
    /// VPN tunnel whose encrypted side the limit counts on the real adapter isn't counted here
    /// as well, and past a dial-up link a private address isn't the local network.
    /// <paramref name="carriesAWindowsVpn"/> says the packet is the encrypted side of a VPN
    /// Windows dialed, whose PPP link counts it inside, or what carries Teredo or IP-HTTPS, whose
    /// interfaces count it, so the whole-PC limit leaves it alone.
    /// <paramref name="tunnelOnLookupPort"/> says the kernel's flow on a DNS or NTP port has sent
    /// more than lookups, so its small packets count as well.
    /// <paramref name="waitsIn"/> is the line it would wait in (<see cref="LineOf"/>); without one,
    /// its connection isn't known. <paramref name="headerBytes"/> (<see cref="HeaderBytes"/>) count
    /// toward the whole-PC limit, which is about the line, and not toward an app's, which is about
    /// what the app moves.
    /// </summary>
    internal static PacketFate Charge(IRateLimiter limiter, PacketScheduler scheduler, uint processId,
        ProcessProtection protection, TransportProtocol protocol, int remotePort, int payloadLength, bool closesFlow,
        bool isOutbound, IPAddress remote, bool loopback, TunnelAdapters.Side side, out TimeSpan delay,
        bool carriesAWindowsVpn = false, bool tunnelOnLookupPort = false, BandwidthRule? matchingRule = null,
        PacketLine? waitsIn = null, int headerBytes = 0)
    {
        // A rule with a connection filter leaves out only what it matches, one on the whole app all of it.
        bool leftOut = protection == ProcessProtection.None
            && (matchingRule is { SkipPcLimit: true } || limiter.SkipsPcLimit(processId));
        bool pcLimitCounts = !leftOut && side != TunnelAdapters.Side.CountedOnItsCarrier && !carriesAWindowsVpn
            && PcLimitScope.Applies(limiter.PcLimit, isOutbound, remote, loopback,
                pastALink: side == TunnelAdapters.Side.PastALink);
        Guid? ruleLimitId = null;
        bool hasAppLimit;
        if (matchingRule is { HasConnectionFilters: true })
        {
            if (matchingRule.Action == RuleAction.Limit)
            {
                if (CapsDirection(matchingRule, isOutbound))
                {
                    bool hasRuleLimit = limiter.HasRuleRateLimit(matchingRule.Id, isOutbound);
                    // If a scheduled rule activated between reconciles, materialize its bucket immediately.
                    if (!hasRuleLimit)
                    {
                        limiter.SetRuleLimit(matchingRule.Id,
                            CapsDirection(matchingRule, isOutbound: false) ? matchingRule.DownloadBytesPerSecond : 0,
                            CapsDirection(matchingRule, isOutbound: true) ? matchingRule.UploadBytesPerSecond : 0);
                        hasRuleLimit = limiter.HasRuleRateLimit(matchingRule.Id, isOutbound);
                    }
                    ruleLimitId = matchingRule.Id;
                    hasAppLimit = hasRuleLimit || limiter.HasQuotaThrottle(processId);
                }
                else
                {
                    // This direction isn't capped by the rule; don't touch any stale per-rule bucket.
                    bool quotaThrottled = limiter.HasQuotaThrottle(processId);
                    ruleLimitId = quotaThrottled ? Guid.Empty : null;
                    hasAppLimit = quotaThrottled;
                }
            }
            else
            {
                // A higher-priority connection-filtered Allow rule exempts this connection from
                // a lower-priority process-wide rule limit, while keeping any active quota throttle
                // and whole-PC limit in force.
                bool quotaThrottled = limiter.HasQuotaThrottle(processId);
                ruleLimitId = quotaThrottled ? Guid.Empty : null;
                hasAppLimit = quotaThrottled;
            }
        }
        else
        {
            hasAppLimit = limiter.HasRateLimit(processId);
        }
        var limits = LimitsFor(protection, protocol, remotePort, payloadLength, closesFlow, pcLimitCounts,
            hasAppLimit, kernel: processId == SocketOwners.SystemProcessId, tunnelOnLookupPort);
        return Reserve(limiter, scheduler, processId, limits, payloadLength, headerBytes,
            waitsIn ?? LineOf(limiter, processId, matchingRule, isOutbound, flow: 0), out delay, ruleLimitId);
    }

    /// <summary>Reserves a packet's place under the limits it waits for; see <see cref="Charge"/>.</summary>
    private static PacketFate Reserve(IRateLimiter limiter, PacketScheduler scheduler, uint processId,
        PacketLimits limits, int payloadLength, int headerBytes, in PacketLine line, out TimeSpan delay,
        Guid? ruleLimitId = null)
    {
        delay = TimeSpan.Zero;
        if (!limits.Any)
        {
            if (limits.UsesWholePc)
                limiter.ChargeWholePc(headerBytes, line.IsOutbound);
            return PacketFate.Send;
        }
        var longestWait = scheduler.LongestWait(line);
        if (longestWait <= TimeSpan.Zero)
            return PacketFate.Drop;
        if (scheduler.TakeDropped(line, payloadLength))
        {
            delay = PacketScheduler.InADroppedPlace;
            return PacketFate.Delay;
        }
        bool isOutbound = line.IsOutbound;
        bool reserved;
        if (limits.App)
        {
            reserved = ruleLimitId is { } ruleId
                ? limiter.TryReserveRule(ruleId, processId, payloadLength, isOutbound, limits.WholePc,
                    longestWait, out delay, headerBytes)
                : limiter.TryReserve(processId, payloadLength, isOutbound, limits.WholePc,
                    longestWait, out delay, headerBytes);
        }
        else
        {
            reserved = limiter.TryReserveWholePc(processId, payloadLength + headerBytes, isOutbound, longestWait, out delay);
        }
        if (!reserved)
            return PacketFate.Drop;
        return delay > TimeSpan.Zero || scheduler.HasQueued(line) ? PacketFate.Delay : PacketFate.Send;
    }

    /// <summary>
    /// A packet key is (source, destination). Outbound packets leave from the local end and
    /// inbound packets arrive from the remote end, so the sides swap with direction.
    /// </summary>
    internal readonly record struct PacketEndpoints(IPAddress LocalAddress, int LocalPort, IPAddress RemoteAddress, int RemotePort)
    {
        public static PacketEndpoints From(in FlowKey packetKey, bool isOutbound) => isOutbound
            ? new(packetKey.LocalAddress, packetKey.LocalPort, packetKey.RemoteAddress, packetKey.RemotePort)
            : new(packetKey.RemoteAddress, packetKey.RemotePort, packetKey.LocalAddress, packetKey.LocalPort);
    }

    /// <summary>
    /// Learns names from DNS over UDP. A lookup this PC sends to port 53 is remembered, and an
    /// answer from port 53 is cached only when it answers one of them, so a forged answer can't
    /// tie an address to any name it likes. Returns true when the packet was an answer that
    /// yielded at least one record.
    /// </summary>
    internal static bool TryCacheDnsResponse(DnsDomainCache cache, in FlowKey packetKey, bool isOutbound, ReadOnlySpan<byte> payload)
    {
        if (packetKey.Protocol != TransportProtocol.Udp || payload.Length <= 12)
            return false;
        var ends = PacketEndpoints.From(packetKey, isOutbound);
        if (ends.RemotePort != 53)
            return false;

        try
        {
            if (isOutbound)
            {
                cache.RecordQuery(ends.LocalAddress, ends.LocalPort, ends.RemoteAddress, payload);
                return false;
            }
            return cache.RecordAnswer(ends.LocalAddress, ends.LocalPort, ends.RemoteAddress, payload);
        }
        catch (Exception ex)
        {
            // A malformed response must never disrupt packet flow.
            Trace.TraceWarning($"DNS response parse failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The packet's flow, its payload, and whether it's a TCP FIN or RST, which has to keep its
    /// place behind the data sent before it. Null for anything but TCP or UDP over IP.
    /// Parsed in managed code to avoid per-packet native P/Invoke and buffer pinning overhead.
    /// </summary>
    internal static (FlowKey flowKey, int payloadLength, Memory<byte> payloadData, bool closesFlow)? ParsePacket(Memory<byte> packet)
    {
        var span = packet.Span;
        if (span.IsEmpty)
            return null;

        IPAddress srcAddr, dstAddr;
        byte proto;
        int transportOffset;
        int ipEnd;

        int version = span[0] >> 4;
        if (version == 4)
        {
            if (span.Length < 20)
                return null;
            int ihl = (span[0] & 0x0F) * 4;
            if (ihl < 20 || ihl > span.Length)
                return null;
            // Non-first IPv4 fragments carry no transport header.
            if ((BinaryPrimitives.ReadUInt16BigEndian(span.Slice(6, 2)) & 0x1FFF) != 0)
                return null;
            int totalLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            ipEnd = totalLen >= ihl && totalLen <= span.Length ? totalLen : span.Length;
            proto = span[9];
            srcAddr = new IPAddress(span.Slice(12, 4));
            dstAddr = new IPAddress(span.Slice(16, 4));
            transportOffset = ihl;
        }
        else if (version == 6)
        {
            if (span.Length < 40)
                return null;
            int payloadLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            ipEnd = 40 + payloadLen <= span.Length ? 40 + payloadLen : span.Length;
            srcAddr = new IPAddress(span.Slice(8, 16));
            dstAddr = new IPAddress(span.Slice(24, 16));

            proto = span[6];
            transportOffset = 40;
            for (int ext = 0; ext < 8; ext++)
            {
                if (proto is 0 or 43 or 60) // Hop-by-Hop, Routing, Destination Options
                {
                    if (transportOffset + 2 > ipEnd)
                        return null;
                    int extLen = (span[transportOffset + 1] + 1) * 8;
                    if (transportOffset + extLen > ipEnd)
                        return null;
                    proto = span[transportOffset];
                    transportOffset += extLen;
                }
                else if (proto == 44) // Fragment
                {
                    if (transportOffset + 8 > ipEnd)
                        return null;
                    if ((BinaryPrimitives.ReadUInt16BigEndian(span.Slice(transportOffset + 2, 2)) >> 3) != 0)
                        return null;
                    proto = span[transportOffset];
                    transportOffset += 8;
                }
                else if (proto == 51) // AH
                {
                    if (transportOffset + 2 > ipEnd)
                        return null;
                    int extLen = (span[transportOffset + 1] + 2) * 4;
                    if (transportOffset + extLen > ipEnd)
                        return null;
                    proto = span[transportOffset];
                    transportOffset += extLen;
                }
                else
                {
                    break;
                }
            }
        }
        else
        {
            return null;
        }

        int transportLen = ipEnd - transportOffset;
        if (proto == 6) // TCP
        {
            if (transportLen < 20)
                return null;
            ushort srcPort = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(transportOffset, 2));
            ushort dstPort = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(transportOffset + 2, 2));
            int dataOffset = (span[transportOffset + 12] >> 4) * 4;
            if (dataOffset < 20 || dataOffset > transportLen)
                return null;
            // The flags are the TCP header's 14th byte: FIN is 0x01, RST 0x04.
            bool closesFlow = (span[transportOffset + 13] & 0x05) != 0;
            int payloadLength = transportLen - dataOffset;
            var payloadData = packet.Slice(transportOffset + dataOffset, payloadLength);
            return (new FlowKey(TransportProtocol.Tcp, srcAddr, srcPort, dstAddr, dstPort), payloadLength, payloadData, closesFlow);
        }

        if (proto == 17) // UDP
        {
            if (transportLen < 8)
                return null;
            ushort srcPort = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(transportOffset, 2));
            ushort dstPort = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(transportOffset + 2, 2));
            int udpLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(transportOffset + 4, 2));
            int payloadLength = udpLen >= 8 && udpLen <= transportLen ? udpLen - 8 : transportLen - 8;
            var payloadData = packet.Slice(transportOffset + 8, payloadLength);
            return (new FlowKey(TransportProtocol.Udp, srcAddr, srcPort, dstAddr, dstPort), payloadLength, payloadData, false);
        }

        return null;
    }

    private static string ResolveProcessName(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch
        {
            return $"PID-{processId}";
        }
    }

    internal static bool ShouldLogBlockedEvent(
        Dictionary<(uint Pid, IPAddress RemoteAddr, int RemotePort, TransportProtocol Protocol), long> recent,
        uint processId,
        IPAddress remoteAddr,
        int remotePort,
        TransportProtocol protocol,
        long nowMs)
    {
        var key = (processId, remoteAddr, remotePort, protocol);
        if (recent.TryGetValue(key, out long lastMs) && nowMs - lastMs < BlockedLogCooldownMs)
            return false;
        if (recent.Count >= MaxRecentBlockedLogs)
            recent.Clear();
        recent[key] = nowMs;
        return true;
    }

    public void Dispose()
    {
        _flowTracker.ForgettingProcess -= OnForgettingProcess;
        // Use ConfigureAwait(false) throughout StopAsync to avoid deadlock
        // when Dispose is called from a synchronization context
        var task = StopAsync();
        if (!task.IsCompleted)
            task.ConfigureAwait(false).GetAwaiter().GetResult();
        _cts?.Dispose();
        _etwDns.Dispose();
        _firstPacketsWake.Dispose();
        _scheduler.Dispose();
        _forwardScheduler.Dispose();
    }
}
