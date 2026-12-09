using SampAccountManager.Models;
using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class FinancePayday10Test
{
    private static void FeedPayday(FinanceService finance, Guid id, string nick, DateTime at, long interest)
    {
        finance.Apply(id, nick, "|___ STATUT BANCAR ___|", at);
        finance.Apply(id, nick, "Plata: 319$    Bonus: 159$", at);
        finance.Apply(id, nick, "Taxa: -1$   Chirie: -0$", at);
        finance.Apply(id, nick, "Sold: 9,417,428$", at);
        finance.Apply(id, nick, "Rata dobanzii: 0.06%", at);
        finance.Apply(id, nick, $"Dobanda: {interest:N0}$", at);
        finance.Apply(id, nick, "Sold curent: 9,423,073$", at);
    }

    [Fact]
    public void HiddenAccountPaydayIsBufferedAndAppliedOnRestore()
    {
        var root = Path.Combine(Path.GetTempPath(), "sam-payday10-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var protector = new DpapiPasswordProtector();
            var accounts = new AccountRepository(paths, settings, protector);
            var acc = accounts.Add("Koda", "p", "");
            var finance = new FinanceService(paths, settings);
            finance.EnsureAccounts(accounts.Items);

            // Contul e sters din Finante (ascuns) cand soseeste payday-ul
            finance.Remove(acc.Id);
            var at = new DateTime(2026, 12, 9, 23, 0, 9, DateTimeKind.Utc);
            FeedPayday(finance, acc.Id, "Koda", at, 5646);
            Assert.Empty(finance.Recent); // ascuns -> buffer, nu in totaluri

            // Utilizatorul apasa „Readuga toate": payday-ul trebuie recuperat
            finance.RestoreAllHidden();
            Assert.Single(finance.Recent);
            Assert.Equal(5646, finance.Accounts.First(a => a.Nickname == "Koda").TotalInterest);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }
}
