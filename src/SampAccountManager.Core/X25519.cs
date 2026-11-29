using System.Numerics;
using System.Security.Cryptography;

namespace SampAccountManager.Core;

/// <summary>
/// X25519 (RFC 7748), folosit pentru a genera perechea de chei WireGuard ceruta de API-ul PIA.
/// Doar Math.BigInteger + RandomNumberGenerator, fara dependinte externe.
/// </summary>
public static class X25519
{
    private static readonly BigInteger P = BigInteger.Parse("57896044618658097711785492504343953926634992332820282019728792003956564819949"); // 2^255 - 19
    private static readonly BigInteger A24 = 121665; // (486662 - 2) / 4
    private static readonly byte[] BasePoint = new byte[32] { 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>Genereaza o pereche proaspata de chei WireGuard (base64, 32 octeti fiecare).</summary>
    public static (string PrivateBase64, string PublicBase64) GenerateKeyPair()
    {
        var privateKey = RandomNumberGenerator.GetBytes(32);
        privateKey[0] &= 248;
        privateKey[31] &= 127;
        privateKey[31] |= 64;
        var publicKey = ScalarMult(privateKey, BasePoint);
        return (Convert.ToBase64String(privateKey), Convert.ToBase64String(publicKey));
    }

    /// <summary>Inmultirea scalara Montgomery. Respecta clamp-ul din RFC 7748.</summary>
    public static byte[] ScalarMult(byte[] scalar, byte[] uCoordinate)
    {
        if (scalar.Length != 32 || uCoordinate.Length != 32)
            throw new ArgumentException("X25519: cheile trebuie sa aiba 32 de octeti.");

        var k = (byte[])scalar.Clone();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;

        // RFC 7748: bitul 255 al u-coordinate e mascat (vectorul 2 il are setat).
        var uBytes = (byte[])uCoordinate.Clone();
        uBytes[31] &= 127;
        var u = new BigInteger(uBytes, isUnsigned: true, isBigEndian: false) % P;
        BigInteger x1 = u;
        BigInteger x2 = BigInteger.One, z2 = BigInteger.Zero;
        BigInteger x3 = u, z3 = BigInteger.One;
        int swap = 0;

        for (var t = 254; t >= 0; t--)
        {
            var kt = (k[t / 8] >> (t % 8)) & 1;
            swap ^= kt;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            var a = (x2 + z2) % P;
            var aa = (a * a) % P;
            var b = (x2 - z2 + P) % P;
            var bb = (b * b) % P;
            var e = (aa - bb + P) % P;
            var c = (x3 + z3) % P;
            var d = (x3 - z3 + P) % P;
            var da = (d * a) % P;
            var cb = (c * b) % P;
            var sum = (da + cb) % P;
            x3 = (sum * sum) % P;
            var diff = (da - cb + P) % P;
            z3 = (u * diff * diff) % P;
            x2 = (aa * bb) % P;
            z2 = (e * (aa + A24 * e)) % P;
        }
        if (swap != 0)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        var result = (x2 * BigInteger.ModPow(z2, P - 2, P)) % P;
        var bytes = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        if (bytes.Length == 32) return bytes;
        var output = new byte[32];
        Array.Copy(bytes, output, Math.Min(bytes.Length, 32));
        return output;
    }
}
