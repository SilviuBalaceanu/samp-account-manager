using System.Globalization;
using System.Text.RegularExpressions;
using SampAccountManager.Models;

namespace SampAccountManager.Services;

/// <summary>
/// Extrage payday-urile raportate de server (B-Zone: block-ul "STATUT BANCAR" la fiecare ora)
/// si tine totalurile de dobanda/salariu pe cont. Datele supravietuiesc repornirii.
/// </summary>
public sealed class FinanceService
{
    private readonly AppPaths _paths;
    private readonly SettingsService _settings;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, PaydayRecord> _pending = new();
    private FinanceData _data;

    private static readonly Regex LogLine = new(
        @"^\[(?<h>\d{2}):(?<m>\d{2}):(?<s>\d{2})\] Server: (?<text>.*)$", RegexOptions.Compiled);
    private static readonly Regex LogFile = new(
        @"^session-(?<nick>.+)-(?<date>\d{8})\.log$", RegexOptions.Compiled);

    public FinanceService(AppPaths paths, SettingsService settings)
    {
        _paths = paths;
        _settings = settings;
        _data = JsonFileStore.Load(_paths.FinanceFile, () => new FinanceData());
        if (_data.Accounts == null) _data.Accounts = new List<AccountFinance>();
        if (_data.Recent == null) _data.Recent = new List<PaydayRecord>();
        if (_data.ArchivedKeys == null) _data.ArchivedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        else _data.ArchivedKeys = new HashSet<string>(_data.ArchivedKeys, StringComparer.OrdinalIgnoreCase);
        if (_data.HiddenAccountIds == null) _data.HiddenAccountIds = new HashSet<Guid>();
        if (_data.HiddenNicknames == null) _data.HiddenNicknames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        else _data.HiddenNicknames = new HashSet<string>(_data.HiddenNicknames, StringComparer.OrdinalIgnoreCase);
        if (_data.HiddenPaydays == null) _data.HiddenPaydays = new List<PaydayRecord>();
        // Reparatie unica: utilizatorul a resetat statisticile la 00:00 (azi), dar
        // payday-ul de la 01:00 nu a fost contabilizat. Il recuperam din jurnale,
        // doar pe cel de dupa reset, fara a readuce si zilele anterioare.
        if (!_data.PostResetRepairDone)
        {
            // Miezul noptii LOCALE, nu UTC: DateTime.Today e miezul noptii locale,
            // iar ToUniversalTime il face UTC corect (in Romania iarna = ziua precedenta 22:00Z).
            // Calculul anterior (UtcNow.Date.AddHours(-2)) dadea 00:00 UTC = 02:00 local
            // si aducea inapoi toate payday-urile de ieri.
            if (_data.StatsResetUtc == null)
                _data.StatsResetUtc = DateTime.Today.ToUniversalTime();
            ImportFromLogs();
            _data.PostResetRepairDone = true;
            _data.RestoreRepairDone = true;
        }
        // Reparatie pentru datele deja afectate de bug-ul de mai sus: cutoff-ul a fost
        // salvat o zi prea devreme (00:00 de ieri). Il mutam la miezul noptii curente,
        // stergem payday-urile vechi si reimportam numai ce e dupa reset.
        if (!_data.MidnightCutoffFixed && _data.StatsResetUtc != null)
        {
            var cutoff = _data.StatsResetUtc.Value;
            var todayLocalMidnightUtc = DateTime.Today.ToUniversalTime();
            if (cutoff < todayLocalMidnightUtc)
            {
                _data.StatsResetUtc = todayLocalMidnightUtc;
                _data.Recent.Clear();
                _data.ArchivedKeys.Clear();
                _data.HiddenPaydays.Clear();
                foreach (var a in _data.Accounts)
                {
                    a.Paydays = 0; a.TotalInterest = 0; a.TotalSalary = 0; a.TotalBonus = 0;
                    a.TotalTax = 0; a.TotalRent = 0; a.LastBalance = 0; a.LastPaydayUtc = null;
                    a.LifetimePaydays = 0; a.LifetimeInterest = 0; a.LifetimeSalary = 0;
                    a.LifetimeBonus = 0; a.LifetimeTax = 0; a.LifetimeRent = 0;
                }
                ImportFromLogs();
            }
            _data.MidnightCutoffFixed = true;
        }
        // Reparatie veche (daca nu s-a facut inca).
        if (!_data.RestoreRepairDone)
        {
            ImportFromLogs();
            _data.RestoreRepairDone = true;
        }
        // Initializam totalurile cumulative DIN datele existente inainte de orice import:
        // altfel inregistrarile deja prezente ar fi contabilizate de doua ori.
        MigrateLifetime();
        if (!_data.ImportDone || !_data.RepairDone || !_data.ThousandsRepairDone)
        {
            ImportFromLogs();
            _data.ImportDone = true;
            _data.RepairDone = true;
            _data.ThousandsRepairDone = true;
        }
        Normalize();
        RefreshLastBalances();
        Save();
    }

    public string LogDir => string.IsNullOrWhiteSpace(_settings.Settings.LogFolder)
        ? _paths.DefaultLogsDir : _settings.Settings.LogFolder!;

    /// <summary>Totalurile se RECALCULEAZA din inregistrari, nu se acumuleaza separat:
    /// astfel nu pot aparea sume duble dupa un import sau o resetare.</summary>
    public IReadOnlyList<AccountFinance> Accounts
    {
        get
        {
            lock (_gate)
            {
                var result = new List<AccountFinance>();
                foreach (var a in _data.Accounts)
                {
                    var copy = new AccountFinance { AccountId = a.AccountId, Nickname = a.Nickname };
                    // Totalurile cumulative sunt autoritative: Recent e doar o fereastra
                    // de 400 de inregistrari, nu intreaga istorie.
                    copy.Paydays = a.LifetimePaydays;
                    copy.TotalInterest = a.LifetimeInterest;
                    copy.TotalSalary = a.LifetimeSalary;
                    copy.TotalBonus = a.LifetimeBonus;
                    copy.TotalTax = a.LifetimeTax;
                    copy.TotalRent = a.LifetimeRent;
                    copy.LastBalance = a.LastBalance;
                    copy.LastPaydayUtc = a.LastPaydayUtc;
                    result.Add(copy);
                }
                return result.OrderByDescending(x => x.TotalInterest).ToList();
            }
        }
    }

    public event Action? Changed;

    /// <summary>Creeaza intrarea cu zero pentru conturile noi si actualizeaza numele
    /// dupa editare, ca un cont proaspat adaugat sa apara imediat in pagina Finante.</summary>
    public void EnsureAccounts(IEnumerable<Account> accounts)
    {
        lock (_gate)
        {
            foreach (var a in accounts)
            {
                // Daca un cont exista inca in lista principala si e conectat, nu mai
                // e „sters": il readucem in Finante (altfel payday-urile i se pierd).
                _data.HiddenAccountIds.Remove(a.Id);
                var entry = _data.Accounts.FirstOrDefault(x => x.AccountId == a.Id);
                if (entry == null)
                {
                    // Importul din loguri nu cunoaste Guid-ul: il legam dupa nickname.
                    entry = _data.Accounts.FirstOrDefault(x =>
                        x.AccountId == Guid.Empty &&
                        x.Nickname.Equals(a.Nickname, StringComparison.OrdinalIgnoreCase));
                    if (entry != null) entry.AccountId = a.Id;
                    else
                    {
                        entry = new AccountFinance { AccountId = a.Id, Nickname = a.Nickname };
                        _data.Accounts.Add(entry);
                    }
                }
                // Daca utilizatorul a redenumit contul, mutam si inregistrarile vechi:
                // altfel totalurile raman sub numele vechi si par 0 in pagina Finante.
                if (!entry.Nickname.Equals(a.Nickname, StringComparison.OrdinalIgnoreCase))
                {
                    var oldNickname = entry.Nickname;
                    foreach (var r in _data.Recent.Where(r => r.AccountId == a.Id ||
                            (r.AccountId == Guid.Empty && r.Nickname.Equals(oldNickname, StringComparison.OrdinalIgnoreCase))))
                        r.Nickname = a.Nickname;
                    var prefix = oldNickname + "|";
                    foreach (var key in _data.ArchivedKeys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        _data.ArchivedKeys.Remove(key);
                        _data.ArchivedKeys.Add(a.Nickname + key[oldNickname.Length..]);
                    }
                    entry.Nickname = a.Nickname;
                }
            }
        }
        Save();
    }

    /// <summary>Reincarca datele de pe disk (de exemplu dupa o restaurare de backup).</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _data = JsonFileStore.Load(_paths.FinanceFile, () => new FinanceData());
            if (_data.Accounts == null) _data.Accounts = new List<AccountFinance>();
            if (_data.Recent == null) _data.Recent = new List<PaydayRecord>();
            if (_data.ArchivedKeys == null) _data.ArchivedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            else _data.ArchivedKeys = new HashSet<string>(_data.ArchivedKeys, StringComparer.OrdinalIgnoreCase);
            if (_data.HiddenAccountIds == null) _data.HiddenAccountIds = new HashSet<Guid>();
            if (_data.HiddenNicknames == null) _data.HiddenNicknames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            else _data.HiddenNicknames = new HashSet<string>(_data.HiddenNicknames, StringComparer.OrdinalIgnoreCase);
            _pending.Clear();
            MigrateLifetime();
            Normalize();
            RefreshLastBalances();
        }
        Changed?.Invoke();
    }

    /// <summary>Adauga manual o intrare in Finante (fara cont SA-MP asociat).</summary>
    public AccountFinance? AddManual(string nickname)
    {
        nickname = nickname.Trim();
        if (nickname.Length == 0) return null;
        AccountFinance? entry = null;
        lock (_gate)
        {
            if (_data.Accounts.Any(a => a.Nickname.Equals(nickname, StringComparison.OrdinalIgnoreCase))) return null;
            entry = new AccountFinance { AccountId = Guid.NewGuid(), Nickname = nickname };
            _data.Accounts.Add(entry);
        }
        Save();
        Changed?.Invoke();
        return entry;
    }

    /// <summary>Sterge definitiv un cont din Finante (si ascunde intrarile care ar reveni din loguri).</summary>
    public void Remove(Guid accountId)
    {
        lock (_gate)
        {
            var entry = _data.Accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (entry == null) return;
            _data.HiddenAccountIds.Add(accountId);
            _data.HiddenNicknames.Add(entry.Nickname);
            _data.Accounts.Remove(entry);
            _data.Recent.RemoveAll(r => r.AccountId == accountId ||
                r.Nickname.Equals(entry.Nickname, StringComparison.OrdinalIgnoreCase));
            foreach (var key in _data.ArchivedKeys.Where(k => k.StartsWith(entry.Nickname + "|", StringComparison.OrdinalIgnoreCase)).ToList())
                _data.ArchivedKeys.Remove(key);
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>Readauga toate conturile sterse manual si aplica payday-urile care au
    /// sosit cat timp erau ascunse (in loc sa le piarda definitiv).</summary>
    public void RestoreAllHidden()
    {
        List<PaydayRecord> buffered;
        lock (_gate)
        {
            _data.HiddenAccountIds.Clear();
            _data.HiddenNicknames.Clear();
            buffered = _data.HiddenPaydays.ToList();
            _data.HiddenPaydays.Clear();
        }
        foreach (var r in buffered) Add(r, dedupe: true);
        Save();
        Changed?.Invoke();
    }

    public IReadOnlyList<PaydayRecord> Recent
    {
        get { lock (_gate) return _data.Recent.OrderByDescending(r => r.AtUtc).ToList(); }
    }

    public long TotalInterest { get { lock (_gate) return _data.Accounts.Sum(a => a.LifetimeInterest); } }

    private static bool Belongs(PaydayRecord r, AccountFinance a) =>
        (a.AccountId != Guid.Empty && r.AccountId == a.AccountId)
        || r.Nickname.Equals(a.Nickname, StringComparison.OrdinalIgnoreCase);

    /// <summary>Conversie unica de la varianta care recalcula totalurile din Recent:
    /// dupa taierea la 400 de inregistrari, sumele vechi se pierdeau definitiv.</summary>
    private void MigrateLifetime()
    {
        foreach (var a in _data.Accounts)
        {
            if (a.LifetimePaydays != 0) continue;
            var recs = _data.Recent.Where(r => Belongs(r, a)).ToList();
            if (recs.Count == 0) continue;
            a.LifetimePaydays = recs.Count;
            a.LifetimeInterest = recs.Sum(r => r.Interest);
            a.LifetimeSalary = recs.Sum(r => r.Salary);
            a.LifetimeBonus = recs.Sum(r => r.Bonus);
            a.LifetimeTax = recs.Sum(r => r.Tax);
            a.LifetimeRent = recs.Sum(r => r.Rent);
            var last = recs.OrderByDescending(r => r.AtUtc).First();
            a.LastBalance = last.BalanceAfter;
            a.LastPaydayUtc = last.AtUtc;
        }
    }

    /// <summary>Soldul afisat trebuie sa fie ultimul raportat de server, nu cel dintr-o
    /// inregistrare veche reimportata din loguri dupa ce totalurile au fost reparate.</summary>
    private void RefreshLastBalances()
    {
        foreach (var a in _data.Accounts)
        {
            var last = _data.Recent.Where(r => Belongs(r, a)).OrderByDescending(r => r.AtUtc).FirstOrDefault();
            if (last == null || (a.LastPaydayUtc != null && last.AtUtc < a.LastPaydayUtc.Value)) continue;
            a.LastBalance = last.BalanceAfter;
            a.LastPaydayUtc = last.AtUtc;
        }
    }

    /// <summary>Pastram o singura inregistrare per cont si ora (ceasul poate fi modificat,
    /// iar serverul poate retrimite block-ul la relogin). Pastreaza ultima varianta.</summary>
    private void Normalize()
    {
        lock (_gate)
        {
            var best = new Dictionary<string, PaydayRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in _data.Recent.OrderBy(r => r.AtUtc))
            {
                var key = Key(r);
                if (best.TryGetValue(key, out var old) && old.AtUtc > r.AtUtc) continue;
                best[key] = r;
            }
            _data.Recent = best.Values.OrderBy(r => r.AtUtc).ToList();
            // Stergem definitiv intrarile orfane: conturi importate demult, fara cont
            // in accounts.json si fara nicio inregistrare de payday.
            _data.Accounts.RemoveAll(a => a.AccountId == Guid.Empty &&
                !_data.Recent.Any(r => r.Nickname.Equals(a.Nickname, StringComparison.OrdinalIgnoreCase)));
            // Campurile vechi acumulate nu mai sunt folosite. LastBalance si
            // LastPaydayUtc raman: sunt actualizate in Add() si afisate in UI.
            foreach (var a in _data.Accounts)
            {
                a.Paydays = 0; a.TotalInterest = 0; a.TotalSalary = 0; a.TotalBonus = 0;
                a.TotalTax = 0; a.TotalRent = 0;
            }
        }
    }

    /// <summary>Sterge toate statisticile. Nu reimportam logurile dupa reset.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _data.Recent.Clear();
            _data.ArchivedKeys.Clear();
            foreach (var a in _data.Accounts)
            {
                a.Paydays = 0; a.TotalInterest = 0; a.TotalSalary = 0; a.TotalBonus = 0;
                a.TotalTax = 0; a.TotalRent = 0; a.LastBalance = 0; a.LastPaydayUtc = null;
                a.LifetimePaydays = 0; a.LifetimeInterest = 0; a.LifetimeSalary = 0;
                a.LifetimeBonus = 0; a.LifetimeTax = 0; a.LifetimeRent = 0;
            }
            _data.ImportDone = true;
            _data.RepairDone = true;
            // Marcam momentul resetului: logurile mai vechi nu se mai reimporta,
            // asa ca „reseteaza statistica" chiar inchide ziua anterioara.
            _data.StatsResetUtc = DateTime.UtcNow;
            _data.RestoreRepairDone = true; // nu mai readucem nimic din loguri dupa reset
            _pending.Clear();
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>Hranit cu fiecare ServerMessage primit de clientul headless.</summary>
    public void Apply(Guid accountId, string nickname, string text, DateTime atUtc)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        PaydayRecord? done = null;
        lock (_gate)
        {
            if (text.Contains("STATUT BANCAR", StringComparison.OrdinalIgnoreCase))
            {
                _pending[accountId] = new PaydayRecord { AtUtc = atUtc, AccountId = accountId, Nickname = nickname };
                return;
            }
            if (!_pending.TryGetValue(accountId, out var p)) return;

            if (TryMoney(text, "Plata", out var v)) p.Salary = v;
            if (TryMoney(text, "Bonus", out v)) p.Bonus = v;
            if (TryMoney(text, "Taxa", out v)) p.Tax = v;
            if (TryMoney(text, "Chirie", out v)) p.Rent = v;
            if (TryMoney(text, "Sold", out v)) p.BalanceBefore = v; // "Sold:" (inainte de dobanda)
            if (TryRate(text, out var rate)) p.InterestRate = rate;
            if (TryMoney(text, "Dobanda", out v)) p.Interest = v;
            if (TryMoney(text, "Sold curent", out v))
            {
                p.BalanceAfter = v;
                if (p.Nickname.Length == 0) p.Nickname = nickname;
                done = p;
                _pending.Remove(accountId);
            }
        }
        if (done != null) Add(done, dedupe: false);
    }

    private void Add(PaydayRecord record, bool dedupe)
    {
        lock (_gate)
        {
            var key = Key(record);
            // O cheie deja contabilizata (inregistrare iesita din Recent) nu trebuie
            // sa mai adauge o data dobanda daca serverul retrimite block-ul la relogin.
            if (_data.ArchivedKeys.Contains(key)) return;
            var old = _data.Recent.FirstOrDefault(r => Key(r) == key);
            if (old != null)
            {
                if (dedupe) return;
                _data.Recent.Remove(old); // inlocuim varianta veche a aceleiasi ore
            }
            // Conturile sterse manual nu trebuie sa reapara in tabel, dar payday-ul
            // primit cat timp e ascuns NU trebuie pierdut: il pastram intr-un buffer
            // si il aplicam cand utilizatorul apasa „Readuga toate".
            if (_data.HiddenAccountIds.Contains(record.AccountId) ||
                _data.HiddenNicknames.Contains(record.Nickname))
            {
                if (!_data.HiddenPaydays.Any(r => Key(r) == key)) _data.HiddenPaydays.Add(record);
                return;
            }

            var known = record.AccountId == Guid.Empty ? null
                : _data.Accounts.FirstOrDefault(a => a.AccountId == record.AccountId);
            if (known == null)
                known = _data.Accounts.FirstOrDefault(a =>
                    a.Nickname.Equals(record.Nickname, StringComparison.OrdinalIgnoreCase));
            if (known == null)
            {
                known = new AccountFinance { AccountId = record.AccountId, Nickname = record.Nickname };
                _data.Accounts.Add(known);
            }
            else
            {
                if (known.Nickname.Length == 0) known.Nickname = record.Nickname;
                // Nu suprascriem un Guid valid: astfel evitam AccountId-uri duplicate.
                if (known.AccountId == Guid.Empty && record.AccountId != Guid.Empty) known.AccountId = record.AccountId;
            }

            // Totalul cumulativ se mareste o singura data pe ora/cont. La inlocuirea
            // unei inregistrari adaugam doar diferenta, ca sa nu contam de doua ori.
            known.LifetimePaydays += old == null ? 1 : 0;
            known.LifetimeInterest += record.Interest - (old?.Interest ?? 0);
            known.LifetimeSalary += record.Salary - (old?.Salary ?? 0);
            known.LifetimeBonus += record.Bonus - (old?.Bonus ?? 0);
            known.LifetimeTax += record.Tax - (old?.Tax ?? 0);
            known.LifetimeRent += record.Rent - (old?.Rent ?? 0);
            if (known.LastPaydayUtc == null || record.AtUtc >= known.LastPaydayUtc.Value)
            {
                known.LastBalance = record.BalanceAfter;
                known.LastPaydayUtc = record.AtUtc;
            }

            _data.Recent.Add(record);
            // Recent e doar fereastra de afisare; sumele au fost deja contabilizate,
            // deci taierea celor mai vechi nu mai pierde din total.
            while (_data.Recent.Count > 400)
            {
                var oldest = _data.Recent.OrderBy(r => r.AtUtc).First();
                _data.ArchivedKeys.Add(Key(oldest));
                _data.Recent.Remove(oldest);
            }
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>O singura inregistrare per cont + ora, indiferent de valori.</summary>
    private static string Key(PaydayRecord r) => $"{r.Nickname}|{r.AtUtc:yyyyMMddHH}";

    private static bool TryMoney(string text, string label, out long value)
    {
        value = 0;
        var m = Regex.Match(text, Regex.Escape(label) + @"\s*:\s*(-?[\d,\.]+)\$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        var token = m.Groups[1].Value;
        // 1,234.56$ (US), 1.234,56$ (EU), dar si 9,193,786$ (US cu grupuri de mii).
        // Un simplu Replace(',', '.') strica sumele cu mai multi separatori.
        var lastComma = token.LastIndexOf(',');
        var lastDot = token.LastIndexOf('.');
        string raw;
        if (lastComma >= 0 && lastDot >= 0)
            raw = lastComma > lastDot ? token.Replace(".", "").Replace(',', '.') : token.Replace(",", "");
        else if (lastComma >= 0)
        {
            var parts = token.Split(',');
            raw = parts.Length == 2 && parts[1].Length is 1 or 2 && parts[0].Length <= 3
                ? parts[0] + "." + parts[1]   // 1,5
                : token.Replace(",", "");     // 9,193,786
        }
        else if (lastDot >= 0)
        {
            var parts = token.Split('.');
            raw = parts.Length == 2 && parts[1].Length is 1 or 2 && parts[0].Length <= 3
                ? token                        // 0.06
                : token.Replace(".", "");      // 1.234.567
        }
        else raw = token;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            value = (long)Math.Round(d);
            return true;
        }
        return false;
    }

    private static bool TryRate(string text, out double value)
    {
        value = 0;
        var m = Regex.Match(text, @"Rata dobanzii\s*:\s*([\d,\.]+)\s*%", RegexOptions.IgnoreCase);
        return m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'),
            NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Importa payday-urile din logurile deja existente (prima rulare).</summary>
    private void ImportFromLogs()
    {
        try
        {
            if (!Directory.Exists(LogDir)) return;
            foreach (var file in Directory.GetFiles(LogDir, "session-*.log"))
            {
                var fm = LogFile.Match(Path.GetFileName(file));
                if (!fm.Success || !DateTime.TryParseExact(fm.Groups["date"].Value, "yyyyMMdd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                var nick = fm.Groups["nick"].Value;
                PaydayRecord? pending = null;
                foreach (var line in File.ReadLines(file))
                {
                    var lm = LogLine.Match(line);
                    if (!lm.Success) continue;
                    var text = lm.Groups["text"].Value;
                    var local = day.AddHours(int.Parse(lm.Groups["h"].Value))
                                   .AddMinutes(int.Parse(lm.Groups["m"].Value))
                                   .AddSeconds(int.Parse(lm.Groups["s"].Value));
                    if (text.Contains("STATUT BANCAR", StringComparison.OrdinalIgnoreCase))
                    {
                        var utc = local.ToUniversalTime();
                        // Nu readucem payday-uri de dinainte de reset: utilizatorul a
                        // inchis ziua anterioara si vrea statistica doar de la 00:00.
                        if (_data.StatsResetUtc != null && utc < _data.StatsResetUtc.Value) { pending = null; continue; }
                        pending = new PaydayRecord { AtUtc = utc, Nickname = nick };
                        continue;
                    }
                    if (pending == null) continue;
                    if (TryMoney(text, "Plata", out var v)) pending.Salary = v;
                    if (TryMoney(text, "Bonus", out v)) pending.Bonus = v;
                    if (TryMoney(text, "Taxa", out v)) pending.Tax = v;
                    if (TryMoney(text, "Chirie", out v)) pending.Rent = v;
                    if (TryMoney(text, "Sold", out v)) pending.BalanceBefore = v;
                    if (TryRate(text, out var rate)) pending.InterestRate = rate;
                    if (TryMoney(text, "Dobanda", out v)) pending.Interest = v;
                    if (TryMoney(text, "Sold curent", out v))
                    {
                        pending.BalanceAfter = v;
                        Add(pending, dedupe: true);
                        pending = null;
                    }
                }
            }
        }
        catch { /* logurile sunt diagnostic; importul nu trebuie sa opreasca aplicatia */ }
    }

    public void Save()
    {
        try { JsonFileStore.Save(_paths.FinanceFile, _data); } catch { }
    }
}
