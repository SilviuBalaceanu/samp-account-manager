using SampAccountManager.Core;
using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public class PiaServiceTests
{
    [Fact]
    public void Generated_config_is_valid_and_keeps_allowed_ips_full_tunnel_before_rewriting()
    {
        var config = PiaService.BuildConfig("priv-key", "10.4.10.2", "server-pub-key", "89.35.10.20", 1337, "10.0.0.242");
        Assert.True(WireGuardConfigParser.TryParse(config, out var parsed, out var error), error);
        Assert.Equal("10.4.10.2", parsed.LocalIp);
        Assert.Equal("89.35.10.20:1337", parsed.Endpoint);
        Assert.Contains("AllowedIPs = 0.0.0.0/0", config);

        var routed = WireGuardConfigParser.WithAllowedIPs(config, new[] { "89.35.10.25" });
        Assert.Contains("AllowedIPs = 89.35.10.25/32", routed);
        Assert.DoesNotContain("AllowedIPs = 0.0.0.0/0", routed);
        Assert.True(WireGuardConfigParser.TryParse(routed, out _, out error), error);
    }
}
