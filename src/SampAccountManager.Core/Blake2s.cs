using System.Buffers.Binary;
using System.Numerics;

namespace SampAccountManager.Core;

/// <summary>BLAKE2s (RFC 7693) — singurul hash folosit de WireGuard. Fara dependinte.</summary>
public static class Blake2s
{
    private static readonly uint[] Iv =
    {
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
        0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
    };

    private static readonly int[][] Sigma =
    {
        new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        new[] { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
        new[] { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
        new[] { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
        new[] { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
        new[] { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
        new[] { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
        new[] { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
        new[] { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
        new[] { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 },
    };

    public static byte[] Hash(ReadOnlySpan<byte> input, int outputLength = 32, ReadOnlySpan<byte> key = default)
    {
        if (outputLength is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(outputLength));
        if (key.Length > 64) throw new ArgumentException("BLAKE2s key <= 64 bytes", nameof(key));

        Span<uint> h = stackalloc uint[8];
        for (var i = 0; i < 8; i++) h[i] = Iv[i];
        h[0] ^= 0x01010000u ^ ((uint)key.Length << 8) ^ (uint)outputLength;

        ulong t = 0;
        Span<byte> block = stackalloc byte[64];

        if (!key.IsEmpty)
        {
            block.Clear();
            key.CopyTo(block);
            t += 64;
            Compress(h, block, t, 0);
        }

        if (input.IsEmpty)
        {
            block.Clear();
            Compress(h, block, t, ulong.MaxValue);
        }
        else
        {
            var offset = 0;
            while (offset < input.Length)
            {
                var len = Math.Min(64, input.Length - offset);
                block.Clear();
                input.Slice(offset, len).CopyTo(block);
                offset += len;
                t += (ulong)len;
                Compress(h, block, t, offset == input.Length ? ulong.MaxValue : 0);
            }
        }

        var full = new byte[32];
        for (var i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(i * 4, 4), h[i]);
        return full.AsSpan(0, outputLength).ToArray();
    }

    private static void Compress(Span<uint> h, ReadOnlySpan<byte> block, ulong t, ulong f0)
    {
        Span<uint> m = stackalloc uint[16];
        for (var i = 0; i < 16; i++) m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4, 4));

        Span<uint> v = stackalloc uint[16];
        for (var i = 0; i < 8; i++) { v[i] = h[i]; v[i + 8] = Iv[i]; }
        v[12] ^= (uint)t;
        v[13] ^= (uint)(t >> 32);
        if (f0 == ulong.MaxValue) v[14] = ~v[14];

        for (var r = 0; r < 10; r++)
        {
            var s = Sigma[r];
            G(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
            G(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
            G(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
            G(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
            G(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
            G(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
            G(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
            G(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
        }

        for (var i = 0; i < 8; i++) h[i] ^= v[i] ^ v[i + 8];
    }

    private static void G(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] = unchecked(v[a] + v[b] + x);
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] = unchecked(v[a] + v[b] + y);
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}
