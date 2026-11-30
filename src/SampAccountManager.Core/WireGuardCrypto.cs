using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SampAccountManager.Core;

/// <summary>Primitivele criptografice WireGuard, conform whitepaper-ului (Noise_IKpsk2).</summary>
public static class WireGuardCrypto
{
    public static readonly byte[] Construction = Encoding.UTF8.GetBytes("Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s");
    public static readonly byte[] Identifier = Encoding.UTF8.GetBytes("WireGuard v1 zx2c4 Jason@zx2c4.com");
    public static readonly byte[] LabelMac1 = Encoding.UTF8.GetBytes("mac1----");
    public static readonly byte[] LabelCookie = Encoding.UTF8.GetBytes("cookie--");
    public static readonly byte[] ZeroPsk = new byte[32];
    public static readonly byte[] Zero32 = new byte[32];

    public static byte[] Hash(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var p in parts) ms.Write(p);
        return Blake2s.Hash(ms.ToArray());
    }

    private static byte[] PadKey(byte[] key)
    {
        var padded = new byte[64];
        Array.Copy(key, padded, Math.Min(key.Length, 64));
        return padded;
    }

    /// <summary>HMAC-BLAKE2s-256 (bloc 64), asa cum e definit in whitepaper.</summary>
    public static byte[] Hmac(byte[] key, byte[] input)
    {
        var k = PadKey(key);
        var inner = new byte[64 + input.Length];
        var outer = new byte[96];
        for (var i = 0; i < 64; i++) { inner[i] = (byte)(k[i] ^ 0x36); outer[i] = (byte)(k[i] ^ 0x5c); }
        Array.Copy(input, 0, inner, 64, input.Length);
        var intermediate = Blake2s.Hash(inner, 32);
        Array.Copy(intermediate, 0, outer, 64, 32);
        return Blake2s.Hash(outer, 32);
    }

    /// <summary>Keyed BLAKE2s cu 16 bytes iesire (mac1/mac2).</summary>
    public static byte[] Mac(byte[] key, byte[] input) => Blake2s.Hash(input, 16, key);

    public static byte[] Mac1(ReadOnlySpan<byte> message, byte[] peerStaticPublic)
    {
        var key = Blake2s.Hash(Concat(LabelMac1, peerStaticPublic));
        return Mac(key, message.ToArray());
    }

    /// <summary>KDF cu 2 iesiri: chaining_key' si prima cheie (conform capitolului "First Message").</summary>
    public static (byte[] Ck, byte[] Key) Kdf2(byte[] ck, byte[] input)
    {
        var temp = Hmac(ck, input);
        var newCk = Hmac(temp, new byte[] { 1 });
        var key = Hmac(temp, Concat(newCk, new byte[] { 2 }));
        return (newCk, key);
    }

    /// <summary>Folosit la derivarea cheilor de transport din chaining key-ul final.</summary>
    public static (byte[] Sending, byte[] Receiving) DeriveTransportKeys(byte[] ck)
    {
        var temp1 = Hmac(ck, Array.Empty<byte>());
        var sending = Hmac(temp1, new byte[] { 1 });
        var receiving = Hmac(temp1, Concat(sending, new byte[] { 2 }));
        return (sending, receiving);
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var len = parts.Sum(p => p.Length);
        var result = new byte[len];
        var offset = 0;
        foreach (var p in parts) { Array.Copy(p, 0, result, offset, p.Length); offset += p.Length; }
        return result;
    }

    /// <summary>Noncele AEAD: 4 octeti zero + counter little-endian pe 64 de biti.</summary>
    public static byte[] Nonce(ulong counter)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), counter);
        return nonce;
    }

    public static byte[] AeadEncrypt(byte[] key, ulong counter, byte[] plaintext, byte[] associatedData) =>
        ChaCha20Poly1305Impl.Encrypt(key, Nonce(counter), plaintext, associatedData);

    public static byte[]? AeadDecrypt(byte[] key, ulong counter, byte[] ciphertext, byte[] associatedData) =>
        ChaCha20Poly1305Impl.Decrypt(key, Nonce(counter), ciphertext, associatedData);

    /// <summary>TAI64N (12 octeti), cu monotonie asigurata intre handshake-uri.</summary>
    public static byte[] Tai64Now(ref long lastUnixSeconds, ref int lastNanos)
    {
        var now = DateTimeOffset.UtcNow;
        var seconds = now.ToUnixTimeSeconds();
        // Ticks e pe 64 de biti: cast-ul la int inainte de modulo dadea valori
        // negative/uriasе in campul TAI64N (handshake-ul putea fi respins).
        var nanos = (int)(now.Ticks % TimeSpan.TicksPerSecond) * 100;
        if (seconds < lastUnixSeconds || (seconds == lastUnixSeconds && nanos <= lastNanos))
        {
            seconds = lastUnixSeconds;
            nanos = lastNanos + 1;
            if (nanos >= 1_000_000_000) { seconds++; nanos = 0; }
        }
        lastUnixSeconds = seconds;
        lastNanos = nanos;
        var result = new byte[12];
        // TAI = Unix + 10 secunde; epoch TAI64 incepe la 2^62.
        BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(0, 8), 0x4000000000000000UL + (ulong)seconds + 10);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8, 4), (uint)nanos);
        return result;
    }
}
