using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SampAccountManager.Core;
using SampAccountManager.Models;

namespace SampAccountManager.Services;

/// <summary>
/// Gestioneaze tunelurile WireGuard ale aplicatiei (IP dedicate PIA), cate unul per profil.
/// Fiecare sesiune "imprumuta" tunelul profilului sau, iar cand ultima sesiune se opreste
/// tunelul este demontat. Configul generat contine doar IP-urile serverelor folosite de
/// conturile acelui profil, deci nu exista conflicte intre rute default 0.0.0.0/0.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VpnService : IDisposable
{
    private enum ServiceState { Missing, Stopped, Running }

    private sealed class TunnelState
    {
        public string ConfigHash = "";
        public string LocalIp = "";
        public string ServerKey = "";
        public uint InterfaceIndex;
        public WireGuardTunnel Tunnel = null!;
        public HashSet<Guid> Leases { get; } = new();
    }

    private readonly AppPaths _paths;
    private readonly PiaService? _pia;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, TunnelState> _active = new();
    /// <summary>Profile ale caror tuneluri se demonteaza in background; un tunnel nou
    /// trebuie sa astepte inainte de a folosi acelasi nume de adaptor Wintun.</summary>
    private readonly HashSet<Guid> _disposing = new();
    private readonly string? _wireguardExe;

    public VpnService(AppPaths paths, PiaService? pia = null)
    {
        _paths = paths;
        _pia = pia;
        _wireguardExe = FindWireGuardExe();
    }

    public bool IsWindows => OperatingSystem.IsWindows();
    public bool IsAdministrator => IsWindows && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public bool HasWintun => File.Exists(Path.Combine(AppContext.BaseDirectory, "wintun.dll"));

    /// <summary>Porneste (sau reutilizeaza) tunelul profilului si intoarce IP-ul local de legat.</summary>
    public string? EnsureConnected(VpnProfile profile, string serverHost, Guid leaseId, Action<string> log, out string? error, out uint interfaceIndex)
    {
        error = null;
        interfaceIndex = 0;
        if (!IsWindows) { error = "VPN-ul WireGuard functioneaza doar pe Windows."; return null; }
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "wintun.dll")))
        {
            error = "wintun.dll lipseste din folderul aplicatiei (e livrat de PIA ca pia-wintun.dll).";
            return null;
        }
        if (!IsAdministrator)
        {
            error = "Pornirea tunelurilor WireGuard necesita privilegii de Administrator. Reporneste aplicatia ca Administrator.";
            return null;
        }
        var serverIps = WireGuardConfigParser.ResolveIPv4(serverHost);
        if (serverIps.Count == 0)
        {
            error = $"Nu pot rezolva serverul {serverHost} catre un IPv4 pentru rutarea prin VPN.";
            return null;
        }
        var serverKey = string.Join(",", serverIps);

        // Daca acest profil e in curs de demontare in background, asteptam (max 3 s)
        // ca adaptorul Wintun cu acelasi nume sa fie liber inainte de a-l recrea.
        for (var i = 0; i < 30; i++)
        {
            lock (_gate) { if (!_disposing.Contains(profile.Id)) break; }
            Thread.Sleep(100);
        }

        lock (_gate)
        {
            try
            {
                // Un tunel deja folosit de alte sesiuni NU trebuie regenerat: PIA /addKey
                // ar schimba cheile si ar demonta tunelul sub sesiunea vie (bug confirmat in loguri).
                // DAR numai daca e SANATOS: un tunel cu handshake-ul mort (IsReady=false)
                // e exact cauza „sesiune expirata timeout" — traficul intra in gol. Il demontam
                // si generam configuratie proaspata (chei + endpoint PIA noi).
                if (_active.TryGetValue(profile.Id, out var existing) && existing.Leases.Count > 0 && existing.Tunnel.IsReady)
                {
                    if (existing.ServerKey != serverKey)
                    {
                        error = $"Profilul '{profile.Name}' este deja folosit pentru alt server VPN.";
                        return null;
                    }
                    existing.Leases.Add(leaseId);
                    interfaceIndex = existing.InterfaceIndex;
                    log($"VPN '{profile.Name}': reutilizez tunelul activ ({existing.LocalIp}).");
                    return existing.LocalIp;
                }
                if (existing != null)
                {
                    if (existing.Leases.Count > 0)
                        log($"VPN '{profile.Name}': tunelul existent are handshake-ul mort; il demontez si generez unul nou.");
                    existing.Tunnel.Dispose();
                    _active.Remove(profile.Id);
                }

                string configText;
                if (!string.IsNullOrWhiteSpace(profile.PiaRegionId))
                {
                    // PIA standard: chei si config proaspete DOAR cand pornim un tunel nou.
                    if (_pia == null) { error = "Serviciul PIA nu este disponibil."; return null; }
                    var region = _pia.Regions.FirstOrDefault(r => r.Id == profile.PiaRegionId);
                    if (region == null)
                    {
                        try { _pia.GetRegionsAsync(force: true).GetAwaiter().GetResult(); }
                        catch (Exception ex) { error = "PIA: nu pot incarca regiunile: " + ex.Message; return null; }
                        region = _pia.Regions.FirstOrDefault(r => r.Id == profile.PiaRegionId);
                    }
                    if (region == null) { error = $"Regiunea PIA '{profile.PiaRegionId}' nu mai e in lista; actualizeaza regiunile."; return null; }
                    try
                    {
                        configText = _pia.GenerateConfigAsync(region).GetAwaiter().GetResult();
                        log($"VPN '{profile.Name}': configuratie WireGuard generata pentru regiunea {region.Name} (IP public partajat PIA).");
                    }
                    catch (Exception ex) { error = "PIA: " + ex.Message; return null; }
                }
                else
                {
                    configText = profile.ConfigText;
                }
                if (string.IsNullOrWhiteSpace(configText))
                {
                    error = $"Profilul '{profile.Name}' nu are un config valid (posibil creat de alt utilizator Windows).";
                    return null;
                }
                if (!WireGuardConfigParser.TryParse(configText, out var parsed, out var parseError))
                {
                    error = parseError;
                    return null;
                }

                var effective = WireGuardConfigParser.WithAllowedIPs(configText, serverIps);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(effective)));
                var effectiveCfg = WireGuardConfigParser.TryParse(effective, out var cfg, out _) ? cfg : parsed;
                log($"VPN '{profile.Name}': pornesc tunelul WireGuard intern ({serverKey} -> {profile.PublicIp}); IP local {parsed.LocalIp}.");
                var tunnel = WireGuardTunnel.Start(profile.TunnelName,
                    Convert.ToBase64String(Convert.FromBase64String(effectiveCfg.PrivateKey)),
                    effectiveCfg.PeerPublicKey,
                    ParseEndpointIp(effectiveCfg.Endpoint), ParseEndpointPort(effectiveCfg.Endpoint),
                    parsed.LocalIp, serverIps[0], log);

                var state = new TunnelState { ConfigHash = hash, LocalIp = parsed.LocalIp, ServerKey = serverKey, Tunnel = tunnel, InterfaceIndex = tunnel.InterfaceIndex };
                state.Leases.Add(leaseId);
                _active[profile.Id] = state;
                interfaceIndex = tunnel.InterfaceIndex;
                log($"VPN '{profile.Name}': tunel activ. Trafic server -> {profile.PublicIp} (IP local {parsed.LocalIp}, interfata {interfaceIndex}).");
                return parsed.LocalIp;
            }
            catch (Exception ex)
            {
                error = "Eroare la pornirea VPN-ului: " + ex.Message;
                return null;
            }
        }
    }

    /// <summary>Elibereaza o sesiune; cand nu mai e nicio sesiune, tunelul e demontat.
    /// NU blocheaza niciodata UI-ul: EnsureConnected tine _gate pana la 20 s cat asteapta
    /// handshake-ul, deci un lock(_gate) pe thread-ul UI ingheata aplicatia la RECONNECT.
    /// Daca lock-ul e ocupat, toata operatia se muta pe un thread de fundal.</summary>
    public void Release(Guid profileId, Guid leaseId, Action<string>? log = null)
    {
        if (!Monitor.TryEnter(_gate, TimeSpan.FromMilliseconds(150)))
        {
            _ = Task.Run(() => { lock (_gate) ReleaseLocked(profileId, leaseId, log); });
            return;
        }
        try { ReleaseLocked(profileId, leaseId, log); }
        finally { Monitor.Exit(_gate); }
    }

    private void ReleaseLocked(Guid profileId, Guid leaseId, Action<string>? log)
    {
        if (!_active.TryGetValue(profileId, out var state)) return;
        state.Leases.Remove(leaseId);
        if (state.Leases.Count > 0) return;
        _active.Remove(profileId);
        _disposing.Add(profileId);
        var dead = state;
        _ = Task.Run(() =>
        {
            try { dead.Tunnel.Dispose(); }
            catch { }
            try
            {
                var path = Path.Combine(_paths.WireGuardDir, TunnelNameOf(profileId) + ".conf");
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
            lock (_gate) _disposing.Remove(profileId);
            log?.Invoke("Tunelul WireGuard a fost oprit (ultima sesiune deconectata).");
        });
    }

    public string Status(VpnProfile profile)
    {
        if (!IsWindows) return "Indisponibil (nu e Windows)";
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "wintun.dll"))) return "wintun.dll lipseste";
        if (!IsAdministrator) return "Necesita Administrator";
        if (!string.IsNullOrWhiteSpace(profile.PiaRegionId))
        {
            if (_pia == null || !_pia.HasCredentials) return "Credentiale PIA lipsa";
        }
        else if (string.IsNullOrWhiteSpace(profile.ConfigText)) return "Config decriptat imposibil";
        if (!Monitor.TryEnter(_gate, TimeSpan.FromMilliseconds(150))) return "Se pregateste...";
        try { return _active.TryGetValue(profile.Id, out var state) && state.Tunnel.IsReady ? "Activ" : "Oprit"; }
        finally { Monitor.Exit(_gate); }
    }

    private static string ParseEndpointIp(string endpoint) => endpoint.Split(':')[0];
    private static int ParseEndpointPort(string endpoint) =>
        int.TryParse(endpoint.Split(':').LastOrDefault(), out var p) ? p : 1337;

    private static string TunnelNameOf(Guid id) => "samvpn_" + id.ToString("N")[..8];

    /// <summary>WireGuard pentru Windows instaleaza serviciul cu prefixul WireGuardTunnel$.</summary>
    private static string ServiceName(string tunnelName) => "WireGuardTunnel$" + tunnelName;

    private void Uninstall(string tunnelName)
    {
        if (_wireguardExe == null || !File.Exists(_wireguardExe)) return;
        try { Run(_wireguardExe, 15, "/uninstalltunnelservice", tunnelName); } catch { }
    }

    private static ServiceState GetServiceState(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("query");
            psi.ArgumentList.Add(name);
            var started = Process.Start(psi);
            if (started == null) return ServiceState.Missing;
            using var p = started;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            if (output.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("nu exista", StringComparison.OrdinalIgnoreCase)) return ServiceState.Missing;
            return Regex.IsMatch(output, @"STATE\s*:\s*4\s+RUNNING", RegexOptions.IgnoreCase)
                ? ServiceState.Running : ServiceState.Stopped;
        }
        catch { return ServiceState.Missing; }
    }

    private static (int Code, string Output) Run(string exe, int timeoutSeconds, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Nu pot porni " + exe);
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeoutSeconds * 1000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return (-1, output + " (timeout)");
        }
        return (p.ExitCode, output);
    }

    private static string Short(string s)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > 300 ? s[..300] + "..." : s;
    }

    private static string? FindWireGuardExe()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WireGuard");
            var registered = key?.GetValue("InstalledExe") as string;
            if (!string.IsNullOrWhiteSpace(registered) && File.Exists(registered)) return registered;
        }
        catch { }
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            var candidate = Path.Combine(root, "WireGuard", "wireguard.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var state in _active.Values.ToList()) state.Tunnel.Dispose();
            _active.Clear();
        }
    }
}
