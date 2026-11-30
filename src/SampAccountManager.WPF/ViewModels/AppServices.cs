using System.Collections.ObjectModel;
using System.Reflection;
using SampAccountManager.Services;
using SampAccountManager.WPF.Infrastructure;

namespace SampAccountManager.WPF.ViewModels;

/// <summary>Radacina de compozitie: toate serviciile aplicatiei.</summary>
public sealed class AppServices
{
    public AppPaths Paths { get; }
    public SettingsService Settings { get; }
    public AccountRepository Accounts { get; }
    public ServerRepository Servers { get; }
    public VpnProfileRepository VpnProfiles { get; }
    public PiaService Pia { get; }
    public VpnService Vpn { get; }
    public LogService Logs { get; }
    public BackupService Backup { get; }
    public FinanceService Finance { get; }
    public SessionManager Sessions { get; }
    public UpdateService Updates { get; }
    public NotesService Notes { get; }
    public ObservableCollection<string> Activity { get; } = new();

    /// <param name="root">Folderul de instalare, trimis de launcher. Null = build portabil/dezvoltare.</param>
    public AppServices(string? root = null)
    {
        Paths = new AppPaths(root);
        Settings = new SettingsService(Paths);
        var protector = new DpapiPasswordProtector();
        Accounts = new AccountRepository(Paths, Settings, protector);
        Servers = new ServerRepository(Paths, Settings);
        VpnProfiles = new VpnProfileRepository(Paths, Settings, protector);
        Pia = new PiaService(Settings, protector);
        Vpn = new VpnService(Paths, Pia);
        Logs = new LogService(Settings);
        Backup = new BackupService(Paths);
        Finance = new FinanceService(Paths, Settings);
        Finance.EnsureAccounts(Accounts.Items);
        Sessions = new SessionManager(Paths, Logs, Settings, Accounts, VpnProfiles, Vpn, Finance);
        Notes = new NotesService(Paths);
        Updates = new UpdateService(Paths, Settings, AddActivity,
            Assembly.GetExecutingAssembly().GetName().Version?.ToString());
        // Update-ul nu recreeaza scurtaturile: le actualizam iconul o data pe versiune.
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "";
        if (!string.Equals(Settings.Settings.ShortcutIconVersion, version, StringComparison.Ordinal))
        {
            var fixedCount = ShortcutIconFix.Apply(Paths.Root is { Length: > 0 } ? System.IO.Path.Combine(Paths.Root, "SampAccountManager.exe") : "", AddActivity);
            Settings.Settings.ShortcutIconVersion = version;
            Settings.Touch();
            if (fixedCount > 0) AddActivity($"Icon actualizat pe {fixedCount} scurtatura(scurtaturi).");
        }
        var removed = Updates.CleanupOldVersions();
        if (removed.Count > 0) AddActivity("Versiuni vechi sterse: " + string.Join(", ", removed));
    }

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return; // App.OnExit si fereastra pot chema ambele Dispose()
        _disposed = true;
        Sessions.Dispose();
        Vpn.Dispose();
        Finance.Save();
        if (VpnProfiles.Dirty) VpnProfiles.Save();
        Notes.Save();
    }

    public void AddActivity(string text)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {text}";
        UiThread.Post(() =>
        {
            Activity.Insert(0, line);
            while (Activity.Count > 100) Activity.RemoveAt(Activity.Count - 1);
        });
        Logs.Append("activity", line);
    }
}
