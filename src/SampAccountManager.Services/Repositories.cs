using SampAccountManager.Core;
using SampAccountManager.Models;

namespace SampAccountManager.Services;

public sealed class SettingsService
{
    private readonly AppPaths _paths;
    public AppSettings Settings { get; private set; }
    public bool Dirty { get; private set; }
    public event Action? Changed;

    public SettingsService(AppPaths paths)
    {
        _paths = paths;
        Settings = JsonFileStore.Load(paths.SettingsFile, () => new AppSettings());
        // O singura data: instalarile create inainte de v1.0.5 aveau reconectarea
        // automata oprita. O activam fara sa suprascriem alegerea ulterioara a utilizatorului.
        if (!Settings.ReconnectDefaultApplied)
        {
            Settings.ReconnectEnabled = true;
            Settings.ReconnectDefaultApplied = true;
            Save();
        }
    }

    public string LogFolder => string.IsNullOrWhiteSpace(Settings.LogFolder) ? _paths.DefaultLogsDir : Settings.LogFolder!;

    public void Touch()
    {
        Dirty = true;
        if (Settings.AutoSave) Save();
        Changed?.Invoke();
    }

    public void Save()
    {
        JsonFileStore.Save(_paths.SettingsFile, Settings);
        Dirty = false;
    }

    public void Reload()
    {
        Settings = JsonFileStore.Load(_paths.SettingsFile, () => new AppSettings());
        Dirty = false;
        Changed?.Invoke();
    }
}

public sealed class AccountRepository
{
    private readonly AppPaths _paths;
    private readonly SettingsService _settings;
    private readonly IPasswordProtector _protector;
    public List<Account> Items { get; private set; }
    public bool Dirty { get; private set; }

    public AccountRepository(AppPaths paths, SettingsService settings, IPasswordProtector protector)
    {
        _paths = paths; _settings = settings; _protector = protector;
        Items = JsonFileStore.Load(paths.AccountsFile, () => new List<Account>());
    }

    public string? Validate(string nickname, Guid? editingId)
    {
        nickname = nickname.Trim();
        if (nickname.Length is < 3 or > 24) return "Nickname-ul trebuie sa aiba intre 3 si 24 de caractere.";
        if (Items.Any(a => a.Id != editingId && a.Nickname.Equals(nickname, StringComparison.OrdinalIgnoreCase)))
            return "Exista deja un cont cu acest nickname.";
        return null;
    }

    public Account Add(string nickname, string password, string notes, Guid? vpnProfileId = null)
    {
        var a = new Account { Nickname = nickname.Trim(), ProtectedPassword = _protector.Protect(password), Notes = notes, VpnProfileId = vpnProfileId };
        Items.Add(a);
        Persist();
        return a;
    }

    /// <summary>Parola goala la editare = pastreaza parola existenta.</summary>
    public void Update(Account account, string nickname, string? newPassword, string notes, Guid? vpnProfileId = null)
    {
        account.Nickname = nickname.Trim();
        account.Notes = notes;
        account.VpnProfileId = vpnProfileId;
        if (!string.IsNullOrEmpty(newPassword)) account.ProtectedPassword = _protector.Protect(newPassword);
        Persist();
    }

    public void Remove(Account account)
    {
        Items.Remove(account);
        Persist();
    }

    public string GetPassword(Account account) => _protector.Unprotect(account.ProtectedPassword);

    public void MarkUsed(Account account)
    {
        account.LastUsedAt = DateTime.UtcNow;
        _settings.Settings.LastUsedAccountId = account.Id;
        _settings.Touch();
        Persist();
    }

    public void Persist()
    {
        Dirty = true;
        if (_settings.Settings.AutoSave) Save();
    }

    public void Save()
    {
        JsonFileStore.Save(_paths.AccountsFile, Items);
        Dirty = false;
    }

    public void Reload()
    {
        Items = JsonFileStore.Load(_paths.AccountsFile, () => new List<Account>());
        Dirty = false;
    }
}

public sealed class ServerRepository
{
    public const string DefaultName = "B-Zone";
    public const string DefaultHost = "rpg.b-zone.ro";
    public const int DefaultPort = 7777;

    private readonly AppPaths _paths;
    private readonly SettingsService _settings;
    public List<ServerEntry> Items { get; private set; }
    public bool Dirty { get; private set; }

    public ServerRepository(AppPaths paths, SettingsService settings)
    {
        _paths = paths; _settings = settings;
        Items = JsonFileStore.Load(paths.ServersFile, () => new List<ServerEntry>());
        EnsureDefault();
    }

    /// <summary>B-Zone este mereu prezent implicit (se adauga daca lipseste, cand lista e goala sau nu il contine).</summary>
    private void EnsureDefault()
    {
        if (Items.Any(s => s.Host.Equals(DefaultHost, StringComparison.OrdinalIgnoreCase) && s.Port == DefaultPort)) return;
        var s = new ServerEntry { Name = DefaultName, Host = DefaultHost, Port = DefaultPort, Description = "Server implicit B-Zone" };
        Items.Insert(0, s);
        if (_settings.Settings.DefaultServerId == null)
        {
            _settings.Settings.DefaultServerId = s.Id;
            _settings.Touch();
        }
        Persist();
    }

    public string? Validate(string name, string host, int port)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Numele este obligatoriu.";
        if (string.IsNullOrWhiteSpace(host)) return "IP-ul / host-ul este obligatoriu.";
        if (port is < 1 or > 65535) return "Portul trebuie sa fie intre 1 si 65535.";
        return null;
    }

    public ServerEntry Add(string name, string host, int port, string description)
    {
        var s = new ServerEntry { Name = name.Trim(), Host = host.Trim(), Port = port, Description = description };
        Items.Add(s);
        Persist();
        return s;
    }

    public void Update(ServerEntry s, string name, string host, int port, string description)
    {
        s.Name = name.Trim(); s.Host = host.Trim(); s.Port = port; s.Description = description;
        s.Status = ServerStatus.Unknown;
        Persist();
    }

    public void Remove(ServerEntry s)
    {
        Items.Remove(s);
        if (_settings.Settings.DefaultServerId == s.Id)
        {
            _settings.Settings.DefaultServerId = Items.FirstOrDefault()?.Id;
            _settings.Touch();
        }
        Persist();
    }

    public ServerEntry? Default =>
        Items.FirstOrDefault(s => s.Id == _settings.Settings.DefaultServerId) ?? Items.FirstOrDefault();

    public void Persist()
    {
        Dirty = true;
        if (_settings.Settings.AutoSave) Save();
    }

    public void Save()
    {
        JsonFileStore.Save(_paths.ServersFile, Items);
        Dirty = false;
    }

    public void Reload()
    {
        Items = JsonFileStore.Load(_paths.ServersFile, () => new List<ServerEntry>());
        EnsureDefault();
        Dirty = false;
    }
}

/// <summary>Profiluri WireGuard (IP-uri dedicate PIA). Configul e pastrat protejat cu DPAPI pe disk.</summary>
public sealed class VpnProfileRepository
{
    private readonly AppPaths _paths;
    private readonly SettingsService _settings;
    private readonly IPasswordProtector _protector;
    public List<VpnProfile> Items { get; private set; }
    public bool Dirty { get; private set; }

    public VpnProfileRepository(AppPaths paths, SettingsService settings, IPasswordProtector protector)
    {
        _paths = paths; _settings = settings; _protector = protector;
        Items = JsonFileStore.Load(paths.VpnProfilesFile, () => new List<VpnProfile>());
        foreach (var p in Items)
        {
            if (string.IsNullOrEmpty(p.ProtectedConfig)) continue; // profil PIA: configul se genereaza la conectare
            try { p.ConfigText = _protector.Unprotect(p.ProtectedConfig); }
            catch (Exception) { p.ConfigText = ""; } // profil din alt cont Windows: configul nu se poate decripta
        }
    }

    public string? Validate(string name, string config, Guid? editingId)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Numele profilului VPN este obligatoriu.";
        if (Items.Any(p => p.Id != editingId && p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return "Exista deja un profil VPN cu acest nume.";
        if (!string.IsNullOrWhiteSpace(config) && !WireGuardConfigParser.TryParse(config, out _, out var error)) return error;
        return null;
    }

    /// <summary>Profil generat automat dintr-o regiune PIA (fara IP dedicat).</summary>
    public VpnProfile AddPia(PiaRegion region)
    {
        var name = "PIA - " + region.Display;
        var existing = Items.FirstOrDefault(p => p.PiaRegionId == region.Id);
        if (existing != null) return existing;
        var p = new VpnProfile
        {
            Name = name,
            PiaRegionId = region.Id,
            PiaRegionName = region.Name,
            PublicIp = "partajat PIA",
        };
        Items.Add(p);
        Persist();
        return p;
    }

    public VpnProfile Add(string name, string publicIp, string config)
    {
        var p = new VpnProfile { Name = name.Trim(), PublicIp = publicIp.Trim(), ConfigText = config.Trim() };
        p.ProtectedConfig = _protector.Protect(p.ConfigText);
        Items.Add(p);
        Persist();
        return p;
    }

    public void Update(VpnProfile profile, string name, string publicIp, string config)
    {
        profile.Name = name.Trim();
        profile.PublicIp = publicIp.Trim();
        profile.ConfigText = config.Trim();
        profile.ProtectedConfig = _protector.Protect(profile.ConfigText);
        Persist();
    }

    public void Remove(VpnProfile profile)
    {
        Items.Remove(profile);
        Persist();
    }

    public string GetConfig(VpnProfile profile) => profile.ConfigText;

    public void Persist()
    {
        Dirty = true;
        if (_settings.Settings.AutoSave) Save();
    }

    public void Save()
    {
        JsonFileStore.Save(_paths.VpnProfilesFile, Items);
        Dirty = false;
    }

    public void Reload()
    {
        Items = JsonFileStore.Load(_paths.VpnProfilesFile, () => new List<VpnProfile>());
        foreach (var p in Items)
        {
            if (string.IsNullOrEmpty(p.ProtectedConfig)) continue;
            try { p.ConfigText = _protector.Unprotect(p.ProtectedConfig); }
            catch (Exception) { p.ConfigText = ""; }
        }
        Dirty = false;
    }
}
