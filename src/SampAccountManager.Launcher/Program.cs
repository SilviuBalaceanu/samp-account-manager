using System.Diagnostics;
using System.Windows.Forms;

namespace SampAccountManager.Launcher;

/// <summary>
/// Punctul de intrare instalat. Nu se schimba la update: citeste current.txt si porneste
/// exe-ul versiunii curente din versions/&lt;versiune&gt;/. Evita suprascrierea unui exe in rulare.
/// </summary>
internal static class Program
{
    private const string AppExeName = "SampAccountManager.App.exe";

    [STAThread]
    private static int Main(string[] args)
    {
        var root = AppContext.BaseDirectory;
        var versionFile = Path.Combine(root, "current.txt");
        var version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "";

        string? exe = null;
        if (version.Length > 0)
        {
            var candidate = Path.Combine(root, "versions", version, AppExeName);
            if (File.Exists(candidate)) exe = candidate;
        }
        // Calea portabila/dezvoltare (fara current.txt): ruleaza exe-ul aplicatiei
        // de langa launcher. In instalare NU folosim acest fallback, altfel am
        // putea reporni chiar launcherul (in cazul unui folder de versiune lipsa).
        if (exe == null && version.Length == 0)
        {
            var portable = Path.Combine(root, AppExeName.Replace(".App", ""));
            if (File.Exists(portable) &&
                !string.Equals(Path.GetFullPath(portable), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                exe = portable;
        }
        if (exe == null)
        {
            Error($"Nu am gasit aplicatia instalata.\nAsteptat: {Path.Combine(root, "versions", version, AppExeName)}");
            return 1;
        }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? root,
        };
        psi.ArgumentList.Add("--root");
        psi.ArgumentList.Add(root);
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var p = Process.Start(psi);
            if (p == null) return 1;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            Error("Nu am putut porni aplicatia: " + ex.Message);
            return 1;
        }
    }

    private static void Error(string message) =>
        MessageBox.Show(message, "SA-MP Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
}
