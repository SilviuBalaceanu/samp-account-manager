using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SampAccountManager.WPF;

public partial class App : Application
{
    /// <summary>Folderul de instalare trimis de launcher prin --root. Null = build portabil.</summary>
    public static string? InstallRoot { get; private set; }

    public static string? ParseInstallRoot(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--root", StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        InstallRoot = ParseInstallRoot(e.Args);
        DispatcherUnhandledException += OnUnhandled;
        // Handlerul de Dispatcher NU prinde exceptiile de pe thread-uri de background:
        // acelea terminau procesul fara niciun mesaj (crash-ul din WireGuardTunnel).
        AppDomain.CurrentDomain.UnhandledException += (_, a) => LogCrash("UnhandledException", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => LogCrash("UnobservedTaskException", a.Exception);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Demonteaza tunelurile WireGuard ramase, ca sa nu ramana VPN activ dupa inchidere.
        (MainWindow?.DataContext as ViewModels.ShellViewModel)?.Services.Dispose();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("DispatcherUnhandledException", e.Exception);
        MessageBox.Show("Eroare neasteptata:\n" + e.Exception.Message, "SA-MP Account Manager", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void LogCrash(string source, Exception? ex)
    {
        if (ex == null) return;
        try
        {
            // In instalarea versionata, AppContext.BaseDirectory e versions\<v>\,
            // care se sterge la update -> crash.log s-ar pierde. Scriem in radacina.
            var dir = Path.Combine(InstallRoot ?? AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\n---\n");
        }
        catch { }
    }
}
