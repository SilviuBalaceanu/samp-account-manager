using System.Text.RegularExpressions;
using SampAccountManager.Core;
using SampAccountManager.Models;

namespace SampAccountManager.Services;

/// <summary>Sesiunea unui cont: proces Rust + masina de stari + jurnal individual + reconectare optionala.</summary>
public sealed class SessionController : IDisposable
{
    private readonly AppPaths _paths;
    private readonly LogService _logs;
    private readonly Func<AppSettings> _settings;
    private readonly Func<string> _passwordProvider;
    private readonly object _gate = new();
    private HeadlessClientProcess? _proc;
    private bool _userStop;
    private int _reconnectAttempts;
    private CancellationTokenSource? _reconnectCts;
    private readonly VpnService? _vpn;
    private readonly FinanceService? _finance;
    private readonly Func<Guid?, VpnProfile?> _profileProvider;
    /// <summary>Intoarce un profil VPN PIA liber (fara niciun cont asociat), sau null.</summary>
    private readonly Func<Guid, Guid?> _freeProfileProvider;
    private Guid? _accountVpnProfileId;
    /// <summary>Evitam schimbarea repetata a profilului in aceeasi sesiune.</summary>
    private int _vpnSwitches;
    private Guid? _activeVpnProfileId;
    private Guid _vpnLease = Guid.NewGuid();
    /// <summary>Incrementat la Stop/Dispose: un StartAsync in zbor dupa aceea este anulat.</summary>
    private long _generation;

    public Guid AccountId { get; }
    public string Nickname { get; private set; }
    /// <summary>Profilul VPN folosit de sesiunea curenta (null = conexiune directa).</summary>
    public VpnProfile? VpnProfile { get; private set; }
    public ServerEntry Server { get; private set; }
    public SessionStateMachine Machine { get; } = new();
    public List<string> LogLines { get; } = new();
    public string SessionId { get; private set; } = Guid.NewGuid().ToString("N");
    public string? ReconnectInfo { get; private set; }
    /// <summary>Gold-ul raportat de server (/stats); null pana il primim.</summary>
    public long? Gold { get; private set; }
    /// <summary>Nivelul si punctele de respect raportate de server in /stats.</summary>
    public int? Level { get; private set; }
    public int? RespectCurrent { get; private set; }
    public int? RespectMax { get; private set; }
    /// <summary>Bani in mana si banca, raportati de server in /stats.</summary>
    public long? Cash { get; private set; }
    public long? Bank { get; private set; }
    /// <summary>Ultimul mesaj de la server dupa /stats (informativ; poate fi si chat altor jucatori).</summary>
    public DateTime? LastServerAckUtc { get; private set; }
    /// <summary>DOVADA reala ca serverul proceseaza COMENZILE contului: un raspuns /stats
    /// cu ID-ul, Nivel/Respect sau Cash/Banca/Gold. Chatul altor jucatori NU conteaza.</summary>
    public DateTime? LastStatsResponseUtc { get; private set; }
    /// <summary>Ultimul mesaj real primit de la server (heartbeat, inclusiv RPC-uri de status).</summary>
    public DateTime? LastServerSignalUtc { get; private set; }
    private DateTime _lastSignalCheckUtc;
    private DateTime _lastSignalWarnUtc;
    /// <summary>Ultima verificare periodica a comenzilor (/stats). Ghost-urile sunt online
    /// dar ignora comenzile; le detectam doar cu un raspuns /stats real.</summary>
    private DateTime _lastCommandHealthUtc;
    private bool _goldRequested;
    private bool _goldPending;
    private bool _buylevelPending;
    private int _lastPaydayNudge = -1;
    private bool _idConfirmedFromStats;
    private DateTime? _statsRequestedAt;
    private DateTime? _lastCommandRepairUtc;
    private DateTime? _clientCheckAt;

    public event Action<SessionController>? Changed;
    public event Action<SessionController, string>? LogAdded;

    public SessionController(Account account, ServerEntry server, AppPaths paths, LogService logs,
        Func<AppSettings> settings, Func<string> passwordProvider,
        VpnService? vpn = null, Func<Guid?, VpnProfile?>? profileProvider = null,
        FinanceService? finance = null, Func<Guid, Guid?>? freeProfileProvider = null)
    {
        AccountId = account.Id; Nickname = account.Nickname; Server = server;
        _paths = paths; _logs = logs; _settings = settings; _passwordProvider = passwordProvider;
        _vpn = vpn; _finance = finance;
        _profileProvider = profileProvider ?? (_ => null);
        _freeProfileProvider = freeProfileProvider ?? (_ => null);
        _accountVpnProfileId = account.VpnProfileId;
    }

    /// <summary>Actualizeaza asocierea VPN si nickname-ul dupa editarea contului (controllerul e reutilizat).
    /// Nickname-ul trebuie schimbat aici ca viitoarele payday-uri si logurile sa foloseasca numele nou.</summary>
    public void RefreshAccount(Account account)
    {
        _accountVpnProfileId = account.VpnProfileId;
        Nickname = account.Nickname;
    }

    public void Log(string line)
    {
        var stamped = $"[{DateTime.Now:HH:mm:ss}] {line}";
        lock (LogLines)
        {
            LogLines.Add(stamped);
            if (LogLines.Count > 2000) LogLines.RemoveRange(0, 500);
        }
        _logs.Append("session-" + Nickname, stamped);
        LogAdded?.Invoke(this, stamped);
    }

    /// <summary>Porneste sesiunea. Intoarce null la succes sau mesajul de eroare.</summary>
    public async Task<string?> StartAsync(ServerEntry server)
    {
        var generation = Interlocked.Read(ref _generation);
        // Verificari rapide, in afara zonei await, ca sa nu tinem lock-ul peste HTTP.
        string? exe;
        lock (_gate)
        {
            if (Machine.IsActive) return "Sesiunea este deja activa.";
            exe = _paths.FindHeadlessClient();
        }
        if (exe == null) return FailStart("Clientul headless (samp_headless_client.exe) nu a fost gasit.");

        // Tunelul VPN e pregatit in background: HTTP-ul catre PIA si instalarea
        // serviciului WireGuard pot dura secunde si nu trebuie sa blocheze UI-ul.
        // La reconectare folosim ACELASI lease, ca sa nu ramana lease-uri orfane care
        // impiedica demontarea tunelului la deconectarea finala.
        Guid lease;
        if (_activeVpnProfileId != null)
        {
            if (_activeVpnProfileId == _accountVpnProfileId) lease = _vpnLease;
            else { ReleaseVpn(); lease = Guid.NewGuid(); }
        }
        else lease = Guid.NewGuid();
        string? bindIp = null;
        uint bindIf = 0;
        VpnProfile? preparedProfile = null;
        // Rezolvam serverul inainte de a ridica tunelul: dupa activarea VPN-ului
        // DNS-ul sistemului poate fi schimbat de adaptorul Wintun.
        var connectHost = server.Host;
        if (_accountVpnProfileId != null)
        {
            var ips = WireGuardConfigParser.ResolveIPv4(server.Host);
            if (ips.Count > 0) connectHost = ips[0];
        }
        if (_accountVpnProfileId is { } profileId)
        {
            var profile = _profileProvider(profileId);
            if (profile == null) return FailStart("Profilul VPN asociat acestui cont nu mai exista.");
            if (_vpn == null) return FailStart("Serviciul VPN nu este disponibil.");
            Log($"Pornire sesiune VPN pentru {Nickname}: {profile.Name} -> {server.Host}");
            ReconnectInfo = "Se pregateste tunelul VPN (PIA)...";
            Changed?.Invoke(this);
            string? vpnError = null;
            uint ifIndex = 0;
            // Folosim IP-ul rezolvat inainte de ridicarea tunelului: DNS-ul sistemului
            // poate fi schimbat de adaptor, iar o a doua rezolvare poate esua.
            bindIp = await Task.Run(() => _vpn.EnsureConnected(profile, connectHost, lease, Log, out vpnError, out ifIndex));
            if (Interlocked.Read(ref _generation) != generation)
            {
                _vpn.Release(profile.Id, lease, Log);
                return "Sesiunea a fost anulata (deconectare ceruta in timpul pregatirii VPN).";
            }
            if (vpnError != null) return FailStart("VPN: " + vpnError);
            // IP_UNICAST_IF forteaza iesirea pe interfata acestui tunel. Fara el, mai multe
            // tuneluri cu aceeasi ruta /32 catre serverul SA-MP se lupta pentru aceeasi ruta
            // Windows si socketul poate ajunge pe adaptorul gresit (sau 10049).
            bindIf = ifIndex;
            preparedProfile = profile;
        }

        lock (_gate)
        {
            if (Machine.IsActive || Interlocked.Read(ref _generation) != generation)
            {
                if (preparedProfile != null) _vpn?.Release(preparedProfile.Id, lease, Log);
                return "Sesiunea este deja activa sau a fost anulata.";
            }
            _vpnLease = lease;
            VpnProfile = preparedProfile;
            _activeVpnProfileId = preparedProfile?.Id;
            _reconnectCts?.Cancel();
            Server = server;
            _userStop = false;
            SessionId = Guid.NewGuid().ToString("N");
            Machine.BeginStart();
            Gold = null; Level = null; RespectCurrent = null; RespectMax = null; Cash = null; Bank = null;
            LastServerAckUtc = null; LastServerSignalUtc = null; _statsRequestedAt = null; _clientCheckAt = null;
            _lastSignalCheckUtc = DateTime.UtcNow;
            _lastSignalWarnUtc = DateTime.MinValue;
            _goldRequested = false; _goldPending = false; _lastPaydayNudge = -1; _idConfirmedFromStats = false;
            ReconnectInfo = null;
            Log($"Pornire sesiune catre {server.Name} ({server.Host}:{server.Port}) ca {Nickname}");
            Changed?.Invoke(this);
            try
            {
                var p = new HeadlessClientProcess(exe, SessionId, bindIp, bindIf);
                p.EventReceived += OnEvent;
                p.InvalidLine += l => Log("linie necunoscuta de la client: " + Trim(l));
                // Exposed-ul poate fi livrat inainte de ultimele linii stdout: lasam
                // 150 ms ca evenimentele (ban/rejected/Disconnected) sa ajunga in OnEvent.
                var exitedSid = SessionId;
                var exitedGen = Interlocked.Read(ref _generation);
                p.Exited += () => _ = Task.Run(async () =>
                {
                    await Task.Delay(150);
                    OnProcessExited(p, exitedSid, exitedGen);
                });
                _proc = p;
                p.Start();
                // parola e decriptata doar aici si trimisa pe stdin; nu se logheaza
                p.SendConnect(connectHost, server.Port, Nickname, _passwordProvider());
                Log($"Client headless pornit (PID {p.ProcessId})." + (bindIp != null ? $" Legat de VPN {bindIp}." : " iesire directa."));
                return null;
            }
            catch (Exception ex)
            {
                ReleaseVpn();
                return FailStart("Eroare la pornirea clientului: " + ex.Message);
            }
        }
    }

    private string FailStart(string message)
    {
        ReconnectInfo = null;
        VpnProfile = null;
        ReleaseVpn();
        Machine.ProcessExited();
        Log("EROARE: " + message);
        Changed?.Invoke(this);
        return message;
    }

    private void ReleaseVpn()
    {
        if (_activeVpnProfileId is { } id)
        {
            _vpn?.Release(id, _vpnLease, Log);
            _activeVpnProfileId = null;
        }
    }

    public Task StopAsync() => StopAsync(byUser: true);

    /// <summary>Opreste sesiunea. byUser=false pentru opriri interne (reconectare),
    /// ca sa nu apara in jurnal un fals „ceruta de utilizator".</summary>
    private async Task StopAsync(bool byUser)
    {
        HeadlessClientProcess? p;
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            _userStop = true;
            _reconnectCts?.Cancel();
            ReconnectInfo = null;
            p = _proc;
            if (p == null || !Machine.IsActive) { ReleaseVpn(); Changed?.Invoke(this); return; }
            Machine.BeginDisconnect();
        }
        Log(byUser ? "Deconectare ceruta de utilizator..." : "Oprire sesiune pentru reconectare automata...");
        Changed?.Invoke(this);
        await p.StopAsync(TimeSpan.FromSeconds(5));
        ReleaseVpn();
    }

    private void OnEvent(HeadlessEvent e)
    {
        lock (_gate)
        {
            if (e.SessionId != SessionId) return; // evenimente doar pentru sesiunea curenta
            // Heartbeat de REŢEA: clientul Rust emite ServerActivity la ORICE pachet
            // primit de la server (inclusiv ACK/keepalive), nu doar la mesaje de chat.
            // Astfel "online" inseamna conexiunea e vie, nu ca a aparut un anunt in chat.
            if (e.Event == "ServerActivity") { LastServerSignalUtc = DateTime.UtcNow; return; }
            Machine.Apply(e);
            // O sesiune care a ajuns Online e "proaspata": bugetul de reconectare
            // consumat de incercarile anterioare nu trebuie sa se mai aplice.
            if (Machine.State == SessionState.Online) _reconnectAttempts = 0;
        }
        if (e.Event == "ClientCheck")
        {
            _clientCheckAt = DateTime.UtcNow;
            Log($"ClientCheck primit de la server ({e.GetDouble("bytes")?.ToString("0") ?? "?"} octeti); se verifica raspunsul la /stats");
            // Trimitem /stats chiar acum: daca serverul raspunde, conexiunea e sanatoasa.
            // Daca nu raspunde in 12 s, comenzile au fost ignorate -> reconectare.
            RequestGold("ClientCheck nevalidat de server");
        }
        if (e.Event == "ServerMessage")
        {
            var text = e.GetString("text") ?? "";
            // LastServerAckUtc e doar informativ: chatul altor jucatori il actualizeaza,
            // dar NU dovedeste ca serverul ne proceseaza comenzile.
            if (_statsRequestedAt != null && DateTime.UtcNow > _statsRequestedAt.Value)
                LastServerAckUtc = DateTime.UtcNow;
            // Un mesaj e raspuns REAL la /stats doar daca contine marcajele specifice
            // (ID-ul contului, Nivel/Respect, Cash/Banca/Gold). Altfel e doar zgomot.
            var isStatsResponse = text.Contains("***", StringComparison.Ordinal) ||
                                  text.Contains("Cont:", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("Nivel [", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("Respect [", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("General:", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("Gold [", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("Cash [", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("Banca [", StringComparison.OrdinalIgnoreCase);
            if (isStatsResponse && _statsRequestedAt != null && DateTime.UtcNow > _statsRequestedAt.Value)
                LastStatsResponseUtc = DateTime.UtcNow;
            // /stats contine "*** Nick (ID) ***": ID-ul SA-MP real, nu indexul RakNet
            // din handshake. Il folosim pe acesta in interfata.
            if (!_idConfirmedFromStats)
            {
                var idMatch = Regex.Match(text, @"\*\*\*\s*" + Regex.Escape(Nickname) + @"\s*\((\d+)\)\s*\*\*\*", RegexOptions.IgnoreCase);
                if (idMatch.Success && int.TryParse(idMatch.Groups[1].Value, out var sid))
                {
                    Machine.SetPlayerId(sid);
                    LastServerAckUtc = DateTime.UtcNow;
                    _idConfirmedFromStats = true;
                    Log($"ID confirmat de server: {sid}");
                    Changed?.Invoke(this);
                }
            }
            // /stats: "Cont: Nivel [38] ... Respect [131/150] ..."
            var levelMatch = Regex.Match(text, @"\bNivel\s*\[\s*(\d+)\s*\]", RegexOptions.IgnoreCase);
            if (levelMatch.Success && int.TryParse(levelMatch.Groups[1].Value, out var lvl)) Level = lvl;
            var respectMatch = Regex.Match(text, @"\bRespect\s*\[\s*(\d+)\s*/\s*(\d+)\s*\]", RegexOptions.IgnoreCase);
            if (respectMatch.Success && int.TryParse(respectMatch.Groups[1].Value, out var rc) &&
                int.TryParse(respectMatch.Groups[2].Value, out var rm))
            {
                RespectCurrent = rc; RespectMax = rm;
            }
            // /stats: "General: Cash [$999,619] Banca [$9,114,225] Gold [30] ..."
            var cashMatch = Regex.Match(text, @"\bCash\s*\[\s*\$([\d,\.]+)\s*\]", RegexOptions.IgnoreCase);
            if (cashMatch.Success && TryParseLong(cashMatch.Groups[1].Value, out var cash)) Cash = cash;
            var bankMatch = Regex.Match(text, @"\bBanca\s*\[\s*\$([\d,\.]+)\s*\]", RegexOptions.IgnoreCase);
            if (bankMatch.Success && TryParseLong(bankMatch.Groups[1].Value, out var bank)) Bank = bank;
            if (levelMatch.Success || respectMatch.Success || cashMatch.Success || bankMatch.Success) Changed?.Invoke(this);
            try { _finance?.Apply(AccountId, Nickname, text, DateTime.UtcNow); }
            catch { /* finantele nu trebuie sa intrerupa sesiunea */ }
            if (_goldPending && TryParseGold(text, out var gold))
            {
                Gold = gold;
                LastServerAckUtc = DateTime.UtcNow;
                _goldPending = false;
                Log($"GOLD: {gold:N0} (raportat de server)");
                Changed?.Invoke(this);
            }
            if (_buylevelPending && TryParseBuyLevel(text, out var level))
            {
                Level = level;
                LastServerAckUtc = DateTime.UtcNow;
                _buylevelPending = false;
                Log($"BUYLEVEL: level {level} (raportat de server)");
                Changed?.Invoke(this);
            }
        }
        if (e.Event == "Online" && !_goldRequested)
        {
            _goldRequested = true;
            RequestGold(); // singura data pe sesiune, pentru a citi gold-ul
        }
        Log(Describe(e));
        Changed?.Invoke(this);
        if (Machine.State == SessionState.Error && _proc != null && !_proc.HasExited)
        {
            // eroare terminala: nu lasam procesul in fundal
            var p = _proc;
            _ = Task.Run(() => p.StopAsync(TimeSpan.FromSeconds(3)));
        }
    }

    private void OnProcessExited(HeadlessClientProcess p, string sid, long generation)
    {
        bool schedule;
        bool skippedByPolicy;
        lock (_gate)
        {
            // Un callback intarziat de la o sesiune oprita nu are voie sa omoare
            // sesiunea noua pornita intre timp de reconectare.
            if (!ReferenceEquals(p, _proc) || !string.Equals(sid, SessionId, StringComparison.Ordinal) ||
                Interlocked.Read(ref _generation) != generation) return;
            var before = Machine.State;
            Machine.ProcessExited();
            if (before != Machine.State) Log($"Procesul clientului s-a oprit (stare: {Machine.State}).");
            schedule = !_userStop && ShouldReconnect();
            skippedByPolicy = !_userStop && !schedule;
        }
        if (!schedule)
        {
            ReleaseVpn();
            if (skippedByPolicy)
            {
                var s = _settings();
                string why;
                if (!s.ReconnectEnabled)
                    why = "reconectarea e oprita in Settings";
                else if (_reconnectAttempts >= Math.Max(0, s.MaxReconnectAttempts))
                    why = $"au epuizat cele {s.MaxReconnectAttempts} incercari (>= limita din Settings)";
                else if (Machine.LastErrorCode is "Banned" or "InvalidPassword" ||
                         (Machine.DisconnectReason ?? "").Contains("ban", StringComparison.OrdinalIgnoreCase))
                    why = "ban/parola gresita (se reincearca la expirarea banului)";
                else if (Machine.LastErrorCode is "ServerFull" ||
                         (Machine.DisconnectReason ?? "").Contains("server plin", StringComparison.OrdinalIgnoreCase))
                    why = "server plin (optiunea din Settings e oprita)";
                else
                    why = "respingere explicita a serverului";
                Log("Fara reconectare automata: " + why + ".");
            }
        }
        Changed?.Invoke(this);
        if (schedule) ScheduleReconnect();
    }

    private bool ShouldReconnect()
    {
        var s = _settings();
        if (!s.ReconnectEnabled) return false;
        if (_reconnectAttempts >= Math.Max(0, s.MaxReconnectAttempts)) return false;
        if (Machine.State is not (SessionState.Error or SessionState.Disconnected)) return false;
        // reason=2 (nume inca ocupat dupa o cadere) e tranzitoriu: serverul elibereaza
        // slotul in ~30 s, deci reincercam la intervalul ales de utilizator pana reuseste.
        // Verificarea e inainte de filtrele de text, ca mesajul contine "respins".
        if (Machine.NameInUse) return true;

        // Serverul plin e tranzitoriu: elibereaza un slot in timp. Reincercam doar
        // daca utilizatorul a activat optiunea dedicata (implicit activa).
        if (Machine.LastErrorCode is "ServerFull" || Machine.DisconnectReason?.Contains("server plin", StringComparison.OrdinalIgnoreCase) == true)
            return s.RetryWhenServerFull;

        var reason = Machine.DisconnectReason ?? "";
        var err = Machine.LastError ?? "";
        // BAN TEMPORAR: serverul elibereaza slotul dupa un timp, deci REINCERCAM.
        // (Numai respingerea definitiva / parola gresita opresc reconectarea.)
        if (Machine.LastErrorCode == "Banned" ||
            reason.Contains("ban", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("ban", StringComparison.OrdinalIgnoreCase)) return true;
        if (err.Contains("respins", StringComparison.OrdinalIgnoreCase) || err.Contains("parola de server", StringComparison.OrdinalIgnoreCase)) return false;
        if (Machine.LastErrorCode is "InvalidPassword") return false;
        // Eroarea SSL PIA e tranzitorie (restart server PIA / certificat): REINCERCAM.
        return true;
    }

    private void ScheduleReconnect()
    {
        var s = _settings();
        int attempt;
        lock (_gate) attempt = ++_reconnectAttempts;

        // Daca regiunea PIA a expirat (timeout in faza Connecting/Online), incercam
        // o data sa trecem contul pe un profil PIA liber (fara niciun cont asociat).
        // Numai la primele 2 incercari, ca sa nu epuizam toate profilurile disponibile.
        if (attempt <= 2 && Machine.LastErrorCode == "Timeout" && _accountVpnProfileId != null)
            TrySwitchToFreeVpnProfile();
        // Intervalul e ales integral de utilizator (1..3600 s). Sub ~30 s serverul poate
        // vedea numele ca ocupat si respinge reconectarea, dar decizia ii apartine.
        var delay = TimeSpan.FromSeconds(Math.Max(1, s.ReconnectIntervalSeconds));
        _reconnectCts?.Cancel();
        var cts = _reconnectCts = new CancellationTokenSource();
        ReconnectInfo = $"Reconectare {attempt}/{s.MaxReconnectAttempts} in {delay.TotalSeconds:0}s"
            + (Machine.NameInUse ? " (numele e inca ocupat pe server; se reincearca)" : "");
        Log(ReconnectInfo);
        Changed?.Invoke(this);
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay, cts.Token); }
            catch (TaskCanceledException) { return; }
            var error = await StartAsync(Server);
            if (error != null)
            {
                // FailStart nu trece prin OnProcessExited: fara aceasta re-armare,
                // o singura eroare de VPN/retea oprea definitiv reconectarea.
                Log("Reconectare esuata: " + error);
                lock (_gate)
                {
                    if (_userStop || _reconnectAttempts >= Math.Max(0, _settings().MaxReconnectAttempts)) return;
                }
                ScheduleReconnect(); // incrementeaza propriul contor
            }
        });
    }

    /// <summary>Cand regiunea PIA curenta expira (timeout), muta contul pe un profil PIA
    /// care nu e folosit de niciun alt cont. Schimbarea e salvata in accounts.json,
    /// deci persista si dupa repornire. O singura data pe sesiune (max 2 incercari).</summary>
    private void TrySwitchToFreeVpnProfile()
    {
        if (_vpnSwitches >= 1) return;
        var current = _accountVpnProfileId;
        if (current == null) return;
        var next = _freeProfileProvider(AccountId);
        if (next == null || next == current) return;
        _vpnSwitches++;
        _accountVpnProfileId = next;
        var currentName = _profileProvider(current)?.Name ?? "?";
        var nextName = _profileProvider(next)?.Name ?? "?";
        Log($"Regiunea PIA '{currentName}' a expirat (timeout); comut automat pe profilul liber '{nextName}'.");
        Changed?.Invoke(this);
    }

    public void ResetReconnectCounter() { lock (_gate) _reconnectAttempts = 0; }

    private static string Trim(string s) => s.Length > 200 ? s[..200] + "..." : s;

    /// <summary>Trimite text/comanda catre server prin procesul headless al sesiunii.</summary>
    public void SendChat(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Length > 240) return;
        // B-Zone foloseste /stats; multi utilizatori scriu /status din obisnuinta.
        if (text.Equals("/status", StringComparison.OrdinalIgnoreCase)) text = "/stats";
        if (text.Equals("/stats", StringComparison.OrdinalIgnoreCase)) _goldPending = true;
        if (text.Equals("/buylevel", StringComparison.OrdinalIgnoreCase)) _buylevelPending = true;
        _proc?.SendChat(text);
    }

    /// <summary>Apelat de timerul UI: o comanda /stats pe ora, inainte de payday,
    /// ca serverul sa vada contul activ (B-Zone nu a mai trimis statementul la 15/16:00
    /// catre conturile care nu avusesera nicio activitate recenta). O singura data pe ora.</summary>
    public void Tick()
    {
        if (!Machine.IsActive) return;

        var now = DateTime.Now;
        var nowUtc = DateTime.UtcNow;
        var settings = _settings();

        // Heartbeat: la fiecare 10 s verificam daca serverul a trimis vreun mesaj real.
        // Toate marcajele de aici sunt UTC; folosirea lui DateTime.Now introducea
        // offsetul fusului orar si verificarea ajungea sa ruleze la fiecare secunda.
        if (settings.SignalWatchEnabled &&
            Machine.State is SessionState.SpawnConfirmed or SessionState.Online &&
            nowUtc - _lastSignalCheckUtc >= TimeSpan.FromSeconds(10))
        {
            _lastSignalCheckUtc = nowUtc;
            var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.SignalTimeoutSeconds, 1, 300));
            var last = LastServerSignalUtc ?? Machine.ConnectedAtUtc;
            if (last != null && nowUtc - last.Value > timeout &&
                nowUtc - _lastSignalWarnUtc > TimeSpan.FromMinutes(1))
            {
                _lastSignalWarnUtc = nowUtc;
                var quiet = (int)(nowUtc - last.Value).TotalSeconds;
                // Doar avertisment: clientul Rust are propriul timeout de 15 s fara
                // niciun pachet (si 60 s fara mesaj real). Acela e semnalul REAL de
                // offline: cand expira, procesul iese cu Disconnected si OnProcessExited
                // decide reconectarea. Un watchdog WPF mai scurt (ex. 5 s) deconecta
                // conturi perfect active doar pentru ca serverul era linistit.
                Log($"Fara semnal de la server de {quiet} s (limita {timeout.TotalSeconds} s) - doar avertisment; reconectarea se bazeaza pe timeoutul real al clientului.");
            }
        }

        // Verificare periodica a comenzilor: trimitem /stats si confirmam ca serverul
        // raspunde real. Un cont „ghost" e online (primeste anunturi) dar ignora
        // comenzile — fara aceasta verificare nu e detectat. Intervalul e setabil
        // in Settings (1..30 minute); 0 = verificarea e oprita.
        var healthMinutes = settings.CommandHealthIntervalMinutes;
        if (healthMinutes > 0 &&
            Machine.State is SessionState.SpawnConfirmed or SessionState.Online &&
            nowUtc - _lastCommandHealthUtc >= TimeSpan.FromMinutes(healthMinutes))
        {
            _lastCommandHealthUtc = nowUtc;
            RequestGold("Comenzile nu mai raspund (verificare periodica)");
        }

        if (now.Minute < 55) return;
        var key = (now.Year * 10000 + now.Month * 100 + now.Day) * 100 + now.Hour;
        if (_lastPaydayNudge == key) return;
        _lastPaydayNudge = key;
        RequestGold();
        Log("Payday: /stats trimis inainte de ora exacta (mentinere activitate)");
    }

    /// <summary>Re cere gold-ul prin /stats (B-Zone afiseaza gold-ul in acest comenzi).</summary>
    public void RequestGold(string reason = "Comenzile nu mai primesc raspuns de la server")
    {
        _goldPending = true;
        _statsRequestedAt = DateTime.UtcNow;
        _proc?.SendChat("/stats");
        WatchServerStall(_statsRequestedAt.Value, reason);
    }

    /// <summary>Daca serverul nu raspunde la /stats in 12 s, comenzile contului
    /// au fost ignorate (ClientCheck). O reconectare controlata reseteaza starea
    /// serverului, fara sa emitem verificari de client sau identitate falsa.</summary>
    private void WatchServerStall(DateTime sinceUtc, string reason)
    {
        var generation = Interlocked.Read(ref _generation);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(12));
            if (Interlocked.Read(ref _generation) != generation) return;
            lock (_gate)
            {
                if (!Machine.IsActive) return;
                // DOAR un raspuns REAL /stats (ID/Nivel/Cash/Gold) dovedeste ca
                // serverul proceseaza comenzile. Chatul altor jucatori nu e dovada:
                // un cont „ghost" e online si primeste anunturi, dar ignora comenzile.
                if (LastStatsResponseUtc != null && LastStatsResponseUtc > sinceUtc) return;
                if (_lastCommandRepairUtc != null && DateTime.UtcNow - _lastCommandRepairUtc.Value < TimeSpan.FromMinutes(10)) return;
                _lastCommandRepairUtc = DateTime.UtcNow;
            }
            Log(reason + ": reconectare automata...");
            await StopAsync(byUser: false);
            var error = await StartAsync(Server);
            if (error != null)
            {
                // StartAsync iese prin FailStart (nu prin OnProcessExited), deci fara
                // re-armare aici o singura eroare (VPN SSL, timeout) oprea definitiv
                // reconectarea. Reprogramam ca si cum procesul ar fi iesit.
                Log("Reconectare esuata: " + error);
                lock (_gate) { if (_userStop || _reconnectAttempts >= Math.Max(0, _settings().MaxReconnectAttempts)) return; }
                ScheduleReconnect();
            }
        });
    }

    private static bool TryParseLong(string raw, out long value)
    {
        value = 0;
        var s = raw.Replace(",", "").Trim();
        return long.TryParse(s, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseGold(string text, out long value)
    {
        value = 0;
        if (text.IndexOf("gold", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("aur", StringComparison.OrdinalIgnoreCase) < 0) return false;
        var m = Regex.Match(text, @"(?:gold|aur)[^0-9]{0,16}([\d][\d,\.]*)", RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(text, @"([\d][\d,\.]*)[^0-9]{0,16}(?:gold|aur)", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        var raw = m.Groups[1].Value.Replace(",", "");
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d)) return false;
        value = (long)Math.Round(d);
        return true;
    }

    private static bool TryParseBuyLevel(string text, out int level)
    {
        level = 0;
        // Mesaje posibile: "Nivel [38]", "Level [38]", "nivelul 45", "Level 45"
        var m = Regex.Match(text, @"\b(Nivel|Level)\s*\[\s*(\d+)\s*\]", RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(text, @"\b(Nivelul|Nivel|Level)\s+(\d+)\b", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[2].Value, out var lvl)) return false;
        level = lvl;
        return true;
    }

    private static string DescribeDialog(HeadlessEvent e)
    {
        var title = e.GetString("title") ?? "";
        var text = e.GetString("text") ?? "";
        var b1 = e.GetString("button1") ?? "";
        var b2 = e.GetString("button2") ?? "";
        var extra = new List<string>();
        if (text.Length > 0) extra.Add("continut: " + Trim(text));
        if (b1.Length > 0 || b2.Length > 0) extra.Add($"butoane: [{b1} / {b2}]");
        return $"Dialog primit de la server: \"{title}\"" + (extra.Count > 0 ? " (" + string.Join("; ", extra) + ")" : "");
    }

    public static string Describe(HeadlessEvent e) => e.Event switch
    {
        "ClientStarted" => "Client headless pornit",
        "VpnBinding" => $"VPN: socketul UDP a fost legat de IP-ul local {e.GetString("localIp")} ({e.GetString("status")})",
        "SyncStarted" => $"Sincronizare minima pornita la pozitia data de server",
        "Connecting" => $"Conectare la {e.GetString("host")}:{e.GetDouble("port")}",
        "Connected" => $"Conexiune RakNet acceptata de server (id jucator {e.GetDouble("playerId")})",
        "Joined" => $"Serverul a acceptat intrarea in joc: \"{e.GetString("hostName")}\"",
        "DialogShown" => DescribeDialog(e),
        "AuthenticationStarted" => $"Autentificare: raspuns trimis la dialogul \"{e.GetString("title")}\"",
        "AuthenticationCompleted" => "Autentificare incheiata (dedusa din raspunsul serverului)",
        "SpawnRequested" => $"Cerere de spawn trimisa (incercarea {e.GetDouble("attempt")})",
        "SpawnConfirmed" => "SPAWN CONFIRMAT: serverul a acceptat cererea de spawn",
        "Online" => "ONLINE: spawn acceptat si conexiune activa",
        "PositionUpdate" => $"Pozitie raportata de server ({e.GetString("source")}): X={e.GetDouble("x"):0.##} Y={e.GetDouble("y"):0.##} Z={e.GetDouble("z"):0.##}",
        "ServerMessage" => DescribeServerMessage(e),
        "Log" => $"[{e.GetString("level")}] {e.GetString("message")}",
        "ChatSent" => "CHAT: " + e.GetString("text"),
        "ClientCheck" => $"ClientCheck de la server ({e.GetDouble("bytes")?.ToString("0") ?? "?"} octeti)",
        "ServerActivity" => "Semnal de la server (heartbeat)",
        "ConnectionError" => DescribeConnectionError(e),
        "Disconnected" => $"Deconectat: {e.GetString("message") ?? e.GetString("reason")}",
        _ => "Eveniment: " + e.Event,
    };

    /// <summary>Kick-urile anuntate de server sunt evidentiale in jurnal, nu se pierd printre anunturi.</summary>
    private static string DescribeServerMessage(HeadlessEvent e)
    {
        var text = e.GetString("text") ?? "";
        return text.Contains("kick", StringComparison.OrdinalIgnoreCase)
            ? "KICK/ANUNT SERVER: " + text
            : "Server: " + text;
    }

    /// <summary>Afiseaza toate detaliile pe care clientul le trimite: cod, faza, reason, eroare socket.</summary>
    private static string DescribeConnectionError(HeadlessEvent e)
    {
        var code = e.GetString("code") ?? "?";
        var msg = e.GetString("message") ?? "";
        var extra = new List<string>();
        var rejectReason = e.GetDouble("reason");
        if (rejectReason != null) extra.Add("reason=" + (int)rejectReason.Value);
        var phase = e.GetString("phase");
        if (!string.IsNullOrWhiteSpace(phase)) extra.Add("faza=" + phase);
        if (e.GetBool("spawnWasConfirmed") == true) extra.Add("spawn fusese confirmat");
        var detail = e.GetString("detail");
        if (!string.IsNullOrWhiteSpace(detail)) extra.Add(detail);
        return $"EROARE ({code}): {msg}" + (extra.Count > 0 ? " [" + string.Join("; ", extra) + "]" : "");
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _generation);
        _reconnectCts?.Cancel();
        _proc?.Dispose();
        ReleaseVpn();
    }
}
