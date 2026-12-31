using System.Buffers.Binary;
using System.Net;
using System.Text;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Reads the host name an app asks for out of the first data it sends on a TCP connection: the
/// server_name in its TLS ClientHello (RFC 6066). It's the only name there is when the app looked
/// the address up in private. A hello can take a few packets, so the start is kept until the name
/// has come by. Encrypted Client Hello hides the real name and leaves its provider's.
/// </summary>
internal sealed class TlsHello
{
    /// <summary>As far into a connection as it looks. A hello is up to 2 KB, more when it resumes a session.</summary>
    internal const int MaxBytes = 8 * 1024;

    /// <summary>As many packets with data as it looks at.</summary>
    internal const int MaxPackets = 8;

    private const byte HandshakeRecord = 0x16;
    private const byte ClientHello = 1;
    private const int LargestRecord = 16 * 1024;
    private const int ServerName = 0;
    private const int EncryptedClientHello = 0xfe0d;

    private byte[]? _start;
    private int _length;
    private int _packets;
    private uint _next;

    internal enum Outcome { NeedsMore, NoName, Name }

    /// <summary>
    /// The hello carried an Encrypted Client Hello extension, so its name may be only the provider's
    /// (Cloudflare's is cloudflare-ech.com). A client with nothing to encrypt sends a dummy one too
    /// (GREASE, RFC 9849), so it says the name might be a cover, not that it is.
    /// </summary>
    public bool Encrypted { get; private set; }

    /// <summary>
    /// Takes the next packet with data the app sends. True when there's nothing more to look for,
    /// with the <paramref name="name"/> if there was one.
    /// </summary>
    public bool Read(in TcpSegment segment, ReadOnlySpan<byte> data, out string? name)
    {
        name = null;
        if (_packets++ == 0)
            _next = segment.Sequence;
        else if (_packets > MaxPackets)
            return true;
        // Sent again, some or all of it was here before. One from further on has a gap in front of it.
        int seen = unchecked((int)(_next - segment.Sequence));
        if (seen < 0 || seen >= data.Length)
            return false;
        data = data[seen..];
        data = data[..Math.Min(data.Length, MaxBytes - _length)];
        _next = unchecked(_next + (uint)data.Length);

        if (_start is not null)
        {
            data.CopyTo(_start.AsSpan(_length));
            _length += data.Length;
            data = _start.AsSpan(0, _length);
        }
        if (Find(data, out name, out bool encrypted) != Outcome.NeedsMore || data.Length == MaxBytes)
        {
            Encrypted = encrypted;
            return true;
        }
        name = null;
        if (_start is null)
        {
            _start = new byte[MaxBytes];
            data.CopyTo(_start);
            _length = data.Length;
        }
        return false;
    }

    /// <summary>
    /// Everything in here comes from the network, so every length is checked against what's there.
    /// The name counts once every extension has come by, since an ECH one can follow it.
    /// </summary>
    private static Outcome Find(ReadOnlySpan<byte> sent, out string? name, out bool encrypted)
    {
        name = null;
        encrypted = false;
        if (sent[0] != HandshakeRecord)
            return Outcome.NoName;
        if (sent.Length < 9)
            return Outcome.NeedsMore;
        int recordLength = BinaryPrimitives.ReadUInt16BigEndian(sent[3..]);
        int helloLength = sent[6] << 16 | BinaryPrimitives.ReadUInt16BigEndian(sent[7..]);
        // One spread over several records would be bigger than this looks at.
        if (sent[1] != 3 || recordLength > LargestRecord || sent[5] != ClientHello || helloLength + 4 > recordLength)
            return Outcome.NoName;
        return FindInHello(sent[9..], helloLength, out name, out encrypted);
    }

    /// <summary>
    /// The same for a handshake message with no TLS record around it, as QUIC carries the hello in
    /// its CRYPTO frames (RFC 9001): its type, its length in three bytes, then the hello.
    /// </summary>
    internal static Outcome FindInHandshake(ReadOnlySpan<byte> handshake, out string? name, out bool encrypted)
    {
        name = null;
        encrypted = false;
        if (handshake.IsEmpty)
            return Outcome.NeedsMore;
        if (handshake[0] != ClientHello)
            return Outcome.NoName;
        if (handshake.Length < 4)
            return Outcome.NeedsMore;
        int helloLength = handshake[1] << 16 | BinaryPrimitives.ReadUInt16BigEndian(handshake[2..]);
        if (helloLength + 4 > MaxBytes)
            return Outcome.NoName;
        return FindInHello(handshake[4..], helloLength, out name, out encrypted);
    }

    /// <summary>A ClientHello from its version on, which its handshake header said is <paramref name="helloLength"/> bytes.</summary>
    private static Outcome FindInHello(ReadOnlySpan<byte> hello, int helloLength, out string? name, out bool encrypted)
    {
        name = null;
        encrypted = false;
        bool whole = hello.Length >= helloLength;
        if (whole)
            hello = hello[..helloLength];
        // What isn't there yet comes in the next packet, unless it's all here.
        var missing = whole ? Outcome.NoName : Outcome.NeedsMore;

        // The version and the random bytes, then the session ID, the ciphers and the compressions.
        const int versionAndRandom = 2 + 32;
        if (hello.Length < versionAndRandom)
            return missing;
        hello = hello[versionAndRandom..];
        if (!TryTake(ref hello, 1, out _) || !TryTake(ref hello, 2, out _) || !TryTake(ref hello, 1, out _) || hello.Length < 2)
            return missing;
        int extensionsLength = BinaryPrimitives.ReadUInt16BigEndian(hello);
        hello = hello[2..];
        if (hello.Length > extensionsLength)
            hello = hello[..extensionsLength];

        bool named = false;
        while (hello.Length >= 2)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(hello);
            hello = hello[2..];
            if (!TryTake(ref hello, 2, out var extension))
            {
                if (!whole)
                    return Outcome.NeedsMore;
                break;
            }
            if (type == ServerName && !named)
            {
                name = NameIn(extension);
                named = true;
            }
            else if (type == EncryptedClientHello)
                encrypted = true;
        }
        if (!whole)
            return Outcome.NeedsMore;
        return name is null ? Outcome.NoName : Outcome.Name;
    }

    /// <summary>The host name in a server_name extension: a list of names, each with its kind, of which 0 is a host.</summary>
    private static string? NameIn(ReadOnlySpan<byte> extension)
    {
        if (!TryTake(ref extension, 2, out var names) || names.IsEmpty || names[0] != 0)
            return null;
        names = names[1..];
        if (!TryTake(ref names, 2, out var host) || host.IsEmpty)
            return null;
        foreach (byte b in host)
        {
            if (!char.IsAsciiLetterOrDigit((char)b) && b is not ((byte)'.' or (byte)'-' or (byte)'_'))
                return null;
        }
        var name = EtwDnsParser.NormalizeDomain(Encoding.ASCII.GetString(host));
        return name.Length > 0 && !IPAddress.TryParse(name, out _) ? name : null;
    }

    /// <summary>Takes a value that has its length in front, in one or two bytes. False when it isn't all there.</summary>
    private static bool TryTake(ref ReadOnlySpan<byte> left, int lengthBytes, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (left.Length < lengthBytes)
            return false;
        int length = lengthBytes == 1 ? left[0] : BinaryPrimitives.ReadUInt16BigEndian(left);
        if (left.Length - lengthBytes < length)
            return false;
        value = left.Slice(lengthBytes, length);
        left = left[(lengthBytes + length)..];
        return true;
    }
}
