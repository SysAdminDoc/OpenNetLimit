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

    /// <summary>A ClientHello the size Chrome sends, with the name behind a 1.2 KB key share.</summary>
    private static byte[] Hello(string host)
    {
        static byte[] Sized(int lengthBytes, params byte[][] parts)
        {
            var body = parts.SelectMany(part => part).ToArray();
            return lengthBytes == 1 ? [(byte)body.Length, .. body] : [(byte)(body.Length >> 8), (byte)body.Length, .. body];
        }
        var serverName = Sized(2, [0], Sized(2, Encoding.ASCII.GetBytes(host)));
        var extensions = Sized(2, [0, 51], Sized(2, new byte[1200]), [0, 0], Sized(2, serverName), [0, 16], Sized(2, new byte[14]));
        byte[] body = [3, 3, .. new byte[32], .. Sized(1, new byte[32]), .. Sized(2, new byte[32]), .. Sized(1, [0]), .. extensions];
        byte[] handshake = [1, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
        return [0x16, 3, 1, .. Sized(2, handshake)];
    }

    /// <summary>What a rule on <c>*.example.com</c> lets through of the app's data, sent in these pieces.</summary>
    private static List<bool> Sent(byte[] data, int[] cuts, string? lookedUp, out IReadOnlyList<OpenConnection> open,
        string? thenLookedUp = null)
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
            interceptor.DnsCache.RecordMapping(Server, lookedUp, TimeSpan.FromMinutes(1));
        if (thenLookedUp is not null)
            interceptor.DnsCache.RecordMapping(Server, thenLookedUp, TimeSpan.FromMinutes(1));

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
