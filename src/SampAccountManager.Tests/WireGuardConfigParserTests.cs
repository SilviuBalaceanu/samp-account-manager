using SampAccountManager.Core;
using Xunit;

namespace SampAccountManager.Tests;

public class WireGuardConfigParserTests
{
    private const string PiaDipConfig = """
        [Interface]
        PrivateKey = cGlsb3QrZmFrZWtleQ== 
        Address = 10.7.0.2/32
        DNS = 10.0.0.1

        [Peer]
        PublicKey = ZmFrZXBlZXJrZXk=
        Endpoint = 89.35.10.20:1337
        AllowedIPs = 0.0.0.0/0
        PersistentKeepalive = 25
        """;

    [Fact]
    public void Extracts_local_ip_and_endpoint_from_pia_config()
    {
        Assert.True(WireGuardConfigParser.TryParse(PiaDipConfig, out var parsed, out var error), error);
        Assert.Equal("10.7.0.2", parsed.LocalIp);
        Assert.Equal("89.35.10.20:1337", parsed.Endpoint);
        Assert.Equal("cGlsb3QrZmFrZWtleQ==", parsed.PrivateKey);
    }

    [Fact]
    public void Rewrites_allowed_ips_to_only_the_server_addresses()
    {
        var rewritten = WireGuardConfigParser.WithAllowedIPs(PiaDipConfig, new[] { "89.35.10.20", "1.2.3.4" });
        Assert.Contains("AllowedIPs = 89.35.10.20/32, 1.2.3.4/32", rewritten);
        Assert.DoesNotContain("AllowedIPs = 0.0.0.0/0", rewritten);
        Assert.Contains("PrivateKey = cGlsb3QrZmFrZWtleQ==", rewritten);
        Assert.Contains("Endpoint = 89.35.10.20:1337", rewritten);
        // reinparseaza rezultatul: configul adaptat trebuie sa fie in continuare valid
        Assert.True(WireGuardConfigParser.TryParse(rewritten, out var parsed, out var error), error);
        Assert.Equal("10.7.0.2", parsed.LocalIp);
    }

    [Fact]
    public void Rejects_config_without_address_or_peer()
    {
        Assert.False(WireGuardConfigParser.TryParse("[Interface]\nPrivateKey = abc\n", out _, out var error));
        Assert.Contains("Address", error);
        Assert.False(WireGuardConfigParser.TryParse("[Interface]\nPrivateKey = a\nAddress = 10.0.0.1/32\n", out _, out error));
        Assert.Contains("PublicKey", error);
    }

    [Fact]
    public void Resolves_literal_ip_without_dns()
    {
        Assert.Equal(new[] { "89.35.10.20" }, WireGuardConfigParser.ResolveIPv4("89.35.10.20"));
    }
}
