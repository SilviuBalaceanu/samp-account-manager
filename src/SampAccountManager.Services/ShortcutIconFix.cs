using System.Reflection;
using System.Runtime.Versioning;

namespace SampAccountManager.Services;

/// <summary>
/// Actualizeaza iconul scurtaturilor deja create (Desktop / Start Menu) dupa un update.
/// Update-ul nu recreeaza scurtaturile, deci Windows continua sa foloseasca iconul
/// vechi al launcherului pana il schimbam explicit aici.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ShortcutIconFix
{
    private const string ShortcutName = "SA-MP Account Manager";

    /// <summary>Intoarce numarul de scurtaturi actualizate.</summary>
    public static int Apply(string iconPath, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(iconPath)) return 0;
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return 0;

        object shell;
        try { shell = Activator.CreateInstance(type)!; }
        catch { return 0; }

        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
        };

        var count = 0;
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var lnk in Directory.GetFiles(folder, "*.lnk"))
                {
                    if (!Path.GetFileNameWithoutExtension(lnk).Contains(ShortcutName, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var sc = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                        if (sc == null) continue;
                        sc.GetType().InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc,
                            new object[] { iconPath + ",0" });
                        sc.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                        count++;
                        log?.Invoke("Icon actualizat: " + Path.GetFileName(lnk));
                    }
                    catch { }
                }
            }
            catch { }
        }
        return count;
    }
}
