using System.Net;

namespace OpenNetLimit.Core.Models;

/// <summary>Which packets the whole-PC limit covers, and a rule for only one side of the network.</summary>
public static class PcLimitScope
{
    /// <summary>
    /// Whether a packet with this remote end counts toward the limit in its direction. Traffic
    /// within the PC never does, and the local network only when the limit includes it.
    /// <paramref name="loopback"/> is WinDivert saying the packet never leaves the PC, which also
    /// covers traffic to the PC's own network and public addresses. It has no default, so a caller
    /// can't leave it out and count that traffic again.
    /// </summary>
    public static bool Applies(WholePcLimit? limit, bool isUpload, IPAddress remote, bool loopback) =>
        Applies(limit, isUpload, remote, loopback, pastALink: false);

    /// <param name="pastALink">
    /// The packet crossed a dial-up link, Windows' own VPNs included, so a private address is out
    /// past it: a company network behind a VPN uses them too. Link-local and multicast addresses
    /// never get further than the link, so they stay local.
    /// </param>
    public static bool Applies(WholePcLimit? limit, bool isUpload, IPAddress remote, bool loopback, bool pastALink)
    {
        if (limit is null || loopback)
            return false;
        long rate = isUpload ? limit.UploadBytesPerSecond : limit.DownloadBytesPerSecond;
        if (rate <= 0)
            return false;
        var scope = ScopeOf(remote, loopback, pastALink);
        return scope == TrafficScope.Internet || (limit.IncludeLan && scope == TrafficScope.Local);
    }

    /// <summary>
    /// The side of the network a packet is on: the internet or the local network, or
    /// <see cref="TrafficScope.All"/> for one that never leaves the PC and is on neither.
    /// </summary>
    public static TrafficScope ScopeOf(IPAddress remote, bool loopback, bool pastALink)
    {
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        if (loopback || IPAddress.IsLoopback(remote))
            return TrafficScope.All;
        return IsLocalNetwork(remote) && !(pastALink && (IsPrivate(remote) || OnOwnNetwork(remote)))
            ? TrafficScope.Local
            : TrafficScope.Internet;
    }

    /// <summary>
    /// The IPv6 networks the PC's own adapters are on, tunnels and VPN adapters left out. Swapped
    /// whole when the network changes, and read without a lock for every packet.
    /// </summary>
    private static volatile IPNetwork[] _ownNetworks = [];

    /// <summary>
    /// Takes the PC's IPv6 addresses with their prefix lengths, so a neighbor reached over its
    /// public IPv6 address counts as the local network. Link-local addresses are local anyway,
    /// and prefixes shorter than /48 (a provider's, not a home network's) or a whole /128 are left
    /// out. Temporary addresses on the same network count once.
    /// </summary>
    public static void SetOwnNetworks(IEnumerable<(IPAddress Address, int PrefixLength)> addresses)
    {
        var networks = new List<IPNetwork>();
        Span<byte> bytes = stackalloc byte[16];
        foreach (var (address, prefixLength) in addresses)
        {
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || address.IsIPv6LinkLocal
                || address.IsIPv4MappedToIPv6 || prefixLength is < 48 or >= 128 || !address.TryWriteBytes(bytes, out _))
                continue;
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] &= (byte)(0xFF << (8 - Math.Clamp(prefixLength - i * 8, 0, 8)));
            var network = new IPNetwork(new IPAddress(bytes), prefixLength);
            if (!networks.Contains(network))
                networks.Add(network);
        }
        _ownNetworks = [.. networks];
    }

    private static bool OnOwnNetwork(IPAddress address)
    {
        foreach (var network in _ownNetworks)
        {
            if (network.Contains(address))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Private (RFC 1918), link-local, unique local (fc00::/7), the old IPv6 site-local
    /// (fec0::/10) and multicast or broadcast addresses, and an address on one of the PC's own
    /// IPv6 networks (<see cref="SetOwnNetworks"/>). Carrier-grade NAT (100.64.0.0/10) is the provider's side, so it isn't local.
    /// </summary>
    public static bool IsLocalNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IsPrivate(address))
            return true;
        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out int length))
            return false;
        if (length == 4)
            return (b[0] == 169 && b[1] == 254)
                || b[0] == 0
                || b[0] >= 224;
        return (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)
            || b[0] == 0xFF
            || OnOwnNetwork(address);
    }

    /// <summary>
    /// Private (RFC 1918), unique local (fc00::/7) and the old IPv6 site-local (fec0::/10)
    /// addresses: ones a network hands out to its own hosts, which a VPN can route to as well.
    /// </summary>
    private static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out int length))
            return false;
        if (length == 4)
            return b[0] == 10
                || (b[0] == 172 && (b[1] & 0xF0) == 16)
                || (b[0] == 192 && b[1] == 168);
        return (b[0] & 0xFE) == 0xFC
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0);
    }
}
