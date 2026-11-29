using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.2.0", 1, 2, 0, 0)]
    [InlineData("1.2", 1, 2, 0, 0)]
    [InlineData("2.0.1.3", 2, 0, 1, 3)]
    [InlineData("1.2.3-beta.1", 1, 2, 3, 0)]
    [InlineData(" V3.4 ", 3, 4, 0, 0)]
    public void ParseVersionNormalizesToFourComponents(string text, int a, int b, int c, int d)
    {
        Assert.True(UpdateService.TryParseVersion(text, out var version));
        Assert.Equal(new Version(a, b, c, d), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("v1.x.0")]
    public void ParseVersionRejectsGarbage(string text)
    {
        Assert.False(UpdateService.TryParseVersion(text, out _));
    }

    [Fact]
    public void IsNewerComparesFullVersion()
    {
        UpdateService.TryParseVersion("v1.2.0", out var old);
        UpdateService.TryParseVersion("v1.2.1", out var newer);
        UpdateService.TryParseVersion("v1.2", out var same);
        Assert.True(UpdateService.IsNewer(newer, old));
        Assert.False(UpdateService.IsNewer(same, old));
        Assert.False(UpdateService.IsNewer(old, newer));
    }

    [Fact]
    public void ParseReleaseExtractsZipAndChecksums()
    {
        const string json = """
        {
          "tag_name": "v1.3.0",
          "published_at": "2026-11-29T10:00:00Z",
          "body": "Fix spawn pe B-Zone",
          "assets": [
            { "name": "checksums.txt", "size": 100, "browser_download_url": "https://example/checksums.txt" },
            { "name": "SampAccountManager-1.3.0.zip", "size": 999, "browser_download_url": "https://example/app.zip" },
            { "name": "source.tar.gz", "size": 50, "browser_download_url": "https://example/src.tar.gz" }
          ]
        }
        """;
        var info = UpdateService.ParseRelease(json);
        Assert.NotNull(info);
        Assert.Equal(new Version(1, 3, 0, 0), info.Version);
        Assert.Equal("v1.3.0", info.Tag);
        Assert.Equal("https://example/app.zip", info.DownloadUrl);
        Assert.Equal("https://example/checksums.txt", info.ChecksumUrl);
        Assert.Equal(999, info.Size);
        Assert.Equal("Fix spawn pe B-Zone", info.Notes);
        Assert.NotNull(info.PublishedUtc);
    }

    [Fact]
    public void ParseReleaseSkipsAssetsWithoutDownloadUrl()
    {
        const string json = """
        { "tag_name": "v2.0.0", "assets": [ { "name": "app.zip" } ] }
        """;
        Assert.Null(UpdateService.ParseRelease(json));
    }
}
