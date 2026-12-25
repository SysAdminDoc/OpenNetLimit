using System.Net;

namespace OpenNetLimit.Core.Models;

public enum TransportProtocol
{
    Tcp,
    Udp,
    Other
}

public readonly record struct FlowKey(
    TransportProtocol Protocol,
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort);

public class ConnectionInfo
{
    public FlowKey FlowKey { get; init; }
    public uint ProcessId { get; init; }
    public string ProcessName { get; set; } = string.Empty;
    public string? ProcessPath { get; set; }
    public DateTime EstablishedAt { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// When the process with <see cref="ProcessId"/> was last known to be the one named here.
    /// Windows hands an exited process's ID to the next one, and a name read before then can be
    /// the old one's.
    /// </summary>
    public DateTime IdentifiedAt { get; init; } = DateTime.UtcNow;
    public DateTime? ClosedAt { get; set; }

    private sealed class ByteCounts
    {
        public long Sent;
        public long Received;
    }

    private ByteCounts _bytes = new();

    public long BytesSent
    {
        get => Volatile.Read(ref _bytes.Sent);
        set => Volatile.Write(ref _bytes.Sent, value);
    }

    public long BytesReceived
    {
        get => Volatile.Read(ref _bytes.Received);
        set => Volatile.Write(ref _bytes.Received, value);
    }

    public void AddBytesSent(long count) => Interlocked.Add(ref _bytes.Sent, count);
    public void AddBytesReceived(long count) => Interlocked.Add(ref _bytes.Received, count);

    /// <summary>
    /// Carries on from the entry this one replaces by sharing its counts, not copying them. A
    /// thread that looked up <paramref name="earlier"/> just before the swap still counts its
    /// packet where the totals are read; a copy would leave that packet on the dropped entry.
    /// Call it before this entry is shared with other threads.
    /// </summary>
    public void CarryOnFrom(ConnectionInfo earlier) => _bytes = earlier._bytes;

    public bool IsIPv6 => FlowKey.LocalAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
    public bool IsActive => ClosedAt is null;
}
