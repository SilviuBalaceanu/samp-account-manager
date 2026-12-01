using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using SampAccountManager.Models;

namespace SampAccountManager.Services;

/// <summary>Datele unui release GitHub folosite de actualizator.</summary>
public sealed record UpdateInfo(
    Version Version,
    string Tag,
    string? Notes,
    DateTime? PublishedUtc,
    string DownloadUrl,
    string? ChecksumUrl,
    long Size);

/// <summary>
/// Actualizare „self-update" pentru instalarea per-user: verifica GitHub Releases, descarca
/// arhiva, verifica SHA256, o dezarhiveaza intr-un folder versionat si intoarce versiunea
/// curenta prin current.txt. Nu suprascrie niciodata exe-ul in rulare — ruleaza alt exe.
/// </summary>
public sealed class UpdateService
{
    public const string DefaultRepo = "SilviuBalaceanu/samp-account-manager";
    private const string ApiTemplate = "https://api.github.com/repos/{0}/releases/latest";

    public const string AppExecutable = "SampAccountManager.App.exe";
    public const string HeadlessExecutable = "samp_headless_client.exe";
    public const string WintunLibrary = "wintun.dll";
    private const string VersionFile = "current.txt";

    private readonly AppPaths _paths;
    private readonly SettingsService _settings;
    private readonly Action<string> _log;
    private readonly string _repo;
    private readonly HttpClient _http;
    private readonly string _currentVersionText;

    public UpdateService(AppPaths paths, SettingsService settings, Action<string> log,
        string? currentVersion = null, string repo = DefaultRepo, HttpClient? http = null)
    {
        _paths = paths;
        _settings = settings;
        _log = log;
        _repo = repo;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _currentVersionText = string.IsNullOrWhiteSpace(currentVersion) ? "0.0.0.0" : currentVersion;
    }

    /// <summary>True doar in instalare: launcherul + current.txt trebuie sa existe langa folderul radacina.</summary>
    public bool IsInstalled => File.Exists(Path.Combine(_paths.Root, VersionFile)) && File.Exists(LauncherPath);

    public string CurrentVersionText => _currentVersionText;
    public string VersionsDir => Path.Combine(_paths.Root, "versions");
    public string UpdatesDir => Path.Combine(_paths.Root, "updates");
    public string LauncherPath => Path.Combine(_paths.Root, "SampAccountManager.exe");

    public string VersionOf(string version) => Path.Combine(VersionsDir, version);
    public string StagingOf(string version) => Path.Combine(UpdatesDir, "staging", version);

    // --------------------------------------------------------------- versiuni
    /// <summary>Accepta „v1.2.0", „1.2", „1.2.3-beta.1" etc. Intotdeauna 4 componente, ca
    /// comparatia sa nu depinda de numarul de componente scris in tag.</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0) s = s[..cut];

        var nums = new List<int>();
        foreach (var part in s.Split('.'))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
            nums.Add(n);
        }
        if (nums.Count == 0) return false;
        while (nums.Count < 4) nums.Add(0);
        if (nums.Count > 4) nums = nums.GetRange(0, 4);
        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    public static bool IsNewer(Version candidate, Version current) => candidate > current;

    // --------------------------------------------------------------- GitHub
    /// <summary>Parseaza raspunsul /releases/latest. Separat de retea, ca sa fie testabil.</summary>
    public static UpdateInfo? ParseRelease(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String) return null;
            var tag = tagEl.GetString() ?? "";
            if (!TryParseVersion(tag, out var version)) return null;

            string? download = null, checksum = null;
            long size = 0;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        ? n.GetString() ?? "" : "";
                    var url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String
                        ? u.GetString() ?? "" : "";
                    if (url.Length == 0) continue;
                    var bytes = a.TryGetProperty("size", out var z) && z.ValueKind == JsonValueKind.Number &&
                                z.TryGetInt64(out var assetSize) ? assetSize : 0;
                    if (name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase)) checksum = url;
                    else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                             (download == null || (bytes > 0 && bytes > size)))
                    {
                        download = url;
                        size = bytes;
                    }
                }
            }
            if (download == null) return null;

            DateTime? published = null;
            if (root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(p.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                published = dto.UtcDateTime;

            var notes = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            return new UpdateInfo(version, tag, notes, published, download, checksum, size);
        }
        catch (JsonException) { return null; }
    }

    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        // GitHub API poate returna 403 (rate limit) pentru cereri neautentificate.
        // Incercam de 3 ori cu backoff exponențial inainte de a renunta.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(ApiTemplate, _repo));
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("SampAccountManager", _currentVersionText));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var resp = await _http.SendAsync(req, ct);

                if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                    resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    // Rate limit: asteptam si incercam din nou
                    var retryAfter = resp.Headers.RetryAfter?.Delta;
                    var wait = retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero
                        ? retryAfter.Value
                        : TimeSpan.FromSeconds(Math.Pow(2, attempt + 1) * 2);
                    if (attempt < 2) { await Task.Delay(wait, ct); continue; }
                    throw new HttpRequestException($"GitHub API a limitat cererile (HTTP {(int)resp.StatusCode}). Incearca din nou mai tarziu.");
                }

                resp.EnsureSuccessStatusCode();
                var body = await resp.Content.ReadAsStringAsync(ct);
                var info = ParseRelease(body);

                var s = _settings.Settings;
                s.LastUpdateCheckUtc = DateTime.UtcNow;
                if (info != null) s.LastUpdateVersion = info.Version.ToString();
                _settings.Touch();
                return info;
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException) when (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), ct);
            }
        }
        return null;
    }

    // --------------------------------------------------------------- download
    /// <summary>Descarca, verifica SHA256 si pregateste folderul nou. Intoarce null la succes.</summary>
    public async Task<string?> DownloadAndStageAsync(UpdateInfo info, Action<string>? progress = null, CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(UpdatesDir);
            var downloadDir = Path.Combine(UpdatesDir, "download");
            Directory.CreateDirectory(downloadDir);
            var fileName = Path.GetFileName(new Uri(info.DownloadUrl).LocalPath);
            if (fileName.Length == 0) fileName = $"SampAccountManager-{info.Version}.zip";
            var zipPath = Path.Combine(downloadDir, fileName);

            progress?.Invoke("Descarcare update...");
            using (var resp = await _http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                using var source = await resp.Content.ReadAsStreamAsync(ct);
                using var target = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await source.CopyToAsync(target, ct);
            }

            if (info.ChecksumUrl == null)
                return "Release-ul nu contine checksums.txt; update-ul a fost refuzat (verificare imposibila).";

            progress?.Invoke("Verificare SHA256...");
            string expectedHash;
            using (var checkResp = await _http.GetAsync(info.ChecksumUrl, ct))
            {
                checkResp.EnsureSuccessStatusCode();
                var text = await checkResp.Content.ReadAsStringAsync(ct);
                expectedHash = FindChecksum(text, fileName);
            }
            if (expectedHash.Length == 0) return $"checksums.txt nu contine {fileName}.";
            await using var zipStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(zipStream, ct));
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                return "Hash-ul arhivei nu corespunde (download corupt sau modificat).";

            progress?.Invoke("Dezarhivare...");
            var staging = StagingOf(info.Version.ToString());
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);

            // Arhiva poate avea fisierele la radacina sau intr-un subfolder (ex. versions/<v>/).
            // Le gasim oriunde si le aducem la radacina staging-ului, indiferent de structura.
            var appExe = FindFile(staging, AppExecutable) ?? Path.Combine(staging, AppExecutable);
            if (!File.Exists(appExe)) return $"Arhiva nu contine {AppExecutable}.";
            var headlessExe = FindFile(staging, HeadlessExecutable) ?? Path.Combine(staging, HeadlessExecutable);
            if (!File.Exists(headlessExe)) return $"Arhiva nu contine {HeadlessExecutable}.";
            var wintunLib = FindFile(staging, WintunLibrary);

            MoveToRoot(appExe, staging, AppExecutable);
            MoveToRoot(headlessExe, staging, HeadlessExecutable);
            if (wintunLib != null) MoveToRoot(wintunLib, staging, WintunLibrary);
            else _log("Avertisment update: wintun.dll lipseste din arhiva (VPN-ul nu va functiona).");

            // In versions/<v> ajung DOAR fisierele aplicatiei: eliminam launcherul,
            // current.txt si eventualele foldere intermediare din arhiva.
            foreach (var entry in Directory.GetFileSystemEntries(staging).ToList())
            {
                var name = Path.GetFileName(entry);
                if (name is AppExecutable or HeadlessExecutable or WintunLibrary) continue;
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                catch { }
            }
            return null;
        }
        catch (OperationCanceledException) { return "Descarcarea a fost anulata."; }
        catch (Exception ex) { return "Eroare la pregatirea update-ului: " + ex.Message; }
    }

    private static string? FindFile(string root, string fileName) =>
        Directory.GetFiles(root, fileName, SearchOption.AllDirectories).FirstOrDefault();

    private static void MoveToRoot(string source, string staging, string fileName)
    {
        var dest = Path.Combine(staging, fileName);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) return;
        File.Move(source, dest, overwrite: true);
    }

    private static string FindChecksum(string checksumsText, string fileName)
    {
        foreach (var raw in checksumsText.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var hash = parts[0];
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;
            if (parts.Length == 1) continue;
            var name = Path.GetFileName(parts[^1].Trim('*'));
            if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase)) return hash;
        }
        return "";
    }

    // --------------------------------------------------------------- aplicare
    /// <summary>Muta folderul pregatit in versions/&lt;v&gt; si schimba current.txt atomic.</summary>
    public void Apply(UpdateInfo info)
    {
        var version = info.Version.ToString();
        var staging = StagingOf(version);
        if (!Directory.Exists(staging)) throw new DirectoryNotFoundException("Update-ul nu a fost pregatit.");
        Directory.CreateDirectory(VersionsDir);
        var target = VersionOf(version);
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Directory.Move(staging, target);

        var current = Path.Combine(_paths.Root, VersionFile);
        var tmp = current + ".tmp";
        File.WriteAllText(tmp, version);
        if (File.Exists(current)) File.Replace(tmp, current, null);
        else File.Move(tmp, current);

        _settings.Settings.LastUpdateVersion = version;
        _settings.Touch();
        _log("Update instalat: " + version + ". Se reporneste aplicatia.");
    }

    /// <summary>Sterge versiunile care nu mai sunt curente. Se cheama la pornire, cand
    /// exe-ul curent ruleaza din folderul sau, deci cel vechi nu mai e blocat.</summary>
    public IReadOnlyList<string> CleanupOldVersions()
    {
        var removed = new List<string>();
        try
        {
            if (!Directory.Exists(VersionsDir)) return removed;
            var current = "";
            var currentFile = Path.Combine(_paths.Root, VersionFile);
            if (File.Exists(currentFile)) current = File.ReadAllText(currentFile).Trim();
            foreach (var dir in Directory.GetDirectories(VersionsDir))
            {
                var name = Path.GetFileName(dir);
                if (name.Equals(current, StringComparison.OrdinalIgnoreCase)) continue;
                // Nu stergem folderul din care ruleaza procesul curent (siguranta in plus).
                if (Environment.ProcessPath != null && Environment.ProcessPath.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(dir, recursive: true); removed.Add(name); } catch { }
            }
            var updates = Path.Combine(UpdatesDir, "staging");
            if (Directory.Exists(updates))
            {
                foreach (var dir in Directory.GetDirectories(updates))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
        }
        catch { }
        return removed;
    }

    /// <summary>Porneste launcherul (care va alege versiunea din current.txt), apoi callerul inchide app-ul.</summary>
    public void RestartApplication()
    {
        try
        {
            var exe = IsInstalled && File.Exists(LauncherPath) ? LauncherPath : Environment.ProcessPath;
            if (exe == null) return;
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? _paths.Root,
            });
        }
        catch (Exception ex) { _log("Nu am putut reporni aplicatia: " + ex.Message); }
    }
}
