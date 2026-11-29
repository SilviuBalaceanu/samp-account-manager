using System.Buffers.Binary;
using System.Numerics;

namespace SampAccountManager.Core;

/// <summary>
/// ChaCha20-Poly1305 AEAD (RFC 7539), implementat in cod pur.
/// System.Security.Cryptography.ChaCha20Poly1305 nu e disponibil pe toate versiunile de Windows.
/// </summary>
public static class ChaCha20Poly1305Impl
{
    private static readonly uint[] Constants = { 0x61707865, 0x3320646e, 0x79622d32, 0x6b206574 };
    private static readonly BigInteger Mod130 = (BigInteger.One << 130) - 5;

    public static byte[] Encrypt(byte[] key, byte[] nonce, byte[] plaintext, byte[] associatedData)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32) throw new ArgumentException("Cheia trebuie sa aiba 32 de octeti.");
        if (nonce.Length != 12) throw new ArgumentException("Noncele trebuie sa aiba 12 octeti.");

        var firstBlock = ChaChaBlock(key, nonce, 0);
        var polyKey = firstBlock.AsSpan(0, 32).ToArray();
        var ciphertext = new byte[plaintext.Length];
        var stream = new byte[64];
        var counter = 1u;
        var offset = 0;
        while (offset < plaintext.Length)
        {
            stream = ChaChaBlock(key, nonce, counter++);
            var take = Math.Min(64, plaintext.Length - offset);
            for (var i = 0; i < take; i++) ciphertext[offset + i] = (byte)(plaintext[offset + i] ^ stream[i]);
            offset += take;
        }
        var tag = AeadTag(polyKey, associatedData, ciphertext);
        return WireGuardCrypto.Concat(ciphertext, tag);
    }

    public static byte[]? Decrypt(byte[] key, byte[] nonce, byte[] ciphertextWithTag, byte[] associatedData)
    {
        if (ciphertextWithTag.Length < 16) return null;
        var len = ciphertextWithTag.Length - 16;
        var ciphertext = ciphertextWithTag.AsSpan(0, len).ToArray();
        var tag = ciphertextWithTag.AsSpan(len, 16).ToArray();
        var firstBlock = ChaChaBlock(key, nonce, 0);
        var expected = AeadTag(firstBlock.AsSpan(0, 32).ToArray(), associatedData, ciphertext);
        if (!CryptographicEquals(tag, expected)) return null;

        var plaintext = new byte[len];
        var counter = 1u;
        var offset = 0;
        byte[] stream;
        while (offset < len)
        {
            stream = ChaChaBlock(key, nonce, counter++);
            var take = Math.Min(64, len - offset);
            for (var i = 0; i < take; i++) plaintext[offset + i] = (byte)(ciphertext[offset + i] ^ stream[i]);
            offset += take;
        }
        return plaintext;
    }

    private static bool CryptographicEquals(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    private static byte[] ChaChaBlock(byte[] key, byte[] nonce, uint counter)
    {
        var st = new uint[16];
        Array.Copy(Constants, 0, st, 0, 4);
        for (var i = 0; i < 8; i++) st[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(i * 4, 4));
        st[12] = counter;
        for (var i = 0; i < 3; i++) st[13 + i] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.AsSpan(i * 4, 4));
        var working = (uint[])st.Clone();

        for (var r = 0; r < 10; r++)
        {
            Quarter(working, 0, 4, 8, 12); Quarter(working, 1, 5, 9, 13);
            Quarter(working, 2, 6, 10, 14); Quarter(working, 3, 7, 11, 15);
            Quarter(working, 0, 5, 10, 15); Quarter(working, 1, 6, 11, 12);
            Quarter(working, 2, 7, 8, 13); Quarter(working, 3, 4, 9, 14);
        }

        var block = new byte[64];
        for (var i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(i * 4, 4), unchecked(working[i] + st[i]));
        return block;
    }

    private static void Quarter(uint[] v, int a, int b, int c, int d)
    {
        v[a] = unchecked(v[a] + v[b]); v[d] = BitOperations.RotateLeft(v[d] ^ v[a], 16);
        v[c] = unchecked(v[c] + v[d]); v[b] = BitOperations.RotateLeft(v[b] ^ v[c], 12);
        v[a] = unchecked(v[a] + v[b]); v[d] = BitOperations.RotateLeft(v[d] ^ v[a], 8);
        v[c] = unchecked(v[c] + v[d]); v[b] = BitOperations.RotateLeft(v[b] ^ v[c], 7);
    }

    /// <summary>Poly1305 cu BigInteger — simplu si corect; trafic SA-MP e mic, deci performanta nu e critica.</summary>
    /// <summary>Tag AEAD (RFC 8439 2.8.1): AAD si ciphertext se zero-paduiuiesc la 16 octeti.</summary>
    private static byte[] AeadTag(byte[] key, byte[] aad, byte[] ciphertext)
    {
        var rBytes = (byte[])key.AsSpan(0, 16).ToArray().Clone();
        rBytes[3] &= 15; rBytes[7] &= 15; rBytes[11] &= 15; rBytes[15] &= 15;
        rBytes[4] &= 252; rBytes[8] &= 252; rBytes[12] &= 252;
        var r = new BigInteger(rBytes, isUnsigned: true, isBigEndian: false);
        var s = new BigInteger(key.AsSpan(16, 16).ToArray(), isUnsigned: true, isBigEndian: false);
        BigInteger acc = 0;
        ProcessAad(r, aad, ref acc);
        ProcessAad(r, ciphertext, ref acc);
        // RFC 8439 2.8: la final se adauga lungimile AAD si ciphertext (64-bit LE fiecare).
        var lengths = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(lengths.AsSpan(0, 8), (ulong)aad.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(lengths.AsSpan(8, 8), (ulong)ciphertext.Length);
        ProcessAad(r, lengths, ref acc);
        return TagFrom(acc, s);
    }

    /// <summary>Poly1305 simplu (RFC 8439 2.5.2), folosit in teste.</summary>
    public static byte[] Poly1305Tag(byte[] key, byte[] aad, byte[] ciphertext)
    {
        var rBytes = (byte[])key.AsSpan(0, 16).ToArray().Clone();
        rBytes[3] &= 15; rBytes[7] &= 15; rBytes[11] &= 15; rBytes[15] &= 15;
        rBytes[4] &= 252; rBytes[8] &= 252; rBytes[12] &= 252;
        var r = new BigInteger(rBytes, isUnsigned: true, isBigEndian: false);
        var s = new BigInteger(key.AsSpan(16, 16).ToArray(), isUnsigned: true, isBigEndian: false);

        BigInteger acc = 0;
        Process(r, aad, ref acc);
        Process(r, ciphertext, ref acc);
        return TagFrom(acc, s);
    }

    private static byte[] TagFrom(BigInteger acc, BigInteger s)
    {
        var result = (acc + s) & ((BigInteger.One << 128) - 1);
        var tag = new byte[16];
        var bytes = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        Array.Copy(bytes, tag, Math.Min(bytes.Length, 16));
        return tag;
    }

    /// <summary>AAD: padding cu zeruri pana la multiplu de 16 (RFC 8439 2.8.1).</summary>
    private static void ProcessAad(BigInteger r, byte[] data, ref BigInteger acc)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            // AAD-ul e zero-paduit la 16 octeti, apoi e un bloc POLY complet
            // (deci cu bitul 2^128 adaugat, ca orice bloc de 16 octeti).
            var block = new byte[17];
            var take = Math.Min(16, data.Length - offset);
            Array.Copy(data, offset, block, 0, take);
            block[16] = 1;
            acc = (acc + new BigInteger(block, isUnsigned: true, isBigEndian: false)) * r % Mod130;
            offset += take;
        }
    }

    private static void Process(BigInteger r, byte[] data, ref BigInteger acc)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var take = Math.Min(16, data.Length - offset);
            var block = new byte[17];
            Array.Copy(data, offset, block, 0, take);
            if (take == 16) block[16] = 1; else block[take] = 1;
            var n = new BigInteger(block, isUnsigned: true, isBigEndian: false);
            acc = (acc + n) * r % Mod130;
            offset += take;
        }
    }
}
