using System.Buffers.Binary;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// The far ends of Windows' own VPN connections (SSTP, L2TP, PPTP, IKEv2), read from RAS: the
/// server each one's encrypted side goes to. Those VPNs are PPP links, which count inside, so
/// their encrypted side mustn't count as well.
/// </summary>
internal static class WindowsVpnServers
{
    // RASCONNW and RASCONNSTATUSW as 64-bit Windows 7 and later lay them out: ras.h packs them to
    // four bytes, so the connection's handle starts at byte 4. RAS turns down any other size.
    internal const int RasConnSize = 1388;
    internal const int RasConnStatusSize = 608;
    private const int HandleOffset = 4;
    private const int RemoteEndPointOffset = 584;

    // RASTUNNELENDPOINT's dwType.
    private const int EndPointIPv4 = 1;
    private const int EndPointIPv6 = 2;

    private const int ErrorBufferTooSmall = 603;

    /// <summary>
    /// The services that carry Windows' own VPNs: PPTP's control and SSTP from RasMan and
    /// SstpSvc, IKE and IPsec policy from IKEEXT and PolicyAgent. The kernel sends the rest.
    /// </summary>
    private static readonly FrozenSet<string> Services = new[] { "RasMan", "SstpSvc", "IKEEXT", "PolicyAgent" }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a svchost runs one of the services that carry Windows' own VPNs.</summary>
    internal static bool HostedIn(IReadOnlyList<string>? services)
    {
        if (services is null)
            return false;
        foreach (var service in services)
            if (Services.Contains(service))
                return true;
        return false;
    }

    /// <summary>Every live RAS connection's server address. Throws when RAS can't list them.</summary>
    public static IReadOnlyList<IPAddress> Read()
    {
        if (!Environment.Is64BitProcess)
            return [];
        int capacity = 4;
        while (true)
        {
            var connections = new byte[capacity * RasConnSize];
            BinaryPrimitives.WriteInt32LittleEndian(connections, RasConnSize);
            int bytes = connections.Length;
            int error = RasEnumConnections(connections, ref bytes, out int count);
            if (error == ErrorBufferTooSmall && bytes > connections.Length)
            {
                // A connection came up since the last try: make room for what RAS asked for.
                capacity = bytes / RasConnSize + 1;
                continue;
            }
            if (error != 0)
                throw new Win32Exception(error);

            var servers = new List<IPAddress>();
            var status = new byte[RasConnStatusSize];
            for (int i = 0; i < Math.Min(count, capacity); i++)
            {
                var handle = (nint)BinaryPrimitives.ReadInt64LittleEndian(connections.AsSpan(i * RasConnSize + HandleOffset));
                Array.Clear(status);
                BinaryPrimitives.WriteInt32LittleEndian(status, RasConnStatusSize);
                // A connection that hung up since it was listed has no status to give.
                if (RasGetConnectStatus(handle, status) == 0 && RemoteEndPoint(status) is { } server)
                    servers.Add(server);
            }
            return servers;
        }
    }

    /// <summary>The server address in a RASCONNSTATUSW, or null when it has none.</summary>
    internal static IPAddress? RemoteEndPoint(ReadOnlySpan<byte> status)
    {
        int type = BinaryPrimitives.ReadInt32LittleEndian(status[RemoteEndPointOffset..]);
        var address = status.Slice(RemoteEndPointOffset + 4, 16);
        var server = type switch
        {
            EndPointIPv4 => new IPAddress(address[..4]),
            EndPointIPv6 => new IPAddress(address),
            _ => null
        };
        return server is null || server.Equals(IPAddress.Any) || server.Equals(IPAddress.IPv6Any) ? null : server;
    }

    [DllImport("rasapi32.dll", EntryPoint = "RasEnumConnectionsW")]
    private static extern int RasEnumConnections([In, Out] byte[] connections, ref int bytes, out int count);

    [DllImport("rasapi32.dll", EntryPoint = "RasGetConnectStatusW")]
    private static extern int RasGetConnectStatus(nint connection, [In, Out] byte[] status);
}
