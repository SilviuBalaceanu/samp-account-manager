using System.Buffers.Binary;
using SampAccountManager.Core;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class WireGuardCryptoTests
{
    [Fact]
    public void Tai64NanosAreWithinOneSecondAndMonotonic()
    {
        long seconds = 0;
        int nanos = 0;
        var a = WireGuardCrypto.Tai64Now(ref seconds, ref nanos);
        var aNanos = BinaryPrimitives.ReadUInt32BigEndian(a.AsSpan(8, 4));
        Assert.InRange(aNanos, 0u, 999_999_999u);

        var b = WireGuardCrypto.Tai64Now(ref seconds, ref nanos);
        var bNanos = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(8, 4));
        Assert.True(bNanos > aNanos, "TAI64N trebuie sa fie monoton intre handshake-uri");
    }
}
