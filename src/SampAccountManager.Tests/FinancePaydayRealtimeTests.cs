using SampAccountManager.Models;
using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class FinancePaydayRealtimeTests
{
    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "sam-payday-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RealPaydayBlockIsRecorded()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var protector = new DpapiPasswordProtector();
            var accounts = new AccountRepository(paths, settings, protector);
            var acc = accounts.Add("Varo", "parola", "");
            var finance = new FinanceService(paths, settings);
            finance.EnsureAccounts(accounts.Items);

            var at = new DateTime(2026, 11, 30, 17, 0, 5, DateTimeKind.Utc);
            finance.Apply(acc.Id, "Varo", "|___ STATUT BANCAR ___|", at);
            finance.Apply(acc.Id, "Varo", "Plata: 263$    Bonus: 131$", at);
            finance.Apply(acc.Id, "Varo", "Taxa: -1$   Chirie: -0$", at);
            finance.Apply(acc.Id, "Varo", "Sold: 9,193,786$", at);
            finance.Apply(acc.Id, "Varo", "Rata dobanzii: 0.06%", at);
            finance.Apply(acc.Id, "Varo", "Dobanda: 5,514$", at);
            finance.Apply(acc.Id, "Varo", "|--------------------------------------|", at);
            finance.Apply(acc.Id, "Varo", "Sold curent: 9,199,299$", at);

            Assert.Contains(finance.Accounts, a => a.Nickname == "Varo" && a.Paydays == 1 && a.TotalInterest == 5514);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }
}
