using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// The servers of the IPv6 transition tunnels the IP Helper service (iphlpsvc) runs: Teredo's,
/// which the Teredo address names, and IP-HTTPS's, from the URL DirectAccess or netsh sets.
/// What crosses those tunnels counts on their interfaces, so what IP Helper sends their servers
/// mustn't count as well.
/// </summary>
internal static class TransitionServers
{
    private const string Service = "iphlpsvc";

    // 2001:0::/32, the Teredo prefix (RFC 4380).
    private const uint TeredoPrefix = 0x2001_0000;

    // Where IP Helper reads the IP-HTTPS URL: group policy first, then what netsh set.
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\TCPIP\v6Transition\IPHTTPS\IPHTTPSInterface";
    private const string LocalKey = @"SYSTEM\CurrentControlSet\Services\iphlpsvc\Parameters\IPHTTPS\IPHTTPSInterface";
    private const string UrlValue = "IPHTTPS_ClientUrl";

    /// <summary>Whether a svchost runs IP Helper.</summary>
    internal static bool HostedIn(IReadOnlyList<string>? services)
    {
        if (services is null)
            return false;
        foreach (var service in services)
            if (string.Equals(service, Service, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// The Teredo server a Teredo address names in its second 32 bits, and the address after
    /// it: a Teredo server answers from two in a row. None for any other address.
    /// </summary>
    internal static IPAddress[] TeredoServers(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return [];
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes) != TeredoPrefix)
            return [];
        uint server = BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]);
        return server == uint.MaxValue ? [IPv4(server)] : [IPv4(server), IPv4(server + 1)];
    }

    private static IPAddress IPv4(uint address)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
        return new IPAddress(bytes);
    }

    /// <summary>
    /// The IP-HTTPS server's addresses, looked up from the URL IP Helper is set to. None when it
    /// has no URL, as on most PCs. Throws when the name doesn't resolve, so the last ones stay.
    /// </summary>
    public static IReadOnlyList<IPAddress> ReadIpHttps() => ReadIpHttps(ReadIpHttpsUrl, Dns.GetHostAddresses);

    internal static IReadOnlyList<IPAddress> ReadIpHttps(Func<string?> readUrl, Func<string, IPAddress[]> resolve)
    {
        if (IpHttpsHost(readUrl()) is not { } host)
            return [];
        return IPAddress.TryParse(host, out var address) ? [address] : resolve(host);
    }

    /// <summary>The host an IP-HTTPS URL names, an IPv6 one without its brackets. Null when it isn't an https URL.</summary>
    internal static string? IpHttpsHost(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.DnsSafeHost.Length > 0
            ? uri.DnsSafeHost
            : null;

    private static string? ReadIpHttpsUrl()
    {
        foreach (var path in (string[])[PolicyKey, LocalKey])
        {
            using var settings = Registry.LocalMachine.OpenSubKey(path);
            if (settings?.GetValue(UrlValue) is string url && !string.IsNullOrWhiteSpace(url))
                return url;
        }
        return null;
    }
}
