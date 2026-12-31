using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Where each interface's routes lead, from the routing table: the next hops they go through,
/// its gateways among them, and each host it has a route of its own to. A VPN whose encrypted
/// side hides its tunnel (ESP) shows it this way when the tunnel goes through its server.
/// </summary>
internal static class RouteHops
{
    // MIB_IPFORWARD_TABLE2 and MIB_IPFORWARD_ROW2 as netioapi.h lays them out: the rows start at
    // byte 8, 104 bytes each, with the interface's index at byte 8, the destination (a
    // SOCKADDR_INET) at 12 with its prefix length at 40, and the next hop at 44.
    internal const int RowSize = 104;
    private const int RowsOffset = 8;
    private const int IndexOffset = 8;
    private const int DestinationOffset = 12;
    private const int PrefixLengthOffset = 40;
    private const int NextHopOffset = 44;
    private const int SockAddrSize = 28;

    private const ushort AfUnspec = 0;
    private const ushort AfInet = 2;
    private const ushort AfInet6 = 23;

    /// <summary>Every interface's hops in both families, by its index. Throws when the table can't be read.</summary>
    public static Dictionary<uint, List<IPAddress>> Read()
    {
        int error = GetIpForwardTable2(AfUnspec, out nint table);
        if (error != 0)
            throw new Win32Exception(error);
        try
        {
            int count = Marshal.ReadInt32(table);
            var rows = new byte[checked(count * RowSize)];
            Marshal.Copy(table + RowsOffset, rows, 0, rows.Length);
            var hops = new Dictionary<uint, List<IPAddress>>();
            for (int i = 0; i < count; i++)
                Add(rows.AsSpan(i * RowSize, RowSize), hops);
            return hops;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// <summary>Adds a route's next hop, and its destination when that's a single host, to its interface's hops.</summary>
    internal static void Add(ReadOnlySpan<byte> row, Dictionary<uint, List<IPAddress>> hops)
    {
        uint index = BinaryPrimitives.ReadUInt32LittleEndian(row[IndexOffset..]);
        if (AddressIn(row.Slice(DestinationOffset, SockAddrSize)) is { } destination
            && row[PrefixLengthOffset] == (destination.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
            AddTo(hops, index, destination);
        if (AddressIn(row.Slice(NextHopOffset, SockAddrSize)) is { } nextHop)
            AddTo(hops, index, nextHop);
    }

    private static void AddTo(Dictionary<uint, List<IPAddress>> hops, uint index, IPAddress address)
    {
        if (!hops.TryGetValue(index, out var list))
            hops[index] = list = [];
        if (!list.Contains(address))
            list.Add(address);
    }

    /// <summary>The address in a SOCKADDR_INET. Null for none, the unspecified one, or the broadcast every interface routes.</summary>
    private static IPAddress? AddressIn(ReadOnlySpan<byte> sockAddr)
    {
        var address = BinaryPrimitives.ReadUInt16LittleEndian(sockAddr) switch
        {
            AfInet => new IPAddress(sockAddr.Slice(4, 4)),
            AfInet6 => new IPAddress(sockAddr.Slice(8, 16)),
            _ => null
        };
        return address is null || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast)
            ? null
            : address;
    }

    // The route's metric offset in MIB_IPFORWARD_ROW2. MIB_IPINTERFACE_ROW is 168 bytes, its
    // family at byte 0, its index at 16 and its metric at 148; MIB_IPINTERFACE_TABLE's rows start at 8.
    private const int RouteMetricOffset = 84;
    private const int InterfaceRowSize = 168;
    private const int InterfaceIndexOffset = 16;
    private const int InterfaceMetricOffset = 148;

    /// <summary>A default route: its family, its interface's index, and its metric with the interface's added, as Windows weighs it.</summary>
    internal readonly record struct DefaultRoute(AddressFamily Family, uint Index, long Metric);

    /// <summary>
    /// Every default route (0.0.0.0/0 and ::/0), weighed as Windows weighs them to pick one: "the
    /// summation of interface metric ... and the route metric offset". Throws when a table can't be read.
    /// </summary>
    public static List<DefaultRoute> ReadDefaultRoutes()
    {
        var interfaceMetrics = ReadInterfaceMetrics();
        int error = GetIpForwardTable2(AfUnspec, out nint table);
        if (error != 0)
            throw new Win32Exception(error);
        try
        {
            int count = Marshal.ReadInt32(table);
            var rows = new byte[checked(count * RowSize)];
            Marshal.Copy(table + RowsOffset, rows, 0, rows.Length);
            var routes = new List<DefaultRoute>();
            for (int i = 0; i < count; i++)
            {
                var row = rows.AsSpan(i * RowSize, RowSize);
                ushort family = BinaryPrimitives.ReadUInt16LittleEndian(row[DestinationOffset..]);
                if (row[PrefixLengthOffset] != 0 || family is not (AfInet or AfInet6))
                    continue;
                uint index = BinaryPrimitives.ReadUInt32LittleEndian(row[IndexOffset..]);
                long metric = BinaryPrimitives.ReadUInt32LittleEndian(row[RouteMetricOffset..])
                    + interfaceMetrics.GetValueOrDefault((family, index));
                routes.Add(new DefaultRoute(family == AfInet ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6,
                    index, metric));
            }
            return routes;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    private static Dictionary<(ushort Family, uint Index), uint> ReadInterfaceMetrics()
    {
        int error = GetIpInterfaceTable(AfUnspec, out nint table);
        if (error != 0)
            throw new Win32Exception(error);
        try
        {
            int count = Marshal.ReadInt32(table);
            var rows = new byte[checked(count * InterfaceRowSize)];
            Marshal.Copy(table + RowsOffset, rows, 0, rows.Length);
            var metrics = new Dictionary<(ushort, uint), uint>();
            for (int i = 0; i < count; i++)
            {
                var row = rows.AsSpan(i * InterfaceRowSize, InterfaceRowSize);
                metrics[(BinaryPrimitives.ReadUInt16LittleEndian(row), BinaryPrimitives.ReadUInt32LittleEndian(row[InterfaceIndexOffset..]))] =
                    BinaryPrimitives.ReadUInt32LittleEndian(row[InterfaceMetricOffset..]);
            }
            return metrics;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpInterfaceTable(ushort family, out nint table);

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpForwardTable2(ushort family, out nint table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(nint memory);
}
