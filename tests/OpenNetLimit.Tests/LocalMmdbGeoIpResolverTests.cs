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

    [Fact]
    public void MmdbReader_DecodesPointerSizes123_AndRejectsOutOfBoundsPointer()
    {
        // Build a data section exercising pointer sizes 1 (+2048 with non-zero v and big-endian bytes),
        // 2 (+526336 with non-zero multi-byte delta), and 3 (32-bit big-endian offset):
        // - Offset 0x0105 (261): "country", referenced via size-3 pointer [0x38, 0x00, 0x00, 0x01, 0x05]
        // - Offset 2048 + 0x010203 (68099): "iso_code", referenced via size-1 pointer [0x29, 0x02, 0x03] (v=1)
        // - Offset 526336 + 0x000102 (526594): "DE", referenced via size-2 pointer [0x30, 0x00, 0x01, 0x02]
        const int countryOffset = 0x0105;
        const int isoCodeOffset = 2048 + 0x010203;
        const int deOffset = 526_336 + 0x000102;

        var data = new List<byte>(530_000);
        while (data.Count < countryOffset) data.Add(0);
        MmdbFixtureBuilder.WriteStringPublic(data, "country");
        while (data.Count < isoCodeOffset) data.Add(0);
        MmdbFixtureBuilder.WriteStringPublic(data, "iso_code");
        while (data.Count < deOffset) data.Add(0);
        MmdbFixtureBuilder.WriteStringPublic(data, "DE");

        int recordOffset = data.Count;
        // Root map: { <ptr3 "country">: { <ptr1 "iso_code">: <ptr2 "DE">, "names": { "en": "Germany" } } }
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 1);
        data.AddRange([0x38, 0x00, 0x00, 0x01, 0x05]);
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 2);
        data.AddRange([0x29, 0x02, 0x03]); // (1<<5)|(1<<3)|1 = 0x29 -> (1<<16)|(2<<8)|3 + 2048
        data.AddRange([0x30, 0x00, 0x01, 0x02]); // (1<<5)|(2<<3)|0 = 0x30 -> 0x0102 + 526336
        MmdbFixtureBuilder.WriteStringPublic(data, "names");
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 1);
        MmdbFixtureBuilder.WriteStringPublic(data, "en");
        MmdbFixtureBuilder.WriteStringPublic(data, "Germany");

        var dbBytes = MmdbFixtureBuilder.BuildWithRawDataSection(
            24, ipVersion: 4, IPAddress.Parse("8.8.8.0"), 24, data.ToArray(), recordOffset);
        var reader = MmdbReader.Load(dbBytes);
        var loc = reader.Lookup(IPAddress.Parse("8.8.8.8"));

        Assert.NotNull(loc);
        Assert.Equal("DE", loc.CountryCode);
        Assert.Equal("Germany", loc.CountryName);

        // Out-of-bounds size-3 pointer must fail cleanly with InvalidDataException.
        var oobDb = MmdbFixtureBuilder.BuildWithRawDataSection(
            24, ipVersion: 4, IPAddress.Parse("8.8.8.0"), 24,
            dataSection: [0x38, 0x01, 0x00, 0x00, 0x00], recordOffset: 0);
        var oobReader = MmdbReader.Load(oobDb);
        Assert.Throws<InvalidDataException>(() => oobReader.Lookup(IPAddress.Parse("8.8.8.8")));
    }

    [Fact]
    public void MmdbReader_DecodesExtendedPayloadSizes29To31_ScalarTypes_AndLocationFallbacks()
    {
        var data = new List<byte>(70_000);
        var len34 = new string('A', 34);     // size 29: 29 + 5
        var len300 = new string('B', 300);   // size 30: 285 + 15
        var len65824 = new string('C', 65824); // size 31: 65821 + 3

        // Record uses registered_country (no country key), non-English name fallback ("de"),
        // subdivisions[0] + city, plus extra scalar fields (double, bytes, int32, uint64, uint128, bool, float)
        // and extended-size strings (29, 30, 31) so every decoder branch is exercised.
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 14);

        MmdbFixtureBuilder.WriteStringPublic(data, "registered_country");
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 2);
        MmdbFixtureBuilder.WriteStringPublic(data, "iso_code");
        MmdbFixtureBuilder.WriteStringPublic(data, "fr");
        MmdbFixtureBuilder.WriteStringPublic(data, "names");
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 2);
        MmdbFixtureBuilder.WriteStringPublic(data, "en");
        MmdbFixtureBuilder.WriteStringPublic(data, "   "); // blank English triggers fallback
        MmdbFixtureBuilder.WriteStringPublic(data, "fr");
        MmdbFixtureBuilder.WriteStringPublic(data, "France");

        MmdbFixtureBuilder.WriteStringPublic(data, "subdivisions");
        // Array (ext type 11 = 7 + 4), count 1
        data.Add(0x01); data.Add(0x04);
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 1);
        MmdbFixtureBuilder.WriteStringPublic(data, "names");
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 1);
        MmdbFixtureBuilder.WriteStringPublic(data, "en");
        MmdbFixtureBuilder.WriteStringPublic(data, "Ile-de-France");

        MmdbFixtureBuilder.WriteStringPublic(data, "city");
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 1);
        MmdbFixtureBuilder.WriteStringPublic(data, "names");
        MmdbFixtureBuilder.WriteMapHeaderPublic(data, 1);
        MmdbFixtureBuilder.WriteStringPublic(data, "de"); // non-English fallback
        MmdbFixtureBuilder.WriteStringPublic(data, "Paris");

        // Extended payload sizes 29, 30, 31
        MmdbFixtureBuilder.WriteStringPublic(data, "s29");
        MmdbFixtureBuilder.WriteStringPublic(data, len34);
        MmdbFixtureBuilder.WriteStringPublic(data, "s30");
        MmdbFixtureBuilder.WriteStringPublic(data, len300);
        MmdbFixtureBuilder.WriteStringPublic(data, "s31");
        MmdbFixtureBuilder.WriteStringPublic(data, len65824);

        // Scalar types: Double (3), Bytes (4), Int32 (ext 8 -> 1), Uint64 (ext 9 -> 2), Uint128 (ext 10 -> 3), Bool (ext 14 -> 7), Float (ext 15 -> 8)
        MmdbFixtureBuilder.WriteStringPublic(data, "dbl");
        data.Add((3 << 5) | 8);
        data.AddRange(new byte[8]);

        MmdbFixtureBuilder.WriteStringPublic(data, "raw");
        data.Add((4 << 5) | 2);
        data.AddRange([0xDE, 0xAD]);

        MmdbFixtureBuilder.WriteStringPublic(data, "i32");
        data.Add(0x02); data.Add(0x01); // ext type 8, len 2
        data.AddRange([0x01, 0x02]);

        MmdbFixtureBuilder.WriteStringPublic(data, "u64");
        data.Add(0x02); data.Add(0x02); // ext type 9, len 2
        data.AddRange([0x00, 0x2A]);

        MmdbFixtureBuilder.WriteStringPublic(data, "u128");
        data.Add(0x04); data.Add(0x03); // ext type 10, len 4
        data.AddRange([0x01, 0x02, 0x03, 0x04]);

        MmdbFixtureBuilder.WriteStringPublic(data, "bool_t");
        data.Add(0x01); data.Add(0x07); // ext type 14 (Bool), payloadSize=1 (true), 0 trailing bytes

        MmdbFixtureBuilder.WriteStringPublic(data, "bool_f");
        data.Add(0x00); data.Add(0x07); // ext type 14 (Bool), payloadSize=0 (false), 0 trailing bytes

        MmdbFixtureBuilder.WriteStringPublic(data, "flt");
        data.Add(0x04); data.Add(0x08); // ext type 15, len 4
        data.AddRange(new byte[4]);

        var dbBytes = MmdbFixtureBuilder.BuildWithRawDataSection(
            24, ipVersion: 4, IPAddress.Parse("198.51.100.0"), 24, data.ToArray(), recordOffset: 0);
        var reader = MmdbReader.Load(dbBytes);
        var loc = reader.Lookup(IPAddress.Parse("198.51.100.5"));

        Assert.NotNull(loc);
        Assert.Equal("FR", loc.CountryCode);
        Assert.Equal("France", loc.CountryName);
        Assert.Equal("Ile-de-France", loc.RegionName);
        Assert.Equal("Paris", loc.CityName);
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

        public static void WriteMapHeaderPublic(List<byte> o, int count) => WriteMapHeader(o, count);

        public static void WriteStringPublic(List<byte> o, string value) => WriteString(o, value);

        private static void WriteMapHeader(List<byte> o, int count) => o.Add((byte)((7 << 5) | count));

        private static void WriteString(List<byte> o, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length < 29)
            {
                o.Add((byte)((2 << 5) | bytes.Length));
            }
            else if (bytes.Length < 285)
            {
                o.Add((byte)((2 << 5) | 29));
                o.Add((byte)(bytes.Length - 29));
            }
            else if (bytes.Length < 65821)
            {
                int delta = bytes.Length - 285;
                o.Add((byte)((2 << 5) | 30));
                o.Add((byte)(delta >> 8));
                o.Add((byte)(delta & 0xFF));
            }
            else
            {
                int delta = bytes.Length - 65821;
                o.Add((byte)((2 << 5) | 31));
                o.Add((byte)(delta >> 16));
                o.Add((byte)((delta >> 8) & 0xFF));
                o.Add((byte)(delta & 0xFF));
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
