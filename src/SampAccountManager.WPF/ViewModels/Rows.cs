using System.Collections.ObjectModel;
using System.Windows.Input;
using SampAccountManager.Core;
using SampAccountManager.Models;
using SampAccountManager.Services;
using SampAccountManager.WPF.Infrastructure;

namespace SampAccountManager.WPF.ViewModels;

public static class StateText
{
    public static string Of(SessionState s) => s switch
    {
        SessionState.WaitingForSpawn => "Waiting for Spawn",
        SessionState.SpawnConfirmed => "Spawn Confirmed",
        _ => s.ToString(),
    };
}

public sealed class AccountRow : ObservableObject
{
    private readonly AppServices? _services;
    public Account Account { get; }
    private SessionState _state = SessionState.Offline;

    public AccountRow(Account a, AppServices? services = null) { Account = a; _services = services; 
        StatsCommand = new RelayCommand(ShowStats, () => _services != null);
        BuyLevelCommand = new RelayCommand(ShowBuyLevel, () => _services != null);
    }

    public string Nickname => Account.Nickname;
    public string Notes => Account.Notes;
    public ICommand StatsCommand { get; }
    public ICommand BuyLevelCommand { get; }
    public string VpnText
    {
        get
        {
            if (Account.VpnProfileId is not { } id) return "Fara VPN (iesire directa)";
            var p = _services?.VpnProfiles.Items.FirstOrDefault(x => x.Id == id);
            return p == null ? "VPN necunoscut" : $"VPN: {p.Name} ({p.PublicIp})";
        }
    }
    public string LastUsedText => Account.LastUsedAt is { } d ? "Ultima utilizare: " + d.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "Neutilizat inca";
    public SessionState State { get => _state; private set { if (Set(ref _state, value)) OnPropertyChanged(nameof(StateLabel)); } }
    public string StateLabel => StateText.Of(_state);

    public void Refresh(SessionState? state = null)
    {
        if (state != null) State = state.Value;
        OnPropertyChanged(nameof(Nickname));
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(VpnText));
        OnPropertyChanged(nameof(LastUsedText));
    }

    private void ShowStats()
    {
        if (_services == null) return;
        SessionController? controller = null;
        foreach (var sc in _services.Sessions.Sessions)
            if (sc.AccountId == Account.Id) { controller = sc; break; }
        if (controller == null) return;
        controller.SendChat("/stats");
    }

    private void ShowBuyLevel()
    {
        if (_services == null) return;
        SessionController? controller = null;
        foreach (var sc in _services.Sessions.Sessions)
            if (sc.AccountId == Account.Id) { controller = sc; break; }
        if (controller == null) return;
        controller.SendChat("/buylevel");
    }
}

public sealed class ServerRow : ObservableObject
{
    public ServerEntry Server { get; }
    public ServerRow(ServerEntry s) => Server = s;
    public string Name => Server.Name;
    public string Address => $"{Server.Host}:{Server.Port}";
    public string Description => Server.Description;
    public ServerStatus Status => Server.Status;
    public string StatusText => Server.Status switch
    {
        ServerStatus.Online => $"Online · {Server.Players}/{Server.MaxPlayers} jucatori",
        ServerStatus.Offline => "Offline / nu raspunde",
        _ => "Necunoscut",
    };
    public string? HostName => Server.ReportedHostName;
    public bool IsDefault { get; set; }
    public string DefaultText => IsDefault ? "implicit" : "";

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name)); OnPropertyChanged(nameof(Address)); OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(Status)); OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(HostName));
        OnPropertyChanged(nameof(DefaultText));
    }
}

public sealed class SessionRow : ObservableObject
{
    private readonly AppServices _s;
    public SessionController Controller { get; }
    public ObservableCollection<string> Log { get; } = new();

    public SessionRow(AppServices s, SessionController c)
    {
        _s = s; Controller = c;
        lock (c.LogLines) foreach (var l in c.LogLines) Log.Add(l);
        ConnectCommand = new RelayCommand(Connect, () => CanConnect);
        DisconnectCommand = new RelayCommand(() => _ = Controller.StopAsync(), () => CanDisconnect);
        ReconnectCommand = new RelayCommand(Reconnect, () => Controller.Machine.State != SessionState.Disconnecting);
        SendChatCommand = new RelayCommand(SendChat, () => Controller.Machine.IsActive);
        RefreshGoldCommand = new RelayCommand(() => Controller.RequestGold(), () => Controller.Machine.IsActive);
        StatsCommand = new RelayCommand(() => Controller.SendChat("/stats"), () => Controller.Machine.IsActive);
        BuyLevelCommand = new RelayCommand(() => Controller.SendChat("/buylevel"), () => Controller.Machine.IsActive);
    }

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand ReconnectCommand { get; }
    public ICommand SendChatCommand { get; }
    public ICommand RefreshGoldCommand { get; }
    public ICommand StatsCommand { get; }
    public ICommand BuyLevelCommand { get; }

    private string _chatText = "";
    public string ChatText { get => _chatText; set => Set(ref _chatText, value); }

    private void SendChat()
    {
        var text = _chatText.Trim();
        if (text.Length == 0) return;
        Controller.SendChat(text);
        ChatText = "";
    }

    public string Nickname => Controller.Nickname;
    public string ServerText => $"{Controller.Server.Name} ({Controller.Server.Host}:{Controller.Server.Port})";
    public string VpnText
    {
        get
        {
            var p = Controller.VpnProfile;
            if (p == null) return "Fara VPN (iesire directa)";
            var local = WireGuardConfigParser.TryParse(p.ConfigText, out var cfg, out _) ? cfg.LocalIp : "?";
            return $"VPN: {p.Name} · IP public {p.PublicIp} · IP local {local}";
        }
    }
    public SessionState State => Controller.Machine.State;
    public string StateLabel => StateText.Of(State);
    public string PlayerIdText => Controller.Machine.PlayerId is { } id
        ? $"ID: {id}" : "ID: -";
    public string PlayerIdValue => Controller.Machine.PlayerId is { } id ? id.ToString() : "-";
    public string GoldText => Controller.Gold is { } g ? $"Gold: {g:N0}" : "Gold: -";
    public string LevelText => Controller.Level is { } l ? $"Nivel {l}" : "Nivel -";
    public string RespectText => Controller.RespectCurrent is { } c && Controller.RespectMax is { } m
        ? $"Respect {c}/{m}" : "Respect -/-";
    public double RespectProgress => Controller.RespectMax is { } m && m > 0 && Controller.RespectCurrent is { } c
        ? Math.Clamp((double)c / m, 0, 1) : 0;
    public string CashText => Controller.Cash is { } c ? $"{c:N0} $" : "-";
    public string BankText => Controller.Bank is { } b ? $"{b:N0} $" : "-";
    public string StatsLine => $"{LevelText}   ·   {RespectText}   ·   Gold {GoldText}   ·   Cash {CashText}";
    public string ServerAckText => Controller.LastStatsResponseUtc is { } a
        ? "Comenzi OK · raspuns /stats la " + a.ToLocalTime().ToString("HH:mm")
        : (Controller.LastServerAckUtc is { } ack
            ? "Comenzi FARA raspuns real (doar chat alti jucatori) de la " + ack.ToLocalTime().ToString("HH:mm")
            : "Fara confirmare /stats");
    public string LastSignalText => Controller.LastServerSignalUtc is { } s
        ? $"Ultimul semnal server: {(int)(DateTime.UtcNow - s).TotalSeconds} s in urma"
        : "Ultimul semnal server: -";
    public bool CanSendChat => Controller.Machine.IsActive;
    public bool CanConnect => !Controller.Machine.IsActive;
    public bool CanDisconnect => Controller.Machine.IsActive && State != SessionState.Disconnecting;

    public string ConnectedFor
    {
        get
        {
            var at = Controller.Machine.ConnectedAtUtc;
            if (at == null || !Controller.Machine.IsActive) return "-";
            var t = DateTime.UtcNow - at.Value;
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        }
    }

    public string PositionText
    {
        get
        {
            var m = Controller.Machine;
            return m.X == null ? "Pozitie necunoscuta (serverul nu a trimis-o inca)"
                : $"X {m.X:0.##}   Y {m.Y:0.##}   Z {m.Z:0.##}   (sursa: {m.PositionSource}, raportat de server)";
        }
    }

    public string WorldText => "Lume virtuala: indisponibila (serverul nu o trimite clientului)";
    public string ServerNameText => Controller.Machine.ServerHostName is { Length: > 0 } n ? "Server: " + n : "";
    public string Note
    {
        get
        {
            var m = Controller.Machine;
            if (m.LastError != null) return "Eroare: " + m.LastError;
            if (m.LastWarning != null) return "Atentie: " + m.LastWarning;
            return Controller.ReconnectInfo ?? "";
        }
    }

    public void Refresh()
    {
        foreach (var n in new[] { nameof(ServerText), nameof(VpnText), nameof(State), nameof(StateLabel), nameof(CanConnect), nameof(CanDisconnect),
                     nameof(ConnectedFor), nameof(PositionText), nameof(ServerNameText), nameof(Note),
                     nameof(PlayerIdText), nameof(PlayerIdValue), nameof(GoldText), nameof(LevelText), nameof(RespectText),
                     nameof(RespectProgress), nameof(StatsLine), nameof(CashText), nameof(BankText),
                     nameof(ServerAckText), nameof(LastSignalText), nameof(CanSendChat) })
            OnPropertyChanged(n);
        ((RelayCommand)ConnectCommand).Raise();
        ((RelayCommand)DisconnectCommand).Raise();
        ((RelayCommand)ReconnectCommand).Raise();
        ((RelayCommand)SendChatCommand).Raise();
        ((RelayCommand)RefreshGoldCommand).Raise();
        ((RelayCommand)StatsCommand).Raise();
        ((RelayCommand)BuyLevelCommand).Raise();
    }

    public void Tick()
    {
        Controller.Tick();
        OnPropertyChanged(nameof(ConnectedFor));
    }

    public void AddLog(string line)
    {
        Log.Add(line);
        while (Log.Count > 1000) Log.RemoveAt(0);
    }

    private Account? FindAccount() => _s.Accounts.Items.FirstOrDefault(a => a.Id == Controller.AccountId);

    private void Connect() => RunSafe(ConnectCore);
    private async Task ConnectCore()
    {
        var a = FindAccount();
        if (a == null) return;
        var err = await _s.Sessions.ConnectAsync(a, Controller.Server);
        if (err != null) System.Windows.MessageBox.Show(err, "Conectare", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }

    private void Reconnect() => RunSafe(ReconnectCore);
    private async Task ReconnectCore()
    {
        var a = FindAccount();
        if (a == null) return;
        var err = await _s.Sessions.ReconnectAsync(a, Controller.Server);
        if (err != null) System.Windows.MessageBox.Show(err, "Reconectare", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }
}
