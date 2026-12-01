using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Cliply.Core.Platform;
using Cliply.Core.Settings;
using Microsoft.Win32;

namespace Cliply.App;

/// <summary>
/// "Cliply.exe --uninstall" (registered as UninstallString by the installer): removes shortcuts,
/// autostart and the uninstall entry, optionally settings/logs, then deletes the program folder.
/// Clips are never deleted.
/// </summary>
internal static class Uninstaller
{
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Cliply";
    public const string MarkerFile = "cliply.installed";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);
    private const uint MB_YESNO = 0x4, MB_ICONQUESTION = 0x20, MB_ICONINFORMATION = 0x40, MB_DEFBUTTON2 = 0x100;
    private const int IDYES = 6;

    public static int Run(bool silent)
    {
        bool de = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
        if (!silent && MessageBoxW(IntPtr.Zero,
                de ? "Cliply wirklich deinstallieren?\n\nDeine gespeicherten Clips bleiben erhalten." : "Uninstall Cliply?\n\nYour saved clips are kept.",
                "Cliply", MB_YESNO | MB_ICONQUESTION) != IDYES)
            return 1;
        bool removeData = !silent && MessageBoxW(IntPtr.Zero,
            de ? "Auch Einstellungen, Protokolle und Vorschaubilder entfernen?" : "Also remove settings, logs and thumbnails?",
            "Cliply", MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2) == IDYES;

        StopRunningInstance();
        Autostart.Set(false, "");
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Cliply.lnk"));
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Cliply.lnk"));
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }
        if (removeData)
        {
            TryDeleteDir(SettingsStore.AppDataDirectory);
            TryDeleteDir(SettingsStore.LocalDataDirectory);
        }

        // Delete the program folder after this process has exited – only if it is an installed copy.
        string dir = AppContext.BaseDirectory.TrimEnd('\\');
        if (File.Exists(Path.Combine(dir, MarkerFile)) && Path.GetFileName(dir).Equals("Cliply", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{dir}\"")
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            });
        }
        if (!silent)
            MessageBoxW(IntPtr.Zero, de ? "Cliply wurde deinstalliert." : "Cliply has been uninstalled.", "Cliply", MB_ICONINFORMATION);
        return 0;
    }

    private static void StopRunningInstance()
    {
        CommandServer.Send("quit", 2000);
        var deadline = DateTime.Now.AddSeconds(6);
        int self = Environment.ProcessId;
        while (DateTime.Now < deadline)
        {
            var others = Process.GetProcessesByName("Cliply").Where(p => p.Id != self).ToList();
            if (others.Count == 0) return;
            Thread.Sleep(200);
        }
        foreach (var p in Process.GetProcessesByName("Cliply").Where(p => p.Id != self))
        {
            try { p.Kill(); } catch { }
        }
    }

    private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch { } }
    private static void TryDeleteDir(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
}
