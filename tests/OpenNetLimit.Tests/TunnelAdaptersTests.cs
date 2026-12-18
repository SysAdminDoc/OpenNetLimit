using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using OpenNetLimit.Engine.Interception;
using Xunit;

namespace OpenNetLimit.Tests;

public class TunnelAdaptersTests
{
    private sealed class FakeAdapters
    {
        public List<TunnelAdapters.Adapter> Adapters { get; } = [];
        public List<Action> Queued { get; } = [];
        public long Now { get; set; }
        public int Reads { get; private set; }
        public Exception? Fail { get; set; }

        /// <summary>The servers of Windows' own VPN connections, as RAS lists them.</summary>
        public List<IPAddress> VpnServers { get; } = [];
        public Exception? VpnFail { get; set; }

        /// <summary>The IP-HTTPS server's addresses, as its URL resolves.</summary>
        public List<IPAddress> IpHttpsServers { get; } = [];
        public Exception? IpHttpsFail { get; set; }

        /// <summary>The Teredo client's local port, null while it isn't running.</summary>
        public ushort? TeredoPort { get; set; }
        public Exception? TeredoFail { get; set; }

        /// <summary>Runs once the read has its list, before it's published.</summary>
        public Action? DuringRead { get; set; }

        public TunnelAdapters Create() => new(() =>
            {
                Reads++;
                if (Fail is not null)
                    throw Fail;
                var list = Adapters.ToList();
                DuringRead?.Invoke();
                return list;
            }, () => VpnFail is null ? VpnServers.ToList() : throw VpnFail,
            () => IpHttpsFail is null ? IpHttpsServers.ToList() : throw IpHttpsFail,
            () => TeredoFail is null ? TeredoPort : throw TeredoFail, () => Now, Queued.Add);

        public void RunQueued()
        {
            var queued = Queued.ToList();
            Queued.Clear();
            foreach (var work in queued)
                work();
        }
    }

    [Theory]
    // Wintun (WireGuard, Tailscale) and wireguard-nt say what they are in their type.
    [InlineData(53, "WireGuard Tunnel", true)]
    [InlineData(53, "Tailscale Tunnel", true)]
    [InlineData(131, "Contoso Secure Link", true)]
    // Windows' IPv6 transition tunnels are tunnels by type, but nothing counts what carries them.
    [InlineData(131, "Teredo Tunneling Pseudo-Interface", false)]
    [InlineData(131, "Microsoft 6to4 Adapter", false)]
    [InlineData(131, "Microsoft ISATAP Adapter #2", false)]
    [InlineData(131, "Microsoft IP-HTTPS Platform Adapter", false)]
    // These pose as Ethernet, so their description gives them away.
    [InlineData(6, "TAP-Windows Adapter V9", true)]
    [InlineData(6, "OpenVPN Data Channel Offload", true)]
    [InlineData(6, "Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter for Windows x64", true)]
    [InlineData(6, "PANGP Virtual Ethernet Adapter Secure", true)]
    [InlineData(6, "ZeroTier Virtual Port", true)]
    [InlineData(6, "Cisco Secure Client Virtual Miniport Adapter for Windows x64", true)]
    [InlineData(6, "Zscaler Network Adapter 1.0.2.0", true)]
    [InlineData(6, "Ivanti Secure Access Client Virtual Adapter", true)]
    // Real adapters, and the switches Hyper-V and WSL add, are not.
    [InlineData(6, "Killer E3100G 2.5 Gigabit Ethernet Controller", false)]
    [InlineData(71, "Intel(R) Wi-Fi 7 BE200 320MHz", false)]
    [InlineData(6, "Hyper-V Virtual Ethernet Adapter #2", false)]
    [InlineData(6, "Cisco VIC Ethernet Interface", false)]
    [InlineData(24, "Software Loopback Interface 1", false)]
    // PPPoE is a PPP link, and on a PC that dials its own DSL it's the only way out.
    [InlineData(23, "WAN Miniport (PPPOE)", false)]
    // So is a VPN Windows dials itself (SSTP, L2TP, PPTP, IKEv2), whatever it's named. Its
    // encrypted side comes from a networking service or is ESP or GRE, none of which count,
    // so it has to count inside.
    [InlineData(23, "Contoso VPN", false)]
    [InlineData(23, "WAN Miniport (IKEv2)", false)]
    public void IsTunnel_GoesByTypeThenDescription(int type, string description, bool tunnel)
    {
        Assert.Equal(tunnel, TunnelAdapters.IsTunnel(type, description));
    }

    [Fact]
    public void TheFirstPacket_StartsAReadOffThePacketThread_AndLaterOnesUseIt()
    {
        var fake = new FakeAdapters { Now = 5_000 };
        fake.Adapters.Add(new TunnelAdapters.Adapter(11, 6, "Killer E3100G 2.5 Gigabit Ethernet Controller"));
        fake.Adapters.Add(new TunnelAdapters.Adapter(40, 53, "WireGuard Tunnel"));
        var adapters = fake.Create();

        Assert.False(adapters.IsTunnel(40));
        Assert.Equal(0, fake.Reads);
        Assert.Single(fake.Queued);
        fake.RunQueued();

        Assert.True(adapters.IsTunnel(40));
        Assert.False(adapters.IsTunnel(11));
        Assert.Equal(1, fake.Reads);
        Assert.Empty(fake.Queued);
    }

    [Fact]
    public void ANewAdapter_IsLookedUpAfterTwoSeconds_AndTheListIsReadAgainEveryMinute()
    {
        var fake = new FakeAdapters();
        fake.Adapters.Add(new TunnelAdapters.Adapter(11, 6, "Killer E3100G 2.5 Gigabit Ethernet Controller"));
        var adapters = fake.Create();
        adapters.IsTunnel(11);
        fake.RunQueued();

        // A VPN connects, and its adapter is one the last read didn't have.
        fake.Adapters.Add(new TunnelAdapters.Adapter(40, 53, "WireGuard Tunnel"));
        fake.Now = 1_999;
        Assert.False(adapters.IsTunnel(40));
        Assert.Empty(fake.Queued);
        fake.Now = 2_000;
        Assert.False(adapters.IsTunnel(40));
        fake.RunQueued();
        Assert.True(adapters.IsTunnel(40));
        Assert.Equal(2, fake.Reads);

        // Known adapters wait for the minute, and only one read is ever on its way.
        fake.Now = 61_999;
        adapters.IsTunnel(11);
        Assert.Empty(fake.Queued);
        fake.Now = 62_000;
        adapters.IsTunnel(11);
        adapters.IsTunnel(99);
        Assert.Single(fake.Queued);
    }

    [Fact]
    public void AnInterfaceTheListNeverHas_IsLookedForOnce_ThenWaitsForTheMinute()
    {
        var fake = new FakeAdapters();
        fake.Adapters.Add(new TunnelAdapters.Adapter(11, 6, "Killer E3100G 2.5 Gigabit Ethernet Controller"));
        var adapters = fake.Create();
        adapters.IsTunnel(11);
        fake.RunQueued();

        fake.Now = 2_000;
        Assert.False(adapters.IsTunnel(99));
        fake.RunQueued();
        Assert.Equal(2, fake.Reads);

        // Still missing after a read that looked for it, so no read every two seconds for it.
        for (fake.Now = 4_000; fake.Now < 62_000; fake.Now += 2_000)
            adapters.IsTunnel(99);
        Assert.Empty(fake.Queued);

        fake.Now = 62_000;
        adapters.IsTunnel(99);
        Assert.Single(fake.Queued);
    }

    [Fact]
    public void AnInterfaceFirstAskedAboutWhileAReadIsOnItsWay_IsLookedForByTheNextOne()
    {
        var fake = new FakeAdapters();
        fake.Adapters.Add(new TunnelAdapters.Adapter(11, 6, "Killer E3100G 2.5 Gigabit Ethernet Controller"));
        var adapters = fake.Create();
        adapters.IsTunnel(11);
        fake.RunQueued();

        // A read starts at 2000 for another interface. After it has the list, the VPN's adapter
        // comes up and a packet names it at 2500.
        fake.Now = 2_000;
        adapters.IsTunnel(99);
        fake.DuringRead = () =>
        {
            fake.DuringRead = null;
            fake.Now = 2_500;
            fake.Adapters.Add(new TunnelAdapters.Adapter(40, 53, "WireGuard Tunnel"));
            Assert.False(adapters.IsTunnel(40));
        };
        fake.RunQueued();
        Assert.False(adapters.IsTunnel(40));

        // That read began before the packet named it, so it never looked, and the next one does.
        fake.Now = 4_500;
        adapters.IsTunnel(40);
        Assert.Single(fake.Queued);
        fake.RunQueued();
        Assert.True(adapters.IsTunnel(40));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedRead_KeepsTheLastList_UntilItsNextTurn(bool unexpected)
    {
        var fake = new FakeAdapters();
        fake.Adapters.Add(new TunnelAdapters.Adapter(40, 53, "WireGuard Tunnel"));
        var adapters = fake.Create();
        adapters.IsTunnel(40);
        fake.RunQueued();

        // Anything the read throws stays in it: on the thread pool it would end the service.
        fake.Fail = unexpected ? new InvalidOperationException("No adapters") : new NetworkInformationException();
        fake.Now = 60_000;
        adapters.IsTunnel(40);
        fake.RunQueued();

        Assert.True(adapters.IsTunnel(40));
        Assert.Empty(fake.Queued);
        Assert.Equal(2, fake.Reads);
    }

    private static byte[] Packet(int version, byte protocol, int length = 0)
    {
        var packet = new byte[Math.Max(length, version == 4 ? 20 : 40)];
        packet[0] = (byte)(version << 4);
        packet[version == 4 ? 9 : 6] = protocol;
        return packet;
    }

    [Fact]
    public void ATunnel_IsCountedOnItsCarrier_UntilThePcSendsACarrierNothingCounts()
    {
        var fake = new FakeAdapters();
        fake.Adapters.Add(new TunnelAdapters.Adapter(40, 53, "WireGuard Tunnel"));
        fake.Adapters.Add(new TunnelAdapters.Adapter(11, 6, "Killer E3100G 2.5 Gigabit Ethernet Controller"));
        fake.Adapters.Add(new TunnelAdapters.Adapter(30, 23, "WAN Miniport (PPPOE)"));
        var adapters = fake.Create();
        adapters.IsTunnel(40);
        fake.RunQueued();

        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.Ordinary, adapters.SideOf(11));
        // A dial-up link counts where it is, and a private address past it isn't the local network.
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(30));

        // ESP that arrives unasked can come from anywhere, one on a tunnel is inside it, and UDP
        // is counted where it crosses.
        var esp = Packet(4, 50);
        fake.Now = 5_000;
        adapters.SawUnparsed(esp, 11, outbound: false);
        adapters.SawUnparsed(esp, 40, outbound: true);
        adapters.SawUnparsed(Packet(4, 17), 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));

        // An IPsec VPN's ESP leaves on the real adapter, and nothing counts it.
        adapters.SawUnparsed(esp, 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.CountsHere, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.Ordinary, adapters.SideOf(11));
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(30));
        fake.Now = 14_999;
        Assert.Equal(TunnelAdapters.Side.CountsHere, adapters.SideOf(40));
        fake.Now = 15_000;
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
    }

    // Whether a packet carries another the way only a tunnel does (ESP, AH, GRE, IP in IP),
    // read through the same header walk the interceptor uses.
    private static bool IsUncountedCarrier(ReadOnlySpan<byte> packet) =>
        TunnelAdapters.TryReadCarried(packet, out int protocol, out _) && TunnelAdapters.IsCarrier(protocol);

    [Theory]
    [InlineData(4, 50, true)]
    [InlineData(4, 51, true)]
    [InlineData(4, 47, true)]
    [InlineData(4, 41, true)]
    [InlineData(4, 4, true)]
    [InlineData(6, 50, true)]
    [InlineData(6, 4, true)]
    [InlineData(4, 6, false)]
    [InlineData(4, 17, false)]
    [InlineData(4, 1, false)]
    [InlineData(6, 58, false)]
    [InlineData(6, 17, false)]
    public void IsUncountedCarrier_GoesByTheIpProtocol(int version, byte protocol, bool carrier)
    {
        var packet = Packet(version, protocol);

        Assert.Equal(carrier, IsUncountedCarrier(packet));
        // Cut short, it's no packet at all.
        Assert.False(IsUncountedCarrier(packet.AsSpan(0, version == 4 ? 19 : 39)));
    }

    [Fact]
    public void IsUncountedCarrier_LooksPastIPv6ExtensionHeaders()
    {
        // Hop-by-hop options (8 bytes), then destination options (16 bytes), then ESP.
        var options = Packet(6, 0, 64);
        options[40] = 60;
        options[48] = 50;
        options[49] = 1;
        Assert.True(IsUncountedCarrier(options));

        // A routing header, then UDP.
        var routed = Packet(6, 43, 64);
        routed[40] = 17;
        Assert.False(IsUncountedCarrier(routed));

        // A VPN's packet too big for the path goes in fragments: the first and a later one.
        var first = Packet(6, 44, 56);
        first[40] = 47;
        Assert.True(IsUncountedCarrier(first));
        var later = Packet(6, 44, 56);
        later[40] = 50;
        later[43] = 0xA8;
        Assert.True(IsUncountedCarrier(later));

        // Past the first fragment, what follows the fragment header is the middle of the
        // packet, and isn't read as a header even when it looks like one.
        var middle = Packet(6, 44, 64);
        middle[40] = 60;
        middle[43] = 0xA8;
        middle[48] = 50;
        Assert.False(IsUncountedCarrier(middle));

        // A header the packet ends inside isn't read past the end.
        Assert.False(IsUncountedCarrier(Packet(6, 0, 41)));
        Assert.False(IsUncountedCarrier(Packet(6, 44, 47)));
    }

    [Fact]
    public void TheRealList_HasTheLoopback_AndItIsNoTunnel()
    {
        // Once for IPv4 and once for IPv6, with the same index.
        var loopbacks = TunnelAdapters.ReadAdapters()
            .Where(adapter => adapter.Type == (int)NetworkInterfaceType.Loopback)
            .ToList();

        Assert.Contains(loopbacks, adapter => adapter.Index == 1);
        Assert.All(loopbacks, adapter => Assert.False(TunnelAdapters.IsTunnel(adapter.Type, adapter.Description)));
    }

    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");
    private static readonly IPAddress OtherServer = IPAddress.Parse("203.0.113.77");
    private static readonly IPAddress RasServer = IPAddress.Parse("198.51.100.20");

    private static readonly TunnelAdapters.Adapter RealAdapter =
        new(11, 6, "Killer E3100G 2.5 Gigabit Ethernet Controller", [Pc]);
    private static readonly TunnelAdapters.Adapter WireGuard =
        new(40, 53, "WireGuard Tunnel", [IPAddress.Parse("10.6.0.2")]);
    private static readonly TunnelAdapters.Adapter SecureLink =
        new(50, 131, "Contoso Secure Link", [IPAddress.Parse("10.8.0.2")]);
    private static readonly TunnelAdapters.Adapter SiteLink =
        new(51, 131, "Contoso Site Link", [IPAddress.Parse("fd00:8::2")]);

    private static TunnelAdapters Read(FakeAdapters fake)
    {
        var adapters = fake.Create();
        adapters.IsTunnel(0);
        fake.RunQueued();
        return adapters;
    }

    /// <summary>An IP packet from one address to another, carrying <paramref name="inside"/> as <paramref name="protocol"/>.</summary>
    private static byte[] Ip(IPAddress source, IPAddress destination, byte protocol, byte[] inside)
    {
        bool v4 = source.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        int header = v4 ? 20 : 40;
        var packet = new byte[header + inside.Length];
        if (v4)
        {
            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
            packet[9] = protocol;
            source.GetAddressBytes().CopyTo(packet, 12);
            destination.GetAddressBytes().CopyTo(packet, 16);
        }
        else
        {
            packet[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)inside.Length);
            packet[6] = protocol;
            source.GetAddressBytes().CopyTo(packet, 8);
            destination.GetAddressBytes().CopyTo(packet, 24);
        }
        inside.CopyTo(packet, header);
        return packet;
    }

    /// <summary>A UDP packet from one address to another, to put inside a carrier.</summary>
    private static byte[] Inner(string source, string destination) =>
        Ip(IPAddress.Parse(source), IPAddress.Parse(destination), 17, new byte[28]);

    /// <summary>
    /// GRE carrying <paramref name="inside"/>: <paramref name="flags"/> says which of the checksum
    /// (0x80), key (0x20) and sequence number (0x10) are there, and version 1 is PPTP's.
    /// </summary>
    private static byte[] Gre(byte flags, byte version, ushort type, byte[] inside)
    {
        int length = 4 + ((flags & 0x80) != 0 ? 4 : 0) + ((flags & 0x20) != 0 ? 4 : 0) + ((flags & 0x10) != 0 ? 4 : 0);
        var gre = new byte[length + inside.Length];
        gre[0] = flags;
        gre[1] = version;
        BinaryPrimitives.WriteUInt16BigEndian(gre.AsSpan(2), type);
        inside.CopyTo(gre, length);
        return gre;
    }

    [Fact]
    public void ACarrierToAWindowsVpnServer_LeavesEveryTunnelCountedOnItsOwnCarrier()
    {
        var fake = new FakeAdapters();
        fake.Adapters.AddRange([RealAdapter, WireGuard]);
        var adapters = Read(fake);
        var esp = Ip(Pc, RasServer, 50, new byte[100]);

        // Windows dials IKEv2 while WireGuard is up. Until the list is read again, its ESP is
        // one nothing counts, so every tunnel counts on its own side, as before.
        fake.Now = 5_000;
        adapters.SawUnparsed(esp, 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.CountsHere, adapters.SideOf(40));

        // Its PPP link is new, so a packet on it gets the list read two seconds on, and RAS's
        // connections with it.
        fake.Adapters.Add(new TunnelAdapters.Adapter(30, 23, "Contoso VPN"));
        fake.VpnServers.Add(RasServer);
        fake.Now = 7_000;
        Assert.Equal(TunnelAdapters.Side.Ordinary, adapters.SideOf(30));
        fake.RunQueued();
        Assert.True(adapters.IsWindowsVpnServer(RasServer));
        Assert.False(adapters.IsWindowsVpnServer(Server));

        // The PPP link counts what its ESP and PPTP's GRE carry, so WireGuard goes back to
        // counting as its UDP, and not twice.
        fake.Now = 8_000;
        adapters.SawUnparsed(esp, 11, outbound: true);
        adapters.SawUnparsed(Ip(Pc, RasServer, 47, Gre(0x30, 1, 0x880B, new byte[40])), 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(30));

        // A failed RAS read keeps the servers it had.
        fake.VpnFail = new Win32Exception(5);
        fake.Now = 70_000;
        adapters.IsTunnel(40);
        fake.RunQueued();
        Assert.True(adapters.IsWindowsVpnServer(RasServer));
        Assert.True(adapters.IsTunnel(40));
    }

    [Fact]
    public void ACarrierTiedToItsTunnel_CountsThatTunnelAlone_AndThePrivateNetworkPastIt()
    {
        var fake = new FakeAdapters();
        fake.Adapters.AddRange([RealAdapter, WireGuard, SecureLink, SiteLink]);
        var adapters = Read(fake);

        // IPv4 in IP from the Secure Link's own address: that's its carrier, and nobody else's.
        fake.Now = 5_000;
        adapters.SawUnparsed(Ip(Pc, Server, 4, Inner("10.8.0.2", "10.20.0.5")), 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(50));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(51));

        // GRE with a key, carrying IPv6 from the Site Link's.
        adapters.SawUnparsed(Ip(Pc, OtherServer, 47, Gre(0x20, 0, 0x86DD, Inner("fd00:8::2", "fd00:20::5"))), 11,
            outbound: true);
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(51));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));

        fake.Now = 15_000;
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(50));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(51));
    }

    [Fact]
    public void ACarrierFromATransitionInterface_LeavesEveryTunnelCountedOnItsOwnCarrier()
    {
        var fake = new FakeAdapters();
        var sixToFour = new TunnelAdapters.Adapter(60, 131, "Microsoft 6to4 Adapter",
            [IPAddress.Parse("2002:c000:21b::c000:21b")]);
        fake.Adapters.AddRange([RealAdapter, WireGuard, sixToFour]);
        var adapters = Read(fake);

        // 6to4 sends IPv6 inside IPv4 from an address of its own, and what it carries counts on it.
        fake.Now = 5_000;
        adapters.SawUnparsed(Ip(Pc, IPAddress.Parse("192.88.99.1"), 41, Inner("2002:c000:21b::c000:21b", "2001:db8::1")),
            11, outbound: true);

        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.Ordinary, adapters.SideOf(60));
    }

    [Fact]
    public void AnEncryptedCarrier_CountsEveryTunnelNotTiedToACarrierOfItsOwn()
    {
        var fake = new FakeAdapters();
        fake.Adapters.AddRange([RealAdapter, WireGuard, SecureLink]);
        var adapters = Read(fake);
        fake.Now = 5_000;
        adapters.SawUnparsed(Ip(Pc, Server, 4, Inner("10.8.0.2", "10.20.0.5")), 11, outbound: true);

        // ESP hides what it carries, so which tunnel it's for isn't known. The Secure Link has a
        // carrier of its own, quiet now, so it isn't this one.
        fake.Now = 20_000;
        adapters.SawUnparsed(Ip(Pc, OtherServer, 50, new byte[100]), 11, outbound: true);

        Assert.Equal(TunnelAdapters.Side.CountsHere, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(50));
    }

    [Fact]
    public void AnEncryptedCarrier_ToTheServerATunnelGoesThrough_IsThatTunnelsAlone()
    {
        var fake = new FakeAdapters();
        // A third-party IPsec client's adapter, with its server as the gateway.
        fake.Adapters.AddRange([RealAdapter, WireGuard, SecureLink with { Hops = [Server] }]);
        var adapters = Read(fake);

        // Its ESP hides what it carries, but the gateway says whose it is, so WireGuard keeps
        // counting as its UDP, and not twice.
        fake.Now = 5_000;
        adapters.SawUnparsed(Ip(Pc, Server, 50, new byte[100]), 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(50));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));

        // ESP to a server no tunnel goes through could still be anyone's.
        adapters.SawUnparsed(Ip(Pc, OtherServer, 50, new byte[100]), 11, outbound: true);
        Assert.Equal(TunnelAdapters.Side.CountsHere, adapters.SideOf(40));
        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(50));
    }

    [Fact]
    public void AnEncryptedCarrier_ToAHostATunnelHasARouteTo_IsThatTunnelsToo()
    {
        var fake = new FakeAdapters();
        var v6Server = IPAddress.Parse("2001:db8::9");
        fake.Adapters.AddRange([RealAdapter, WireGuard, SiteLink with { Hops = [v6Server] }]);
        var adapters = Read(fake);

        fake.Now = 5_000;
        adapters.SawUnparsed(Ip(IPAddress.Parse("2001:db8:1::27"), v6Server, 50, new byte[100]), 11, outbound: true);

        Assert.Equal(TunnelAdapters.Side.PastALink, adapters.SideOf(51));
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
    }

    [Fact]
    public void RouteHops_ReadEachRoutesGatewayAndTheHostItGoesToAlone()
    {
        var hops = new Dictionary<uint, List<IPAddress>>();

        RouteHops.Add(Route(50, IPAddress.Any, 0, Server), hops);
        RouteHops.Add(Route(50, OtherServer, 32, IPAddress.Any), hops);
        // On the link, to a whole network, and the broadcast every interface has: none of them a hop.
        RouteHops.Add(Route(50, IPAddress.Parse("10.8.0.0"), 24, IPAddress.Any), hops);
        RouteHops.Add(Route(50, IPAddress.Broadcast, 32, IPAddress.Any), hops);
        RouteHops.Add(Route(51, IPAddress.IPv6Any, 0, IPAddress.Parse("fd00:8::1")), hops);
        RouteHops.Add(Route(51, IPAddress.Parse("2001:db8::9"), 128, IPAddress.IPv6Any), hops);
        RouteHops.Add(Route(51, IPAddress.Parse("fd00:8::"), 64, IPAddress.IPv6Any), hops);
        RouteHops.Add(Route(50, IPAddress.Any, 0, Server), hops);

        Assert.Equal([Server, OtherServer], hops[50]);
        Assert.Equal([IPAddress.Parse("fd00:8::1"), IPAddress.Parse("2001:db8::9")], hops[51]);
    }

    /// <summary>A MIB_IPFORWARD_ROW2 on an interface, to a prefix, through a next hop.</summary>
    private static byte[] Route(uint index, IPAddress destination, byte prefixLength, IPAddress nextHop)
    {
        var row = new byte[RouteHops.RowSize];
        BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(8), index);
        SockAddr(destination).CopyTo(row, 12);
        row[40] = prefixLength;
        SockAddr(nextHop).CopyTo(row, 44);
        return row;

        static byte[] SockAddr(IPAddress address)
        {
            var sockAddr = new byte[28];
            bool v4 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
            BinaryPrimitives.WriteUInt16LittleEndian(sockAddr, (ushort)(v4 ? 2 : 23));
            address.GetAddressBytes().CopyTo(sockAddr, v4 ? 4 : 8);
            return sockAddr;
        }
    }

    [Fact]
    public void TheRealList_GivesEachAdapterTheGatewaysItsRoutesGoThrough()
    {
        var adapters = TunnelAdapters.ReadAdapters().ToList();

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var properties = adapter.GetIPProperties();
            uint index = (uint)properties.GetIPv4Properties().Index;
            foreach (var gateway in properties.GatewayAddresses.Select(gateway => gateway.Address)
                         .Where(gateway => gateway.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                             && !gateway.Equals(IPAddress.Any)))
                Assert.Contains(adapters, read => read.Index == index && read.Hops?.Contains(gateway) == true);
        }
    }

    private static readonly IPAddress IpHttpsServer = IPAddress.Parse("198.51.100.44");

    /// <summary>Teredo as Windows sets it up, with Microsoft's server, 65.54.227.120, in its address.</summary>
    private static readonly TunnelAdapters.Adapter Teredo = new(70, 131, "Teredo Tunneling Pseudo-Interface",
        [IPAddress.Parse("2001:0:4136:e378:8000:63bf:3fff:fdd2")]);

    [Fact]
    public void TheTeredoAndIpHttpsServers_AreReadWithTheList_AndAnIpHttpsServerThatDoesntResolveStays()
    {
        var fake = new FakeAdapters();
        fake.Adapters.AddRange([RealAdapter, Teredo]);
        fake.IpHttpsServers.Add(IpHttpsServer);
        var adapters = Read(fake);

        // A Teredo server answers from the address after its own as well.
        Assert.True(adapters.IsTransitionServer(IPAddress.Parse("65.54.227.120")));
        Assert.True(adapters.IsTransitionServer(IPAddress.Parse("65.54.227.121")));
        Assert.True(adapters.IsTransitionServer(IpHttpsServer));
        Assert.False(adapters.IsTransitionServer(Server));
        Assert.False(adapters.IsWindowsVpnServer(IpHttpsServer));

        // Teredo goes offline, and the IP-HTTPS server's name doesn't resolve this time.
        fake.Adapters.Remove(Teredo);
        fake.IpHttpsFail = new System.Net.Sockets.SocketException(11001);
        fake.Now = 60_000;
        adapters.IsTunnel(11);
        fake.RunQueued();

        Assert.False(adapters.IsTransitionServer(IPAddress.Parse("65.54.227.120")));
        Assert.True(adapters.IsTransitionServer(IpHttpsServer));
    }

    [Fact]
    public void TheTeredoClientsPort_IsReadWithTheList_AndTheLastOneStaysWhenWindowsCantSay()
    {
        var fake = new FakeAdapters();
        fake.Adapters.AddRange([RealAdapter, Teredo]);
        fake.TeredoPort = 61964;
        var adapters = Read(fake);

        Assert.True(adapters.IsTeredoPort(61964));
        // Not the same port with its bytes the other way round, nor the one Teredo listens on
        // for multicast.
        Assert.False(adapters.IsTeredoPort(3314));
        Assert.False(adapters.IsTeredoPort(3544));

        fake.TeredoFail = new Win32Exception(1168);
        fake.Now = 60_000;
        adapters.IsTunnel(11);
        fake.RunQueued();
        Assert.True(adapters.IsTeredoPort(61964));

        // The client stops.
        fake.TeredoFail = null;
        fake.TeredoPort = null;
        fake.Now = 120_000;
        adapters.IsTunnel(11);
        fake.RunQueued();
        Assert.False(adapters.IsTeredoPort(61964));
    }

    [Fact]
    public void TheTeredoClientsPort_IsReadFromWindows()
    {
        // Most PCs have the client off, which reads as no port rather than an error.
        var port = TransitionServers.ReadTeredoPort();

        Assert.True(port is null or > 0);
    }

    [Theory]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", "65.54.227.120", "65.54.227.121")]
    [InlineData("2001:0:ffff:ffff::1", "255.255.255.255", null)]
    // Documentation, 6to4 and IPv4 addresses aren't Teredo's.
    [InlineData("2001:db8::1", null, null)]
    [InlineData("2002:c000:21b::c000:21b", null, null)]
    [InlineData("65.54.227.120", null, null)]
    public void TeredoServers_AreTheServerATeredoAddressNames_AndTheOneAfterIt(string address, string? server,
        string? secondary)
    {
        var expected = new[] { server, secondary }.OfType<string>().Select(IPAddress.Parse);

        Assert.Equal(expected, TransitionServers.TeredoServers(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("https://da.contoso.com:443/IPHTTPS", "da.contoso.com")]
    [InlineData(" https://203.0.113.50/IPHTTPS ", "203.0.113.50")]
    [InlineData("https://[2001:db8::50]:443/IPHTTPS", "2001:db8::50")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("da.contoso.com", null)]
    public void IpHttpsHost_IsTheHostOfTheUrlIpHelperConnectsTo(string? url, string? host)
    {
        Assert.Equal(host, TransitionServers.IpHttpsHost(url));
    }

    [Fact]
    public void TheIpHttpsServer_IsLookedUpByItsName_UnlessItsUrlHasTheAddress()
    {
        var looked = new List<string>();
        IPAddress[] Resolve(string host)
        {
            looked.Add(host);
            return [IPAddress.Parse("203.0.113.50")];
        }

        Assert.Equal([IPAddress.Parse("203.0.113.50")],
            TransitionServers.ReadIpHttps(() => "https://da.contoso.com/IPHTTPS", Resolve));
        Assert.Equal([IPAddress.Parse("198.51.100.7")],
            TransitionServers.ReadIpHttps(() => "https://198.51.100.7/IPHTTPS", Resolve));
        Assert.Empty(TransitionServers.ReadIpHttps(() => null, Resolve));
        Assert.Equal(["da.contoso.com"], looked);
    }

    [Fact]
    public void TheRealIpHttpsRead_ReadsWhatIpHelperIsSetTo()
    {
        // Most PCs have no IP-HTTPS URL, which reads as no server rather than failing.
        var servers = TransitionServers.ReadIpHttps();

        Assert.All(servers, server => Assert.NotEqual(IPAddress.Any, server));
    }

    [Fact]
    public void ACarrierThatOnlyReceives_KeepsItsTunnelCounted_ButOneNobodyAskedForStartsNothing()
    {
        var fake = new FakeAdapters();
        fake.Adapters.AddRange([RealAdapter, WireGuard]);
        var adapters = Read(fake);
        var sent = Ip(Pc, Server, 50, new byte[100]);
        var received = Ip(Server, Pc, 50, new byte[1400]);

        // ESP from a server nothing here sent to can come from anywhere.
        fake.Now = 5_000;
        adapters.SawUnparsed(received, 11, outbound: false);
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));

        // Once one has gone to it, what comes back keeps the tunnel counted: a stream that only
        // comes in, like a one-way UDP feed, sends nothing after the start.
        fake.Now = 6_000;
        adapters.SawUnparsed(sent, 11, outbound: true);
        fake.Now = 14_000;
        adapters.SawUnparsed(received, 11, outbound: false);
        fake.Now = 22_000;
        adapters.SawUnparsed(received, 11, outbound: false);
        fake.Now = 31_999;
        Assert.Equal(TunnelAdapters.Side.CountsHere, adapters.SideOf(40));
        fake.Now = 32_000;
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));

        // Quiet for a minute, it's forgotten, and what it sends after that starts nothing.
        fake.Now = 82_000;
        adapters.SawUnparsed(received, 11, outbound: false);
        Assert.Equal(TunnelAdapters.Side.CountedOnItsCarrier, adapters.SideOf(40));
    }

    [Fact]
    public void CarriedSource_ReadsWhatIpInIpAndPlainGreCarry()
    {
        static IPAddress? Source(byte[] packet)
        {
            Assert.True(TunnelAdapters.TryReadCarried(packet, out int protocol, out int offset));
            return TunnelAdapters.CarriedSource(packet, protocol, offset);
        }

        var inner = Inner("10.8.0.2", "10.20.0.5");
        Assert.Equal(IPAddress.Parse("10.8.0.2"), Source(Ip(Pc, Server, 4, inner)));
        Assert.Equal(IPAddress.Parse("fd00:8::2"), Source(Ip(Pc, Server, 41, Inner("fd00:8::2", "fd00:20::5"))));
        // With a checksum, a key and a sequence number ahead of it.
        Assert.Equal(IPAddress.Parse("10.8.0.2"), Source(Ip(Pc, Server, 47, Gre(0xB0, 0, 0x0800, inner))));

        // PPTP's GRE carries PPP, and ESP is encrypted.
        Assert.Null(Source(Ip(Pc, Server, 47, Gre(0x30, 1, 0x880B, inner))));
        Assert.Null(Source(Ip(Pc, Server, 50, inner)));
        // GRE that says IPv4 but carries something else, and IP in IP cut short.
        Assert.Null(Source(Ip(Pc, Server, 47, Gre(0, 0, 0x0800, Inner("fd00:8::2", "fd00:20::5")))));
        Assert.Null(Source(Ip(Pc, Server, 4, inner.AsSpan(0, 19).ToArray())));
        // Past the first fragment, what follows the header is the middle of the packet.
        var later = Ip(Pc, Server, 4, inner);
        BinaryPrimitives.WriteUInt16BigEndian(later.AsSpan(6), 185);
        Assert.Null(Source(later));
    }

    [Fact]
    public void RemoteEndPoint_ReadsTheServerOutOfAConnectionsStatus()
    {
        var status = new byte[WindowsVpnServers.RasConnStatusSize];
        Assert.Null(WindowsVpnServers.RemoteEndPoint(status));

        BinaryPrimitives.WriteInt32LittleEndian(status.AsSpan(584), 1);
        RasServer.GetAddressBytes().CopyTo(status, 588);
        Assert.Equal(RasServer, WindowsVpnServers.RemoteEndPoint(status));

        var v6 = IPAddress.Parse("2001:db8::20");
        BinaryPrimitives.WriteInt32LittleEndian(status.AsSpan(584), 2);
        v6.GetAddressBytes().CopyTo(status, 588);
        Assert.Equal(v6, WindowsVpnServers.RemoteEndPoint(status));

        // A connection still dialing has no address yet.
        Array.Clear(status, 588, 16);
        Assert.Null(WindowsVpnServers.RemoteEndPoint(status));
    }

    [Fact]
    public void TheRealRasRead_ListsTheServersOfWhatWindowsHasDialed()
    {
        // Nothing is dialed on a test PC, but RAS takes the structures at these sizes or fails.
        var servers = WindowsVpnServers.Read();

        Assert.All(servers, server => Assert.NotEqual(IPAddress.Any, server));
    }

    [Fact]
    public void TheRealList_GivesEachAdapterItsAddresses()
    {
        var loopback = TunnelAdapters.ReadAdapters().Where(adapter => adapter.Index == 1).ToList();

        Assert.Contains(loopback, adapter => adapter.Addresses?.Contains(IPAddress.Loopback) == true);
        Assert.Contains(loopback, adapter => adapter.Addresses?.Contains(IPAddress.IPv6Loopback) == true);
    }
}
