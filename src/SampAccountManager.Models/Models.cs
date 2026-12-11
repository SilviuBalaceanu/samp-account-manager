using System.Text.Json;
using System.Text.Json.Serialization;

namespace SampAccountManager.Models;

public enum SessionState
{
    Offline,
    Connecting,
    Connected,
    Authenticating,
    WaitingForSpawn,
    SpawnConfirmed,
    Online,
    Disconnecting,
    Disconnected,
    Error
}

public enum ServerStatus { Unknown, Online, Offline }

/// <summary>Comportamentul la verificarea update-urilor: doar anunta, descarca si instaleaza automat, sau nimic.</summary>
public enum UpdateMode { Off, CheckOnly, AutoInstall }

public sealed class Account
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Nickname { get; set; } = "";
    /// <summary>Parola protejata (DPAPI, utilizatorul curent). Nu se stocheaza niciodata in clar.</summary>
    public string ProtectedPassword { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
    /// <summary>Profil VPN (tunel WireGuard) prin care ieseste trafic acestui cont. Null = conexiune directa.</summary>
    public Guid? VpnProfileId { get; set; }
}

/// <summary>Profil WireGuard pentru un IP dedicat PIA. Cheia privata e stocata protejata (DPAPI).</summary>
public sealed class VpnProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>IP-ul public (informativ) sau "partajat" pentru profilurile PIA standard.</summary>
    public string PublicIp { get; set; } = "";
    /// <summary>Daca e setat, profilul e generat automat de PIA pentru aceasta regiune (fara config importat).</summary>
    public string PiaRegionId { get; set; } = "";
    public string PiaRegionName { get; set; } = "";
    /// <summary>Configul WireGuard criptat cu DPAPI. Textul clar exista doar in memorie si in fisierul temporar al tunelului.</summary>
    public string ProtectedConfig { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public string ConfigText { get; set; } = "";

    /// <summary>Numele serviciului WireGuard pentru acest profil (derivat din Id, stabil).</summary>
    [JsonIgnore]
    public string TunnelName => "samvpn_" + Id.ToString("N")[..8];
}

public sealed class ServerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 7777;
    public string Description { get; set; } = "";
    public ServerStatus Status { get; set; } = ServerStatus.Unknown;
    public string? ReportedHostName { get; set; }
    public int? Players { get; set; }
    public int? MaxPlayers { get; set; }
    public DateTime? CheckedAtUtc { get; set; }
}

public sealed class AppSettings
{
    public bool AutoStartWithWindows { get; set; }
    public bool AutoSave { get; set; } = true;
    public string? LogFolder { get; set; }
    public Guid? DefaultServerId { get; set; }
    public Guid? LastSelectedAccountId { get; set; }
    public Guid? LastUsedAccountId { get; set; }
    public bool ReconnectEnabled { get; set; } = true;
    /// <summary>Migrare unica: instalarile vechi aveau reconectarea oprita.</summary>
    public bool ReconnectDefaultApplied { get; set; }
    public int ReconnectIntervalSeconds { get; set; } = 30;
    public int MaxReconnectAttempts { get; set; } = 3;

    /// <summary>Doar diagnostic: scrie in jurnal cand serverul nu trimite pachete. Nu deconecteaza.</summary>
    public bool SignalWatchEnabled { get; set; } = true;
    /// <summary>Secunde fara pachete de la server inainte de avertisment (1..300).</summary>
    public int SignalTimeoutSeconds { get; set; } = 10;
    /// <summary>Verifica raspunsul real la /stats la fiecare N minute (1..30, 0 = oprit).
    /// Prinde conturile „ghost": online, dar serverul le ignora comenzile.</summary>
    public int CommandHealthIntervalMinutes { get; set; } = 5;

    /// <summary>Daca serverul e plin, reincearca la intervalul ales in loc sa astepte manual.</summary>
    public bool RetryWhenServerFull { get; set; } = true;
    /// <summary>Versiunea pentru care a fost actualizat deja iconul scurtaturilor.</summary>
    public string? ShortcutIconVersion { get; set; }

    /// <summary>Token PIA pastrat intre reporniri: fiecare /token consuma o incercare
    /// si PIA limiteaza strict pe IP. Expira dupa 23 h.</summary>
    public string PiaCachedToken { get; set; } = "";
    public DateTime? PiaTokenExpiresUtc { get; set; }

    /// <summary>Regiuni PIA pe care utilizatorul le-a eliminat din lista (nu functioneaza pe server).</summary>
    public List<string> HiddenPiaRegionIds { get; set; } = new();

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UpdateMode UpdateMode { get; set; } = UpdateMode.CheckOnly;
    public DateTime? LastUpdateCheckUtc { get; set; }
    /// <summary>Ultima versiune gasita la verificare (pentru afisare, chiar daca nu a fost instalata).</summary>
    public string? LastUpdateVersion { get; set; }

    /// <summary>Cont PIA standard (nu Dedicated IP). Parola e protejata cu DPAPI.</summary>
    public string PiaUsername { get; set; } = "";
    public string ProtectedPiaPassword { get; set; } = "";
    /// <summary>Mod VPN: prin aplicatia PIA desktop (piactl) sau prin tuneluri WireGuard separate.</summary>
    public string VpnMode { get; set; } = "PiaApp";
}

/// <summary>Regiune PIA din lista publica de servere, cu serverul WireGuard asociat.</summary>
public sealed class PiaRegion
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ServerIp { get; set; } = "";
    public string ServerHostname { get; set; } = "";
    public bool Geo { get; set; }
    public string Display => $"{Name}{(Geo ? " (geo)" : "")}";
}

/// <summary>Eveniment real primit de la clientul Rust (o linie JSON).</summary>
public sealed class HeadlessEvent
{
    public string SessionId { get; set; } = "";
    public string Event { get; set; } = "";
    public long Ts { get; set; }
    public JsonElement Data { get; set; }

    public string? GetString(string name) =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public double? GetDouble(string name) =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : null;

    public bool? GetBool(string name) =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : null;
}
