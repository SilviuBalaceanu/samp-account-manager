using System.Text;
using SampAccountManager.Core;
using Xunit;

namespace SampAccountManager.Tests;

public class Blake2sTests
{
    [Fact]
    public void Matches_rfc7693_vectors()
    {
        Assert.Equal("69217a3079908094e11121d042354a7c1f55b6482ca1a51e1b250dfd1ed0eef9",
            Convert.ToHexString(Blake2s.Hash(Array.Empty<byte>())).ToLowerInvariant());
        Assert.Equal("508c5e8c327c14e2e1a72ba34eeb452f37458b209ed63a294d999b4c86675982",
            Convert.ToHexString(Blake2s.Hash(Encoding.ASCII.GetBytes("abc"))).ToLowerInvariant());
    }

    [Fact]
    public void Digest_length_16_is_supported_for_mac()
    {
        var digest = Blake2s.Hash(Encoding.ASCII.GetBytes("abc"), 16);
        Assert.Equal(16, digest.Length);
        // BLAKE2s cu iesire 16 foloseste un parametru diferit, deci nu e prefixul celui de 32.
        Assert.NotEqual(Blake2s.Hash(Encoding.ASCII.GetBytes("abc"))[..16], digest);
        Assert.Equal(digest, Blake2s.Hash(Encoding.ASCII.GetBytes("abc"), 16));
    }

    [Fact]
    public void Keyed_hash_differs_from_unkeyed()
    {
        var key = Enumerable.Range(1, 28).Select(i => (byte)i).ToArray();
        var keyed = Blake2s.Hash(Encoding.ASCII.GetBytes("Hello world"), 32, key);
        var plain = Blake2s.Hash(Encoding.ASCII.GetBytes("Hello world"));
        Assert.NotEqual(keyed, plain);
        Assert.Equal(32, keyed.Length);
    }
}
