using System.IO.Compression;

namespace SampAccountManager.Services;

/// <summary>Backup/restaurare pentru conturi, servere, setari, finante si notite.
/// Parolele raman protejate prin DPAPI (valabile doar pe acelasi utilizator Windows).</summary>
public sealed class BackupService
{
    private readonly AppPaths _paths;

    /// <summary>Fisierele de date incluse in backup. Ordinea e si lista alba la restaurare.</summary>
    public static readonly string[] DataFiles =
    {
        "accounts.json", "servers.json", "settings.json", "vpn-profiles.json",
        "finance.json", "notes.json",
    };

    public BackupService(AppPaths paths) => _paths = paths;

    public string CreateBackup(string? targetZip = null)
    {
        var path = targetZip ?? Path.Combine(_paths.BackupsDir, $"backup-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in DataFiles)
        {
            var file = Path.Combine(_paths.DataDir, name);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (File.Exists(file))
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        var entry = zip.CreateEntry(name);
                        using var dest = entry.Open();
                        stream.CopyTo(dest);
                    }
                    break;
                }
                catch (IOException) when (attempt < 2) { System.Threading.Thread.Sleep(100); }
            }
        }
        return path;
    }

    /// <summary>Restaureaza dintr-un zip. Inainte face un backup automat al starii curente.</summary>
    public void Restore(string zipPath)
    {
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            if (!zip.Entries.Any(e => DataFiles.Contains(e.Name, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("Arhiva nu contine fisiere de date valide.");
        }
        CreateBackup(Path.Combine(_paths.BackupsDir, $"pre-restore-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip"));
        using var z = ZipFile.OpenRead(zipPath);
        foreach (var e in z.Entries)
        {
            var name = Path.GetFileName(e.Name);
            if (!DataFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue; // evitam path traversal
            e.ExtractToFile(Path.Combine(_paths.DataDir, name), overwrite: true);
        }
    }
}
