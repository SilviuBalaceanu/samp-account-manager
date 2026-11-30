using SampAccountManager.Models;
using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class FinanceServiceTests
{
    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "sam-finance-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RemovedAccountDoesNotComeBackUntilRestored()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var protector = new DpapiPasswordProtector();
            var accounts = new AccountRepository(paths, settings, protector);
            var acc = accounts.Add("RealAcc", "parola", "");

            var finance = new FinanceService(paths, settings);
            finance.EnsureAccounts(accounts.Items);
            Assert.Contains(finance.Accounts, a => a.Nickname == "RealAcc");

            finance.Remove(acc.Id);
            Assert.DoesNotContain(finance.Accounts, a => a.Nickname == "RealAcc");

            // Stergerea reala inseamna ca dispare si din lista de conturi; un cont
            // care ramane in Accounts e considerat activ si e readus in Finante.
            accounts.Remove(acc);
            var reinvented = new FinanceService(paths, settings);
            reinvented.EnsureAccounts(accounts.Items);
            Assert.False(reinvented.Accounts.Any(a => a.Nickname == "RealAcc"),
                "contul sters manual nu trebuie readaugat automat la pornire");

            reinvented.RestoreAllHidden();
            accounts.Add("RealAcc", "parola", ""); // contul e din nou in lista
            var afterRestore = new FinanceService(paths, settings);
            afterRestore.EnsureAccounts(accounts.Items);
            Assert.Contains(afterRestore.Accounts, a => a.Nickname == "RealAcc");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void ManualEntryIsAddedAndCanBeRemoved()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var finance = new FinanceService(paths, settings);

            var entry = finance.AddManual("ContManual");
            Assert.NotNull(entry);
            Assert.Contains(finance.Accounts, a => a.Nickname == "ContManual");
            Assert.Null(finance.AddManual("contmanual")); // duplicate, case-insensitive

            finance.Remove(entry.AccountId);
            Assert.DoesNotContain(finance.Accounts, a => a.Nickname == "ContManual");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }
}
