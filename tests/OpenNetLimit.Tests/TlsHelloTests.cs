using System.Buffers.Binary;
using System.Net;
using System.Text;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class TlsHelloTests
{
    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");
    private const uint FirstByte = uint.MaxValue - 300;

    /// <summary>
    /// A ClientHello the size Chrome sends, with the name behind a 1.2 KB key share, and an
    /// Encrypted Client Hello extension before or after the name when asked for.
    /// </summary>
    internal static byte[] Hello(string host, bool? echFirst = null)
    {
        static byte[] Sized(int lengthBytes, params byte[][] parts)
        {
            var body = parts.SelectMany(part => part).ToArray();
            return lengthBytes == 1 ? [(byte)body.Length, .. body] : [(byte)(body.Length >> 8), (byte)body.Length, .. body];
        }
        var serverName = Sized(2, [0], Sized(2, Encoding.ASCII.GetBytes(host)));
        byte[] ech = echFirst is null ? [] : [0xfe, 0x0d, .. Sized(2, new byte[200])];
        var extensions = Sized(2, [0, 51], Sized(2, new byte[1200]), echFirst == true ? ech : [], [0, 0], Sized(2, serverName),
            echFirst == false ? ech : [], [0, 16], Sized(2, new byte[14]));
        byte[] body = [3, 3, .. new byte[32], .. Sized(1, new byte[32]), .. Sized(2, new byte[32]), .. Sized(1, [0]), .. extensions];
        byte[] handshake = [1, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
        return [0x16, 3, 1, .. Sized(2, handshake)];
    }

    /// <summary>What a rule on <c>*.example.com</c> lets through of the app's data, sent in these pieces.</summary>
    /// <param name="lookedUpBy">The program that made the lookups. The browser is 4242; 0 means not known.</param>
    private static List<bool> Sent(byte[] data, int[] cuts, string? lookedUp, out IReadOnlyList<OpenConnection> open,
        string? thenLookedUp = null, uint lookedUpBy = 0)
    {
        var flow = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
        var flows = new FlowTracker();
        flows.RegisterFlow(flow, 4242, "browser", null);
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "browser", Action = RuleAction.Block, DnsDomainFilter = "*.example.com" });
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        interceptor.SendReset = (_, _) => { };
        if (lookedUp is not null)
            interceptor.DnsCache.RecordMapping(Server, lookedUp, TimeSpan.FromMinutes(1), lookedUpBy);
        if (thenLookedUp is not null)
            interceptor.DnsCache.RecordMapping(Server, thenLookedUp, TimeSpan.FromMinutes(1), lookedUpBy);

        var passed = new List<bool>();
        for (int i = 0; i + 1 < cuts.Length; i++)
        {
            var packet = WinDivertInterceptorTests.Ipv4Tcp(Pc, 50123, Server, 443, cuts[i + 1] - cuts[i]);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(24), unchecked(FirstByte + (uint)cuts[i]));
            data.AsSpan(cuts[i], cuts[i + 1] - cuts[i]).CopyTo(packet.AsSpan(40));
            var address = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };
            passed.Add(interceptor.ProcessNetworkPacket(packet, address));
            // Sent again, it says nothing new.
            passed.Add(interceptor.ProcessNetworkPacket(packet, address));
        }
        open = WinDivertInterceptor.OpenConnections(flows.GetActiveConnections(), interceptor.DnsCache);
        return passed;
    }

    [Fact]
    public void ADomainRule_GoesByTheNameInTheHello_WhenNoLookupGaveOne()
    {
        var hello = Hello("www.example.com");
        int end = hello.Length;

        Assert.Equal([false, false], Sent(hello, [0, end], lookedUp: null, out var open));
        Assert.Equal("www.example.com", Assert.Single(open).RemoteHost);
        // In three packets, the name in two of them. The rule has it once it's whole.
        int inTheName = hello.AsSpan().IndexOf("example"u8);
        Assert.Equal([true, true, true, true, false, false], Sent(hello, [0, 700, inTheName, end], lookedUp: null, out _));

        Assert.Equal([true, true], Sent(Hello("www.example.org"), [0, end], lookedUp: null, out _));
        // A lookup that was seen has the say, as before.
        Assert.Equal([true, true], Sent(hello, [0, end], lookedUp: "cdn.example.net", out _));
    }

    [Fact]
    public void TwoNamesOnOneAddress_TheHelloSaysWhichSiteTheConnectionIsFor()
    {
        int end = Hello("www.example.com").Length;

        // The last lookup was for another site on the same address.
        Assert.Equal([false, false], Sent(Hello("www.example.com"), [0, end], lookedUp: "www.example.com", out var open,
            thenLookedUp: "shop.example.org"));
        Assert.Equal("www.example.com", Assert.Single(open).RemoteHost);
        Assert.Equal([true, true], Sent(Hello("shop.example.org"), [0, Hello("shop.example.org").Length],
            lookedUp: "shop.example.org", out _, thenLookedUp: "www.example.com"));
    }

    [Fact]
    public void AnAliasALookupWentThrough_BlocksOnlyAConnectionWhoseHelloSaysIt()
    {
        // gist.github.com is an alias of github.com, which has the address.
        DnsRecord[] lookup = [new("gist.github.com", Server, TimeSpan.FromMinutes(1), IsAlias: true),
            new("github.com", Server, TimeSpan.FromMinutes(1))];

        // The handshake, then the hello in two pieces, then the same hello over QUIC, then a UDP
        // datagram that isn't QUIC, all to the same address.
        List<bool> Sent(string helloSays, bool? echFirst, out IReadOnlyList<OpenConnection> open)
        {
            var tcp = new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443);
            var flows = new FlowTracker();
            flows.RegisterFlow(tcp, 4242, "browser", null);
            flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 50124, Server, 443), 4242, "browser", null);
            flows.RegisterFlow(new FlowKey(TransportProtocol.Udp, Pc, 50125, Server, 443), 4242, "browser", null);
            var rules = new RuleEngine();
            rules.AddRule(new BandwidthRule { ProcessName = "browser", Action = RuleAction.Block, DnsDomainFilter = "gist.github.com" });
            using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
            using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
                new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
            interceptor.SendReset = (_, _) => { };
            interceptor.DnsCache.RecordResponse(lookup);
            var outbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true };
            var inbound = new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = false };

            var syn = WinDivertInterceptorTests.Ipv4Tcp(Pc, 50123, Server, 443, 0);
            syn[33] = 0x02;
            var synAck = WinDivertInterceptorTests.Ipv4Tcp(Server, 443, Pc, 50123, 0);
            synAck[33] = 0x12;
            var passed = new List<bool> { interceptor.ProcessNetworkPacket(syn, outbound), interceptor.ProcessNetworkPacket(synAck, inbound) };
            var hello = Hello(helloSays, echFirst);
            foreach (var (from, to) in new[] { (0, 700), (700, hello.Length) })
            {
                var packet = WinDivertInterceptorTests.Ipv4Tcp(Pc, 50123, Server, 443, to - from);
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(24), unchecked(FirstByte + (uint)from));
                hello.AsSpan(from, to - from).CopyTo(packet.AsSpan(40));
                passed.Add(interceptor.ProcessNetworkPacket(packet, outbound));
            }
            var quic = QuicInitialTests.Initial(0, QuicInitialTests.Crypto(0, hello[5..]));
            passed.Add(interceptor.ProcessNetworkPacket(WinDivertInterceptorTests.Ipv4Udp(Pc, 50124, Server, 443, quic), outbound));
            passed.Add(interceptor.ProcessNetworkPacket(WinDivertInterceptorTests.Ipv4Udp(Pc, 50125, Server, 443, new byte[100]), outbound));
            open = WinDivertInterceptor.OpenConnections(flows.GetActiveConnections(), interceptor.DnsCache);
            return passed;
        }

        // Browsers put a dummy ECH extension in an ordinary hello, and its name still tells the two apart.
        foreach (bool? echFirst in new bool?[] { null, false })
        {
            // The rule waits for the hello, and the one for the site the CNAME led to goes by, over QUIC too.
            Assert.Equal([true, true, true, true, true, false], Sent("github.com", echFirst, out var open));
            Assert.Contains(open, connection => connection.RemoteHost == "github.com");
            // The one for the alias is stopped at the hello. A datagram with no hello goes by the lookup's names.
            Assert.Equal([true, true, true, false, false, false], Sent("gist.github.com", echFirst, out _));
        }
    }

    [Fact]
    public void TheSweepThatClosesBlockedConnections_WaitsForTheHelloOnASharedAddress()
    {
        DnsRecord[] lookup = [new("gist.github.com", Server, TimeSpan.FromMinutes(1), IsAlias: true),
            new("github.com", Server, TimeSpan.FromMinutes(1))];
        var flows = new FlowTracker();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, Pc, 50123, Server, 443), 4242, "browser", null);
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "browser", Action = RuleAction.Block, DnsDomainFilter = "gist.github.com" });
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        using var interceptor = new WinDivertInterceptor(flows, new ProcessRateLimiter(), rules, monitor,
            new DriverPreflightTests.FakeDriverService(), new FakeServiceHosts());
        int resets = 0;
        interceptor.SendReset = (_, addrs) => resets += addrs.Length;
        interceptor.DnsCache.RecordResponse(lookup);
        var syn = WinDivertInterceptorTests.Ipv4Tcp(Pc, 50123, Server, 443, 0);
        syn[33] = 0x02;
        var synAck = WinDivertInterceptorTests.Ipv4Tcp(Server, 443, Pc, 50123, 0);
        synAck[33] = 0x12;
        Assert.True(interceptor.ProcessNetworkPacket(syn, new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = true }));
        Assert.True(interceptor.ProcessNetworkPacket(synAck, new WinDivertAddress { Layer = WinDivert.Layer.Network, Outbound = false }));

        // Set up, with its hello still to come: it may be for github.com, which the rule leaves alone.
        interceptor.CloseBlockedConnections();
        Assert.Equal(0, resets);
    }

    [Fact]
    public void AnEncryptedHello_KeepsTheNameALookupGave_AndNamesOnlyWhatNoLookupNamed()
    {
        foreach (bool echFirst in new[] { true, false })
        {
            var hello = Hello("cloudflare-ech.com", echFirst);
            // Two sites on one address, so the hello is read. Its outer name is the provider's, not the site's.
            Assert.Equal([false, false], Sent(hello, [0, hello.Length], lookedUp: "shop.example.org", out var open,
                thenLookedUp: "www.example.com"));
            Assert.Equal("www.example.com", Assert.Single(open).RemoteHost);

            // Chrome sends a dummy ECH extension with an ordinary hello, so with no lookup the name still counts.
            var plain = Hello("www.example.com", echFirst);
            Assert.Equal([false, false], Sent(plain, [0, plain.Length], lookedUp: null, out open));
            Assert.Equal("www.example.com", Assert.Single(open).RemoteHost);
        }
    }

    [Fact]
    public void AnEncryptedHello_GoesByItsOwnName_WhenAnotherProgramMadeTheLookup()
    {
        // With secure DNS on the browser's lookups go unseen, so the last one for a shared address can be
        // another program's, for other sites. The dummy ECH extension doesn't make those names the connection's.
        var hello = Hello("www.example.com", echFirst: false);
        Assert.Equal([false, false], Sent(hello, [0, hello.Length], lookedUp: "shop.example.org", out var open,
            thenLookedUp: "news.example.org", lookedUpBy: 777));
        Assert.Equal("www.example.com", Assert.Single(open).RemoteHost);

        // The browser's own lookup still has the say over a provider's name.
        var outer = Hello("cloudflare-ech.com", echFirst: false);
        Assert.Equal([true, true], Sent(outer, [0, outer.Length], lookedUp: "shop.example.org", out _,
            thenLookedUp: "news.example.org", lookedUpBy: 4242));
    }

    [Fact]
    public void DataThatIsntAWholeHello_GivesNoNameAndNoError()
    {
        static string? NameIn(byte[] data)
        {
            var read = new TlsHello();
            read.Read(new TcpSegment(1, 1, TcpSegment.Ack, data.Length), data, out var name);
            return name;
        }
        var hello = Hello("www.example.com");
        Assert.Equal("www.example.com", NameIn(hello));
        int nameEnds = hello.AsSpan().IndexOf("www.example.com"u8) + "www.example.com".Length;
        for (int length = 1; length < nameEnds; length++)
            Assert.Null(NameIn(hello[..length]));

        // Any byte can be anything. A length that's wrong hides the name or cuts it short, and reads nothing past the end.
        for (int at = 0; at < nameEnds; at++)
        {
            foreach (byte value in new byte[] { 0, 1, 0x7F, 0xFF })
            {
                var broken = (byte[])hello.Clone();
                broken[at] = value;
                _ = NameIn(broken);
                _ = NameIn(broken[..nameEnds]);
            }
        }
        Assert.Null(NameIn(Hello("203.0.113.9")));
        Assert.Null(NameIn(Hello("a b.example.com")));

        // One that never ends is given up on.
        var endless = new TlsHello();
        var start = Hello("www.example.com")[..1000];
        Assert.False(endless.Read(new TcpSegment(1, 1, TcpSegment.Ack, start.Length), start, out _));
        int more = 0;
        while (!endless.Read(new TcpSegment(1001 + (uint)more, 1, TcpSegment.Ack, 1), new byte[1], out var none))
        {
            Assert.Null(none);
            Assert.InRange(++more, 1, TlsHello.MaxPackets);
        }
    }
}
