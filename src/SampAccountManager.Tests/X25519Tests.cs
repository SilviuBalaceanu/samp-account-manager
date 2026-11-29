using System.Security.Cryptography;
using SampAccountManager.Core;
using Xunit;

namespace SampAccountManager.Tests;

public class X25519Tests
{
    [Theory]
    // RFC 7748 section 5.2 vector 1
    [InlineData("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4",
                "e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c",
                "c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552")]
    // RFC 7748 section 5.2 vector 2
    [InlineData("4b66e9d4d1b4673c5ad22691957d6af5c11b6421e0ea01d42ca4169e7918ba0d",
                "e5210f12786811d3f4b7959d0538ae2c31dbe7106fc03c3efc4cd549c715a493",
                "95cbde9476e8907d7aade45cb4b873f88b595a68799fa152e6f8f7647aac7957")]
    public void MatchesRfc7748Vectors(string scalarHex, string uHex, string expectedHex)
    {
        var actual = X25519.ScalarMult(Convert.FromHexString(scalarHex), Convert.FromHexString(uHex));
        Assert.Equal(expectedHex, Convert.ToHexString(actual).ToLowerInvariant());
    }

    [Fact]
    public void Generated_pair_produces_the_same_shared_secret_from_both_sides()
    {
        var alice = X25519.GenerateKeyPair();
        var bob = X25519.GenerateKeyPair();
        var alicePriv = Convert.FromBase64String(alice.PrivateBase64);
        var bobPriv = Convert.FromBase64String(bob.PrivateBase64);
        var alicePub = Convert.FromBase64String(alice.PublicBase64);
        var bobPub = Convert.FromBase64String(bob.PublicBase64);

        Assert.Equal(32, alicePriv.Length);
        Assert.Equal(32, alicePub.Length);
        Assert.Equal((alicePriv[0] & 248), alicePriv[0]); // clamp
        Assert.Equal(X25519.ScalarMult(alicePriv, bobPub), X25519.ScalarMult(bobPriv, alicePub));
        Assert.NotEqual(alice.PublicBase64, bob.PublicBase64);
    }

    [Fact]
    public void Rfc7748_alice_bob_shared_secret()
    {
        var alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var bobPub = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
        Assert.Equal("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742",
            Convert.ToHexString(X25519.ScalarMult(alicePriv, bobPub)).ToLowerInvariant());
    }
}
