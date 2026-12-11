using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SampAccountManager.Models;
using SampAccountManager.Services;
using SampAccountManager.WPF.Infrastructure;
using SampAccountManager.WPF.Views;

namespace SampAccountManager.WPF.ViewModels;

// ------------------------------------------------------------------ Accounts
public sealed class AccountsViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly AppServices _s;
    private string _search = "";
    private AccountRow? _selected;

    public ObservableCollection<AccountRow> Rows { get; } = new();
    public ICollectionView View { get; }

    public AccountsViewModel(ShellViewModel shell, AppServices s)
    {
        _shell = shell; _s = s;
        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is AccountRow r && (_search.Length == 0 || r.Nickname.Contains(_search, StringComparison.OrdinalIgnoreCase));
        AddCommand = new RelayCommand(Add);
        EditCommand = new RelayCommand(Edit, () => Selected != null);
        DeleteCommand = new RelayCommand(() => Delete(Selected), () => Selected != null);
        DeleteRowCommand = new RelayCommand(p => Delete(p as AccountRow));
        ConnectCommand = new RelayCommand(Connect, () => Selected != null);
        DisconnectCommand = new RelayCommand(() => { if (Selected != null) _ = _s.Sessions.DisconnectAsync(Selected.Account.Id); }, () => Selected != null);
        ReconnectCommand = new RelayCommand(Reconnect, () => Selected != null);
        StatsCommand = new RelayCommand(ShowStats, () => Selected != null);
        BuyLevelCommand = new RelayCommand(ShowBuyLevel, () => Selected != null);
        Reload();
    }

    public ICommand AddCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DeleteRowCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand ReconnectCommand { get; }
    public ICommand StatsCommand { get; }
    public ICommand BuyLevelCommand { get; }

    public string Search { get => _search; set { if (Set(ref _search, value)) View.Refresh(); } }

    public AccountRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            foreach (var c in new[] { EditCommand, DeleteCommand, ConnectCommand, DisconnectCommand, ReconnectCommand })
                ((RelayCommand)c).Raise();
            if (value != null && _s.Settings.Settings.LastSelectedAccountId != value.Account.Id)
            {
                _s.Settings.Settings.LastSelectedAccountId = value.Account.Id;
                _s.Settings.Touch();
            }
            _shell.Dashboard.Refresh();
        }
    }

    public void Reload()
    {
        Rows.Clear();
        foreach (var a in _s.Accounts.Items.OrderBy(a => a.Nickname, StringComparer.OrdinalIgnoreCase)) Rows.Add(new AccountRow(a, _s));
        var last = _s.Settings.Settings.LastSelectedAccountId;
        Selected = Rows.FirstOrDefault(r => r.Account.Id == last) ?? Rows.FirstOrDefault();
    }

    public void RefreshState(SessionController c)
    {
        var row = Rows.FirstOrDefault(r => r.Account.Id == c.AccountId);
        row?.Refresh(c.Machine.State);
    }

    private void Add()
    {
        var dlg = new AccountDialog(null, (nick, pass, id) =>
            _s.Accounts.Validate(nick, id) ?? (pass.Length == 0 ? "Parola este obligatorie la adaugare." : null),
            _s.VpnProfiles.Items);
        if (dlg.ShowDialog() != true) return;
        var acc = _s.Accounts.Add(dlg.Nickname, dlg.Password, dlg.Notes, dlg.VpnProfileId);
        _s.Finance.EnsureAccounts(_s.Accounts.Items);
        var row = new AccountRow(acc, _s);
        Rows.Add(row);
        Selected = row;
        _s.AddActivity($"Cont adaugat: {acc.Nickname}");
        _shell.Dashboard.Refresh();
    }

    private void Edit()
    {
        if (Selected == null) return;
        var acc = Selected.Account;
        var dlg = new AccountDialog(acc, (nick, _, id) => _s.Accounts.Validate(nick, id), _s.VpnProfiles.Items);
        if (dlg.ShowDialog() != true) return;
        _s.Accounts.Update(acc, dlg.Nickname, dlg.Password, dlg.Notes, dlg.VpnProfileId);
        _s.Finance.EnsureAccounts(_s.Accounts.Items);
        Selected.Refresh();
        View.Refresh();
        _s.AddActivity($"Cont modificat: {acc.Nickname}");
    }

    private void Delete(AccountRow? row)
    {
        if (row == null) return;
        var acc = row.Account;
        if (_s.Sessions.Sessions.Any(x => x.AccountId == acc.Id && x.Machine.IsActive))
        {
            MessageBox.Show("Contul are o sesiune activa. Deconecteaza-l intai.", "Stergere cont", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show($"Stergi contul {acc.Nickname}?", "Stergere cont", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _s.Accounts.Remove(acc);
        Rows.Remove(row);
        _s.AddActivity($"Cont sters: {acc.Nickname}");
        _shell.Dashboard.Refresh();
    }

    private void Connect() => RunSafe(ConnectCore);
    private async Task ConnectCore()
    {
        if (Selected == null) return;
        var server = _shell.EffectiveServer;
        if (server == null) { MessageBox.Show("Nu exista niciun server configurat.", "Conectare"); return; }
        var err = await _s.Sessions.ConnectAsync(Selected.Account, server);
        if (err != null) MessageBox.Show(err, "Conectare", MessageBoxButton.OK, MessageBoxImage.Warning);
        else
        {
            Selected.Refresh();
            _s.AddActivity($"CONNECT {Selected.Nickname} -> {server.Name}");
            _shell.Dashboard.Refresh();
        }
    }

    private void Reconnect() => RunSafe(ReconnectCore);

    private void ShowStats()
    {
        if (Selected == null) return;
        // Găsește controllerul sesiunii pentru contul selectat din lista sesiunilor active
        SessionController? controller = null;
        foreach (var sc in _s.Sessions.Sessions)
            if (sc.AccountId == Selected.Account.Id) { controller = sc; break; }
        if (controller == null) return;
        controller.SendChat("/stats");
    }

    private void ShowBuyLevel()
    {
        if (Selected == null) return;
        SessionController? controller = null;
        foreach (var sc in _s.Sessions.Sessions)
            if (sc.AccountId == Selected.Account.Id) { controller = sc; break; }
        if (controller == null) return;
        controller.SendChat("/buylevel");
    }
    private async Task ReconnectCore()
    {
        if (Selected == null) return;
        var server = _shell.EffectiveServer;
        if (server == null) return;
        var err = await _s.Sessions.ReconnectAsync(Selected.Account, server);
        if (err != null) MessageBox.Show(err, "Reconectare", MessageBoxButton.OK, MessageBoxImage.Warning);
        else _s.AddActivity($"RECONNECT {Selected.Nickname} -> {server.Name}");
    }
}

// ------------------------------------------------------------------ Servers
public sealed class ServersViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly AppServices _s;
    private ServerRow? _selected;

    public ObservableCollection<ServerRow> Rows { get; } = new();

    public ServersViewModel(ShellViewModel shell, AppServices s)
    {
        _shell = shell; _s = s;
        AddCommand = new RelayCommand(Add);
        EditCommand = new RelayCommand(Edit, () => Selected != null);
        DeleteCommand = new RelayCommand(Delete, () => Selected != null && Rows.Count > 1);
        DefaultCommand = new RelayCommand(SetDefault, () => Selected != null);
        RefreshCommand = new RelayCommand(() => _ = RefreshAllAsync());
        Reload();
    }

    public ICommand AddCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DefaultCommand { get; }
    public ICommand RefreshCommand { get; }

    public ServerRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            foreach (var c in new[] { EditCommand, DeleteCommand, DefaultCommand }) ((RelayCommand)c).Raise();
            _shell.Dashboard.Refresh();
        }
    }

    public void Reload()
    {
        Rows.Clear();
        foreach (var sv in _s.Servers.Items) Rows.Add(new ServerRow(sv));
        MarkDefault();
        Selected = Rows.FirstOrDefault(r => r.Server.Id == _s.Servers.Default?.Id) ?? Rows.FirstOrDefault();
    }

    private void MarkDefault()
    {
        var id = _s.Servers.Default?.Id;
        foreach (var r in Rows) { r.IsDefault = r.Server.Id == id; r.Refresh(); }
    }

    private void Add()
    {
        var dlg = new ServerDialog(null, (n, h, p) => _s.Servers.Validate(n, h, p));
        if (dlg.ShowDialog() != true) return;
        var sv = _s.Servers.Add(dlg.ServerName, dlg.Host, dlg.Port, dlg.Description);
        var row = new ServerRow(sv);
        Rows.Add(row);
        Selected = row;
        _s.AddActivity($"Server adaugat: {sv.Name}");
        _ = RefreshOneAsync(row);
    }

    private void Edit()
    {
        if (Selected == null) return;
        var dlg = new ServerDialog(Selected.Server, (n, h, p) => _s.Servers.Validate(n, h, p));
        if (dlg.ShowDialog() != true) return;
        _s.Servers.Update(Selected.Server, dlg.ServerName, dlg.Host, dlg.Port, dlg.Description);
        Selected.Refresh();
        _s.AddActivity($"Server modificat: {Selected.Name}");
        _ = RefreshOneAsync(Selected);
    }

    private void Delete()
    {
        if (Selected == null || Rows.Count <= 1) return;
        if (_s.Sessions.Sessions.Any(x => x.Machine.IsActive && x.Server.Id == Selected.Server.Id))
        {
            MessageBox.Show("Exista sesiuni active pe acest server.", "Stergere server", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show($"Stergi serverul {Selected.Name}?", "Stergere server", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var row = Selected;
        _s.Servers.Remove(row.Server);
        Rows.Remove(row);
        Selected = Rows.FirstOrDefault();
        MarkDefault();
        _s.AddActivity($"Server sters: {row.Name}");
    }

    private void SetDefault()
    {
        if (Selected == null) return;
        _s.Settings.Settings.DefaultServerId = Selected.Server.Id;
        _s.Settings.Touch();
        MarkDefault();
        _shell.Settings.Reload();
        _s.AddActivity($"Server implicit: {Selected.Name}");
    }

    public async Task RefreshOneAsync(ServerRow row)
    {
        await ServerQueryService.RefreshAsync(row.Server);
        _s.Servers.Persist(); // I/O pe thread-ul de fundal, nu pe dispatcher
        UiThread.Post(() => { row.Refresh(); _shell.Dashboard.Refresh(); });
    }

    public async Task RefreshAllAsync()
    {
        await Task.WhenAll(Rows.ToList().Select(RefreshOneAsync));
    }
}

// ------------------------------------------------------------------ Sessions
public sealed class SessionsViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly AppServices _s;
    private SessionRow? _selected;
    private readonly DispatcherTimer _timer;
    private bool _bulkRunning;
    private string _bulkStatus = "";

    public ObservableCollection<SessionRow> Rows { get; } = new();

    public SessionsViewModel(ShellViewModel shell, AppServices s)
    {
        _shell = shell;
        _s = s;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { foreach (var r in Rows) r.Tick(); };
        _timer.Start();
        DisconnectAllCommand = new RelayCommand(() => RunSafe(() => _s.Sessions.DisconnectAllAsync()));
        ConnectAllCommand = new RelayCommand(() => RunSafe(() => BulkAsync(false)), () => !_bulkRunning);
        ReconnectAllCommand = new RelayCommand(() => RunSafe(() => BulkAsync(true)), () => !_bulkRunning);
    }

    public ICommand DisconnectAllCommand { get; }
    public ICommand ConnectAllCommand { get; }
    public ICommand ReconnectAllCommand { get; }
    public string BulkStatus { get => _bulkStatus; private set => Set(ref _bulkStatus, value); }

    /// <summary>Conectare/reconectare in serie, cu pauza intre conturi, ca sa nu se
    /// ridice toate tunelurile si procesele headless in acelasi timp.</summary>
    private async Task BulkAsync(bool reconnect)
    {
        if (_bulkRunning) return;
        var server = _shell.EffectiveServer;
        if (server == null)
        {
            MessageBox.Show("Nu exista niciun server configurat.", "Conectare in masa", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var accounts = _s.Accounts.Items.OrderBy(a => a.Nickname, StringComparer.OrdinalIgnoreCase).ToList();
        if (accounts.Count == 0) return;

        _bulkRunning = true;
        ((RelayCommand)ConnectAllCommand).Raise();
        ((RelayCommand)ReconnectAllCommand).Raise();
        var label = reconnect ? "RECONNECT ALL" : "CONNECT ALL";
        try
        {
            for (var i = 0; i < accounts.Count; i++)
            {
                var a = accounts[i];
                BulkStatus = $"{label}: {i + 1}/{accounts.Count} - {a.Nickname}";
                string? err;
                try
                {
                    var active = _s.Sessions.Sessions.Any(x => x.AccountId == a.Id && x.Machine.IsActive);
                    if (!reconnect && active)
                    {
                        _s.AddActivity($"{label}: {a.Nickname} deja activ");
                        err = null;
                    }
                    else
                    {
                        err = reconnect
                            ? await _s.Sessions.ReconnectAsync(a, server)
                            : await _s.Sessions.ConnectAsync(a, server);
                        _s.AddActivity(err == null
                            ? $"{label}: {a.Nickname} -> {server.Name}"
                            : $"{label}: {a.Nickname} EROARE: {err}");
                    }
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    _s.AddActivity($"{label}: {a.Nickname} EROARE: {ex.Message}");
                }
                if (i + 1 < accounts.Count) await Task.Delay(TimeSpan.FromSeconds(5));
            }
            BulkStatus = $"{label}: terminat ({accounts.Count} conturi)";
        }
        finally
        {
            _bulkRunning = false;
            ((RelayCommand)ConnectAllCommand).Raise();
            ((RelayCommand)ReconnectAllCommand).Raise();
        }
    }

    public SessionRow? Selected { get => _selected; set => Set(ref _selected, value); }

    private SessionRow RowFor(SessionController c)
    {
        var row = Rows.FirstOrDefault(r => ReferenceEquals(r.Controller, c));
        if (row == null)
        {
            row = new SessionRow(_s, c);
            Rows.Add(row);
            Selected ??= row;
        }
        return row;
    }

    public void OnChanged(SessionController c) => RowFor(c).Refresh();
    public void OnLog(SessionController c, string line) => RowFor(c).AddLog(line);
}

// ------------------------------------------------------------------ Logs
public sealed class LogsViewModel : ObservableObject
{
    private readonly AppServices _s;
    private string _filter = "";

    public ObservableCollection<string> Lines { get; } = new();
    public ICollectionView View { get; }

    public LogsViewModel(AppServices s)
    {
        _s = s;
        View = CollectionViewSource.GetDefaultView(Lines);
        View.Filter = o => o is string l && (_filter.Length == 0 || l.Contains(_filter, StringComparison.OrdinalIgnoreCase));
        ClearCommand = new RelayCommand(() => Lines.Clear());
        OpenFolderCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _s.Settings.LogFolder + "\"") { UseShellExecute = true }); }
            catch { }
        });
    }

    public ICommand ClearCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) View.Refresh(); } }

    public void Add(string nick, string line)
    {
        Lines.Add($"{nick,-14} {line}");
        while (Lines.Count > 5000) Lines.RemoveAt(0);
    }
}

// ------------------------------------------------------------------ Dashboard
public sealed class DashboardViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly AppServices _s;

    public DashboardViewModel(ShellViewModel shell, AppServices s) { _shell = shell; _s = s; }

    public ObservableCollection<string> Activity => _s.Activity;
    public int TotalAccounts => _s.Accounts.Items.Count;
    public int ConfirmedSessions => _s.Sessions.ConfirmedOnlineCount;
    public string SelectedAccount => _shell.Accounts.Selected?.Nickname ?? "-";
    public string LastUsedAccount
    {
        get
        {
            var id = _s.Settings.Settings.LastUsedAccountId;
            return _s.Accounts.Items.FirstOrDefault(a => a.Id == id)?.Nickname ?? "-";
        }
    }
    public string SelectedServer => _shell.EffectiveServer is { } sv ? $"{sv.Name} ({sv.Host}:{sv.Port})" : "-";
    public string ConnectionSummary
    {
        get
        {
            var all = _s.Sessions.Sessions;
            if (all.Count == 0) return "Nicio sesiune pornita";
            var groups = all.GroupBy(x => x.Machine.State).Select(g => $"{g.Count()} {StateText.Of(g.Key)}");
            return string.Join("  ·  ", groups);
        }
    }

    public void Refresh()
    {
        if (!_shell.Ready) return;
        foreach (var n in new[] { nameof(TotalAccounts), nameof(ConfirmedSessions), nameof(SelectedAccount), nameof(LastUsedAccount),
                     nameof(SelectedServer), nameof(ConnectionSummary) })
            OnPropertyChanged(n);
    }
}

// ------------------------------------------------------------------ Settings
public sealed class SettingsViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly AppServices _s;
    private string _status = "";
    private UpdateInfo? _availableUpdate;
    private string _updateStatus = "Verificare la pornire...";
    private bool _updateBusy;
    private DispatcherTimer? _updateTimer;

    public SettingsViewModel(ShellViewModel shell, AppServices s)
    {
        _shell = shell; _s = s;
        BrowseLogsCommand = new RelayCommand(BrowseLogs);
        BackupCommand = new RelayCommand(Backup);
        RestoreCommand = new RelayCommand(Restore);
        SaveNowCommand = new RelayCommand(SaveNow);
        ResetLogFolderCommand = new RelayCommand(() => { _s.Settings.Settings.LogFolder = null; _s.Settings.Touch(); OnPropertyChanged(nameof(LogFolder)); });
        SavePiaCommand = new RelayCommand(SavePia);
        TestPiaCommand = new RelayCommand(() => _ = TestPiaAsync());
        RefreshPiaCommand = new RelayCommand(() => _ = RefreshPiaAsync());
        AddReconnectSecondCommand = new RelayCommand(() => ReconnectInterval = ReconnectInterval + 1);
        SubReconnectSecondCommand = new RelayCommand(() => ReconnectInterval = ReconnectInterval - 1);
        CheckUpdateCommand = new RelayCommand(() => _ = CheckUpdateAsync(false), () => !_updateBusy);
        InstallUpdateCommand = new RelayCommand(() => _ = InstallUpdateAsync(), () => _availableUpdate != null && !_updateBusy);
        StartUpdateChecks();
    }

    public ICommand BrowseLogsCommand { get; }
    public ICommand BackupCommand { get; }
    public ICommand RestoreCommand { get; }
    public ICommand SaveNowCommand { get; }
    public ICommand ResetLogFolderCommand { get; }
    public ICommand SavePiaCommand { get; }
    public ICommand TestPiaCommand { get; }
    public ICommand RefreshPiaCommand { get; }
    public ICommand AddReconnectSecondCommand { get; }
    public ICommand SubReconnectSecondCommand { get; }
    public ICommand CheckUpdateCommand { get; }
    public ICommand InstallUpdateCommand { get; }

    private AppSettings M => _s.Settings.Settings;

    // --------------------------------------------------------------- update
    public string CurrentVersion => _s.Updates.CurrentVersionText;
    public string UpdateStatus { get => _updateStatus; set => Set(ref _updateStatus, value); }
    public bool UpdateInstalled => _s.Updates.IsInstalled;
    public bool UpdateAvailable => _availableUpdate != null;
    public string AvailableVersionText => _availableUpdate == null ? "-" : _availableUpdate.Tag;
    public string AvailableNotes => _availableUpdate?.Notes ?? "";
    public string LastUpdateCheckText => M.LastUpdateCheckUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "niciodata";

    public Array UpdateModes => Enum.GetValues<UpdateMode>();

    public UpdateMode UpdateMode
    {
        get => M.UpdateMode;
        set { if (M.UpdateMode == value) return; M.UpdateMode = value; _s.Settings.Touch(); OnPropertyChanged(); }
    }

    private void RaiseUpdateCommands()
    {
        ((RelayCommand)CheckUpdateCommand).Raise();
        ((RelayCommand)InstallUpdateCommand).Raise();
    }

    private void StartUpdateChecks()
    {
        if (!_s.Updates.IsInstalled)
        {
            UpdateStatus = "Build portabil: update-ul automat e disponibil doar in instalare.";
            return;
        }
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += (_, _) => _ = CheckUpdateAsync(true);
        _updateTimer.Start();
        // Prima verificare la 10 s dupa pornire, ca sa nu intarzie interfata.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            UiThread.Post(() => _ = CheckUpdateAsync(true));
        });
    }

    private async Task CheckUpdateAsync(bool quiet)
    {
        if (_updateBusy) return;
        if (!_s.Updates.IsInstalled)
        {
            if (!quiet) UpdateStatus = "Update-ul automat e disponibil doar in instalare (ruleaza setup-ul).";
            return;
        }
        _updateBusy = true;
        var autoInstall = false;
        RaiseUpdateCommands();
        if (!quiet) UpdateStatus = "Verificare GitHub Releases...";
        try
        {
            var info = await _s.Updates.CheckAsync();
            if (info == null)
            {
                if (!quiet) UpdateStatus = "Nu am putut citi release-ul de pe GitHub.";
                return;
            }
            if (!UpdateService.IsNewer(info.Version, ParseCurrent()))
            {
                _availableUpdate = null;
                if (!quiet) UpdateStatus = "Aplicatia e la zi (" + CurrentVersion + ").";
                return;
            }
            _availableUpdate = info;
            UpdateStatus = "Update disponibil: " + info.Tag;
            _s.AddActivity("Update disponibil: " + info.Tag);
            // Nu intrerupem sesiuni active pentru un update automat; utilizatorul
            // va instala dupa ce deconecteaza conturile.
            autoInstall = M.UpdateMode == UpdateMode.AutoInstall &&
                          !_s.Sessions.Sessions.Any(x => x.Machine.IsActive);
        }
        catch (Exception ex)
        {
            var msg = ex.Message;
            if (msg.Contains("403") || msg.Contains("Forbidden") || msg.Contains("limitat"))
                msg = "GitHub a limitat temporar cererile. Incearca din nou in cateva minute.";
            if (!quiet) UpdateStatus = "Eroare la verificare: " + msg;
        }
        finally
        {
            _updateBusy = false;
            RaiseUpdateCommands();
            OnPropertyChanged(nameof(UpdateAvailable));
            OnPropertyChanged(nameof(AvailableVersionText));
            OnPropertyChanged(nameof(AvailableNotes));
            OnPropertyChanged(nameof(LastUpdateCheckText));
            if (autoInstall) _ = InstallUpdateAsync();
        }
    }

    private Version ParseCurrent()
    {
        UpdateService.TryParseVersion(CurrentVersion, out var v);
        return v;
    }

    private async Task InstallUpdateAsync()
    {
        if (_availableUpdate == null || _updateBusy) return;
        _updateBusy = true;
        RaiseUpdateCommands();
        try
        {
            UpdateStatus = "Descarcare update...";
            var err = await _s.Updates.DownloadAndStageAsync(_availableUpdate,
                p => UiThread.Post(() => UpdateStatus = p));
            if (err != null) { UpdateStatus = err; return; }

            _s.Updates.Apply(_availableUpdate);
            UpdateStatus = "Update instalat. Se reporneste aplicatia...";
            _s.Updates.RestartApplication();
            UiThread.Post(() => Application.Current?.Shutdown());
        }
        catch (Exception ex) { UpdateStatus = "Eroare la instalare: " + ex.Message; }
        finally { _updateBusy = false; RaiseUpdateCommands(); }
    }

    public bool AutoStart
    {
        get => M.AutoStartWithWindows;
        set
        {
            if (M.AutoStartWithWindows == value) return;
            try
            {
                StartupRegistration.Set(value, Environment.ProcessPath ?? "");
                M.AutoStartWithWindows = value;
                _s.Settings.Touch();
            }
            catch (Exception ex) { Status = "Nu am putut modifica pornirea automata: " + ex.Message; }
            OnPropertyChanged();
        }
    }

    public bool AutoSave
    {
        get => M.AutoSave;
        set { if (M.AutoSave == value) return; M.AutoSave = value; _s.Settings.Touch(); if (value) SaveNow(); OnPropertyChanged(); OnPropertyChanged(nameof(ManualSaveVisible)); }
    }

    public bool ManualSaveVisible => !M.AutoSave;
    public string LogFolder => _s.Settings.LogFolder;

    public ObservableCollection<ServerRow> ServerChoices => _shell.Servers.Rows;
    public ServerRow? DefaultServer
    {
        get => _shell.Servers.Rows.FirstOrDefault(r => r.Server.Id == _s.Servers.Default?.Id);
        set
        {
            if (value == null) return;
            M.DefaultServerId = value.Server.Id;
            _s.Settings.Touch();
            foreach (var r in _shell.Servers.Rows) { r.IsDefault = r.Server.Id == value.Server.Id; r.Refresh(); }
            OnPropertyChanged();
            _shell.Dashboard.Refresh();
        }
    }

    public bool ReconnectEnabled { get => M.ReconnectEnabled; set { M.ReconnectEnabled = value; _s.Settings.Touch(); OnPropertyChanged(); } }
    public int ReconnectInterval
    {
        get => M.ReconnectIntervalSeconds;
        set { M.ReconnectIntervalSeconds = Math.Clamp(value, 1, 3600); _s.Settings.Touch(); OnPropertyChanged(); }
    }
    public int MaxReconnectAttempts
    {
        get => M.MaxReconnectAttempts;
        set { M.MaxReconnectAttempts = Math.Clamp(value, 0, 20); _s.Settings.Touch(); OnPropertyChanged(); }
    }

    public bool SignalWatchEnabled
    {
        get => M.SignalWatchEnabled;
        set { if (M.SignalWatchEnabled == value) return; M.SignalWatchEnabled = value; _s.Settings.Touch(); OnPropertyChanged(); }
    }
    public int SignalTimeoutSeconds
    {
        get => M.SignalTimeoutSeconds;
        set { M.SignalTimeoutSeconds = Math.Clamp(value, 1, 300); _s.Settings.Touch(); OnPropertyChanged(); }
    }
    public int CommandHealthIntervalMinutes
    {
        get => M.CommandHealthIntervalMinutes;
        set { M.CommandHealthIntervalMinutes = value < 0 ? 0 : Math.Clamp(value, 0, 30); _s.Settings.Touch(); OnPropertyChanged(); }
    }
    public bool RetryWhenServerFull
    {
        get => M.RetryWhenServerFull;
        set { if (M.RetryWhenServerFull == value) return; M.RetryWhenServerFull = value; _s.Settings.Touch(); OnPropertyChanged(); }
    }


    public string Status { get => _status; set => Set(ref _status, value); }

    // --------------------------------------------------------------- PIA standard
    public string PiaUsername
    {
        get => M.PiaUsername;
        set { if (M.PiaUsername == value) return; M.PiaUsername = value; _s.Settings.Touch(); OnPropertyChanged(); }
    }
    private string _piaPassword = "";
    public string PiaPassword { get => _piaPassword; set => Set(ref _piaPassword, value); }
    public string PiaStatus { get => _piaStatus; set => Set(ref _piaStatus, value); }
    private string _piaStatus = "";
    public string PiaRegionCount => _s.Pia.Regions.Count == 0 ? "regiuni incarcate: 0" : $"regiuni incarcate: {_s.Pia.Regions.Count}";

    private void SavePia()
    {
        if (string.IsNullOrWhiteSpace(PiaUsername)) { PiaStatus = "Username-ul PIA este obligatoriu."; return; }
        if (!_s.Pia.HasCredentials && string.IsNullOrEmpty(PiaPassword)) { PiaStatus = "Introdu parola PIA."; return; }
        _s.Pia.ConfigureCredentials(PiaUsername, PiaPassword);
        PiaPassword = "";
        PiaStatus = "Credentiale PIA salvate (parola protejata DPAPI).";
        OnPropertyChanged(nameof(PiaRegionCount));
    }

    private async Task TestPiaAsync()
    {
        PiaStatus = "Verificare...";
        var err = await _s.Pia.TestCredentialsAsync();
        PiaStatus = err ?? "Autentificare PIA reusita.";
        OnPropertyChanged(nameof(PiaRegionCount));
    }

    private async Task RefreshPiaAsync()
    {
        PiaStatus = "Incarc regiunile PIA...";
        try
        {
            var regions = await _s.Pia.GetRegionsAsync(force: true);
            PiaStatus = $"Regiuni PIA: {regions.Count}.";
            _ = _shell.Vpn.RefreshPiaRegionsAsync();
        }
        catch (Exception ex) { PiaStatus = "Eroare la incarcarea regiunilor: " + ex.Message; }
        OnPropertyChanged(nameof(PiaRegionCount));
    }

    public void Reload()
    {
        foreach (var n in new[] { nameof(AutoStart), nameof(AutoSave), nameof(ManualSaveVisible), nameof(LogFolder), nameof(DefaultServer),
                     nameof(ReconnectEnabled), nameof(ReconnectInterval), nameof(MaxReconnectAttempts),
                     nameof(SignalWatchEnabled), nameof(SignalTimeoutSeconds), nameof(CommandHealthIntervalMinutes), nameof(RetryWhenServerFull),
                     nameof(PiaUsername), nameof(PiaRegionCount),
                     nameof(CurrentVersion), nameof(UpdateMode), nameof(UpdateStatus), nameof(UpdateInstalled),
                     nameof(LastUpdateCheckText), nameof(UpdateAvailable), nameof(AvailableVersionText), nameof(AvailableNotes) })
            OnPropertyChanged(n);
    }

    private void BrowseLogs()
    {
        var dlg = new OpenFolderDialog { Title = "Alege folderul pentru loguri", InitialDirectory = _s.Settings.LogFolder };
        if (dlg.ShowDialog() != true) return;
        M.LogFolder = dlg.FolderName;
        _s.Settings.Touch();
        OnPropertyChanged(nameof(LogFolder));
    }

    private void SaveNow()
    {
        try
        {
            _s.Settings.Save(); _s.Accounts.Save(); _s.Servers.Save(); _s.VpnProfiles.Save();
            Status = "Salvat la " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception ex) { Status = "Salvare esuata: " + ex.Message; }
    }

    private void Backup()
    {
        try
        {
            SaveNow();
            var path = _s.Backup.CreateBackup();
            Status = "Backup creat: " + path;
            _s.AddActivity("Backup creat");
        }
        catch (Exception ex) { Status = "Backup esuat: " + ex.Message; }
    }

    private void Restore()
    {
        if (_s.Sessions.Sessions.Any(x => x.Machine.IsActive))
        {
            MessageBox.Show("Deconecteaza toate sesiunile inainte de restaurare.", "Restaurare", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new OpenFileDialog { Filter = "Backup (*.zip)|*.zip", InitialDirectory = _s.Paths.BackupsDir, Title = "Alege backup-ul" };
        if (dlg.ShowDialog() != true) return;
        if (MessageBox.Show("Restaurarea inlocuieste conturile, serverele si setarile curente (se face un backup automat inainte). Continui?",
                "Restaurare", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            _s.Backup.Restore(dlg.FileName);
            _s.Settings.Reload(); _s.Accounts.Reload(); _s.Servers.Reload();
            _s.VpnProfiles.Reload(); _s.Finance.Reload(); _s.Notes.Reload();
            _shell.ReloadAll();
            Status = "Restaurat din " + System.IO.Path.GetFileName(dlg.FileName) +
                     ". Parolele sunt protejate pe utilizatorul Windows care a facut backup-ul.";
            _s.AddActivity("Backup restaurat");
        }
        catch (Exception ex) { Status = "Restaurare esuata: " + ex.Message; }
    }
}

// ------------------------------------------------------------------ Finante
public sealed class FinanceRow : ObservableObject
{
    public AccountFinance Data { get; }
    public FinanceRow(AccountFinance d) => Data = d;
    public string Nickname => Data.Nickname;
    public string Paydays => Data.Paydays.ToString();
    public string Interest => Data.TotalInterest.ToString("N0");
    public string Salary => Data.TotalSalary.ToString("N0");
    public string Bonus => Data.TotalBonus.ToString("N0");
    public string Balance => Data.LastBalance.ToString("N0");
    public string LastPayday => Data.LastPaydayUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "-";
    public string Rate => Data.Paydays > 0 ? (Data.TotalInterest / (double)Math.Max(1, Data.LastBalance)).ToString("P2") : "-";
    /// <summary>Dobanda castigata in ultimul ciclu de payday (pentru coloana „Ultimul payday").</summary>
    public long LastCycleInterest { get; set; }
    public string LastCycleText => LastCycleInterest > 0 ? LastCycleInterest.ToString("N0") + " $" : "-";
    public Brush InterestBrush => Data.TotalInterest > 0
        ? (Application.Current?.FindResource("GoodBrush") as Brush ?? Brushes.LightGreen)
        : (Application.Current?.FindResource("MutedBrush") as Brush ?? Brushes.Gray);
    public Brush LastCycleBrush => LastCycleInterest > 0
        ? (Application.Current?.FindResource("AccentBrush") as Brush ?? Brushes.CornflowerBlue)
        : (Application.Current?.FindResource("MutedBrush") as Brush ?? Brushes.Gray);
}

/// <summary>Un ciclu de payday (ora) cu totalul pe toate conturile - pentru graficul din Finante.</summary>
public sealed class PaydayCycle
{
    public DateTime HourUtc { get; set; }
    public long Total { get; set; }
    public int Accounts { get; set; }
    public string Hour => HourUtc.ToLocalTime().ToString("HH:mm");
    public string TotalText => Total.ToString("N0") + " $";
    /// <summary>Inaltimea barei relative la cel mai mare ciclu (0..1).</summary>
    public double BarHeight { get; set; }
}

public sealed class FinanceViewModel : ObservableObject
{
    private readonly AppServices _s;
    public ObservableCollection<FinanceRow> Rows { get; } = new();
    public ObservableCollection<string> Recent { get; } = new();
    public ObservableCollection<PaydayCycle> Cycles { get; } = new();
    public ICommand RefreshCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand DeleteRowCommand { get; }
    public ICommand RestoreAllCommand { get; }

    public FinanceViewModel(AppServices s)
    {
        _s = s;
        AddCommand = new RelayCommand(Add);
        DeleteRowCommand = new RelayCommand(p => Delete(p as FinanceRow));
        RestoreAllCommand = new RelayCommand(RestoreAll);
        RefreshCommand = new RelayCommand(Refresh);
        ResetCommand = new RelayCommand(() =>
        {
            if (MessageBox.Show("Stergi toate statisticile financiare? Logurile ramân neatinsa.", "Reset statistica",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _s.Finance.Reset();
            Refresh();
        });
        _s.Finance.Changed += () => UiThread.Post(Refresh);
        Refresh();
    }

    private void Add()
    {
        var dlg = new NameInputDialog();
        dlg.Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        if (dlg.ShowDialog() != true) return;
        if (_s.Finance.AddManual(dlg.Value) == null)
        {
            MessageBox.Show("Exista deja o intrare cu acest nume.", "Finante", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _s.AddActivity("Cont financiar adaugat: " + dlg.Value);
    }

    private void Delete(FinanceRow? row)
    {
        if (row == null) return;
        if (MessageBox.Show($"Stergi din Finante contul {row.Nickname}?\nIstoricul de payday al acestui cont va fi eliminat.",
                "Stergere cont financiar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _s.Finance.Remove(row.Data.AccountId);
        _s.AddActivity("Cont financiar sters: " + row.Nickname);
    }

    private void RestoreAll()
    {
        _s.Finance.RestoreAllHidden();
        Refresh();
        _s.AddActivity("Toate conturile financiare au fost readaugate.");
    }

    public string TotalInterest => "Dobanda totala: " + Rows.Sum(r => r.Data.TotalInterest).ToString("N0") + "$";
    public string Info => "Payday-urile se citesc automat din mesajele serverului (B-Zone: la fiecare ora) si din logurile existente.";

    // ------------------------------------------------- total per payday (pe toate conturile)
    public string TotalPerPayday => LastCycleTotal.ToString("N0") + " $";
    public string TotalPerPaydayLabel => LastCycleAccounts + " conturi · ultimul payday";
    public string AveragePerAccount => LastCycleAccounts > 0
        ? (LastCycleTotal / (double)LastCycleAccounts).ToString("N0") + " $ / cont" : "-";
    public string TotalSalaryText => "Salarii: " + Rows.Sum(r => r.Data.TotalSalary).ToString("N0") + " $";
    public string TotalBalanceText => "Sold total: " + Rows.Sum(r => r.Data.LastBalance).ToString("N0") + " $";
    private long LastCycleTotal { get; set; }
    private int LastCycleAccounts { get; set; }

    public void Refresh()
    {
        _s.Finance.EnsureAccounts(_s.Accounts.Items);
        var recent = _s.Finance.Recent;
        Rows.Clear();
        // Ascundem doar inregistrarile orfane (fara cont asociat si fara payday-uri),
        // nu un anumit nickname hardcodat: orice cont real trebuie sa apara in lista.
        foreach (var a in _s.Finance.Accounts.Where(a => a.AccountId != Guid.Empty ||
                 recent.Any(r => r.Nickname.Equals(a.Nickname, StringComparison.OrdinalIgnoreCase))))
            Rows.Add(new FinanceRow(a));
        Recent.Clear();
        foreach (var r in recent.Take(80))
            Recent.Add($"{r.AtUtc.ToLocalTime():dd.MM.yyyy HH:mm}  {r.Nickname,-16} dobanda {r.Interest,8:N0}$  plata {r.Salary,6:N0}$  sold {r.BalanceAfter,12:N0}$");

        // Grupam payday-urile pe ore (un ciclu = o ora) ca sa vedem cat castigam
        // pe toate conturile intr-un singur payday.
        var byHour = recent.GroupBy(r => new DateTime(r.AtUtc.Year, r.AtUtc.Month, r.AtUtc.Day, r.AtUtc.Hour, 0, 0))
                           .OrderByDescending(g => g.Key).ToList();
        var lastHour = byHour.FirstOrDefault();
        LastCycleTotal = lastHour?.Sum(r => r.Interest) ?? 0;
        LastCycleAccounts = lastHour?.Count() ?? 0;

        // Marca fiecare rand cu dobanda din ultimul ciclu
        if (lastHour != null)
        {
            foreach (var grp in lastHour.GroupBy(r => r.Nickname, StringComparer.OrdinalIgnoreCase))
            {
                var row = Rows.FirstOrDefault(x => x.Nickname.Equals(grp.Key, StringComparison.OrdinalIgnoreCase));
                if (row != null) row.LastCycleInterest = grp.Sum(r => r.Interest);
            }
        }

        // Ultimele 12 cicluri pentru grafic (de la vechi la nou)
        Cycles.Clear();
        var cycles = byHour.Take(12).Reverse().ToList();
        var max = cycles.Count > 0 ? cycles.Max(g => g.Sum(r => r.Interest)) : 1;
        if (max <= 0) max = 1;
        foreach (var g in cycles)
        {
            var total = g.Sum(r => r.Interest);
            Cycles.Add(new PaydayCycle
            {
                HourUtc = g.Key,
                Total = total,
                Accounts = g.Count(),
                BarHeight = Math.Max(0.02, total / (double)max),
            });
        }

        OnPropertyChanged(nameof(TotalInterest));
        OnPropertyChanged(nameof(TotalPerPayday));
        OnPropertyChanged(nameof(TotalPerPaydayLabel));
        OnPropertyChanged(nameof(AveragePerAccount));
        OnPropertyChanged(nameof(TotalSalaryText));
        OnPropertyChanged(nameof(TotalBalanceText));
    }
}
