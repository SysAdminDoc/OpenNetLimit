using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class EtwDnsWatcherTests
{
    [Fact]
    public void NativeEtwStructSizes_MatchWindowsX64Abi()
    {
        if (!Environment.Is64BitProcess)
            return;

        Assert.Equal(48, Marshal.SizeOf<WindowsEtwNative.WNODE_HEADER>());
        Assert.Equal(120, Marshal.SizeOf<WindowsEtwNative.EVENT_TRACE_PROPERTIES>());
        Assert.Equal(16, Marshal.SizeOf<WindowsEtwNative.EVENT_DESCRIPTOR>());
        Assert.Equal(80, Marshal.SizeOf<WindowsEtwNative.EVENT_HEADER>());
        Assert.Equal(112, Marshal.SizeOf<WindowsEtwNative.EVENT_RECORD>());
        Assert.Equal(88, Marshal.SizeOf<WindowsEtwNative.EVENT_TRACE>());
        Assert.Equal(280, Marshal.SizeOf<WindowsEtwNative.TRACE_LOGFILE_HEADER>());
        Assert.Equal(448, Marshal.SizeOf<WindowsEtwNative.EVENT_TRACE_LOGFILEW>());
    }

    [Fact]
    public void TryParseEvent3006_ParsesValidPayloadAndRejectsTruncated()
    {
        var payload = BuildEvent3006Payload(
            queryName: "api.github.com.",
            queryType: 1,
            queryOptions: 0x1040000000000UL,
            serverList: "1.1.1.1;8.8.8.8",
            isNetworkQuery: 1,
            networkQueryIndex: 0,
            interfaceIndex: 12,
            isAsyncQuery: 1);

        Assert.True(EtwDnsParser.TryParseEvent3006(payload, out var parsed));
        Assert.Equal("api.github.com", parsed.QueryName);
        Assert.Equal(1u, parsed.QueryType);
        Assert.Equal(0x1040000000000UL, parsed.QueryOptions);
        Assert.Equal("1.1.1.1;8.8.8.8", parsed.ServerList);
        Assert.Equal(1u, parsed.IsNetworkQuery);
        Assert.Equal(12u, parsed.InterfaceIndex);
        Assert.Equal(1u, parsed.IsAsyncQuery);

        Assert.False(EtwDnsParser.TryParseEvent3006(payload[..10], out _));
        Assert.False(EtwDnsParser.TryParseEvent3006(ReadOnlySpan<byte>.Empty, out _));
    }

    [Fact]
    public void TryParseEvent3008_ParsesValidPayloadAndRejectsTruncated()
    {
        var payload = BuildEvent3008Payload(
            queryName: "www.example.com.",
            queryType: 28,
            queryOptions: 0x0001UL,
            queryStatus: 0,
            queryResults: "type:  5 cdn.example.net;::ffff:93.184.216.34;2606:2800:220:1:248:1893:25c8:1946;");

        Assert.True(EtwDnsParser.TryParseEvent3008(payload, out var parsed));
        Assert.Equal("www.example.com", parsed.QueryName);
        Assert.Equal(28u, parsed.QueryType);
        Assert.Equal(0u, parsed.QueryStatus);
        Assert.Contains("cdn.example.net", parsed.QueryResults);

        Assert.False(EtwDnsParser.TryParseEvent3008(payload[..^4], out _));
    }

    [Fact]
    public void ParseQueryResults_HandlesIpv4Ipv6MappedIpv6TypedAndMultiAnswerCnames()
    {
        var records = EtwDnsParser.ParseQueryResults(
            "www.example.com.",
            "type:  5 edge.cdn.net.;type: 5 origin.cdn.net;::ffff:93.184.216.34;type: 1 93.184.216.35;type: 28 2606:2800:220:1:248:1893:25c8:1946;type: 65 ignored;0.0.0.0;::;");

        var cache = new DnsDomainCache();
        cache.RecordResponse(records);

        var ipv4Mapped = IPAddress.Parse("93.184.216.34");
        var ipv4Typed = IPAddress.Parse("93.184.216.35");
        var ipv6 = IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946");

        Assert.Equal("www.example.com", cache.LookupDomain(ipv4Mapped));
        Assert.Equal("www.example.com", cache.LookupDomain(ipv4Typed));
        Assert.Equal("www.example.com", cache.LookupDomain(ipv6));

        var domains = cache.LookupDomains(ipv4Mapped);
        Assert.NotNull(domains);
        Assert.Contains("www.example.com", domains);
        Assert.Contains("edge.cdn.net", domains);
        Assert.Contains("origin.cdn.net", domains);

        // Unspecified addresses are ignored.
        Assert.Null(cache.LookupDomain(IPAddress.Any));
        Assert.Null(cache.LookupDomain(IPAddress.IPv6Any));

        // Verify rule matching works on both requested hostname and CNAME alias.
        var ruleOnPrimary = new BandwidthRule { ProcessName = "chrome", DnsDomainFilter = "*.example.com" };
        var ruleOnAlias = new BandwidthRule { ProcessName = "chrome", DnsDomainFilter = "*.cdn.net" };
        Assert.True(ruleOnPrimary.MatchesDomain(cache.LookupDomain(ipv4Mapped), domains));
        Assert.True(ruleOnAlias.MatchesDomain(cache.LookupDomain(ipv4Mapped), domains));
    }

    [Fact]
    public void ParseQueryResults_RejectsIpLiteralsShorthandIpv4AndStripsIpv6ScopeId()
    {
        Assert.Empty(EtwDnsParser.ParseQueryResults("1.1.1.1", "1.1.1.1;"));
        Assert.Empty(EtwDnsParser.ParseQueryResults("", "1.2.3.4;"));
        Assert.Empty(EtwDnsParser.ParseQueryResults("example.com", "type: 5 alias.only;type: 16 txt=hello;"));

        // Bare integers and shorthand IPv4 must be rejected so malformed tokens aren't cached as 0.0.0.42.
        Assert.Empty(EtwDnsParser.ParseQueryResults("example.com", "42;10.1;type: 1 12345;"));

        // IPv6 scope IDs (e.g. fe80::1%12) are stripped so lookups from packet headers (ScopeId == 0) hit.
        var scopedRecords = EtwDnsParser.ParseQueryResults("printer.local", "fe80::1%12;");
        var record = Assert.Single(scopedRecords);
        Assert.Equal(0, record.Address.ScopeId);

        var cache = new DnsDomainCache();
        cache.RecordResponse(scopedRecords);
        Assert.Equal("printer.local", cache.LookupDomain(IPAddress.Parse("fe80::1")));
    }

    [Fact]
    public void EtwDnsWatcher_FeedsCacheFromEventsAndDegradesCleanlyOnSessionLimit()
    {
        var cache = new DnsDomainCache();
        var fakeSession = new FakeEtwSession(EtwSessionStartResult.Ok());
        using (var watcher = new EtwDnsWatcher(cache, () => fakeSession, enabled: true))
        {
            Assert.True(watcher.Start());
            Assert.True(watcher.IsRunning);
            Assert.Null(watcher.DegradedReason);

            fakeSession.Emit(EtwDnsParser.EventIdQueryInitiated,
                BuildEvent3006Payload("doh.example.org", 1, 0, "1.1.1.1", 1, 0, 1, 1));
            Assert.Equal(1, watcher.QueriesObserved);

            // Failed query (QueryStatus != 0) must not populate the cache.
            fakeSession.Emit(EtwDnsParser.EventIdQueryCompleted,
                BuildEvent3008Payload("nxdomain.example.org", 1, 0, queryStatus: 9003, queryResults: "1.2.3.4;"));
            Assert.Null(cache.LookupDomain(IPAddress.Parse("1.2.3.4")));

            // Successful DoH query populates cache with both IPv4 and IPv6 answers.
            fakeSession.Emit(EtwDnsParser.EventIdQueryCompleted,
                BuildEvent3008Payload("doh.example.org", 1, 0, queryStatus: 0,
                    queryResults: "::ffff:198.51.100.10;2001:db8::10;"));
            Assert.Equal("doh.example.org", cache.LookupDomain(IPAddress.Parse("198.51.100.10")));
            Assert.Equal("doh.example.org", cache.LookupDomain(IPAddress.Parse("2001:db8::10")));
            Assert.Equal(2, watcher.MappingsRecorded);

            watcher.Stop();
            Assert.False(watcher.IsRunning);
            Assert.True(fakeSession.Stopped);
        }

        // Session limit hit (ERROR_NO_SYSTEM_RESOURCES = 1450) degrades gracefully without throwing.
        var cappedSession = new FakeEtwSession(
            EtwSessionStartResult.Failed(WindowsEtwNative.ErrorNoSystemResources,
                EtwDnsWatcher.DescribeEtwError(WindowsEtwNative.ErrorNoSystemResources)));
        using (var degraded = new EtwDnsWatcher(cache, () => cappedSession, enabled: true))
        {
            Assert.False(degraded.Start());
            Assert.False(degraded.IsRunning);
            Assert.Contains("1450", degraded.DegradedReason);
        }

        // Opt-out via environment flag skips session creation entirely.
        Assert.True(EtwDnsWatcher.IsEnabledFromEnvironment(""));
        Assert.False(EtwDnsWatcher.IsEnabledFromEnvironment("0"));
        Assert.False(EtwDnsWatcher.IsEnabledFromEnvironment("false"));
        bool factoryCalled = false;
        using (var disabled = new EtwDnsWatcher(cache, () => { factoryCalled = true; return fakeSession; }, enabled: false))
        {
            Assert.False(disabled.Start());
            Assert.False(factoryCalled);
            Assert.Contains(EtwDnsWatcher.EnableEnvVar, disabled.DegradedReason);
        }
    }

    private static byte[] BuildEvent3006Payload(
        string queryName, uint queryType, ulong queryOptions, string serverList,
        uint isNetworkQuery, uint networkQueryIndex, uint interfaceIndex, uint isAsyncQuery)
    {
        using var ms = new MemoryStream();
        WriteUtf16Z(ms, queryName);
        WriteUInt32(ms, queryType);
        WriteUInt64(ms, queryOptions);
        WriteUtf16Z(ms, serverList);
        WriteUInt32(ms, isNetworkQuery);
        WriteUInt32(ms, networkQueryIndex);
        WriteUInt32(ms, interfaceIndex);
        WriteUInt32(ms, isAsyncQuery);
        return ms.ToArray();
    }

    private static byte[] BuildEvent3008Payload(
        string queryName, uint queryType, ulong queryOptions, uint queryStatus, string queryResults)
    {
        using var ms = new MemoryStream();
        WriteUtf16Z(ms, queryName);
        WriteUInt32(ms, queryType);
        WriteUInt64(ms, queryOptions);
        WriteUInt32(ms, queryStatus);
        WriteUtf16Z(ms, queryResults);
        return ms.ToArray();
    }

    private static void WriteUtf16Z(MemoryStream ms, string value)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        ms.Write(bytes);
        ms.WriteByte(0);
        ms.WriteByte(0);
    }

    private static void WriteUInt32(MemoryStream ms, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        ms.Write(buf);
    }

    private static void WriteUInt64(MemoryStream ms, ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        ms.Write(buf);
    }

    private sealed class FakeEtwSession(EtwSessionStartResult startResult) : IEtwDnsSession
    {
        private EtwRawEventHandler? _handler;
        public bool Stopped { get; private set; }

        public EtwSessionStartResult Start(EtwRawEventHandler onEvent)
        {
            _handler = onEvent;
            return startResult;
        }

        public void Emit(ushort eventId, ReadOnlySpan<byte> userData) => _handler?.Invoke(eventId, userData);

        public void Stop() => Stopped = true;

        public void Dispose() => Stopped = true;
    }
}
