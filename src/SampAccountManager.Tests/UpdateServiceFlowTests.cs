using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class UpdateServiceFlowTests
{
    private const string ReleaseJson = """
    {
      "tag_name": "v2.0.0",
      "body": "Update de test",
      "assets": [
        { "name": "checksums.txt", "size": 64, "browser_download_url": "https://test.local/checksums.txt" },
        { "name": "app.zip", "size": 100, "browser_download_url": "https://test.local/app.zip" }
      ]
    }
    """;

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly byte[] _zip;
        private readonly string _hash;
        public FakeHandler(byte[] zip, string hash) { _zip = zip; _hash = hash; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri?.ToString() ?? "";
            if (url.Contains("/releases/latest")) return Ok(ReleaseJson);
            if (url.EndsWith("checksums.txt", StringComparison.Ordinal)) return Ok($"{_hash}  app.zip\n");
            if (url.EndsWith(".zip", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_zip),
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Ok(string text) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
    }

    private static byte[] MakeZip(params string[] names)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                using var entry = z.CreateEntry(name).Open();
                entry.Write(new byte[] { 1, 2, 3, 4 });
            }
        }
        return ms.ToArray();
    }

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "sam-update-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DownloadVerifiesAndAppliesUpdate()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var zip = MakeZip("SampAccountManager.App.exe", "samp_headless_client.exe", "wintun.dll");
            var hash = Convert.ToHexString(SHA256.HashData(zip));
            using var http = new HttpClient(new FakeHandler(zip, hash));
            var svc = new UpdateService(paths, settings, _ => { }, "1.0.0.0", "test/repo", http);

            var info = await svc.CheckAsync();
            Assert.NotNull(info);
            Assert.True(UpdateService.IsNewer(info.Version, new Version(1, 0, 0, 0)));
            Assert.Null(await svc.DownloadAndStageAsync(info));

            svc.Apply(info);
            Assert.Equal("2.0.0.0", File.ReadAllText(Path.Combine(root, "current.txt")).Trim());
            Assert.True(File.Exists(Path.Combine(svc.VersionOf("2.0.0.0"), "SampAccountManager.App.exe")));
            Assert.Equal("2.0.0.0", settings.Settings.LastUpdateVersion);
            Assert.NotNull(settings.Settings.LastUpdateCheckUtc);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task NestedArchiveIsFlattenedBeforeApply()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            using var ms = new MemoryStream();
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var name in new[]
                         {
                             "SampAccountManager.exe", "current.txt",
                             "versions/1.0.1/SampAccountManager.App.exe",
                             "versions/1.0.1/samp_headless_client.exe",
                             "versions/1.0.1/wintun.dll",
                         })
                {
                    using var entry = z.CreateEntry(name).Open();
                    entry.Write(new byte[] { 1, 2, 3 });
                }
            }
            var zip = ms.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(zip));
            using var http = new HttpClient(new FakeHandler(zip, hash));
            var svc = new UpdateService(paths, settings, _ => { }, "1.0.0.0", "test/repo", http);

            var info = await svc.CheckAsync();
            Assert.NotNull(info);
            Assert.Null(await svc.DownloadAndStageAsync(info));

            var staging = svc.StagingOf(info.Version.ToString());
            Assert.True(File.Exists(Path.Combine(staging, "SampAccountManager.App.exe")));
            Assert.True(File.Exists(Path.Combine(staging, "samp_headless_client.exe")));
            Assert.False(Directory.Exists(Path.Combine(staging, "versions")));

            svc.Apply(info);
            Assert.True(File.Exists(Path.Combine(svc.VersionOf("2.0.0.0"), "SampAccountManager.App.exe")));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task WrongChecksumRefusesUpdate()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var zip = MakeZip("SampAccountManager.App.exe", "samp_headless_client.exe");
            using var http = new HttpClient(new FakeHandler(zip, new string('0', 64)));
            var svc = new UpdateService(paths, settings, _ => { }, "1.0.0.0", "test/repo", http);
            var info = await svc.CheckAsync();
            Assert.NotNull(info);
            var error = await svc.DownloadAndStageAsync(info);
            Assert.NotNull(error);
            Assert.Contains("Hash", error, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(root, "current.txt")));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task ArchiveWithoutAppExecutableIsRejected()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var zip = MakeZip("readme.txt");
            var hash = Convert.ToHexString(SHA256.HashData(zip));
            using var http = new HttpClient(new FakeHandler(zip, hash));
            var svc = new UpdateService(paths, settings, _ => { }, "1.0.0.0", "test/repo", http);
            var info = await svc.CheckAsync();
            Assert.NotNull(info);
            var error = await svc.DownloadAndStageAsync(info);
            Assert.NotNull(error);
            Assert.Contains("SampAccountManager.App.exe", error);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }
}
