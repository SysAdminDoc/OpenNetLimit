using System.Security.Cryptography;
using OpenNetLimit.Engine.Interception;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed partial class QuicInitialTests
{
    // RFC 9001 Appendix A.1: a client's Initial keys for this connection ID.
    private static readonly byte[] ConnectionId = Convert.FromHexString("8394c8f03e515708");
    private static readonly byte[] Key = Convert.FromHexString("1f369613dd76d5467730efcbe3b1a22d");
    private static readonly byte[] Iv = Convert.FromHexString("fa044b2f42a3fd3b46fb255c");
    private static readonly byte[] HeaderKey = Convert.FromHexString("9f50449e04a0e810283a1e9933adedd2");

    /// <summary>
    /// A client Initial numbered <paramref name="number"/> holding <paramref name="frames"/>, with a
    /// 4-byte packet number, protected as RFC 9001 sections 5.3 and 5.4 say with Appendix A.1's keys.
    /// </summary>
    /// <param name="sentTo">The destination ID in the header, by default the one the keys came from.</param>
    internal static byte[] Initial(uint number, byte[] frames, uint version = 1, byte[]? sentTo = null)
    {
        sentTo ??= ConnectionId;
        // The header protection sample needs 16 bytes past the packet number's first 4.
        if (frames.Length < 16)
            frames = [.. frames, .. new byte[16 - frames.Length]];
        int length = 4 + frames.Length + 16;
        byte[] header = [0xc3, (byte)(version >> 24), (byte)(version >> 16), (byte)(version >> 8), (byte)version,
            (byte)sentTo.Length, .. sentTo, 0, 0, (byte)(0x40 | length >> 8), (byte)length,
            (byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number];
        int numberAt = header.Length - 4;
        var nonce = (byte[])Iv.Clone();
        for (int i = 0; i < 4; i++)
            nonce[^(i + 1)] ^= (byte)(number >> 8 * i);
        var payload = new byte[frames.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(Key, 16))
            gcm.Encrypt(nonce, frames, payload, tag, header);
        using var aes = Aes.Create();
        aes.Key = HeaderKey;
        var mask = aes.EncryptEcb(payload.AsSpan(0, 16), PaddingMode.None);
        header[0] ^= (byte)(mask[0] & 0x0f);
        for (int i = 0; i < 4; i++)
            header[numberAt + i] ^= mask[1 + i];
        return [.. header, .. payload, .. tag];
    }

    /// <summary>A CRYPTO frame with this piece of the handshake, at its offset.</summary>
    internal static byte[] Crypto(int offset, byte[] data) => [0x06, .. Varint(offset), .. Varint(data.Length), .. data];

    private static byte[] Varint(int value) => [(byte)(0x80 | value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    [Fact]
    public void TheRfcsSampleClientInitial_OpensToTheCryptoFrameItPrints_AndNamesItsHost()
    {
        var reader = new QuicInitial();

        Assert.True(reader.Read(Convert.FromHexString(SampleClientInitial), out var name));

        // The frame's type, its offset and its length come before the handshake it carries.
        Assert.Equal(Convert.FromHexString(SampleCryptoFrame)[4..], reader.Crypto.ToArray());
        Assert.Equal("example.com", name);
        Assert.False(reader.Encrypted);
    }

    [Fact]
    public void AHelloInTwoInitials_SentOutOfOrder_IsNamedOnceBothHaveCome_AndAnotherVersionOrABrokenOneIsLeftUnnamed()
    {
        var hello = TlsHelloTests.Hello("www.example.com")[5..];
        int half = hello.Length / 2;

        // Chrome sends the pieces out of order, with PING and PADDING between them.
        var reader = new QuicInitial();
        Assert.False(reader.Read(Initial(1, [.. Crypto(half, hello[half..]), 0x01]), out var name));
        Assert.Null(name);
        Assert.True(reader.Read(Initial(0, [0x00, 0x01, 0x00, .. Crypto(0, hello[..half])]), out name));
        Assert.Equal("www.example.com", name);

        // QUIC version 2 has keys of its own, and a packet changed on the way doesn't open.
        Assert.True(new QuicInitial().Read(Initial(0, Crypto(0, hello), version: 0x6b3343cf), out name));
        Assert.Null(name);
        var changed = Initial(0, Crypto(0, hello));
        changed[^1] ^= 1;
        Assert.True(new QuicInitial().Read(changed, out name));
        Assert.Null(name);
    }

    [Fact]
    public void AnInitialSentToTheIdTheServerGave_OpensWithTheFirstInitialsKeys()
    {
        var hello = TlsHelloTests.Hello("www.example.com")[5..];
        int half = hello.Length / 2;
        var reader = new QuicInitial();

        Assert.False(reader.Read(Initial(0, Crypto(0, hello[..half])), out var name));
        // The rest goes to the ID the server's reply chose, under the same keys.
        Assert.True(reader.Read(Initial(1, Crypto(half, hello[half..]), sentTo: Convert.FromHexString("0a0b0c0d")), out name));
        Assert.Equal("www.example.com", name);
    }
}
