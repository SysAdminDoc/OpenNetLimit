using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Which network interfaces are VPN tunnels. With a VPN up, an app's packets cross WinDivert
/// twice: on the tunnel as the app sent them, and again encrypted on the real adapter. The
/// whole-PC limit counts only the encrypted side, so the same bytes don't count twice.
/// The list is read off the packet thread, again a minute after the last read, or two seconds
/// after a packet names an interface it doesn't have yet (a VPN that just connected).
/// A VPN whose encrypted side can't be counted (ESP, GRE, IP in IP) has its tunnel side counted
/// instead: the tunnel whose address the carried packets come from, or the one that has the
/// server as its gateway or a route of its own, or when neither shows, every tunnel without a
/// carrier of its own. A Windows VPN's encrypted side leaves every tunnel as it is, since its PPP
/// link counts inside. Its server comes from RAS with the list, as do the Teredo and IP-HTTPS
/// servers and the Teredo client's port, whose tunnels count on their own interfaces. One whose server is on the local network
/// counts as local traffic, like the Tailscale and ZeroTier peers that talk to each other
/// directly over it.
/// </summary>
internal sealed class TunnelAdapters
{
    /// <summary>
    /// One network interface: its index, its IANA interface type, its description, and the
    /// addresses it has and its routes go through or to in the family it was read for.
    /// </summary>
    internal readonly record struct Adapter(uint Index, int Type, string Description,
        IReadOnlyList<IPAddress>? Addresses = null, IReadOnlyList<IPAddress>? Hops = null);

    /// <summary>How the whole-PC limit takes a packet on an interface.</summary>
    internal enum Side
    {
        /// <summary>An ordinary adapter. The local network counts only when the limit includes it.</summary>
        Ordinary,

        /// <summary>A VPN tunnel whose encrypted side the limit counts on the real adapter, so this side doesn't.</summary>
        CountedOnItsCarrier,

        /// <summary>
        /// A tunnel counted on its own side. Every tunnel without a carrier of its own is, while an
        /// encrypted side the limit can't count and whose tunnel doesn't show (ESP) has crossed a
        /// real adapter in the last 10 seconds. The local network counts only when the limit
        /// includes it, as on an ordinary adapter.
        /// </summary>
        CountsHere,

        /// <summary>
        /// A dial-up link, Windows' own VPNs included, or a tunnel whose own carrier, one the limit
        /// can't count, has crossed in the last 10 seconds. It counts here, and a private address
        /// at the far end is out past it (a company network behind the VPN), so it isn't taken for
        /// the local network.
        /// </summary>
        PastALink
    }

    /// <summary>
    /// One read: the interfaces, which are tunnels and which dial-up links, which interface each
    /// address is on, which tunnel goes through or to each address its routes name, the servers
    /// of Windows' own VPN connections and of Teredo and IP-HTTPS, and the Teredo client's port.
    /// </summary>
    private sealed record Snapshot(FrozenSet<uint> Known, FrozenSet<uint> Tunnels, FrozenSet<uint> Links,
        FrozenDictionary<IPAddress, uint> Owners, FrozenDictionary<IPAddress, uint> TunnelHops,
        FrozenSet<IPAddress> VpnServers, FrozenSet<IPAddress> TeredoServers, FrozenSet<IPAddress> IpHttpsServers,
        ushort? TeredoPort, long ReadAtMs);

    /// <summary>
    /// An encrypted side the limit can't count, by the server it goes to. <see cref="Tunnel"/> is
    /// the tunnel it carries when what it carries shows that. One that <see cref="Marks"/> no
    /// tunnel is a Windows VPN's, whose PPP link counts inside, or an IPv6 transition interface's.
    /// </summary>
    private sealed class Carrier(byte[] server, uint? tunnel, bool marks, Snapshot weighedOn, long seenAtMs)
    {
        public byte[] Server { get; } = server;
        public uint? Tunnel { get; } = tunnel;
        public bool Marks { get; } = marks;

        /// <summary>The read it was weighed against. A later one can name its server or its tunnel.</summary>
        public Snapshot WeighedOn { get; } = weighedOn;

        public long SeenAtMs = seenAtMs;
    }

    private const long RefreshEveryMs = 60_000;
    private const long UnknownWaitMs = 2_000;
    private const long UncountedCarrierCountsForMs = 10_000;
    private const long CarrierForgottenAfterMs = 60_000;
    private const int MaxCarriers = 32;

    // IANA interface types (ifType). PPP (23) is left out on purpose: PPPoE is a PPP link, and
    // on a PC that dials its own DSL it's the only way out. Windows' own VPNs (IKEv2, L2TP,
    // SSTP, PPTP) are PPP links too, which count, while their encrypted side comes from
    // networking services or is ESP or GRE, which don't.
    private const int PropVirtual = 53;
    private const int Tunnel = 131;
    private const int Ppp = 23;

    /// <summary>
    /// What VPN adapters that pose as Ethernet (TAP, AnyConnect, GlobalProtect and the like)
    /// have in their description. Wintun and WireGuard adapters say so in their type too.
    /// </summary>
    private static readonly string[] VpnMarkers =
    [
        "TAP-", "VPN", "Tunnel", "WireGuard", "Wintun", "AnyConnect", "Cisco Secure Client", "PANGP", "ZeroTier",
        "Hamachi", "Fortinet", "Juniper", "Pulse Secure", "Ivanti", "SonicWall", "Zscaler", "NordLynx", "ExpressVPN"
    ];

    /// <summary>
    /// Windows' IPv6 transition tunnels. They're tunnels by type, but nothing counts what carries
    /// them: Teredo and IP-HTTPS come from the IP Helper service, which is networking, and 6to4
    /// and ISATAP are IPv6 in IP. What crosses them counts there.
    /// </summary>
    private static readonly string[] TransitionMarkers = ["Teredo", "6to4", "ISATAP", "IP-HTTPS"];

    // What only a tunnel's encrypted side is: IPv4 in IP, IPv6 in IP, GRE, ESP and AH.
    private const byte IPv4InIP = 4;
    private const byte IPv6InIP = 41;
    private const byte Gre = 47;
    private const byte Esp = 50;
    private const byte Ah = 51;

    // IPv6 headers that can come before what a packet carries.
    private const byte HopByHop = 0;
    private const byte Routing = 43;
    private const byte Fragment = 44;
    private const byte DestinationOptions = 60;
    private const int MaxExtensionHeaders = 8;

    private readonly Func<IEnumerable<Adapter>> _read;
    private readonly Func<IEnumerable<IPAddress>> _readVpnServers;
    private readonly Func<IEnumerable<IPAddress>> _readIpHttpsServers;
    private readonly Func<ushort?> _readTeredoPort;
    private readonly Func<long> _nowMs;
    private readonly Action<Action> _run;
    private volatile Snapshot _snapshot;
    private int _reading;

    /// <summary>The servers of the encrypted sides seen lately. Changed under the lock, read without it.</summary>
    private volatile Carrier[] _carriers = [];
    private readonly Lock _carriersLock = new();

    /// <summary>When a carrier that marks a tunnel last crossed, so a tunnel's packet skips the list when none has lately.</summary>
    private long _carrierAtMs;

    /// <summary>
    /// Interfaces a packet named that the list didn't have, with when that was first asked. A
    /// read that starts later looks for each one. One still missing after it (an interface the
    /// list never shows) waits for the minute like the rest.
    /// </summary>
    private readonly ConcurrentDictionary<uint, long> _lookedFor = new();

    public TunnelAdapters()
        : this(ReadAdapters, WindowsVpnServers.Read, TransitionServers.ReadIpHttps, TransitionServers.ReadTeredoPort,
            () => Environment.TickCount64, work => ThreadPool.UnsafeQueueUserWorkItem(_ => work(), null))
    {
    }

    internal TunnelAdapters(Func<IEnumerable<Adapter>> read, Func<long> nowMs, Action<Action> run)
        : this(read, () => [], nowMs, run)
    {
    }

    internal TunnelAdapters(Func<IEnumerable<Adapter>> read, Func<IEnumerable<IPAddress>> readVpnServers,
        Func<long> nowMs, Action<Action> run)
        : this(read, readVpnServers, () => [], nowMs, run)
    {
    }

    internal TunnelAdapters(Func<IEnumerable<Adapter>> read, Func<IEnumerable<IPAddress>> readVpnServers,
        Func<IEnumerable<IPAddress>> readIpHttpsServers, Func<long> nowMs, Action<Action> run)
        : this(read, readVpnServers, readIpHttpsServers, () => null, nowMs, run)
    {
    }

    /// <param name="readVpnServers">Reads the servers of Windows' own VPN connections.</param>
    /// <param name="readIpHttpsServers">Reads the addresses of the IP-HTTPS server IP Helper is set to.</param>
    /// <param name="readTeredoPort">Reads the Teredo client's local UDP port, null while it isn't running.</param>
    /// <param name="run">Runs a read of the adapter list. The service runs it on the thread pool.</param>
    internal TunnelAdapters(Func<IEnumerable<Adapter>> read, Func<IEnumerable<IPAddress>> readVpnServers,
        Func<IEnumerable<IPAddress>> readIpHttpsServers, Func<ushort?> readTeredoPort, Func<long> nowMs,
        Action<Action> run)
    {
        _read = read;
        _readVpnServers = readVpnServers;
        _readIpHttpsServers = readIpHttpsServers;
        _readTeredoPort = readTeredoPort;
        _nowMs = nowMs;
        _run = run;
        long now = nowMs();
        // Already due, so the first packet starts the first read.
        _snapshot = new Snapshot(FrozenSet<uint>.Empty, FrozenSet<uint>.Empty, FrozenSet<uint>.Empty,
            FrozenDictionary<IPAddress, uint>.Empty, FrozenDictionary<IPAddress, uint>.Empty, FrozenSet<IPAddress>.Empty,
            FrozenSet<IPAddress>.Empty, FrozenSet<IPAddress>.Empty, null, now - RefreshEveryMs);
        _carrierAtMs = now - UncountedCarrierCountsForMs;
    }

    /// <summary>Whether an address is the server of a VPN Windows dialed (SSTP, L2TP, PPTP, IKEv2), as of the last read.</summary>
    public bool IsWindowsVpnServer(IPAddress address) => _snapshot.VpnServers.Contains(address);

    /// <summary>
    /// Whether an address is the Teredo server or the IP-HTTPS server, which IP Helper carries
    /// IPv6 to over UDP and HTTPS, as of the last read.
    /// </summary>
    public bool IsTransitionServer(IPAddress address)
    {
        var snapshot = _snapshot;
        return snapshot.TeredoServers.Contains(address) || snapshot.IpHttpsServers.Contains(address);
    }

    /// <summary>
    /// Whether a local UDP port is the Teredo client's, as of the last read. Teredo's data goes to
    /// relays and peers at any address, from that port.
    /// </summary>
    public bool IsTeredoPort(int localPort) => _snapshot.TeredoPort is { } port && port == localPort;

    /// <summary>Whether the interface a packet crossed is a VPN tunnel, as of the last read.</summary>
    public bool IsTunnel(uint interfaceIndex)
    {
        var snapshot = _snapshot;
        long now = _nowMs();
        long sinceRead = now - snapshot.ReadAtMs;
        if (sinceRead >= RefreshEveryMs
            || (sinceRead >= UnknownWaitMs && !snapshot.Known.Contains(interfaceIndex)
                && snapshot.ReadAtMs < _lookedFor.GetOrAdd(interfaceIndex, now)))
            StartRead();
        return _snapshot.Tunnels.Contains(interfaceIndex);
    }

    /// <summary>
    /// How the whole-PC limit takes a packet on this interface. A tunnel's own side is left for
    /// its encrypted side to count, unless that's one the limit can't count, crossing a real
    /// adapter in the last 10 seconds. One that shows which tunnel it carries counts that tunnel
    /// alone. One that doesn't (ESP) counts every tunnel without a carrier of its own.
    /// </summary>
    public Side SideOf(uint interfaceIndex)
    {
        if (IsTunnel(interfaceIndex))
            return TunnelSide(interfaceIndex, _nowMs());
        return _snapshot.Links.Contains(interfaceIndex) ? Side.PastALink : Side.Ordinary;
    }

    private Side TunnelSide(uint tunnel, long now)
    {
        if (now - Volatile.Read(ref _carrierAtMs) >= UncountedCarrierCountsForMs)
            return Side.CountedOnItsCarrier;
        bool untied = false;
        bool hasItsOwn = false;
        foreach (var carrier in _carriers)
        {
            long quiet = now - Volatile.Read(ref carrier.SeenAtMs);
            if (!carrier.Marks || quiet >= CarrierForgottenAfterMs)
                continue;
            bool live = quiet < UncountedCarrierCountsForMs;
            if (carrier.Tunnel == tunnel)
            {
                // Its own carrier: what crosses it is what reaches the far network.
                if (live)
                    return Side.PastALink;
                hasItsOwn = true;
            }
            else if (carrier.Tunnel is null && live)
                untied = true;
        }
        return untied && !hasItsOwn ? Side.CountsHere : Side.CountedOnItsCarrier;
    }

    /// <summary>
    /// Looks at a packet nothing parsed. One on a real adapter that carries another the way only
    /// a tunnel does is a VPN's encrypted side, which the limit can't count. One sent starts its
    /// tunnel counting inside. One received keeps a server something here sent to going, as a
    /// stream that only comes in needs, but starts nothing: a GRE or ESP packet nobody asked for
    /// can arrive from anywhere.
    /// </summary>
    public void SawUnparsed(ReadOnlySpan<byte> packet, uint interfaceIndex, bool outbound)
    {
        if (!TryReadCarried(packet, out int protocol, out int offset) || !IsCarrier(protocol) || IsTunnel(interfaceIndex))
            return;
        var server = ServerOf(packet, outbound);
        long now = _nowMs();
        var snapshot = _snapshot;
        var carrier = Find(server, now);
        if (carrier is not null && (!outbound || carrier.WeighedOn == snapshot))
        {
            Seen(carrier, now);
            return;
        }
        if (!outbound)
            return;
        carrier = Weigh(packet, protocol, offset, server, snapshot, now);
        Keep(carrier, now);
        Seen(carrier, now);
    }

    /// <summary>The server a carrier goes to when sent, or comes from when received.</summary>
    private static ReadOnlySpan<byte> ServerOf(ReadOnlySpan<byte> packet, bool outbound) => packet[0] >> 4 == 4
        ? packet.Slice(outbound ? 16 : 12, 4)
        : packet.Slice(outbound ? 24 : 8, 16);

    private Carrier? Find(ReadOnlySpan<byte> server, long now)
    {
        foreach (var carrier in _carriers)
            if (server.SequenceEqual(carrier.Server) && now - Volatile.Read(ref carrier.SeenAtMs) < CarrierForgottenAfterMs)
                return carrier;
        return null;
    }

    private void Seen(Carrier carrier, long now)
    {
        Volatile.Write(ref carrier.SeenAtMs, now);
        if (carrier.Marks)
            Volatile.Write(ref _carrierAtMs, now);
    }

    /// <summary>
    /// Which tunnel a carrier sent to this server is for. A Windows VPN's server marks none: its
    /// PPP link counts inside. Otherwise the tunnel is the one whose address the carried packet
    /// comes from, when that shows. One from a 6to4 or ISATAP address marks none either, since
    /// what those carry counts on them. When what it carries doesn't show (ESP), the tunnel that
    /// has the server as its gateway or a route of its own to it is the one.
    /// </summary>
    private static Carrier Weigh(ReadOnlySpan<byte> packet, int protocol, int offset, ReadOnlySpan<byte> server,
        Snapshot snapshot, long now)
    {
        uint? tunnel = null;
        var serverAddress = new IPAddress(server);
        bool marks = !snapshot.VpnServers.Contains(serverAddress);
        if (marks && CarriedSource(packet, protocol, offset) is { } source
            && snapshot.Owners.TryGetValue(source, out uint owner))
        {
            if (snapshot.Tunnels.Contains(owner))
                tunnel = owner;
            else
                marks = false;
        }
        else if (marks && snapshot.TunnelHops.TryGetValue(serverAddress, out uint routed))
            tunnel = routed;
        return new Carrier(server.ToArray(), tunnel, marks, snapshot, now);
    }

    /// <summary>Adds or replaces a carrier, forgetting those quiet for a minute and, past the limit, the quietest.</summary>
    private void Keep(Carrier carrier, long now)
    {
        lock (_carriersLock)
        {
            var kept = new List<Carrier>(_carriers.Length + 1);
            foreach (var other in _carriers)
                if (!other.Server.AsSpan().SequenceEqual(carrier.Server)
                    && now - Volatile.Read(ref other.SeenAtMs) < CarrierForgottenAfterMs)
                    kept.Add(other);
            if (kept.Count >= MaxCarriers)
                kept.Remove(kept.MinBy(other => Volatile.Read(ref other.SeenAtMs))!);
            kept.Add(carrier);
            _carriers = [.. kept];
        }
    }

    /// <summary>
    /// The source of the packet a carrier carries, when it shows: IPv4 or IPv6 inside IP, or
    /// inside plain GRE. Null for ESP and AH, which are encrypted or signed past their header,
    /// for PPTP's GRE, which carries PPP, and for anything cut short or past the first fragment.
    /// </summary>
    internal static IPAddress? CarriedSource(ReadOnlySpan<byte> packet, int protocol, int offset)
    {
        if (offset < 0)
            return null;
        var inner = packet[offset..];
        if (protocol == Gre)
        {
            // Flags and version, then the protocol it carries. A checksum, a key and a sequence
            // number follow when their flags say so (RFC 2784 and 2890).
            if (inner.Length < 4 || (inner[1] & 0x07) != 0)
                return null;
            int length = 4 + ((inner[0] & 0x80) != 0 ? 4 : 0) + ((inner[0] & 0x20) != 0 ? 4 : 0)
                + ((inner[0] & 0x10) != 0 ? 4 : 0);
            if (inner.Length < length)
                return null;
            protocol = ((inner[2] << 8) | inner[3]) switch
            {
                0x0800 => IPv4InIP,
                0x86DD => IPv6InIP,
                _ => -1
            };
            inner = inner[length..];
        }
        return protocol switch
        {
            IPv4InIP when inner.Length >= 20 && inner[0] >> 4 == 4 => new IPAddress(inner.Slice(12, 4)),
            IPv6InIP when inner.Length >= 40 && inner[0] >> 4 == 6 => new IPAddress(inner.Slice(8, 16)),
            _ => null
        };
    }

    /// <summary>
    /// The protocol an IP packet carries, past IPv6's option, routing and fragment headers, and
    /// where what it carries starts: -1 past the first fragment, where that's the middle of the
    /// packet, or when the headers run past its end. False for anything but IPv4 or IPv6, or an
    /// IPv6 header cut short.
    /// </summary>
    internal static bool TryReadCarried(ReadOnlySpan<byte> packet, out int protocol, out int offset)
    {
        protocol = 0;
        offset = -1;
        if (packet.IsEmpty)
            return false;
        int version = packet[0] >> 4;
        if (version == 4)
        {
            if (packet.Length < 20)
                return false;
            protocol = packet[9];
            int headerLength = (packet[0] & 0x0F) * 4;
            bool firstFragment = (((packet[6] << 8) | packet[7]) & 0x1FFF) == 0;
            if (firstFragment && headerLength >= 20 && headerLength <= packet.Length)
                offset = headerLength;
            return true;
        }
        if (version != 6 || packet.Length < 40)
            return false;
        // IPv6 can put option, routing and fragment headers ahead of what it carries. A tunnel's
        // packet too big for the path goes in fragments, for one.
        int next = packet[6];
        int at = 40;
        for (int i = 0; i < MaxExtensionHeaders; i++)
        {
            switch (next)
            {
                case HopByHop or Routing or DestinationOptions when packet.Length >= at + 2:
                    next = packet[at];
                    at += (packet[at + 1] + 1) * 8;
                    break;
                case Fragment when packet.Length >= at + 8:
                    next = packet[at];
                    // Past the first fragment, what follows is the middle of the packet.
                    if (((packet[at + 2] << 8) | packet[at + 3]) >> 3 != 0)
                    {
                        protocol = next;
                        return true;
                    }
                    at += 8;
                    break;
                case HopByHop or Routing or DestinationOptions or Fragment:
                    return false;
                default:
                    protocol = next;
                    if (at <= packet.Length)
                        offset = at;
                    return true;
            }
        }
        return false;
    }

    /// <summary>ESP, AH, GRE, or IPv4 or IPv6 inside IP: what only a tunnel's encrypted side is.</summary>
    internal static bool IsCarrier(int protocol) => protocol is IPv4InIP or IPv6InIP or Gre or Esp or Ah;

    /// <summary>Whether an interface of this type and description is a VPN tunnel.</summary>
    internal static bool IsTunnel(int type, string description)
    {
        if (type == Ppp || HasAny(description, TransitionMarkers))
            return false;
        return type is PropVirtual or Tunnel || HasAny(description, VpnMarkers);
    }

    private static bool HasAny(string description, string[] markers)
    {
        foreach (var marker in markers)
            if (description.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private void StartRead()
    {
        if (Interlocked.Exchange(ref _reading, 1) == 1)
            return;
        _run(() =>
        {
            try
            {
                Read();
            }
            finally
            {
                Volatile.Write(ref _reading, 0);
            }
        });
    }

    private void Read()
    {
        long readAt = _nowMs();
        try
        {
            var known = new HashSet<uint>();
            var tunnels = new HashSet<uint>();
            var links = new HashSet<uint>();
            var owners = new Dictionary<IPAddress, uint>();
            var tunnelHops = new Dictionary<IPAddress, uint>();
            var teredoServers = new HashSet<IPAddress>();
            foreach (var adapter in _read())
            {
                known.Add(adapter.Index);
                if (IsTunnel(adapter.Type, adapter.Description))
                {
                    tunnels.Add(adapter.Index);
                    foreach (var hop in adapter.Hops ?? [])
                        tunnelHops.TryAdd(hop, adapter.Index);
                }
                else if (adapter.Type == Ppp)
                    links.Add(adapter.Index);
                foreach (var address in adapter.Addresses ?? [])
                {
                    owners.TryAdd(address, adapter.Index);
                    teredoServers.UnionWith(TransitionServers.TeredoServers(address));
                }
            }
            var last = _snapshot;
            _snapshot = new Snapshot(known.ToFrozenSet(), tunnels.ToFrozenSet(), links.ToFrozenSet(),
                owners.ToFrozenDictionary(), tunnelHops.ToFrozenDictionary(),
                ReadServers(_readVpnServers, last.VpnServers, "Windows' VPN connections"), teredoServers.ToFrozenSet(),
                ReadServers(_readIpHttpsServers, last.IpHttpsServers, "the IP-HTTPS server"),
                ReadTeredoPort(_readTeredoPort, last.TeredoPort), readAt);
            foreach (var index in _lookedFor.Keys)
                if (known.Contains(index))
                    _lookedFor.TryRemove(index, out _);
        }
        catch (Exception ex)
        {
            // Keep the last list and try again on the usual schedule. This runs on the thread
            // pool, where anything thrown would end the service.
            Trace.TraceWarning($"Couldn't read the network adapters: {ex.Message}");
            _snapshot = _snapshot with { ReadAtMs = readAt };
        }
    }

    /// <summary>
    /// Servers read off the system (RAS's connections, the IP-HTTPS server), or the last ones
    /// when it can't say.
    /// </summary>
    private static FrozenSet<IPAddress> ReadServers(Func<IEnumerable<IPAddress>> read, FrozenSet<IPAddress> last,
        string what)
    {
        try
        {
            return read().ToFrozenSet();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Couldn't read {what}: {ex.Message}");
            return last;
        }
    }

    /// <summary>The Teredo client's port, or the last one when Windows can't say.</summary>
    private static ushort? ReadTeredoPort(Func<ushort?> read, ushort? last)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Couldn't read the Teredo client's port: {ex.Message}");
            return last;
        }
    }

    internal static IEnumerable<Adapter> ReadAdapters()
    {
        var hops = ReadRouteHops();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            var properties = adapter.GetIPProperties();
            // Both give the interface's index, but an adapter may run only one of the two.
            if (adapter.Supports(NetworkInterfaceComponent.IPv4))
            {
                uint index = (uint)properties.GetIPv4Properties().Index;
                yield return new Adapter(index, (int)adapter.NetworkInterfaceType, adapter.Description,
                    AddressesOf(properties, AddressFamily.InterNetwork), HopsOf(hops, index, AddressFamily.InterNetwork));
            }
            if (adapter.Supports(NetworkInterfaceComponent.IPv6))
            {
                uint index = (uint)properties.GetIPv6Properties().Index;
                yield return new Adapter(index, (int)adapter.NetworkInterfaceType, adapter.Description,
                    AddressesOf(properties, AddressFamily.InterNetworkV6),
                    HopsOf(hops, index, AddressFamily.InterNetworkV6));
            }
        }
    }

    /// <summary>The routing table's hops, or none when it can't be read: the tunnels still show, only not by their routes.</summary>
    private static Dictionary<uint, List<IPAddress>> ReadRouteHops()
    {
        try
        {
            return RouteHops.Read();
        }
        catch (Win32Exception ex)
        {
            Trace.TraceWarning($"Couldn't read the routes: {ex.Message}");
            return [];
        }
    }

    private static List<IPAddress>? HopsOf(Dictionary<uint, List<IPAddress>> hops, uint index, AddressFamily family) =>
        hops.TryGetValue(index, out var all) ? all.Where(hop => hop.AddressFamily == family).ToList() : null;

    /// <summary>An adapter's addresses in one family, without the scope link-local IPv6 ones carry, as packets have them.</summary>
    private static List<IPAddress> AddressesOf(IPInterfaceProperties properties, AddressFamily family) =>
        properties.UnicastAddresses
            .Select(unicast => unicast.Address)
            .Where(address => address.AddressFamily == family)
            .Select(address => family == AddressFamily.InterNetworkV6 ? new IPAddress(address.GetAddressBytes()) : address)
            .ToList();
}
