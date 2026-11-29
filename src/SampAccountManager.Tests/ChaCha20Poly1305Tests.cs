using System.Text;
using SampAccountManager.Core;
using Xunit;

namespace SampAccountManager.Tests;

public class ChaCha20Poly1305Tests
{
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Nonce = Convert.FromHexString("070000004041424344454647");
    private static readonly byte[] Aad = Convert.FromHexString("50515253c0c1c2c3c4c5c6c7");

    [Fact]
    public void Roundtrip_works_with_and_without_aad()
    {
        var plain = Encoding.ASCII.GetBytes("Message scurt de test pentru WireGuard");
        var sealedMsg = ChaCha20Poly1305Impl.Encrypt(Key, Nonce, plain, Aad);
        Assert.Equal(plain.Length + 16, sealedMsg.Length);
        Assert.Equal(plain, ChaCha20Poly1305Impl.Decrypt(Key, Nonce, sealedMsg, Aad));
        Assert.Null(ChaCha20Poly1305Impl.Decrypt(Key, Nonce, sealedMsg, Array.Empty<byte>()));
    }

    [Fact]
    public void Poly1305_matches_rfc8439_section_2_5_2()
    {
        var key = Convert.FromHexString("85d6be7857556d337f4452fe42d506a80103808afb0db2fd4abff6af4149f51b");
        var msg = Encoding.ASCII.GetBytes("Cryptographic Forum Research Group");
        var tag = ChaCha20Poly1305Impl.Poly1305Tag(key, Array.Empty<byte>(), msg);
        Assert.Equal("a8061dc1305136c6c22b8baf0c0127a9", Convert.ToHexString(tag).ToLowerInvariant());
    }

    [Fact]
    public void Matches_openssl_rfc8439_vector()
    {
        var key = Convert.FromHexString("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
        var nonce = Convert.FromHexString("070000004041424344454647");
        var aad = Convert.FromHexString("50515253c0c1c2c3c4c5c6c7");
        var plain = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
        var expected = "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b61161ae10b594f09e26a7e902ecbd0600691";
        var actual = ChaCha20Poly1305Impl.Encrypt(key, nonce, plain, aad);
        Assert.Equal(expected, Convert.ToHexString(actual).ToLowerInvariant());
    }

    [Fact]
    public void Rejects_tampered_ciphertext_and_tag()
    {
        var plain = Encoding.ASCII.GetBytes("alt mesaj");
        var sealedMsg = ChaCha20Poly1305Impl.Encrypt(Key, Nonce, plain, Aad);
        var modified = (byte[])sealedMsg.Clone();
        modified[0] ^= 1;
        Assert.Null(ChaCha20Poly1305Impl.Decrypt(Key, Nonce, modified, Aad));
        var badTag = (byte[])sealedMsg.Clone();
        badTag[^1] ^= 1;
        Assert.Null(ChaCha20Poly1305Impl.Decrypt(Key, Nonce, badTag, Aad));
    }
}
