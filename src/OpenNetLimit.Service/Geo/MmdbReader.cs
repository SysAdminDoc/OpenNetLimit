using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenNetLimit.Service.Geo;

internal sealed record MmdbLocation(
    string? CountryCode,
    string? CountryName,
    string? RegionName,
    string? CityName);

/// <summary>
/// Minimal, zero-dependency MaxMind DB (MMDB v2) binary reader supporting DB-IP Country Lite and
/// GeoLite2 Country/City databases (24-, 28-, and 32-bit trees, IPv4 and IPv6).
/// </summary>
internal sealed class MmdbReader
{
    public const long MaxDatabaseBytes = 128L * 1024 * 1024;
    private const int MaxMetadataSearchBytes = 128 * 1024;
    private const int SeparatorSize = 16;
    private const int MaxDecodeDepth = 32;
    private const int MaxDecodeNodes = 4096;

    private static readonly byte[] MetadataMarker =
        [0xAB, 0xCD, 0xEF, (byte)'M', (byte)'a', (byte)'x', (byte)'M', (byte)'i', (byte)'n', (byte)'d', (byte)'.', (byte)'c', (byte)'o', (byte)'m'];

    private readonly byte[] _data;
    private readonly uint _nodeCount;
    private readonly int _recordSize;
    private readonly int _nodeByteSize;
    private readonly long _searchTreeSize;
    private readonly int _dataSectionStart;
    private readonly int _metadataStart;
    private readonly int _ipVersion;
    private readonly uint _ipv4StartNode;

    public string DatabaseType { get; }
    public int IpVersion => _ipVersion;
    public uint NodeCount => _nodeCount;

    private MmdbReader(
        byte[] data,
        uint nodeCount,
        int recordSize,
        int ipVersion,
        int metadataStart,
        string databaseType)
    {
        _data = data;
        _nodeCount = nodeCount;
        _recordSize = recordSize;
        _nodeByteSize = recordSize * 2 / 8;
        _searchTreeSize = (long)nodeCount * _nodeByteSize;
        _dataSectionStart = checked((int)(_searchTreeSize + SeparatorSize));
        _metadataStart = metadataStart;
        _ipVersion = ipVersion;
        DatabaseType = databaseType;
        _ipv4StartNode = ipVersion == 6 ? FindIpv4StartNode() : 0;
    }

    public static MmdbReader Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Database path is required.", nameof(path));

        var trimmed = path.Trim();
        if (IsDisallowedPath(trimmed))
            throw new InvalidOperationException("GeoIP database path must be a local drive file, not a UNC or device path.");

        var fullPath = Path.GetFullPath(trimmed);
        if (IsDisallowedPath(fullPath))
            throw new InvalidOperationException("GeoIP database path must resolve to a local drive file.");

        int remainingHops = 16;
        var validatedPath = ResolveAndValidateLocalPath(fullPath, expectFile: true, ref remainingHops);

        using var stream = new FileStream(validatedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = ReadBounded(stream, MaxDatabaseBytes);
        return Load(bytes);
    }

    internal static bool IsDisallowedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;
        // Reject UNC shares, mixed-slash network paths (/\ or \/), and Win32 device namespaces.
        if (path[0] is '\\' or '/')
            return true;
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/'))
            return true;
        return false;
    }

    private static string ResolveAndValidateLocalPath(string fullPath, bool expectFile, ref int remainingHops)
    {
        if (remainingHops < 0)
            throw new InvalidOperationException("GeoIP database path exceeded maximum symlink resolution hops.");

        // Walk top-down from the drive root inspecting LinkTarget at each hop without opening
        // remote targets (avoids triggering SMB on UNC symlinks/junctions before rejecting them).
        if (expectFile && (fullPath.EndsWith('\\') || fullPath.EndsWith('/')))
            throw new InvalidOperationException("GeoIP database path must name a file, not a directory.");

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root) || IsDisallowedPath(root))
            throw new InvalidOperationException("GeoIP database path must be rooted on a local drive.");

        var driveType = new DriveInfo(root).DriveType;
        if (driveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new InvalidOperationException("GeoIP database must reside on a local drive, not a network share.");

        var remainder = fullPath[root.Length..];
        var parts = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            if (expectFile)
                throw new InvalidOperationException("GeoIP database path must name a file, not a drive root.");
            if (!new DirectoryInfo(root).Exists)
                throw new DirectoryNotFoundException($"GeoIP MMDB drive root not found: {root}");
            return root;
        }

        var current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            var segment = parts[i];
            if (segment.Contains(':'))
                throw new InvalidOperationException("GeoIP database path contains an invalid segment.");

            current = Path.Join(current, segment);
            bool isFileSegment = expectFile && i == parts.Length - 1;
            FileSystemInfo info = isFileSegment ? new FileInfo(current) : new DirectoryInfo(current);
            if (!info.Exists)
            {
                if (isFileSegment)
                    throw new FileNotFoundException("GeoIP MMDB database file not found.", fullPath);
                throw new DirectoryNotFoundException($"GeoIP MMDB parent directory not found: {current}");
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (--remainingHops < 0)
                    throw new InvalidOperationException("GeoIP database path exceeded maximum symlink resolution hops.");

                var rawTarget = info.LinkTarget;
                if (string.IsNullOrWhiteSpace(rawTarget))
                    throw new InvalidOperationException("GeoIP database reparse point target could not be verified.");

                // Reject UNC/device/rooted-backslash targets immediately before any normalization/open.
                if (rawTarget[0] is '\\' or '/')
                    throw new InvalidOperationException("GeoIP database link target must be a local drive path.");

                var parentDir = Path.GetDirectoryName(current) ?? root;
                var resolvedTarget = Path.GetFullPath(rawTarget, parentDir);
                if (IsDisallowedPath(resolvedTarget))
                    throw new InvalidOperationException("GeoIP database link target must resolve to a local drive path.");

                // Recursively validate every hop and ancestor of the target, then continue from it.
                current = ResolveAndValidateLocalPath(resolvedTarget, isFileSegment, ref remainingHops);
            }
        }

        return current;
    }

    private static byte[] ReadBounded(Stream stream, long maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"GeoIP MMDB database exceeds maximum allowed size ({maxBytes} bytes).");
            ms.Write(buffer, 0, read);
        }
        if (total <= 0)
            throw new InvalidDataException("GeoIP MMDB database file is empty.");
        return ms.ToArray();
    }

    public static MmdbReader Load(byte[] data)
    {
        if (data is null || data.Length < MetadataMarker.Length + SeparatorSize)
            throw new InvalidDataException("MMDB file is too small.");

        int markerIndex = FindMetadataMarker(data);
        if (markerIndex < 0)
            throw new InvalidDataException("MMDB metadata marker not found.");

        int metadataOffset = markerIndex + MetadataMarker.Length;
        int pos = metadataOffset;
        int budget = MaxDecodeNodes;
        var metadataObj = DecodeValue(data, metadataOffset, data.Length, ref pos, depth: 0, ref budget);
        if (metadataObj is not Dictionary<string, object?> metadata)
            throw new InvalidDataException("MMDB metadata section is not a map.");

        ulong majorVersion = GetUInt(metadata, "binary_format_major_version");
        if (majorVersion != 2)
            throw new InvalidDataException($"Unsupported MMDB major version: {majorVersion}.");

        ulong nodeCountRaw = GetUInt(metadata, "node_count");
        ulong recordSizeRaw = GetUInt(metadata, "record_size");
        ulong ipVersionRaw = GetUInt(metadata, "ip_version");

        if (nodeCountRaw == 0 || nodeCountRaw > uint.MaxValue)
            throw new InvalidDataException($"Invalid MMDB node_count: {nodeCountRaw}.");
        if (recordSizeRaw is not (24 or 28 or 32))
            throw new InvalidDataException($"Unsupported MMDB record_size: {recordSizeRaw}.");
        if (ipVersionRaw is not (4 or 6))
            throw new InvalidDataException($"Unsupported MMDB ip_version: {ipVersionRaw}.");

        uint nodeCount = (uint)nodeCountRaw;
        int recordSize = (int)recordSizeRaw;
        int nodeByteSize = recordSize * 2 / 8;
        long searchTreeSize = (long)nodeCount * nodeByteSize;
        if (searchTreeSize + SeparatorSize > markerIndex)
            throw new InvalidDataException("MMDB search tree exceeds file bounds.");

        string dbType = metadata.TryGetValue("database_type", out var typeVal) && typeVal is string s
            ? s
            : "MMDB";

        return new MmdbReader(data, nodeCount, recordSize, (int)ipVersionRaw, markerIndex, dbType);
    }

    public MmdbLocation? Lookup(IPAddress ipAddress)
    {
        if (ipAddress.IsIPv4MappedToIPv6)
            ipAddress = ipAddress.MapToIPv4();

        bool isIpv4 = ipAddress.AddressFamily == AddressFamily.InterNetwork;
        if (!isIpv4 && _ipVersion == 4)
            return null;

        Span<byte> addrBytes = stackalloc byte[16];
        if (!ipAddress.TryWriteBytes(addrBytes, out int byteLen))
            return null;

        int bitCount = byteLen * 8;
        uint node = isIpv4 && _ipVersion == 6 ? _ipv4StartNode : 0;

        for (int i = 0; i < bitCount && node < _nodeCount; i++)
        {
            int bit = (addrBytes[i >> 3] >> (7 - (i & 7))) & 1;
            node = ReadNode(node, bit);
        }

        if (node == _nodeCount)
            return null;
        if (node < _nodeCount)
            return null;

        long offsetLong = (long)(node - _nodeCount) + _searchTreeSize;
        if (offsetLong < _dataSectionStart || offsetLong >= _metadataStart)
            return null;

        int pos = (int)offsetLong;
        int budget = MaxDecodeNodes;
        var decoded = DecodeValue(_data, _dataSectionStart, _metadataStart, ref pos, depth: 0, ref budget);
        return decoded is Dictionary<string, object?> map ? ExtractLocation(map) : null;
    }

    private uint FindIpv4StartNode()
    {
        uint node = 0;
        for (int i = 0; i < 96 && node < _nodeCount; i++)
            node = ReadNode(node, bit: 0);
        return node;
    }

    private uint ReadNode(uint nodeNumber, int bit)
    {
        long offsetLong = (long)nodeNumber * _nodeByteSize;
        int o = (int)offsetLong;
        var d = _data;
        return _recordSize switch
        {
            24 => bit == 0
                ? (uint)((d[o] << 16) | (d[o + 1] << 8) | d[o + 2])
                : (uint)((d[o + 3] << 16) | (d[o + 4] << 8) | d[o + 5]),
            28 => bit == 0
                ? (uint)(((d[o + 3] & 0xF0) << 20) | (d[o] << 16) | (d[o + 1] << 8) | d[o + 2])
                : (uint)(((d[o + 3] & 0x0F) << 24) | (d[o + 4] << 16) | (d[o + 5] << 8) | d[o + 6]),
            32 => bit == 0
                ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o + 4, 4)),
            _ => throw new InvalidDataException($"Unsupported record size: {_recordSize}")
        };
    }

    private static int FindMetadataMarker(byte[] data)
    {
        int minSearch = Math.Max(0, data.Length - MaxMetadataSearchBytes);
        for (int i = data.Length - MetadataMarker.Length; i >= minSearch; i--)
        {
            if (data.AsSpan(i, MetadataMarker.Length).SequenceEqual(MetadataMarker))
                return i;
        }
        return -1;
    }

    private static object? DecodeValue(byte[] data, int baseOffset, int limit, ref int pos, int depth, ref int budget)
    {
        if (depth > MaxDecodeDepth)
            throw new InvalidDataException("MMDB maximum nesting depth exceeded.");
        if (--budget < 0)
            throw new InvalidDataException("MMDB decode node budget exceeded.");
        EnsureAvailable(pos, 1, limit);

        byte ctrl = data[pos++];
        int type = ctrl >> 5;

        if (type == 1) // Pointer
        {
            int size = (ctrl >> 3) & 0x03;
            int v = ctrl & 0x07;
            uint ptr;
            switch (size)
            {
                case 0:
                    EnsureAvailable(pos, 1, limit);
                    ptr = (uint)((v << 8) | data[pos++]);
                    break;
                case 1:
                    EnsureAvailable(pos, 2, limit);
                    ptr = (uint)(((v << 16) | (data[pos] << 8) | data[pos + 1]) + 2048);
                    pos += 2;
                    break;
                case 2:
                    EnsureAvailable(pos, 3, limit);
                    ptr = (uint)(((v << 24) | (data[pos] << 16) | (data[pos + 1] << 8) | data[pos + 2]) + 526336);
                    pos += 3;
                    break;
                default:
                    EnsureAvailable(pos, 4, limit);
                    ptr = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                    pos += 4;
                    break;
            }

            long targetLong = (long)baseOffset + ptr;
            if (targetLong < baseOffset || targetLong >= limit)
                throw new InvalidDataException("MMDB pointer out of bounds.");
            int targetPos = (int)targetLong;
            return DecodeValue(data, baseOffset, limit, ref targetPos, depth + 1, ref budget);
        }

        if (type == 0) // Extended type
        {
            EnsureAvailable(pos, 1, limit);
            type = 7 + data[pos++];
        }

        int payloadSize = ctrl & 0x1F;
        if (type != 14) // Boolean encodes value in payloadSize, 0 trailing bytes
        {
            if (payloadSize == 29)
            {
                EnsureAvailable(pos, 1, limit);
                payloadSize = 29 + data[pos++];
            }
            else if (payloadSize == 30)
            {
                EnsureAvailable(pos, 2, limit);
                payloadSize = 285 + ((data[pos] << 8) | data[pos + 1]);
                pos += 2;
            }
            else if (payloadSize == 31)
            {
                EnsureAvailable(pos, 3, limit);
                payloadSize = 65821 + ((data[pos] << 16) | (data[pos + 1] << 8) | data[pos + 2]);
                pos += 3;
            }
        }

        switch (type)
        {
            case 2: // UTF-8 string
                EnsureAvailable(pos, payloadSize, limit);
                var str = Encoding.UTF8.GetString(data, pos, payloadSize);
                pos += payloadSize;
                return str;
            case 3: // Double
                EnsureAvailable(pos, 8, limit);
                var dbl = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos, 8));
                pos += 8;
                return dbl;
            case 4: // Bytes
                EnsureAvailable(pos, payloadSize, limit);
                var bytes = data.AsSpan(pos, payloadSize).ToArray();
                pos += payloadSize;
                return bytes;
            case 5: // Uint16
            case 6: // Uint32
            case 9: // Uint64
                EnsureAvailable(pos, payloadSize, limit);
                ulong uval = 0;
                for (int i = 0; i < payloadSize; i++)
                    uval = (uval << 8) | data[pos++];
                return uval;
            case 10: // Uint128 (skip/return bytes)
                EnsureAvailable(pos, payloadSize, limit);
                var u128 = data.AsSpan(pos, payloadSize).ToArray();
                pos += payloadSize;
                return u128;
            case 8: // Int32
                EnsureAvailable(pos, payloadSize, limit);
                int ival = 0;
                for (int i = 0; i < payloadSize; i++)
                    ival = (ival << 8) | data[pos++];
                return ival;
            case 7: // Map
            {
                var map = new Dictionary<string, object?>(Math.Min(payloadSize, 64), StringComparer.Ordinal);
                for (int i = 0; i < payloadSize; i++)
                {
                    var keyObj = DecodeValue(data, baseOffset, limit, ref pos, depth + 1, ref budget);
                    var valObj = DecodeValue(data, baseOffset, limit, ref pos, depth + 1, ref budget);
                    if (keyObj is string key)
                        map[key] = valObj;
                }
                return map;
            }
            case 11: // Array
            {
                var list = new List<object?>(Math.Min(payloadSize, 64));
                for (int i = 0; i < payloadSize; i++)
                    list.Add(DecodeValue(data, baseOffset, limit, ref pos, depth + 1, ref budget));
                return list;
            }
            case 12: // Data cache container
                return null;
            case 13: // End marker
                return null;
            case 14: // Boolean
                return payloadSize != 0;
            case 15: // Float
                EnsureAvailable(pos, 4, limit);
                var flt = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(pos, 4));
                pos += 4;
                return flt;
            default:
                throw new InvalidDataException($"Unsupported MMDB data type: {type}.");
        }
    }

    private static void EnsureAvailable(int pos, int count, int limit)
    {
        if (count < 0 || pos < 0 || pos > limit - count)
            throw new InvalidDataException("Unexpected end of MMDB data section.");
    }

    private static ulong GetUInt(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var val) && val is ulong u ? u : 0;

    private static MmdbLocation? ExtractLocation(Dictionary<string, object?> root)
    {
        var countryMap = GetMap(root, "country") ?? GetMap(root, "registered_country");
        var code = GetString(countryMap, "iso_code");
        var countryName = GetLocalizedName(countryMap);

        string? regionName = null;
        if (root.TryGetValue("subdivisions", out var subsObj) && subsObj is List<object?> subs && subs.Count > 0 && subs[0] is Dictionary<string, object?> subMap)
            regionName = GetLocalizedName(subMap);

        var cityName = GetLocalizedName(GetMap(root, "city"));

        if (string.IsNullOrWhiteSpace(code) && string.IsNullOrWhiteSpace(countryName))
            return null;

        return new MmdbLocation(
            code?.Trim().ToUpperInvariant(),
            countryName,
            regionName,
            cityName);
    }

    private static Dictionary<string, object?>? GetMap(Dictionary<string, object?>? map, string key) =>
        map is not null && map.TryGetValue(key, out var val) && val is Dictionary<string, object?> child
            ? child
            : null;

    private static string? GetString(Dictionary<string, object?>? map, string key) =>
        map is not null && map.TryGetValue(key, out var val) && val is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : null;

    private static string? GetLocalizedName(Dictionary<string, object?>? map)
    {
        var names = GetMap(map, "names");
        if (names is null)
            return null;
        if (names.TryGetValue("en", out var en) && en is string enStr && !string.IsNullOrWhiteSpace(enStr))
            return enStr;
        foreach (var val in names.Values)
        {
            if (val is string s && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        return null;
    }
}
