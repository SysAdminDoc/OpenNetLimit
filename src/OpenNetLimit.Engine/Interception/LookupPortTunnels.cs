using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Kernel flows on the DNS and NTP ports that carry a VPN rather than lookups. A WireGuard or
/// OpenVPN DCO tunnel moved to port 53 or 123 gets past firewalls that only let lookups out, and
/// its keepalives and ACKs are a lookup's size. Once one of a flow's packets has gone past that
/// size, the rest of the flow counts too. A flow is forgotten two minutes after its last packet,
/// and only the most recently used are kept.
/// </summary>
internal sealed class LookupPortTunnels
{
    private readonly record struct Key(TransportProtocol Protocol, WinDivertInterceptor.PacketEndpoints Ends);

    internal const int MaxFlows = 256;
    internal const long ForgottenAfterMs = 120_000;

    private readonly Dictionary<Key, long> _flows = new();
    private readonly Lock _lock = new();
    private readonly Func<long> _nowMs;

    /// <summary>How many flows are kept, read without the lock so lookups skip it while there are none.</summary>
    private volatile int _count;

    public LookupPortTunnels()
        : this(() => Environment.TickCount64)
    {
    }

    internal LookupPortTunnels(Func<long> nowMs) => _nowMs = nowMs;

    internal int Count => _count;

    /// <summary>
    /// Whether a kernel packet's flow is a tunnel on a lookup port: this packet is bigger than a
    /// lookup, or one of the flow's before it was. Only port 53 and 123 at the far end are looked at.
    /// </summary>
    public bool Saw(TransportProtocol protocol, in WinDivertInterceptor.PacketEndpoints ends, int payloadLength)
    {
        if (ends.RemotePort is not (53 or 123))
            return false;
        bool tunnel = payloadLength > WinDivertInterceptor.LookupPayloadMax;
        if (!tunnel && _count == 0)
            return false;
        var key = new Key(protocol, ends);
        long now = _nowMs();
        lock (_lock)
        {
            if (!tunnel)
            {
                if (!_flows.TryGetValue(key, out long seenAt))
                    return false;
                if (now - seenAt >= ForgottenAfterMs)
                {
                    _flows.Remove(key);
                    _count = _flows.Count;
                    return false;
                }
            }
            _flows[key] = now;
            if (_flows.Count > MaxFlows)
                Trim(now);
            _count = _flows.Count;
            return true;
        }
    }

    /// <summary>
    /// Drops the flows quiet for two minutes, then the least recently used, down to seven eighths
    /// of the limit so the next new flow doesn't trim again.
    /// </summary>
    private void Trim(long now)
    {
        foreach (var (key, seenAt) in _flows)
            if (now - seenAt >= ForgottenAfterMs)
                _flows.Remove(key);
        int excess = _flows.Count - MaxFlows * 7 / 8;
        if (excess <= 0)
            return;
        foreach (var key in _flows.OrderBy(flow => flow.Value).Take(excess).Select(flow => flow.Key).ToList())
            _flows.Remove(key);
    }
}
