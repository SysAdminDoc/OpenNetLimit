using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Service.Geo;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class LocalMmdbGeoIpResolverTests
{
    [Theory]
    [InlineData(24)]
    [InlineData(28)]
    [InlineData(32)]
    public async Task LocalMmdb_ResolvesIpv4Ipv4MappedAndIpv6_AcrossAllRecordSizes(int recordSize)
    {
        var dbBytes = MmdbFixtureBuilder.Build(recordSize, ipVersion: 6, routes:
        [
            (IPAddress.Parse("8.8.8.0"), 24, "US", "United States"),
            (IPAddress.Parse("1.1.1.0"), 24, "AU", "Australia"),
            (IPAddress.Parse("2001:4860:4860::"), 48, "DE", "Germany")
        ]);

        var path = WriteTempMmdb(dbBytes);
        try
        {
            var resolver = new LocalMmdbGeoIpResolver(path, NullLogger<LocalMmdbGeoIpResolver>.Instance);
            Assert.True(resolver.IsLoaded);

            var us = await resolver.ResolveAsync(IPAddress.Parse("8.8.8.8"));
            Assert.Equal(GeoIpStatus.Located, us.Status);
            Assert.Equal("US", us.CountryCode);
            Assert.Equal("United States", us.CountryName);

            var mapped = await resolver.ResolveAsync(IPAddress.Parse("::ffff:8.8.8.8"));
            Assert.Equal(GeoIpStatus.Located, mapped.Status);
            Assert.Equal("US", mapped.CountryCode);
            Assert.True(mapped.FromCache);

            var mappedUncached = await resolver.ResolveAsync(IPAddress.Parse("::ffff:1.1.1.1"));
            Assert.Equal(GeoIpStatus.Located, mappedUncached.Status);
            Assert.Equal("AU", mappedUncached.CountryCode);
            Assert.False(mappedUncached.FromCache);

            var au = await resolver.ResolveAsync(IPAddress.Parse("1.1.1.1"));
            Assert.Equal(GeoIpStatus.Located, au.Status);
            Assert.Equal("AU", au.CountryCode);
            Assert.True(au.FromCache);

            var v6 = await resolver.ResolveAsync(IPAddress.Parse("2001:4860:4860::8888"));
            Assert.Equal(GeoIpStatus.Located, v6.Status);
            Assert.Equal("DE", v6.CountryCode);
            Assert.Equal("Germany", v6.CountryName);

            var unmapped = await resolver.ResolveAsync(IPAddress.Parse("9.9.9.9"));
            Assert.Equal(GeoIpStatus.Unknown, unmapped.Status);

            var priv = await resolver.ResolveAsync(IPAddress.Parse("192.168.1.10"));
            Assert.Equal(GeoIpStatus.PrivateAddress, priv.Status);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void LocalMmdb_GetCached_ResolvesSynchronouslyOnFirstPacket_WithoutPriorResolveAsync()
    {
        var dbBytes = MmdbFixtureBuilder.Build(24, ipVersion: 6, routes:
        [
            (IPAddress.Parse("93.184.216.0"), 24, "JP", "Japan")
        ]);

        var reader = MmdbReader.Load(dbBytes);
        var resolver = new LocalMmdbGeoIpResolver(reader);

        var hit = resolver.GetCached(IPAddress.Parse("93.184.216.34"));
        Assert.NotNull(hit);
        Assert.Equal(GeoIpStatus.Located, hit.Status);
        Assert.Equal("JP", hit.CountryCode);
        Assert.Null(resolver.GetCached(IPAddress.Parse("10.0.0.1")));

        // Repeated GetCached calls for an unmapped public IP consistently return null (not an Unknown stub).
        Assert.Null(resolver.GetCached(IPAddress.Parse("9.9.9.9")));
        Assert.Null(resolver.GetCached(IPAddress.Parse("9.9.9.9")));

        // Fast-path GetCachedCountryCode returns cached country code and null for private/unmapped.
        Assert.Equal("JP", resolver.GetCachedCountryCode(IPAddress.Parse("93.184.216.34")));
        Assert.Null(resolver.GetCachedCountryCode(IPAddress.Parse("10.0.0.1")));
        Assert.Null(resolver.GetCachedCountryCode(IPAddress.Parse("9.9.9.9")));
    }

    [Fact]
    public async Task LocalMmdb_TakesPrecedenceOverFreeIpApi_WithZeroOutboundHttpCalls()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-geo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var defaultDb = Path.Combine(dir, GeoIpOptions.DefaultDatabaseFileName);
        await File.WriteAllBytesAsync(defaultDb, MmdbFixtureBuilder.Build(24, ipVersion: 6, routes:
        [
            (IPAddress.Parse("8.8.8.0"), 24, "US", "United States")
        ]));

        try
        {
            var resolvedDefault = GeoIpOptions.ResolveDatabasePath(envPath: null, dataDirectory: dir);
            Assert.Equal(defaultDb, resolvedDefault);

            var explicitEnv = Path.Combine(dir, "custom.mmdb");
            Assert.Equal(explicitEnv, GeoIpOptions.ResolveDatabasePath(envPath: explicitEnv, dataDirectory: dir));

            var failingHttp = new HttpClient(new ThrowingHandler());
            var options = new GeoIpOptions
            {
                Enabled = true, // Even if online GeoIP is also enabled, local MMDB must win.
                DatabasePath = resolvedDefault
            };

            var resolver = GeoIpOptions.CreateResolver(options, NullLoggerFactory.Instance, failingHttp);
            Assert.IsType<LocalMmdbGeoIpResolver>(resolver);

            var info = await resolver.ResolveAsync(IPAddress.Parse("8.8.8.8"));
            Assert.Equal(GeoIpStatus.Located, info.Status);
            Assert.Equal("US", info.CountryCode);

            // Fail-closed: when OPENNETLIMIT_GEOIP_DB points to a missing/corrupt/UNC file, CreateResolver
            // must NOT fall back to FreeIpApiGeoIpResolver even when Enabled = true.
            foreach (var badDb in new[] { explicitEnv, @"\\server\share\db.mmdb" })
            {
                var badResolver = GeoIpOptions.CreateResolver(
                    new GeoIpOptions { Enabled = true, DatabasePath = badDb },
                    NullLoggerFactory.Instance,
                    failingHttp);
                Assert.IsType<LocalMmdbGeoIpResolver>(badResolver);
                var badResult = await badResolver.ResolveAsync(IPAddress.Parse("8.8.8.8"));
                Assert.Equal(GeoIpStatus.Error, badResult.Status);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(@"\\server\share\dbip-country-lite.mmdb")]
    [InlineData(@"//server/share/dbip-country-lite.mmdb")]
    [InlineData(@"\/server\share\dbip-country-lite.mmdb")]
    [InlineData(@"/\server\share\dbip-country-lite.mmdb")]
    [InlineData(@"/\?\UNC\server\share\dbip-country-lite.mmdb")]
    [InlineData(@"relative\dbip-country-lite.mmdb")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows\C:db.mmdb")]
    [InlineData(@"C:\Windows\db.mmdb\")]
    public async Task LocalMmdb_RejectsUncMixedSlashAndRelativePaths(string badPath)
    {
        var resolver = new LocalMmdbGeoIpResolver(badPath, NullLogger<LocalMmdbGeoIpResolver>.Instance);
        Assert.False(resolver.IsLoaded);
        var result = await resolver.ResolveAsync(IPAddress.Parse("8.8.8.8"));
        Assert.Equal(GeoIpStatus.Error, result.Status);
        Assert.Null(resolver.GetCached(IPAddress.Parse("8.8.8.8")));
    }

    [Fact]
    public async Task LocalMmdb_RejectsMissingFilesAndCorruptData_WithoutFallingBackToHttp()
    {
        var missing = new LocalMmdbGeoIpResolver(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.mmdb"), NullLogger<LocalMmdbGeoIpResolver>.Instance);
        Assert.False(missing.IsLoaded);
        Assert.Equal(GeoIpStatus.Error, (await missing.ResolveAsync(IPAddress.Parse("8.8.8.8"))).Status);

        var corruptPath = WriteTempMmdb("not an mmdb file"u8.ToArray());
        try
        {
            var corrupt = new LocalMmdbGeoIpResolver(corruptPath, NullLogger<LocalMmdbGeoIpResolver>.Instance);
            Assert.False(corrupt.IsLoaded);
            Assert.Equal(GeoIpStatus.Error, (await corrupt.ResolveAsync(IPAddress.Parse("8.8.8.8"))).Status);
        }
        finally
        {
            try { File.Delete(corruptPath); } catch { }
        }
    }

    [Fact]
    public void MmdbReader_SupportsPointerCompression()
    {
        var dbBytes = MmdbFixtureBuilder.Build(24, ipVersion: 4, routes:
        [
            (IPAddress.Parse("8.8.8.0"), 24, "US", "United States")
        ], usePointerForIsoCode: true);

        var reader = MmdbReader.Load(dbBytes);
        var loc = reader.Lookup(IPAddress.Parse("8.8.8.8"));
        Assert.NotNull(loc);
        Assert.Equal("US", loc.CountryCode);
        Assert.Equal("United States", loc.CountryName);
    }

    [Fact]
    public void MmdbReader_RejectsCyclicPointerAndDagAmplification()
    {
        // Self-referential pointer at data offset 0 pointing back to offset 0.
        var cyclicBytes = MmdbFixtureBuilder.BuildWithRawDataSection(24, ipVersion: 4,
            IPAddress.Parse("8.8.8.0"), 24, dataSection: [0x20, 0x00]); // pointer size=0, offset=0
        var cyclicReader = MmdbReader.Load(cyclicBytes);
        Assert.Throws<InvalidDataException>(() => cyclicReader.Lookup(IPAddress.Parse("8.8.8.8")));

        // Exponential DAG bomb: 16 layers of 2-element arrays each pointing to the next layer (2^16 = 65536 nodes > 4096 budget).
        var dag = new List<byte>();
        // Layer 0 at offset 0: leaf boolean true (extended type 14 -> 0x00, 0x07; payload 1 -> ctrl 0x01, ext 0x07)
        dag.Add(0x01); dag.Add(0x07);
        int prevOffset = 0;
        for (int layer = 0; layer < 16; layer++)
        {
            int curOffset = dag.Count;
            // Array (extended type 11 = 7 + 4) of length 2: ctrl = (0 << 5) | 2 = 0x02, ext = 4
            dag.Add(0x02); dag.Add(0x04);
            // Two size=0 pointers to prevOffset
            dag.Add((byte)((1 << 5) | ((prevOffset >> 8) & 0x07))); dag.Add((byte)(prevOffset & 0xFF));
            dag.Add((byte)((1 << 5) | ((prevOffset >> 8) & 0x07))); dag.Add((byte)(prevOffset & 0xFF));
            prevOffset = curOffset;
        }
        var dagBytes = MmdbFixtureBuilder.BuildWithRawDataSection(24, ipVersion: 4,
            IPAddress.Parse("8.8.8.0"), 24, dataSection: dag.ToArray(), recordOffset: prevOffset);
        var dagReader = MmdbReader.Load(dagBytes);
        Assert.Throws<InvalidDataException>(() => dagReader.Lookup(IPAddress.Parse("8.8.8.8")));
    }

    private static string WriteTempMmdb(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-test-{Guid.NewGuid():N}.mmdb");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Offline MMDB resolver must never perform HTTP requests.");
    }

    /// <summary>Minimal MaxMind DB v2 binary fixture builder for unit tests.</summary>
    private static class MmdbFixtureBuilder
    {
        private sealed class TreeNode
        {
            public TreeNode? Left;
            public TreeNode? Right;
            public int? LeftDataOffset;
            public int? RightDataOffset;
            public uint Index;
        }

        public static byte[] Build(
            int recordSize,
            int ipVersion,
            IReadOnlyList<(IPAddress Network, int PrefixLength, string IsoCode, string CountryName)> routes,
            bool usePointerForIsoCode = false)
        {
            // Encode data section records first so we know each record's relative offset from dataSectionStart.
            var dataSection = new List<byte>();
            int sharedIsoCodeKeyOffset = -1;
            if (usePointerForIsoCode)
            {
                sharedIsoCodeKeyOffset = dataSection.Count;
                WriteString(dataSection, "iso_code");
            }

            var root = new TreeNode();
            foreach (var (network, prefixLength, isoCode, countryName) in routes)
            {
                int dataOffset = dataSection.Count;
                // Root map: { "country": { "iso_code": isoCode, "names": { "en": countryName } } }
                WriteMapHeader(dataSection, 1);
                WriteString(dataSection, "country");
                WriteMapHeader(dataSection, 2);
                if (usePointerForIsoCode)
                    WritePointer(dataSection, sharedIsoCodeKeyOffset);
                else
                    WriteString(dataSection, "iso_code");
                WriteString(dataSection, isoCode);
                WriteString(dataSection, "names");
                WriteMapHeader(dataSection, 1);
                WriteString(dataSection, "en");
                WriteString(dataSection, countryName);

                byte[] bits = ToAddressBytes(network, ipVersion, out int adjustedPrefix, prefixLength);
                Insert(root, bits, adjustedPrefix, dataOffset);
            }

            // Assign contiguous indices to tree nodes.
            var nodes = new List<TreeNode>();
            void Collect(TreeNode n)
            {
                n.Index = (uint)nodes.Count;
                nodes.Add(n);
                if (n.Left is not null) Collect(n.Left);
                if (n.Right is not null) Collect(n.Right);
            }
            Collect(root);

            uint nodeCount = (uint)nodes.Count;
            int nodeByteSize = recordSize * 2 / 8;
            var output = new List<byte>();

            // Write search tree.
            Span<byte> buf = stackalloc byte[8];
            foreach (var n in nodes)
            {
                uint left = n.Left is not null ? n.Left.Index
                    : n.LeftDataOffset is int lo ? nodeCount + 16u + (uint)lo
                    : nodeCount;
                uint right = n.Right is not null ? n.Right.Index
                    : n.RightDataOffset is int ro ? nodeCount + 16u + (uint)ro
                    : nodeCount;

                WriteNode(buf, recordSize, left, right);
                for (int i = 0; i < nodeByteSize; i++)
                    output.Add(buf[i]);
            }

            // 16-byte zero separator.
            for (int i = 0; i < 16; i++) output.Add(0);

            // Data section.
            output.AddRange(dataSection);

            // Metadata marker + map.
            output.AddRange([0xAB, 0xCD, 0xEF, (byte)'M', (byte)'a', (byte)'x', (byte)'M', (byte)'i', (byte)'n', (byte)'d', (byte)'.', (byte)'c', (byte)'o', (byte)'m']);
            WriteMapHeader(output, 5);
            WriteString(output, "binary_format_major_version"); WriteUInt16(output, 2);
            WriteString(output, "node_count"); WriteUInt32(output, nodeCount);
            WriteString(output, "record_size"); WriteUInt16(output, (ushort)recordSize);
            WriteString(output, "ip_version"); WriteUInt16(output, (ushort)ipVersion);
            WriteString(output, "database_type"); WriteString(output, "DBIP-Country-Lite-Test");

            return output.ToArray();
        }

        public static byte[] BuildWithRawDataSection(
            int recordSize,
            int ipVersion,
            IPAddress network,
            int prefixLength,
            byte[] dataSection,
            int recordOffset = 0)
        {
            var root = new TreeNode();
            byte[] bits = ToAddressBytes(network, ipVersion, out int adjustedPrefix, prefixLength);
            Insert(root, bits, adjustedPrefix, recordOffset);

            var nodes = new List<TreeNode>();
            void Collect(TreeNode n)
            {
                n.Index = (uint)nodes.Count;
                nodes.Add(n);
                if (n.Left is not null) Collect(n.Left);
                if (n.Right is not null) Collect(n.Right);
            }
            Collect(root);

            uint nodeCount = (uint)nodes.Count;
            int nodeByteSize = recordSize * 2 / 8;
            var output = new List<byte>();
            Span<byte> buf = stackalloc byte[8];
            foreach (var n in nodes)
            {
                uint left = n.Left is not null ? n.Left.Index
                    : n.LeftDataOffset is int lo ? nodeCount + 16u + (uint)lo
                    : nodeCount;
                uint right = n.Right is not null ? n.Right.Index
                    : n.RightDataOffset is int ro ? nodeCount + 16u + (uint)ro
                    : nodeCount;
                WriteNode(buf, recordSize, left, right);
                for (int i = 0; i < nodeByteSize; i++) output.Add(buf[i]);
            }
            for (int i = 0; i < 16; i++) output.Add(0);
            output.AddRange(dataSection);
            output.AddRange([0xAB, 0xCD, 0xEF, (byte)'M', (byte)'a', (byte)'x', (byte)'M', (byte)'i', (byte)'n', (byte)'d', (byte)'.', (byte)'c', (byte)'o', (byte)'m']);
            WriteMapHeader(output, 5);
            WriteString(output, "binary_format_major_version"); WriteUInt16(output, 2);
            WriteString(output, "node_count"); WriteUInt32(output, nodeCount);
            WriteString(output, "record_size"); WriteUInt16(output, (ushort)recordSize);
            WriteString(output, "ip_version"); WriteUInt16(output, (ushort)ipVersion);
            WriteString(output, "database_type"); WriteString(output, "DBIP-Country-Lite-Test");
            return output.ToArray();
        }

        private static byte[] ToAddressBytes(IPAddress network, int ipVersion, out int adjustedPrefix, int prefixLength)
        {
            if (ipVersion == 6 && network.AddressFamily == AddressFamily.InterNetwork)
            {
                var v4 = network.GetAddressBytes();
                var v6 = new byte[16];
                Buffer.BlockCopy(v4, 0, v6, 12, 4); // ::/96 IPv4 subtree
                adjustedPrefix = 96 + prefixLength;
                return v6;
            }
            adjustedPrefix = prefixLength;
            return network.GetAddressBytes();
        }

        private static void Insert(TreeNode root, byte[] bytes, int prefixLength, int dataOffset)
        {
            var cur = root;
            for (int i = 0; i < prefixLength; i++)
            {
                int bit = (bytes[i >> 3] >> (7 - (i & 7))) & 1;
                bool last = i == prefixLength - 1;
                if (bit == 0)
                {
                    if (last)
                        cur.LeftDataOffset = dataOffset;
                    else
                        cur = cur.Left ??= new TreeNode();
                }
                else
                {
                    if (last)
                        cur.RightDataOffset = dataOffset;
                    else
                        cur = cur.Right ??= new TreeNode();
                }
            }
        }

        private static void WriteNode(Span<byte> buf, int recordSize, uint left, uint right)
        {
            if (recordSize == 24)
            {
                buf[0] = (byte)(left >> 16); buf[1] = (byte)(left >> 8); buf[2] = (byte)left;
                buf[3] = (byte)(right >> 16); buf[4] = (byte)(right >> 8); buf[5] = (byte)right;
            }
            else if (recordSize == 28)
            {
                buf[0] = (byte)(left >> 16); buf[1] = (byte)(left >> 8); buf[2] = (byte)left;
                buf[3] = (byte)(((left >> 20) & 0xF0) | ((right >> 24) & 0x0F));
                buf[4] = (byte)(right >> 16); buf[5] = (byte)(right >> 8); buf[6] = (byte)right;
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf[..4], left);
                BinaryPrimitives.WriteUInt32BigEndian(buf[4..8], right);
            }
        }

        private static void WriteMapHeader(List<byte> o, int count) => o.Add((byte)((7 << 5) | count));

        private static void WriteString(List<byte> o, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length < 29)
            {
                o.Add((byte)((2 << 5) | bytes.Length));
            }
            else
            {
                o.Add((byte)((2 << 5) | 29));
                o.Add((byte)(bytes.Length - 29));
            }
            o.AddRange(bytes);
        }

        private static void WritePointer(List<byte> o, int offset)
        {
            o.Add((byte)((1 << 5) | ((offset >> 8) & 0x07)));
            o.Add((byte)(offset & 0xFF));
        }

        private static void WriteUInt16(List<byte> o, ushort value)
        {
            if (value == 0) { o.Add(5 << 5); return; }
            if (value <= 0xFF) { o.Add((5 << 5) | 1); o.Add((byte)value); return; }
            o.Add((5 << 5) | 2); o.Add((byte)(value >> 8)); o.Add((byte)value);
        }

        private static void WriteUInt32(List<byte> o, uint value)
        {
            if (value == 0) { o.Add(6 << 5); return; }
            var tmp = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(tmp, value);
            int start = 0;
            while (start < 3 && tmp[start] == 0) start++;
            int len = 4 - start;
            o.Add((byte)((6 << 5) | len));
            for (int i = start; i < 4; i++) o.Add(tmp[i]);
        }
    }
}
