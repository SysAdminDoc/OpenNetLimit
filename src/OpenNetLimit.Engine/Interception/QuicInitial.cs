using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Reads the host name an app asks for out of the first packets it sends on a QUIC connection
/// (HTTP/3), where its TLS ClientHello goes in Initial packets. Their keys come from the
/// connection ID the packet carries (RFC 9001 section 5.2), so anyone on the path can open them,
/// and this does, for the hello's server_name. Only QUIC version 1. A hello can take more than one
/// Initial, and Chrome sends its pieces out of order, so the CRYPTO data is put back together by
/// its offsets. The packets themselves are never changed.
/// </summary>
internal sealed class QuicInitial
{
    /// <summary>The port HTTP/3 runs on, and the only one this is read for.</summary>
    internal const ushort Port = 443;

    /// <summary>As many datagrams as it looks at. A hello with a post-quantum key share takes two Initials.</summary>
    internal const int MaxPackets = 4;

    private const uint Version1 = 1;
    private const int MaxConnectionId = 20;
    private const int SampleBytes = 16;
    private const int TagBytes = 16;
    private const int NonceBytes = 12;
    private const int InitialType = 0;
    private const int RetryType = 3;

    /// <summary>RFC 9001 section 5.2, for version 1.</summary>
    private static ReadOnlySpan<byte> InitialSalt =>
    [
        0x38, 0x76, 0x2c, 0xf7, 0xf5, 0x59, 0x34, 0xb3, 0x4d, 0x17,
        0x9a, 0xe6, 0xa4, 0xc8, 0x0c, 0xad, 0xcc, 0xbb, 0x7f, 0x0a,
    ];

    private sealed record Keys(byte[] ConnectionId, byte[] Key, byte[] Iv, byte[] HeaderKey);

    private Keys? _keys;
    private byte[]? _crypto;

    /// <summary>The parts of the CRYPTO data that have come, in order, none touching another.</summary>
    private readonly List<(int Start, int End)> _have = [];

    private int _packets;

    /// <summary>The hello carried an Encrypted Client Hello extension; see <see cref="TlsHello.Encrypted"/>.</summary>
    public bool Encrypted { get; private set; }

    /// <summary>The CRYPTO data from its start up to the first part that hasn't come.</summary>
    internal ReadOnlySpan<byte> Crypto => _crypto is null ? default : _crypto.AsSpan(0, Contiguous());

    /// <summary>
    /// Takes the next datagram the app sends. True when there's nothing more to look for, with the
    /// <paramref name="name"/> if there was one. Another QUIC version, or a packet that doesn't open,
    /// ends it with no name.
    /// </summary>
    public bool Read(ReadOnlySpan<byte> datagram, out string? name)
    {
        name = null;
        if (++_packets > MaxPackets)
            return true;
        // A short header comes once the handshake is done, or the datagram isn't QUIC at all.
        if (datagram.IsEmpty || (datagram[0] & 0x80) == 0)
            return true;
        // One datagram can hold several packets (RFC 9000 section 12.2), each long one with its length.
        while (!datagram.IsEmpty && (datagram[0] & 0x80) != 0)
        {
            if (!TryOpenNext(ref datagram))
                return true;
        }

        int have = Contiguous();
        if (have == 0)
            return _packets == MaxPackets;
        var outcome = TlsHello.FindInHandshake(_crypto.AsSpan(0, have), out name, out bool encrypted);
        if (outcome == TlsHello.Outcome.NeedsMore)
            name = null;
        if (outcome != TlsHello.Outcome.NeedsMore || have == TlsHello.MaxBytes || _packets == MaxPackets)
        {
            Encrypted = encrypted;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Opens the long-header packet at the start of <paramref name="datagram"/> and moves past it,
    /// skipping one that isn't an Initial. False when it isn't version 1 or doesn't open.
    /// </summary>
    private bool TryOpenNext(ref ReadOnlySpan<byte> datagram)
    {
        var packet = datagram;
        // The first byte, the version and the destination connection ID's length.
        if (packet.Length < 6 || (packet[0] & 0x40) == 0 || BinaryPrimitives.ReadUInt32BigEndian(packet[1..]) != Version1)
            return false;
        int type = packet[0] >> 4 & 0x03;
        if (type == RetryType)
            return false;
        int at = 5;
        if (!TryTakeConnectionId(packet, ref at, out var connectionId) || !TryTakeConnectionId(packet, ref at, out _))
            return false;
        if (type == InitialType)
        {
            if (!TryVarint(packet, ref at, out ulong tokenLength) || tokenLength > (ulong)(packet.Length - at))
                return false;
            at += (int)tokenLength;
        }
        if (!TryVarint(packet, ref at, out ulong length) || length > (ulong)(packet.Length - at))
            return false;
        int end = at + (int)length;
        datagram = datagram[end..];
        return type != InitialType || TryOpenInitial(packet[..end], connectionId, at);
    }

    /// <summary>
    /// Takes header protection off a copy of the header, opens the payload with AES-128-GCM and
    /// keeps its CRYPTO frames' data (RFC 9001 sections 5.3 and 5.4).
    /// </summary>
    private bool TryOpenInitial(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> connectionId, int numberAt)
    {
        // The sample starts 4 bytes past where the packet number does, whatever its length.
        if (packet.Length < numberAt + 4 + SampleBytes)
            return false;
        // The keys come from the client's first Initial and stay when the server's reply gives it
        // another destination ID (RFC 9001 section 5.2). Only a Retry changes them, so a new ID
        // tries the kept keys first.
        if (_keys is { } kept)
        {
            if (TryOpenWith(kept, packet, numberAt, out var frames))
                return TakeFrames(frames);
            if (connectionId.SequenceEqual(kept.ConnectionId))
                return false;
        }
        var keys = KeysFor(connectionId);
        if (!TryOpenWith(keys, packet, numberAt, out var opened))
            return false;
        _keys = keys;
        return TakeFrames(opened);
    }

    private static bool TryOpenWith(Keys keys, ReadOnlySpan<byte> packet, int numberAt, out byte[] frames)
    {
        frames = [];
        Span<byte> mask = stackalloc byte[SampleBytes];
        using (var aes = Aes.Create())
        {
            aes.Key = keys.HeaderKey;
            aes.EncryptEcb(packet.Slice(numberAt + 4, SampleBytes), mask, PaddingMode.None);
        }
        // A long header protects the low 4 bits of its first byte, which hold the number's length.
        int numberLength = ((packet[0] ^ mask[0]) & 0x03) + 1;
        int payloadAt = numberAt + numberLength;
        if (packet.Length - payloadAt < TagBytes)
            return false;
        byte[] header = packet[..payloadAt].ToArray();
        header[0] ^= (byte)(mask[0] & 0x0f);
        // A client's first Initials are numbered from 0, so the number sent is the whole number.
        ulong number = 0;
        for (int i = 0; i < numberLength; i++)
        {
            header[numberAt + i] ^= mask[1 + i];
            number = number << 8 | header[numberAt + i];
        }
        Span<byte> nonce = stackalloc byte[NonceBytes];
        keys.Iv.CopyTo(nonce);
        for (int i = 0; i < 8; i++)
            nonce[NonceBytes - 1 - i] ^= (byte)(number >> 8 * i);

        var opened = new byte[packet.Length - payloadAt - TagBytes];
        try
        {
            using var gcm = new AesGcm(keys.Key, TagBytes);
            gcm.Decrypt(nonce, packet.Slice(payloadAt, opened.Length), packet[^TagBytes..], opened, header);
        }
        catch (CryptographicException)
        {
            return false;
        }
        frames = opened;
        return true;
    }

    /// <summary>
    /// Keeps what the CRYPTO frames carry. PADDING, PING and ACK are passed over. Anything else
    /// can't be in an Initial (RFC 9000 section 12.4), so the packet isn't read further.
    /// </summary>
    private bool TakeFrames(ReadOnlySpan<byte> frames)
    {
        int at = 0;
        while (at < frames.Length)
        {
            byte type = frames[at++];
            switch (type)
            {
                case 0x00 or 0x01:
                    continue;
                case 0x02 or 0x03:
                    // The largest acknowledged, the delay, the count of ranges and the first range,
                    // then a gap and a range for each, and three ECN counts after a 0x03.
                    if (!TryVarint(frames, ref at, out _) || !TryVarint(frames, ref at, out _)
                        || !TryVarint(frames, ref at, out ulong ranges) || !TryVarint(frames, ref at, out _)
                        || ranges > (ulong)frames.Length)
                        return false;
                    for (ulong i = 0, count = ranges * 2 + (type == 0x03 ? 3UL : 0UL); i < count; i++)
                    {
                        if (!TryVarint(frames, ref at, out _))
                            return false;
                    }
                    continue;
                case 0x06:
                    if (!TryVarint(frames, ref at, out ulong offset) || !TryVarint(frames, ref at, out ulong length)
                        || length > (ulong)(frames.Length - at))
                        return false;
                    Keep(offset, frames.Slice(at, (int)length));
                    at += (int)length;
                    continue;
                case 0x1c:
                    return true;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>Puts a piece of the CRYPTO data where its offset says, up to <see cref="TlsHello.MaxBytes"/>.</summary>
    private void Keep(ulong offset, ReadOnlySpan<byte> data)
    {
        if (offset >= TlsHello.MaxBytes || data.IsEmpty)
            return;
        int start = (int)offset;
        data = data[..Math.Min(data.Length, TlsHello.MaxBytes - start)];
        _crypto ??= new byte[TlsHello.MaxBytes];
        data.CopyTo(_crypto.AsSpan(start));
        int end = start + data.Length;
        int i = 0;
        while (i < _have.Count && _have[i].End < start)
            i++;
        while (i < _have.Count && _have[i].Start <= end)
        {
            start = Math.Min(start, _have[i].Start);
            end = Math.Max(end, _have[i].End);
            _have.RemoveAt(i);
        }
        _have.Insert(i, (start, end));
    }

    private int Contiguous() => _have.Count > 0 && _have[0].Start == 0 ? _have[0].End : 0;

    /// <summary>The client's Initial keys for a destination connection ID (RFC 9001 section 5.2).</summary>
    private static Keys KeysFor(ReadOnlySpan<byte> connectionId)
    {
        Span<byte> initial = stackalloc byte[32];
        HKDF.Extract(HashAlgorithmName.SHA256, connectionId, InitialSalt, initial);
        Span<byte> client = stackalloc byte[32];
        ExpandLabel(initial, "client in", client);
        var keys = new Keys(connectionId.ToArray(), new byte[16], new byte[NonceBytes], new byte[16]);
        ExpandLabel(client, "quic key", keys.Key);
        ExpandLabel(client, "quic iv", keys.Iv);
        ExpandLabel(client, "quic hp", keys.HeaderKey);
        return keys;
    }

    /// <summary>TLS 1.3's HKDF-Expand-Label (RFC 8446 section 7.1) with no context.</summary>
    private static void ExpandLabel(ReadOnlySpan<byte> secret, string label, Span<byte> output)
    {
        string full = "tls13 " + label;
        Span<byte> info = stackalloc byte[4 + full.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)output.Length);
        info[2] = (byte)full.Length;
        Encoding.ASCII.GetBytes(full, info[3..]);
        info[^1] = 0;
        HKDF.Expand(HashAlgorithmName.SHA256, secret, output, info);
    }

    /// <summary>A connection ID with its length in front, of at most 20 bytes in version 1.</summary>
    private static bool TryTakeConnectionId(ReadOnlySpan<byte> packet, ref int at, out ReadOnlySpan<byte> id)
    {
        id = default;
        if (at >= packet.Length)
            return false;
        int length = packet[at];
        if (length > MaxConnectionId || packet.Length - at - 1 < length)
            return false;
        id = packet.Slice(at + 1, length);
        at += 1 + length;
        return true;
    }

    /// <summary>A variable-length integer (RFC 9000 section 16): 1, 2, 4 or 8 bytes, by its first two bits.</summary>
    private static bool TryVarint(ReadOnlySpan<byte> data, ref int at, out ulong value)
    {
        value = 0;
        if (at >= data.Length)
            return false;
        int length = 1 << (data[at] >> 6);
        if (data.Length - at < length)
            return false;
        value = (ulong)(data[at] & 0x3f);
        for (int i = 1; i < length; i++)
            value = value << 8 | data[at + i];
        at += length;
        return true;
    }
}

/// <summary>What a QUIC flow to port 443 said of its own name, kept with its flow as <see cref="TcpState"/> is for TCP.</summary>
internal sealed class QuicState
{
    /// <summary>Reads the first datagrams the app sends for the host name in them. Null once that's done.</summary>
    public QuicInitial? Hello { get; set; } = new();

    /// <summary>The host name the app's hello asked for; see <see cref="TcpState.HelloNames"/>.</summary>
    public IReadOnlyList<string>? HelloNames { get; set; }
}
