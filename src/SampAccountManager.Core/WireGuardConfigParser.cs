using System.Collections.Concurrent;
using System.Net;

namespace SampAccountManager.Core;

/// <summary>
/// Lucram cu configurarile WireGuard generate de PIA (Dedicated IP). Nu folosim API-ul PIA:
/// Utilizatorul importa fisierul .conf descarcat din contul PIA, iar aplicatia il adapteaza pentru
/// a ruta DOAR traficul catre serverul SA-MP prin tunelul respectiv (fara a schimba ruta default
/// a intregului sistem, ca atunci cand ruleaza mai multe tuneluri simultan).
/// </summary>
public static class WireGuardConfigParser
{
    private enum Section { None, Interface, Peer }

    public sealed record ParsedConfig(string LocalIp, string PrivateKey, string PeerPublicKey, string Endpoint);

    /// <summary>Valideaza structura minima si returneaza datele folosite de aplicatie.</summary>
    public static bool TryParse(string config, out ParsedConfig parsed, out string error)
    {
        parsed = new ParsedConfig("", "", "", "");
        if (string.IsNullOrWhiteSpace(config))
        {
            error = "Fisierul .conf este gol.";
            return false;
        }

        var section = Section.None;
        string? address = null, privateKey = null, peerKey = null, endpoint = null;
        foreach (var raw in config.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant() switch
                {
                    "interface" => Section.Interface,
                    "peer" => Section.Peer,
                    _ => Section.None,
                };
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Equals("Address", StringComparison.OrdinalIgnoreCase) && section == Section.Interface)
                address ??= value;
            else if (key.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase) && section == Section.Interface)
                privateKey ??= value;
            else if (key.Equals("PublicKey", StringComparison.OrdinalIgnoreCase) && section == Section.Peer)
                peerKey ??= value;
            else if (key.Equals("Endpoint", StringComparison.OrdinalIgnoreCase) && section == Section.Peer)
                endpoint ??= value;
        }

        var localIp = FirstIpv4(address);
        if (localIp == null) { error = "Lipseste 'Address = x.x.x.x/32' valid in sectiunea [Interface]."; return false; }
        if (string.IsNullOrWhiteSpace(privateKey)) { error = "Lipseste 'PrivateKey' in sectiunea [Interface]."; return false; }
        if (string.IsNullOrWhiteSpace(peerKey)) { error = "Lipseste 'PublicKey' in sectiunea [Peer]."; return false; }
        if (string.IsNullOrWhiteSpace(endpoint)) { error = "Lipseste 'Endpoint' in sectiunea [Peer]."; return false; }

        parsed = new ParsedConfig(localIp, privateKey, peerKey, endpoint);
        error = "";
        return true;
    }

    /// <summary>
    /// Inlocuieste AllowedIPs cu lista de IP-uri catre care va fi rutat acest tunel.
    /// Astfel fiecare tunel PIA are doar serverele propriilor sale conturi, iar Windows-ul
    /// nu mai are mai multe rute default 0.0.0.0/0 care se bat intre ele.
    /// </summary>
    public static string WithAllowedIPs(string config, IEnumerable<string> ipv4Addresses)
    {
        var ips = ipv4Addresses.Where(IsIpv4).Distinct(StringComparer.Ordinal).ToList();
        if (ips.Count == 0) ips.Add("0.0.0.0/0"); // fallback sigur: nu lasam tunelul fara rute
        var allowed = string.Join(", ", ips.Select(ip => ip + "/32"));

        var section = Section.None;
        var replaced = false;
        var output = new List<string>();
        foreach (var raw in config.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                section = trimmed[1..^1].Trim().ToLowerInvariant() switch
                {
                    "interface" => Section.Interface,
                    "peer" => Section.Peer,
                    _ => Section.None,
                };
                output.Add(line);
                continue;
            }
            var eq = trimmed.IndexOf('=');
            if (eq >= 0 && section == Section.Peer &&
                trimmed[..eq].Trim().Equals("AllowedIPs", StringComparison.OrdinalIgnoreCase))
            {
                // Prima linie AllowedIPs devine lista noastra; celelalte sunt comentate
                // (configuratile PIA au un singur peer, dar pastrarea evita duplicatele).
                output.Add(replaced ? "# AllowedIPs (deja setat mai sus): " + trimmed[(eq + 1)..].Trim()
                                    : "AllowedIPs = " + allowed);
                replaced = true;
                continue;
            }
            output.Add(line);
        }
        if (!replaced)
        {
            // Config fara AllowedIPs: o adaugam in sectiunea [Peer] (sau o creem).
            var idx = output.FindIndex(l => l.Trim().Equals("[Peer]", StringComparison.OrdinalIgnoreCase));
            if (idx < 0) { output.Add("[Peer]"); idx = output.Count - 1; }
            output.Insert(idx + 1, "AllowedIPs = " + allowed);
        }
        return string.Join("\n", output) + "\n";
    }

    private static string? FirstIpv4(string? list)
    {
        if (list == null) return null;
        foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = part.Trim().Split('/')[0];
            if (IsIpv4(candidate)) return candidate;
        }
        return null;
    }

    public static bool IsIpv4(string? value) =>
        IPAddress.TryParse(value, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    private sealed record DnsEntry(DateTime At, List<string> Ips);
    private static readonly ConcurrentDictionary<string, DnsEntry> DnsCache = new();

    /// <summary>
    /// Rezolva un host SA-MP in IP-uri IPv4 pentru AllowedIPs. Tinem un cache scurt:
    /// dupa ridicarea tunelului DNS-ul sistemului se poate schimba si rezolvarile esueaza
    /// (EROARE: Nu pot rezolva serverul ... din loguri). La esec folosim ultimul IP valid.
    /// </summary>
    public static List<string> ResolveIPv4(string host)
    {
        if (IsIpv4(host)) return new List<string> { host };
        if (DnsCache.TryGetValue(host, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(10))
            return cached.Ips.ToList();
        try
        {
            var ips = Dns.GetHostAddresses(host)
                .Where(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(ip => ip.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (ips.Count > 0) DnsCache[host] = new DnsEntry(DateTime.UtcNow, ips);
            return ips;
        }
        catch (Exception)
        {
            return DnsCache.TryGetValue(host, out var stale) ? stale.Ips.ToList() : new List<string>();
        }
    }
}
