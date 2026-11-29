using System.IO.Compression;
using SampAccountManager.Models;
using SampAccountManager.Services;
using Xunit;

namespace SampAccountManager.Tests;

public sealed class BackupAndNotesTests
{
    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "sam-backup-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void BackupContainsFinanceAndNotesAndRestoreBringsThemBack()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsService(paths);
            var protector = new DpapiPasswordProtector();
            var accounts = new AccountRepository(paths, settings, protector);
            accounts.Add("BackupUser", "parola", "");
            var finance = new FinanceService(paths, settings);
            finance.EnsureAccounts(accounts.Items);
            var notes = new NotesService(paths);
            var note = notes.Add("Test", "Continut de test");

            var zip = new BackupService(paths).CreateBackup();
            using (var z = ZipFile.OpenRead(zip))
            {
                var names = z.Entries.Select(e => e.Name).ToList();
                Assert.Contains("finance.json", names);
                Assert.Contains("notes.json", names);
                Assert.Contains("accounts.json", names);
            }

            // Stergem datele, apoi restauram.
            File.Delete(paths.NotesFile);
            notes.Reload();
            Assert.Empty(notes.Items);

            new BackupService(paths).Restore(zip);
            notes.Reload();
            Assert.Contains(notes.Items, n => n.Id == note.Id && n.Text == "Continut de test");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void NotesPersistAcrossRestart()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var first = new NotesService(paths);
            var n = first.Add("Titlu", "Text");
            first.Update(n.Id, "Titlu schimbat", "Text nou", true);

            var second = new NotesService(paths);
            var loaded = second.Items.FirstOrDefault(x => x.Id == n.Id);
            Assert.NotNull(loaded);
            Assert.Equal("Titlu schimbat", loaded.Title);
            Assert.Equal("Text nou", loaded.Text);
            Assert.True(loaded.Pinned);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }
}
