using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SampAccountManager.Core;
using SampAccountManager.Models;

namespace SampAccountManager.Services;

/// <summary>
/// Integrare cu abonamentul PIA standard (fara IP dedicat): token de autentificare,
/// lista de regiuni si generare configuratie WireGuard per sesiune, folosind API-ul
/// public PIA (acelasi protocol ca scriptul oficial pia-foss/manual-connections).
/// </summary>
public sealed class PiaService
{
    private const string MetaBase = "https://www.privateinternetaccess.com/api/client/v2";
    private const string ServerListUrl = "https://serverlist.piaservers.net/vpninfo/servers/v6";
    private const int WireGuardPort = 1337;

    private readonly SettingsService _settings;
    private readonly IPasswordProtector _protector;
    private readonly HttpClient _meta = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _piaGate = new(1, 1);
    private DateTime _lastPiaCallUtc = DateTime.MinValue;
    private DateTime _throttledUntilUtc = DateTime.MinValue;
    private string? _token;
    private DateTime _tokenExpiresUtc;
    private List<PiaRegion> _regions = new();

    public PiaService(SettingsService settings, IPasswordProtector protector)
    {
        _settings = settings;
        _protector = protector;
        var s = settings.Settings;
        if (!string.IsNullOrWhiteSpace(s.PiaCachedToken) && s.PiaTokenExpiresUtc > DateTime.UtcNow)
        {
            _token = s.PiaCachedToken;
            _tokenExpiresUtc = s.PiaTokenExpiresUtc.Value;
        }
    }

    public bool HasCredentials => !string.IsNullOrWhiteSpace(_settings.Settings.PiaUsername) &&
                                  !string.IsNullOrWhiteSpace(_settings.Settings.ProtectedPiaPassword);

    /// <summary>Copie pentru cititori: lista interna e inlocuita la refresh, nu trebuie enumerata concurrent.</summary>
    public IReadOnlyList<PiaRegion> Regions { get { lock (_gate) return _regions.ToList(); } }
    public bool IsAuthenticated { get { lock (_gate) return _token != null && DateTime.UtcNow < _tokenExpiresUtc; } }

    /// <summary>Elimina o regiune din lista (de ex. una care nu functioneaza pe server). Persistent.</summary>
    public void HideRegion(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var hidden = _settings.Settings.HiddenPiaRegionIds ??= new List<string>();
        if (!hidden.Contains(id)) hidden.Add(id);
        _settings.Touch();
        lock (_gate) _regions = _regions.Where(r => r.Id != id).ToList();
    }

    /// <summary>Readoaga toate regiunile eliminate (la urmatoarea incarcare se reiau de pe PIA).</summary>
    public void RestoreAllRegions()
    {
        (_settings.Settings.HiddenPiaRegionIds ??= new List<string>()).Clear();
        _settings.Touch();
        lock (_gate) _regions = new List<PiaRegion>();
    }

    /// <summary>Respecta pauza minima intre ORICE apel PIA si perioada de cooldown
    /// dupa un 429. Se cheama doar cu _piaGate detinut.</summary>
    private async Task WaitForPiaSlotAsync()
    {
        var now = DateTime.UtcNow;
        var until = _throttledUntilUtc > now ? _throttledUntilUtc : now;
        var spacing = _lastPiaCallUtc == DateTime.MinValue ? DateTime.MinValue : _lastPiaCallUtc.AddMilliseconds(1200);
        if (spacing > until) until = spacing;
        if (until > now) await Task.Delay(until - now);
        _lastPiaCallUtc = DateTime.UtcNow;
    }

    /// <summary>Parola goala = pastreaza parola deja salvata.</summary>
    public void ConfigureCredentials(string username, string? password)
    {
        _settings.Settings.PiaUsername = username.Trim();
        if (!string.IsNullOrEmpty(password))
            _settings.Settings.ProtectedPiaPassword = _protector.Protect(password);
        _settings.Settings.PiaCachedToken = "";
        _settings.Settings.PiaTokenExpiresUtc = null;
        _settings.Touch();
        lock (_gate) { _token = null; _regions = new List<PiaRegion>(); }
    }

    public async Task<string?> TestCredentialsAsync()
    {
        try { await GetTokenAsync(force: false); return null; }
        catch (Exception ex) { return "Autentificare PIA esuata: " + ex.Message; }
    }

    private async Task<string> GetTokenAsync(bool force = false)
    {
        await _piaGate.WaitAsync();
        try { return await GetTokenCoreAsync(force); }
        finally { _piaGate.Release(); }
    }

    /// <summary>Fara _piaGate: se cheama din GenerateConfigAsync care detine deja semaphore-ul.</summary>
    private async Task<string> GetTokenCoreAsync(bool force)
    {
        lock (_gate)
        {
            if (!force && _token != null && DateTime.UtcNow < _tokenExpiresUtc) return _token;
        }
        var s = _settings.Settings;
        if (string.IsNullOrWhiteSpace(s.PiaUsername) || string.IsNullOrWhiteSpace(s.ProtectedPiaPassword))
            throw new InvalidOperationException("Introdu username-ul si parola PIA in pagina Settings.");
        var password = _protector.Unprotect(s.ProtectedPiaPassword);

        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("username", s.PiaUsername),
            new KeyValuePair<string, string>("password", password),
        });
        // Un 429 inseamna ca PIA a limitat IP/contul. NOI incercari agraveaza
        // limitarea, deci oprim imediat si afisam un mesaj clar, cu backoff lung.
        var now = DateTime.UtcNow;
        if (_throttledUntilUtc > now)
            throw new InvalidOperationException(
                $"PIA a limitat temporar cererile (429). Se reia automat dupa {_throttledUntilUtc.ToLocalTime():HH:mm}.");

        {
            string body = "";
            string? token = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await WaitForPiaSlotAsync();
                using var response = await _meta.PostAsync(MetaBase + "/token", content);
                body = await response.Content.ReadAsStringAsync();
                var code = (int)response.StatusCode;
                if (code == 429)
                {
                    var retry = response.Headers.RetryAfter?.Delta;
                    var cooldown = retry.HasValue && retry.Value > TimeSpan.Zero ? retry.Value : TimeSpan.FromMinutes(30);
                    _throttledUntilUtc = DateTime.UtcNow.Add(cooldown);
                    throw new InvalidOperationException(
                        $"PIA a limitat cererile (429). Nu mai insistam: urmatoarea incercare dupa {_throttledUntilUtc.ToLocalTime():HH:mm}.");
                }
                if (response.IsSuccessStatusCode)
                {
                    using var json = JsonDocument.Parse(body);
                    token = json.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(token)) break;
                }
                if (attempt == 2 || (code != 401 && code != 403 && code < 500))
                    throw new InvalidOperationException($"PIA a refuzat autentificarea ({code}): {Trim(body)}");
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("PIA nu a returnat token de autentificare: " + Trim(body));

            var expires = DateTime.UtcNow.AddHours(23); // scriptul oficial considera 24h
            lock (_gate) { _token = token; _tokenExpiresUtc = expires; }
            // Cache persistent: repornirea aplicatiei NU mai consuma o cerere /token.
            var st = _settings.Settings;
            st.PiaCachedToken = token;
            st.PiaTokenExpiresUtc = expires;
            _settings.Touch();
            return token;
        }
    }

    public async Task<List<PiaRegion>> GetRegionsAsync(bool force = false)
    {
        lock (_gate)
        {
            if (!force && _regions.Count > 0) return _regions.ToList();
        }
        var body = await _meta.GetStringAsync(ServerListUrl);
        // Endpointul PIA trimite JSON-ul pe prima linie, urmat de continut auxiliar;
        // scriptul oficial foloseste `head -1` din acelasi motiv.
        var firstLine = body.Split('\n')[0].Trim();
        using var json = JsonDocument.Parse(firstLine);
        var list = new List<PiaRegion>();
        if (!json.RootElement.TryGetProperty("regions", out var regions)) return list;
        foreach (var r in regions.EnumerateArray())
        {
            // PIA schimba uneori schema raspunsului: o regiune poate lipsi cu "servers"
            // sau cu "wg" ( KeyNotFoundException -> nici o regiune incarcata, toate
            // profilurile VPN eșuează la conectare). Saram peste intrarile incomplete.
            if (r.ValueKind != JsonValueKind.Object) continue;
            if (!r.TryGetProperty("servers", out var servers) || servers.ValueKind != JsonValueKind.Object) continue;
            if (!servers.TryGetProperty("wg", out var wg) || wg.ValueKind != JsonValueKind.Array || wg.GetArrayLength() == 0) continue;
            var server = wg[0];
            if (server.ValueKind != JsonValueKind.Object) continue;
            list.Add(new PiaRegion
            {
                Id = r.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                Name = r.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                Geo = r.TryGetProperty("geo", out var geo) && geo.ValueKind == JsonValueKind.True,
                ServerIp = server.TryGetProperty("ip", out var ip) ? ip.GetString() ?? "" : "",
                ServerHostname = server.TryGetProperty("cn", out var cn) ? cn.GetString() ?? "" : "",
            });
        }
        var hidden = _settings.Settings.HiddenPiaRegionIds ??= new List<string>();
        list = list.Where(x => x.Id.Length > 0 && WireGuardConfigParser.IsIpv4(x.ServerIp) && x.ServerHostname.Length > 0 &&
                               !hidden.Contains(x.Id))
                   .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        lock (_gate) _regions = list;
        return list;
    }

    /// <summary>
    /// Genereaza o configuratie WireGuard proaspata pentru regiunea aleasa: chei X25519
    /// noi, inregistrare la serverul PIA prin /addKey si configul .conf rezultat.
    /// </summary>
    public async Task<string> GenerateConfigAsync(PiaRegion region)
    {
        if (!WireGuardConfigParser.IsIpv4(region.ServerIp) || string.IsNullOrWhiteSpace(region.ServerHostname))
            throw new InvalidOperationException($"Regiunea {region.Name} nu are server WireGuard valid.");
        var token = await GetTokenAsync();
        var (privateKey, publicKey) = X25519.GenerateKeyPair();

        string body = "";
        // PIA limiteaza /addKey pe IP. Conectarea in masa (10+ conturi) declansa
        // HTTP 429 too_many_attempts: serializam apelurile si lasam un mic间隔
        // intre ele, cu retry conform Retry-After.
        await _piaGate.WaitAsync();
        try
        {
            using var handler = new SocketsHttpHandler { ConnectCallback = (ctx, ct) => ConnectToServerAsync(region.ServerIp, ct) };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => ValidatePiaCertificate(cert, region.ServerHostname);
            using var http = new HttpClient(handler);
            var needFreshToken = false;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                // Nu reimprospatam tokenul la fiecare incercare: fiecare /token
                // era inca un apel care alimenta rate-limit-ul PIA.
                if (needFreshToken)
                {
                    needFreshToken = false;
                    token = await GetTokenCoreAsync(force: true); // _piaGate e deja detinut
                }
                await WaitForPiaSlotAsync();
                var url = $"https://{region.ServerHostname}:{WireGuardPort}/addKey?pt={Uri.EscapeDataString(token)}&pubkey={Uri.EscapeDataString(publicKey)}";
                // Eroarea SSL e tranzitorie (TCP reset, certificat temporar, server PIA
                // care repornește). O mai încercăm cu backoff în loc să oprim sesiunea.
                HttpResponseMessage response;
                try
                {
                    response = await http.GetAsync(url);
                }
                catch (HttpRequestException) when (attempt < 4)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(600 * (attempt + 1)));
                    continue;
                }
                using (response)
                {
                    body = await response.Content.ReadAsStringAsync();
                    if (response.IsSuccessStatusCode) break;
                    var code = (int)response.StatusCode;
                    if (code is 401 or 403) needFreshToken = true;
                    if (code == 429)
                    {
                        var retryAfter = response.Headers.RetryAfter?.Delta;
                        var cooldown = retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero ? retryAfter.Value : TimeSpan.FromMinutes(30);
                        _throttledUntilUtc = DateTime.UtcNow.Add(cooldown);
                        throw new InvalidOperationException(
                            $"PIA a limitat cererile (429). Nu mai insistam: urmatoarea incercare dupa {_throttledUntilUtc.ToLocalTime():HH:mm}.");
                    }
                    var delay = TimeSpan.FromMilliseconds(300);
                    if (attempt < 4 && ((code is 401 or 403) || code >= 500))
                    {
                        await Task.Delay(delay);
                        continue;
                    }
                    throw new InvalidOperationException($"PIA WireGuard a refuzat cheia ({code}): {Trim(body)}");
                }
            }
        }
        finally { _piaGate.Release(); }

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        if (!root.TryGetProperty("status", out var st) || st.GetString() != "OK")
            throw new InvalidOperationException("PIA WireGuard /addKey: " + Trim(body));

        var peerIp = GetString(root, "peer_ip");
        var serverKey = GetString(root, "server_key");
        var port = root.TryGetProperty("server_port", out var p) ? p.GetInt32() : WireGuardPort;
        var dns = "";
        if (root.TryGetProperty("dns_servers", out var dnsList) && dnsList.GetArrayLength() > 0)
            dns = dnsList[0].GetString() ?? "";

        return BuildConfig(privateKey, peerIp, serverKey, region.ServerIp, port, dns);
    }

    /// <summary>Construieste textul .conf. Separat de retea ca sa poata fi testat unitar.</summary>
    public static string BuildConfig(string privateKey, string peerIp, string serverKey, string endpointIp, int port, string dns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Interface]");
        sb.AppendLine("Address = " + peerIp);
        sb.AppendLine("PrivateKey = " + privateKey);
        if (!string.IsNullOrWhiteSpace(dns)) sb.AppendLine("DNS = " + dns);
        sb.AppendLine("[Peer]");
        sb.AppendLine("PublicKey = " + serverKey);
        sb.AppendLine("Endpoint = " + endpointIp + ":" + port);
        sb.AppendLine("AllowedIPs = 0.0.0.0/0");
        sb.AppendLine("PersistentKeepalive = 25");
        return sb.ToString();
    }

    private static async ValueTask<Stream> ConnectToServerAsync(string serverIp, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(serverIp, WireGuardPort, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool ValidatePiaCertificate(X509Certificate? cert, string hostname)
    {
        if (cert == null) return false;
        try
        {
            using var leaf = new X509Certificate2(cert.GetRawCertData());
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("SampAccountManager.Services.pia-ca.rsa.4096.crt");
            if (stream == null) return false;
            using var reader = new StreamReader(stream);
            using var ca = X509Certificate2.CreateFromPem(reader.ReadToEnd());

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (!chain.Build(leaf)) return false;
            var cn = leaf.GetNameInfo(X509NameType.DnsName, false);
            return string.Equals(cn, hostname, StringComparison.OrdinalIgnoreCase) ||
                   (leaf.SubjectName.Name?.Contains(hostname, StringComparison.OrdinalIgnoreCase) ?? false);
        }
        catch { return false; }
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Trim(string s)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > 250 ? s[..250] + "..." : s;
    }
}
