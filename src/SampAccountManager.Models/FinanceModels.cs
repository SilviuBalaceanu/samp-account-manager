namespace SampAccountManager.Models;

/// <summary>Un payday asa cum l-a raportat serverul (B-Zone: la fiecare ora exacta).</summary>
public sealed class PaydayRecord
{
    public DateTime AtUtc { get; set; }
    public Guid AccountId { get; set; }
    public string Nickname { get; set; } = "";
    public long Salary { get; set; }
    public long Bonus { get; set; }
    public long Tax { get; set; }
    public long Rent { get; set; }
    public long BalanceBefore { get; set; }
    public double InterestRate { get; set; }
    public long Interest { get; set; }
    public long BalanceAfter { get; set; }
}

/// <summary>Totaluri pe cont, folosite de pagina Finante.</summary>
public sealed class AccountFinance
{
    public Guid AccountId { get; set; }
    public string Nickname { get; set; } = "";
    public int Paydays { get; set; }
    public long TotalInterest { get; set; }
    public long TotalSalary { get; set; }
    public long TotalBonus { get; set; }
    public long TotalTax { get; set; }
    public long TotalRent { get; set; }
    public long LastBalance { get; set; }
    public DateTime? LastPaydayUtc { get; set; }

    /// <summary>Totaluri pe toata durata de viata. Sunt autoritative: lista Recent e limitata
    /// la 400 de inregistrari pentru afisare, dar aceste sume nu se pierd la taiere.</summary>
    public int LifetimePaydays { get; set; }
    public long LifetimeInterest { get; set; }
    public long LifetimeSalary { get; set; }
    public long LifetimeBonus { get; set; }
    public long LifetimeTax { get; set; }
    public long LifetimeRent { get; set; }
}

public sealed class FinanceData
{
    public List<AccountFinance> Accounts { get; set; } = new();
    public List<PaydayRecord> Recent { get; set; } = new();
    /// <summary>Cheile payday-urilor deja contabilizate in totaluri, dar iesite din Recent.</summary>
    public HashSet<string> ArchivedKeys { get; set; } = new();
    /// <summary>Dupa reset nu reimportam logurile, altfel statisticile reapar.</summary>
    public bool ImportDone { get; set; }
    /// <summary>O singura reparatie: reimporta din loguri payday-urile taiete de limita veche.</summary>
    public bool RepairDone { get; set; }
    /// <summary>Conturi sterse manual din Finante; nu mai sunt re-adaugate automat.</summary>
    public HashSet<Guid> HiddenAccountIds { get; set; } = new();
    /// <summary>Nickname-uri sterse manual (pentru importul din loguri, unde Guid-ul e gol).</summary>
    public HashSet<string> HiddenNicknames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Repara o singura data payday-urile respinse de parserul cu grupuri de mii.</summary>
    public bool ThousandsRepairDone { get; set; }
    /// <summary>Payday-uri primite cat contul era ascuns din Finante; se aplica la restore.</summary>
    public List<PaydayRecord> HiddenPaydays { get; set; } = new();
    /// <summary>O singura reparatie: reimporta din loguri payday-urile pierdute cat conturile erau ascunse.</summary>
    public bool RestoreRepairDone { get; set; }
    /// <summary>Data/ora resetului statisticilor. Payday-urile din loguri mai vechi de aici
    /// nu se mai reimporta — „reseteaza statistica" inchide ziua anterioara.</summary>
    public DateTime? StatsResetUtc { get; set; }
    /// <summary>Reparatie unica: importa doar payday-urile de dupa ultimul reset (ora 01:00).</summary>
    public bool PostResetRepairDone { get; set; }
    /// <summary>Reparatie unica: corecteaza cutoff-ul de miezul noptii gresit cu o zi.</summary>
    public bool MidnightCutoffFixed { get; set; }
}
