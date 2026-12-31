using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using Xunit;

namespace OpenNetLimit.Tests;

public class DnsDomainTests
{
    [Fact]
    public void MatchesDomain_NullFilter_MatchesAnything()
    {
        var rule = new BandwidthRule { ProcessName = "test", DnsDomainFilter = null };
        Assert.True(rule.MatchesDomain(null));
        Assert.True(rule.MatchesDomain("example.com"));
    }

    [Fact]
    public void MatchesDomain_ExactMatch()
    {
        var rule = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "cdn.example.com" };
        Assert.True(rule.MatchesDomain("cdn.example.com"));
        Assert.True(rule.MatchesDomain("CDN.EXAMPLE.COM"));
        Assert.False(rule.MatchesDomain("api.example.com"));
        Assert.False(rule.MatchesDomain("example.com"));
    }

    [Fact]
    public void MatchesDomain_WildcardSubdomain()
    {
        var rule = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "*.example.com" };
        Assert.True(rule.MatchesDomain("cdn.example.com"));
        Assert.True(rule.MatchesDomain("api.example.com"));
        Assert.True(rule.MatchesDomain("sub.cdn.example.com"));
        Assert.True(rule.MatchesDomain("example.com")); // bare domain also matches
        Assert.False(rule.MatchesDomain("example.org"));
        Assert.False(rule.MatchesDomain("notexample.com"));
    }

    [Fact]
    public void MatchesDomain_FilterSet_NullDomain_NoMatch()
    {
        var rule = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "*.example.com" };
        Assert.False(rule.MatchesDomain(null));
    }

    [Fact]
    public void DnsDomainCache_RecordAndLookup()
    {
        var cache = new DnsDomainCache();
        var ip = IPAddress.Parse("93.184.216.34");
        cache.RecordMapping(ip, "example.com");

        Assert.Equal("example.com", cache.LookupDomain(ip));
        Assert.Null(cache.LookupDomain(IPAddress.Parse("1.2.3.4")));
    }

    [Fact]
    public void ANameWithAShortTtl_IsKeptAnHour_AsOneAHelloCanOverrule()
    {
        long now = 0;
        var cache = new DnsDomainCache(() => now);
        var ip = IPAddress.Parse("104.16.1.1");
        var other = IPAddress.Parse("104.16.1.2");
        cache.RecordMapping(ip, "shop.example.org", TimeSpan.FromSeconds(30));
        cache.RecordMapping(other, "shop.example.org", TimeSpan.FromSeconds(30));
        Assert.False(cache.IsShared(ip));

        // An app that connects again from its own cache, ten minutes on.
        now += 10 * 60 * 1000;
        Assert.Equal("shop.example.org", cache.LookupDomain(ip));
        Assert.True(cache.IsShared(ip));
        // A newer lookup for another name replaces it at once, and isn't shared with it.
        cache.RecordMapping(other, "www.example.com", TimeSpan.FromSeconds(30));
        Assert.Equal(["www.example.com"], cache.LookupDomains(other));
        Assert.False(cache.IsShared(other));

        now = DnsDomainCache.KeptAtLeastMs;
        Assert.Null(cache.LookupDomain(ip));
        cache.PruneExpired();
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void DnsDomainCache_MultipleIPs_SameDomain()
    {
        var cache = new DnsDomainCache();
        cache.RecordMapping(IPAddress.Parse("1.1.1.1"), "cdn.example.com");
        cache.RecordMapping(IPAddress.Parse("1.1.1.2"), "cdn.example.com");

        Assert.Equal("cdn.example.com", cache.LookupDomain(IPAddress.Parse("1.1.1.1")));
        Assert.Equal("cdn.example.com", cache.LookupDomain(IPAddress.Parse("1.1.1.2")));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void DnsResponseParser_ParsesSimpleARecord()
    {
        // Minimal DNS response: 1 question, 1 A record answer for "test.com" → 1.2.3.4
        var data = BuildDnsResponse("test.com", IPAddress.Parse("1.2.3.4"));
        var records = DnsResponseParser.ParseResponse(data);

        Assert.Single(records);
        Assert.Equal("test.com", records[0].Domain);
        Assert.Equal(IPAddress.Parse("1.2.3.4"), records[0].Address);
    }

    [Fact]
    public void DnsResponseParser_IgnoresQueries()
    {
        // Build a query (QR=0)
        var data = new byte[12];
        // flags: QR=0 (query)
        data[2] = 0x00;
        var records = DnsResponseParser.ParseResponse(data);
        Assert.Empty(records);
    }

    [Fact]
    public void DnsResponseParser_HandlesEmptyPayload()
    {
        var records = DnsResponseParser.ParseResponse(ReadOnlySpan<byte>.Empty);
        Assert.Empty(records);
    }

    [Fact]
    public void Clone_PreservesDnsDomainFilter()
    {
        var rule = new BandwidthRule
        {
            ProcessName = "test",
            DnsDomainFilter = "*.cdn.example.com"
        };
        var clone = rule.Clone();
        Assert.Equal("*.cdn.example.com", clone.DnsDomainFilter);
    }

    [Fact]
    public void HasConnectionFilters_IncludesDnsDomainFilter()
    {
        var rule = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "example.com" };
        Assert.True(rule.HasConnectionFilters);
    }

    [Fact]
    public void DnsResponseParser_ParsesAAAARecord()
    {
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var data = BuildDnsResponseAAAA("test.com", ipv6);
        var records = DnsResponseParser.ParseResponse(data);

        Assert.Single(records);
        Assert.Equal("test.com", records[0].Domain);
        Assert.Equal(ipv6, records[0].Address);
    }

    [Fact]
    public void DnsResponseParser_TruncatedPayload_ReturnsEmpty()
    {
        // Valid header but truncated before answer section
        var data = new byte[12];
        data[2] = 0x81; // QR=1
        data[3] = 0x80; // RA=1
        data[7] = 1;    // ANCOUNT = 1
        var records = DnsResponseParser.ParseResponse(data);
        Assert.Empty(records);
    }

    [Fact]
    public void DnsResponseParser_InvalidPointer_ReturnsNull()
    {
        // Build a response with a pointer to offset 255 (way past payload)
        var data = new byte[20];
        data[2] = 0x81; data[3] = 0x80; // Flags: QR=1
        data[5] = 1; // QDCOUNT=1
        data[7] = 1; // ANCOUNT=1
        data[12] = 0xC0; // Compression pointer
        data[13] = 0xFF; // Points to offset 255 — way past end
        // Parser should handle this gracefully
        var records = DnsResponseParser.ParseResponse(data);
        // Should return empty or partial — not throw
        Assert.NotNull(records);
    }

    [Fact]
    public void DnsResponseParser_OversizedResponse_HandledGracefully()
    {
        // 65KB+ payload should not crash
        var data = new byte[70000];
        data[2] = 0x81; data[3] = 0x80;
        var records = DnsResponseParser.ParseResponse(data);
        Assert.NotNull(records);
    }

    [Fact]
    public void DnsResponseParser_ResolvesCnameAliasesForARecords()
    {
        var ip = IPAddress.Parse("142.250.72.206");
        var ms = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(ms);

        writer.Write((ushort)0x1234);
        writer.Write(SwapBytes((ushort)0x8180));
        writer.Write(SwapBytes((ushort)1)); // QDCOUNT
        writer.Write(SwapBytes((ushort)2)); // ANCOUNT (CNAME + A)
        writer.Write(SwapBytes((ushort)0));
        writer.Write(SwapBytes((ushort)0));

        // Question: www.youtube.com A
        WriteDnsName(writer, "www.youtube.com");
        writer.Write(SwapBytes((ushort)1));
        writer.Write(SwapBytes((ushort)1));

        // Answer 1: www.youtube.com CNAME youtube-ui.l.google.com
        WriteDnsName(writer, "www.youtube.com");
        writer.Write(SwapBytes((ushort)5)); // CNAME
        writer.Write(SwapBytes((ushort)1));
        writer.Write(SwapBytes((uint)300));
        var cnameTarget = new System.IO.MemoryStream();
        WriteDnsName(new System.IO.BinaryWriter(cnameTarget), "youtube-ui.l.google.com");
        var targetBytes = cnameTarget.ToArray();
        writer.Write(SwapBytes((ushort)targetBytes.Length));
        writer.Write(targetBytes);

        // Answer 2: youtube-ui.l.google.com A 142.250.72.206
        WriteDnsName(writer, "youtube-ui.l.google.com");
        writer.Write(SwapBytes((ushort)1)); // A
        writer.Write(SwapBytes((ushort)1));
        writer.Write(SwapBytes((uint)300));
        writer.Write(SwapBytes((ushort)4));
        writer.Write(ip.GetAddressBytes());

        var records = DnsResponseParser.ParseResponse(ms.ToArray());
        Assert.Contains(records, r => r.Domain == "www.youtube.com" && r.Address.Equals(ip) && r.IsAlias);
        Assert.Contains(records, r => r.Domain == "youtube-ui.l.google.com" && r.Address.Equals(ip) && !r.IsAlias);
        // The address record's own name comes last, so a cache written record by record keeps it.
        Assert.Equal("youtube-ui.l.google.com", records[^1].Domain);

        var cache = new DnsDomainCache();
        cache.RecordResponse(records);
        Assert.Equal("youtube-ui.l.google.com", cache.LookupDomain(ip));
        Assert.Equal(new[] { "youtube-ui.l.google.com", "www.youtube.com" }, cache.LookupDomains(ip)!);

        // A rule on either name matches the address.
        var names = cache.LookupDomains(ip);
        var onAlias = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "www.youtube.com" };
        var onCanonical = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "*.google.com" };
        var onOther = new BandwidthRule { ProcessName = "test", DnsDomainFilter = "example.com" };
        Assert.True(onAlias.MatchesDomain(cache.LookupDomain(ip), names));
        Assert.True(onCanonical.MatchesDomain(cache.LookupDomain(ip), names));
        Assert.False(onOther.MatchesDomain(cache.LookupDomain(ip), names));
        Assert.False(onAlias.MatchesDomain(cache.LookupDomain(ip)));
    }

    [Fact]
    public void DnsResponseParser_ManyAliasesForManyAddresses_StaysWithinItsCaps()
    {
        // 200 aliases all pointing at one name with 100 addresses: once every alias went with
        // every address, 20,000 records from one packet.
        const int aliasCount = 200;
        const int addressCount = 100;
        var ms = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(ms);
        writer.Write((ushort)0x1234);
        writer.Write(SwapBytes((ushort)0x8180));
        writer.Write(SwapBytes((ushort)0)); // QDCOUNT
        writer.Write(SwapBytes((ushort)(aliasCount + addressCount)));
        writer.Write(SwapBytes((ushort)0));
        writer.Write(SwapBytes((ushort)0));

        var target = new System.IO.MemoryStream();
        WriteDnsName(new System.IO.BinaryWriter(target), "cdn.example.net");
        var targetBytes = target.ToArray();
        for (int i = 0; i < aliasCount; i++)
        {
            WriteDnsName(writer, $"a{i}.example.com");
            writer.Write(SwapBytes((ushort)5)); // CNAME
            writer.Write(SwapBytes((ushort)1));
            writer.Write(SwapBytes((uint)300));
            writer.Write(SwapBytes((ushort)targetBytes.Length));
            writer.Write(targetBytes);
        }
        for (int i = 0; i < addressCount; i++)
        {
            WriteDnsName(writer, "cdn.example.net");
            writer.Write(SwapBytes((ushort)1)); // A
            writer.Write(SwapBytes((ushort)1));
            writer.Write(SwapBytes((uint)300));
            writer.Write(SwapBytes((ushort)4));
            writer.Write(new byte[] { 10, 0, (byte)(i >> 8), (byte)i });
        }

        var records = DnsResponseParser.ParseResponse(ms.ToArray());

        Assert.True(records.Count <= DnsResponseParser.MaxRecords);
        Assert.All(records.GroupBy(r => r.Address), group =>
        {
            Assert.True(group.Count(r => r.IsAlias) <= DnsResponseParser.MaxAliasesPerAddress);
            // Every address that made it in has its own record, last of its group.
            Assert.Equal("cdn.example.net", group.Last().Domain);
            Assert.False(group.Last().IsAlias);
        });

        var cache = new DnsDomainCache();
        cache.RecordResponse(records);
        var first = new IPAddress(new byte[] { 10, 0, 0, 0 });
        Assert.Equal("cdn.example.net", cache.LookupDomain(first));
        Assert.True(cache.LookupDomains(first)!.Count <= DnsDomainCache.MaxNamesPerAddress);
    }

    [Fact]
    public void DnsResponseParser_NamesPointedAtOverAndOver_StayWithinDnsLimits()
    {
        // One long name and thousands of records that each point back at it, every one of them
        // once built out to its full length.
        var ms = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(ms);
        const int recordCount = 3000;
        writer.Write((ushort)0x1234);
        writer.Write(SwapBytes((ushort)0x8180));
        writer.Write(SwapBytes((ushort)0));
        writer.Write(SwapBytes((ushort)(recordCount + 1)));
        writer.Write(SwapBytes((ushort)0));
        writer.Write(SwapBytes((ushort)0));
        void Address(int i)
        {
            writer.Write(SwapBytes((ushort)1));
            writer.Write(SwapBytes((ushort)1));
            writer.Write(SwapBytes((uint)300));
            writer.Write(SwapBytes((ushort)4));
            writer.Write(new byte[] { 10, 0, (byte)(i >> 8), (byte)i });
        }
        WriteDnsName(writer, "short.example");
        Address(0);
        int longName = (int)ms.Position;
        WriteDnsName(writer, string.Join('.', Enumerable.Repeat(new string('a', 60), 80)));
        Address(1);
        for (int i = 2; i < recordCount; i++)
        {
            writer.Write(SwapBytes((ushort)(0xC000 | longName)));
            Address(i);
        }

        var records = DnsResponseParser.ParseResponse(ms.ToArray());

        Assert.Equal("short.example", Assert.Single(records).Domain);
    }

    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.27");
    private static readonly IPAddress Resolver = IPAddress.Parse("1.1.1.1");

    [Fact]
    public void AnAnswer_CountsOnlyFromTheServerAndToThePortTheLookupUsed_WithItsIdAndName()
    {
        var cache = new DnsDomainCache();
        cache.RecordQuery(Pc, 51000, Resolver, Query(0x0101, "example.com"));

        // Another port, another server, another id or another name: each is someone's guess.
        Assert.False(cache.RecordAnswer(Pc, 51001, Resolver, Answer(0x0101, "example.com", IPAddress.Parse("10.0.0.1"))));
        Assert.False(cache.RecordAnswer(Pc, 51000, IPAddress.Parse("8.8.8.8"),
            Answer(0x0101, "example.com", IPAddress.Parse("10.0.0.2"))));
        Assert.False(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0102, "example.com", IPAddress.Parse("10.0.0.3"))));
        Assert.False(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0101, "bank.example", IPAddress.Parse("10.0.0.4"))));
        Assert.Equal(0, cache.Count);

        // The real one still gets through after them, in any case, as resolvers that mix the
        // case of a name send it back.
        Assert.True(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0101, "Example.COM", IPAddress.Parse("93.184.216.34"))));
        Assert.Equal("Example.COM", cache.LookupDomain(IPAddress.Parse("93.184.216.34")));
    }

    [Fact]
    public void AnAnswer_IsTakenOncePerLookup()
    {
        var cache = new DnsDomainCache();
        cache.RecordQuery(Pc, 51000, Resolver, Query(0x0101, "example.com"));

        Assert.True(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0101, "example.com", IPAddress.Parse("93.184.216.34"))));
        Assert.False(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0101, "example.com", IPAddress.Parse("10.6.6.6"))));

        Assert.Null(cache.LookupDomain(IPAddress.Parse("10.6.6.6")));
        Assert.Equal(0, cache.PendingQueries);
    }

    [Fact]
    public void ALookupUnansweredForFifteenSeconds_IsForgotten()
    {
        long now = 1_000;
        var cache = new DnsDomainCache(() => now);
        cache.RecordQuery(Pc, 51000, Resolver, Query(0x0101, "late.example"));
        cache.RecordQuery(Pc, 51002, Resolver, Query(0x0202, "slow.example"));

        now += DnsDomainCache.QueryWaitMs - 1;
        Assert.True(cache.RecordAnswer(Pc, 51002, Resolver, Answer(0x0202, "slow.example", IPAddress.Parse("10.0.0.2"))));
        now += 1;
        Assert.False(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0101, "late.example", IPAddress.Parse("10.0.0.1"))));
    }

    [Fact]
    public void RecordsTheQuestionDoesntLeadTo_AreLeftOut()
    {
        var cache = new DnsDomainCache();
        cache.RecordQuery(Pc, 51000, Resolver, Query(0x0101, "www.example.com"));
        var answer = Message(0x0101, response: true, "www.example.com",
            ("www.example.com", 5, Name("edge.example.net")),
            ("edge.example.net", 1, new byte[] { 93, 184, 216, 34 }),
            ("bank.example", 1, new byte[] { 10, 6, 6, 6 }),
            ("bank.example", 1, new byte[] { 93, 184, 216, 35 }));

        Assert.True(cache.RecordAnswer(Pc, 51000, Resolver, answer));

        Assert.Equal(new[] { "edge.example.net", "www.example.com" }, cache.LookupDomains(IPAddress.Parse("93.184.216.34"))!);
        Assert.Null(cache.LookupDomain(IPAddress.Parse("10.6.6.6")));
        Assert.Null(cache.LookupDomain(IPAddress.Parse("93.184.216.35")));
    }

    [Fact]
    public void LookupsWaitingForAnAnswer_StayBounded()
    {
        var cache = new DnsDomainCache();
        for (int i = 0; i < DnsDomainCache.MaxPendingQueries * 4; i++)
            cache.RecordQuery(Pc, 1024 + i, Resolver, Query((ushort)i, $"n{i}.example"));

        Assert.InRange(cache.PendingQueries, 1, DnsDomainCache.MaxPendingQueries);
        // The newest lookup is never the one pushed out.
        int last = DnsDomainCache.MaxPendingQueries * 4 - 1;
        Assert.True(cache.RecordAnswer(Pc, 1024 + last, Resolver, Answer((ushort)last, $"n{last}.example",
            IPAddress.Parse("10.0.0.1"))));
    }

    [Fact]
    public void AnswersAndMessagesWithoutOneQuestion_AreNoLookups()
    {
        var cache = new DnsDomainCache();
        cache.RecordQuery(Pc, 51000, Resolver, Answer(0x0101, "example.com", IPAddress.Parse("10.0.0.1")));
        cache.RecordQuery(Pc, 51001, Resolver, new byte[12]);

        Assert.Equal(0, cache.PendingQueries);
        Assert.False(cache.RecordAnswer(Pc, 51000, Resolver, Answer(0x0101, "example.com", IPAddress.Parse("10.0.0.1"))));
    }

    internal static byte[] Query(ushort id, string name) => Message(id, response: false, name);

    internal static byte[] Answer(ushort id, string name, IPAddress address) =>
        Message(id, response: true, name, (name, (ushort)(address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 1 : 28),
            address.GetAddressBytes()));

    /// <summary>A DNS message asking about <paramref name="question"/>, with these answers, without name compression.</summary>
    internal static byte[] Message(ushort id, bool response, string question, params (string Name, ushort Type, byte[] Data)[] answers)
    {
        var ms = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(ms);
        writer.Write(SwapBytes(id));
        writer.Write(SwapBytes((ushort)(response ? 0x8180 : 0x0100)));
        writer.Write(SwapBytes((ushort)1));
        writer.Write(SwapBytes((ushort)answers.Length));
        writer.Write(SwapBytes((ushort)0));
        writer.Write(SwapBytes((ushort)0));
        WriteDnsName(writer, question);
        writer.Write(SwapBytes((ushort)1));
        writer.Write(SwapBytes((ushort)1));
        foreach (var (name, type, data) in answers)
        {
            WriteDnsName(writer, name);
            writer.Write(SwapBytes(type));
            writer.Write(SwapBytes((ushort)1));
            writer.Write(SwapBytes((uint)300));
            writer.Write(SwapBytes((ushort)data.Length));
            writer.Write(data);
        }
        return ms.ToArray();
    }

    private static byte[] Name(string name)
    {
        var ms = new System.IO.MemoryStream();
        WriteDnsName(new System.IO.BinaryWriter(ms), name);
        return ms.ToArray();
    }

    private static byte[] BuildDnsResponseAAAA(string domain, IPAddress ipv6)
    {
        var ms = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(ms);

        writer.Write((ushort)0x1234);
        writer.Write(SwapBytes((ushort)0x8180));
        writer.Write(SwapBytes((ushort)1)); // QDCOUNT
        writer.Write(SwapBytes((ushort)1)); // ANCOUNT
        writer.Write(SwapBytes((ushort)0));
        writer.Write(SwapBytes((ushort)0));

        WriteDnsName(writer, domain);
        writer.Write(SwapBytes((ushort)28)); // QTYPE AAAA
        writer.Write(SwapBytes((ushort)1));

        WriteDnsName(writer, domain);
        writer.Write(SwapBytes((ushort)28));   // TYPE AAAA
        writer.Write(SwapBytes((ushort)1));    // CLASS IN
        writer.Write(SwapBytes((uint)300));    // TTL
        writer.Write(SwapBytes((ushort)16));   // RDLENGTH
        writer.Write(ipv6.GetAddressBytes());  // RDATA

        return ms.ToArray();
    }

    internal static byte[] BuildDnsResponse(string domain, IPAddress ip)
    {
        var ms = new System.IO.MemoryStream();
        var writer = new System.IO.BinaryWriter(ms);

        // Header
        writer.Write((ushort)0x1234); // ID
        writer.Write(SwapBytes((ushort)0x8180)); // Flags: QR=1, RD=1, RA=1
        writer.Write(SwapBytes((ushort)1)); // QDCOUNT
        writer.Write(SwapBytes((ushort)1)); // ANCOUNT
        writer.Write(SwapBytes((ushort)0)); // NSCOUNT
        writer.Write(SwapBytes((ushort)0)); // ARCOUNT

        // Question section
        WriteDnsName(writer, domain);
        writer.Write(SwapBytes((ushort)1)); // QTYPE A
        writer.Write(SwapBytes((ushort)1)); // QCLASS IN

        // Answer section
        WriteDnsName(writer, domain);
        writer.Write(SwapBytes((ushort)1));    // TYPE A
        writer.Write(SwapBytes((ushort)1));    // CLASS IN
        writer.Write(SwapBytes((uint)300));    // TTL
        writer.Write(SwapBytes((ushort)4));    // RDLENGTH
        writer.Write(ip.GetAddressBytes());    // RDATA

        return ms.ToArray();
    }

    private static void WriteDnsName(System.IO.BinaryWriter writer, string name)
    {
        foreach (var part in name.Split('.'))
        {
            writer.Write((byte)part.Length);
            foreach (var c in part)
                writer.Write((byte)c);
        }
        writer.Write((byte)0);
    }

    private static ushort SwapBytes(ushort value) =>
        (ushort)((value >> 8) | (value << 8));

    private static uint SwapBytes(uint value) =>
        ((value >> 24) & 0xFF) |
        ((value >> 8) & 0xFF00) |
        ((value << 8) & 0xFF0000) |
        ((value << 24) & 0xFF000000);
}
