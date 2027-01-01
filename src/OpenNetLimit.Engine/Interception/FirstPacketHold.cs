using System.Diagnostics;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Outbound packets that open a flow nothing has named yet: a UDP datagram or a TCP SYN. The flow
/// layer reports a TCP connection once it's set up and a UDP one about when its first datagram
/// goes, and the socket tables were read every 30 seconds, so a blocked app's first packets got
/// out. Each one here waits up to <see cref="MaxWaitMs"/> for the flow layer or a table read to
/// name its flow, and is then judged like any other packet. One still unknown by then goes on, and
/// its flow isn't held again: Windows' NAT for WSL or a VM sends plenty that no socket owns.
/// Not thread-safe; the interceptor calls it under the lock its network loop holds.
/// </summary>
internal sealed class FirstPacketHold
{
    internal const int MaxPackets = 256;
    internal const int MaxBytes = 1024 * 1024;
    internal const long MaxWaitMs = 50;
    /// <summary>How often the tables are read while no read names a held flow, as with a NAT's flood.</summary>
    internal const long ReadEveryMs = 250;
    /// <summary>How soon after a read that named one the next can come, for a page that opens many connections.</summary>
    internal const long ReadAgainAfterNamingMs = 50;
    internal const int MaxUnknown = 8192;
    internal const long UnknownForgottenAfterMs = 30_000;

    internal readonly record struct Held(FlowKey Key, byte[] Packet, WinDivertAddress Addr, long DueMs);

    private readonly Func<long> _nowMs;
    private readonly List<Held> _held = [];
    private readonly Dictionary<FlowKey, int> _heldPerFlow = [];
    private readonly Dictionary<FlowKey, long> _unknown = [];
    private int _heldBytes;
    private volatile int _count;
    private long _lastReadMs = long.MinValue / 2;
    private bool _lastReadNamed;
    private bool _heldSinceRead;

    public FirstPacketHold(Func<long>? nowMs = null) => _nowMs = nowMs ?? StopwatchMs;

    private static long StopwatchMs() => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

    public long NowMs => _nowMs();

    /// <summary>How many packets wait, readable from any thread.</summary>
    public int Count => _count;

    /// <summary>Whether a packet of this flow waits here.</summary>
    public bool IsHolding(in FlowKey key) => _heldPerFlow.ContainsKey(key);

    /// <summary>
    /// Holds the packet when it opens a flow, or follows one that's held so it can't leave first.
    /// False when it isn't one, its flow was found unknown before, or the hold is full.
    /// </summary>
    public bool TryHold(in FlowKey key, ReadOnlySpan<byte> packet, in WinDivertAddress addr, bool opensFlow)
    {
        long now = _nowMs();
        if (_unknown.ContainsKey(key))
        {
            _unknown[key] = now;
            return false;
        }
        if ((!opensFlow && !_heldPerFlow.ContainsKey(key)) || _held.Count >= MaxPackets || _heldBytes + packet.Length > MaxBytes)
            return false;

        _held.Add(new Held(key, packet.ToArray(), addr, now + MaxWaitMs));
        _heldPerFlow[key] = _heldPerFlow.GetValueOrDefault(key) + 1;
        _heldBytes += packet.Length;
        _count = _held.Count;
        _heldSinceRead = true;
        return true;
    }

    /// <summary>
    /// Takes, in the order they came, every packet of a flow <paramref name="isKnown"/> now names
    /// or whose first packet has waited long enough. A flow let go unnamed is remembered as unknown.
    /// Returns how many flows were named.
    /// </summary>
    public int TakeReleasable(Func<FlowKey, bool> isKnown, List<Held> into)
    {
        if (_held.Count == 0)
            return 0;
        long now = _nowMs();
        var going = new Dictionary<FlowKey, bool>();
        foreach (var held in _held)
        {
            if (going.ContainsKey(held.Key))
                continue;
            if (isKnown(held.Key))
                going[held.Key] = true;
            else if (held.DueMs <= now)
                going[held.Key] = false;
        }
        if (going.Count == 0)
            return 0;

        int named = 0;
        foreach (var (key, known) in going)
        {
            _heldPerFlow.Remove(key);
            if (known)
                named++;
            else
                RememberUnknown(key, now);
        }
        _held.RemoveAll(held =>
        {
            if (!going.ContainsKey(held.Key))
                return false;
            into.Add(held);
            _heldBytes -= held.Packet.Length;
            return true;
        });
        _count = _held.Count;
        return named;
    }

    private void RememberUnknown(in FlowKey key, long now)
    {
        if (_unknown.Count >= MaxUnknown)
        {
            foreach (var (old, seenAt) in _unknown)
            {
                if (now - seenAt >= UnknownForgottenAfterMs)
                    _unknown.Remove(old);
            }
            // Every one seen lately: those go through one more hold each.
            if (_unknown.Count >= MaxUnknown)
                _unknown.Clear();
        }
        _unknown[key] = now;
    }

    /// <summary>
    /// Whether the socket tables should be read now: a packet was held since the last read began,
    /// one still waits, and that read is old enough. One read in a while does for any number of
    /// unknown flows. With nothing left waiting (the flow layer named a UDP flow first) a read
    /// would name nothing and hold off the next one, so an app's SYN right after its datagram got
    /// no read in its wait and went out.
    /// </summary>
    public bool TakeReadDue()
    {
        long now = _nowMs();
        if (_held.Count == 0)
            _heldSinceRead = false;
        if (!_heldSinceRead || now - _lastReadMs < (_lastReadNamed ? ReadAgainAfterNamingMs : ReadEveryMs))
            return false;
        _lastReadMs = now;
        _heldSinceRead = false;
        return true;
    }

    /// <summary>Says whether the read just made named a held flow, which lets the next one come sooner.</summary>
    public void ReadNamed(bool named) => _lastReadNamed = named;

    /// <summary>How long until something here is due: a packet's wait ending, or a wanted read. Infinite with nothing held.</summary>
    public int MillisecondsUntilDue()
    {
        if (_held.Count == 0)
            return Timeout.Infinite;
        long now = _nowMs();
        long due = _held[0].DueMs;
        if (_heldSinceRead)
            due = Math.Min(due, _lastReadMs + (_lastReadNamed ? ReadAgainAfterNamingMs : ReadEveryMs));
        return (int)Math.Clamp(due - now, 0, MaxWaitMs);
    }

    /// <summary>Takes everything, for a stop.</summary>
    public void TakeAll(List<Held> into)
    {
        into.AddRange(_held);
        _held.Clear();
        _heldPerFlow.Clear();
        _heldBytes = 0;
        _count = 0;
    }
}
