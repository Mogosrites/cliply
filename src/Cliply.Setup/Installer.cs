using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using Microsoft.Win32;

namespace Cliply.Setup;

internal sealed record InstallOptions(string Folder, bool DesktopShortcut, bool Autostart, bool Launch);

/// <summary>Per-user installation (no administrator rights): extract, shortcuts, autostart, uninstall entry.</summary>
internal static class Installer
{
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Cliply";
    public const string MarkerFile = "cliply.installed";

    public static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public static string DefaultFolder =>
        (Registry.CurrentUser.OpenSubKey(UninstallKey)?.GetValue("InstallLocation") as string) is { Length: > 0 } existing
            ? existing
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Cliply");

    public static bool HasPayload => Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") != null;

    /// <summary>Cliply is already installed (an update): the earlier choices are kept as defaults.</summary>
    public static bool IsUpdate => Registry.CurrentUser.OpenSubKey(UninstallKey)?.GetValue("InstallLocation") is string { Length: > 0 };

    public static bool AutostartEnabled =>
        Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")?.GetValue("Cliply") != null;

    public static bool DesktopShortcutExists =>
        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Cliply.lnk"));

    /// <summary>Default for "start with Windows": on for a new installation, unchanged for an update.</summary>
    public static bool DefaultAutostart => !IsUpdate || AutostartEnabled;

    /// <summary>Default for the desktop shortcut: on for a new installation, unchanged for an update.</summary>
    public static bool DefaultDesktopShortcut => !IsUpdate || DesktopShortcutExists;

    /// <summary>The actual program folder: always ends in "Cliply".</summary>
    public static string ResolveFolder(string folder)
    {
        folder = Path.GetFullPath(folder).TrimEnd('\\');
        return Path.GetFileName(folder).Equals("Cliply", StringComparison.OrdinalIgnoreCase) ? folder : Path.Combine(folder, "Cliply");
    }

    /// <summary>Version written by the installer into the program folder (null if unknown).</summary>
    public static string? ReadInstalledVersion(string folder)
    {
        try { string marker = Path.Combine(folder, MarkerFile); return File.Exists(marker) ? File.ReadAllText(marker).Trim() : null; }
        catch { return null; }
    }

    public static void SetDisplayVersion(string version)
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
        key?.SetValue("DisplayVersion", version);
    }

    public static void Install(InstallOptions o, IProgress<(double Fraction, string Text)> progress)
    {
        string folder = ResolveFolder(o.Folder);

        progress.Report((0.02, Text("Laufendes Cliply wird beendet …", "Closing running Cliply …")));
        StopRunningCliply();

        Directory.CreateDirectory(folder);
        if (File.Exists(Path.Combine(folder, MarkerFile)))
        {
            progress.Report((0.04, Text("Alte Version wird entfernt …", "Removing previous version …")));
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) TryDelete(f);
        }

        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
                             ?? throw new InvalidOperationException("Installationsdaten fehlen (payload.zip)."))
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            long total = zip.Entries.Sum(e => e.Length), done = 0;
            foreach (var entry in zip.Entries)
            {
                string target = Path.GetFullPath(Path.Combine(folder, entry.FullName));
                if (!target.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue; // zip-slip guard
                if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                done += entry.Length;
                progress.Report((0.05 + 0.85 * done / Math.Max(1, total), Text("Dateien werden kopiert …", "Copying files …")));
            }
        }
        File.WriteAllText(Path.Combine(folder, MarkerFile), Version);

        string exe = Path.Combine(folder, "Cliply.exe");
        if (!File.Exists(exe)) throw new InvalidOperationException("Cliply.exe fehlt in den Installationsdaten.");

        progress.Report((0.92, Text("Verknüpfungen werden erstellt …", "Creating shortcuts …")));
        CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Cliply.lnk"), exe, folder);
        string desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Cliply.lnk");
        if (o.DesktopShortcut) CreateShortcut(desktopLink, exe, folder);
        else TryDelete(desktopLink);

        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
        {
            if (o.Autostart) run.SetValue("Cliply", $"\"{exe}\" --background");
            else run.DeleteValue("Cliply", false);
        }

        progress.Report((0.96, Text("Wird registriert …", "Registering …")));
        long sizeKb = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024;
        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey, true))
        {
            key.SetValue("DisplayName", "Cliply");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "Cliply");
            key.SetValue("DisplayIcon", $"\"{exe}\",0");
            key.SetValue("InstallLocation", folder);
            key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{exe}\" --uninstall --silent");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, sizeKb), RegistryValueKind.DWord);
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        }
        progress.Report((1.0, Text("Cliply wurde erfolgreich installiert.", "Cliply was installed successfully.")));
    }

    public static string InstalledExe(string folder)
    {
        folder = Path.GetFullPath(folder);
        if (!Path.GetFileName(folder.TrimEnd('\\')).Equals("Cliply", StringComparison.OrdinalIgnoreCase)) folder = Path.Combine(folder, "Cliply");
        return Path.Combine(folder, "Cliply.exe");
    }

    public static void StopRunningCliply()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", $"Cliply.Control.{Environment.UserName}", PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(1000);
            using var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            w.WriteLine("quit");
        }
        catch { /* not running */ }
        var deadline = DateTime.Now.AddSeconds(8);
        while (DateTime.Now < deadline && Process.GetProcessesByName("Cliply").Length > 0) Thread.Sleep(200);
        foreach (var p in Process.GetProcessesByName("Cliply")) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
    }

    private static void CreateShortcut(string path, string target, string workingDir)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell fehlt");
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = target;
            link.WorkingDirectory = workingDir;
            link.IconLocation = target + ",0";
            link.Description = "Cliply – Instant Replay";
            link.Save();
        }
        catch (Exception ex) { Debug.WriteLine($"Shortcut {path}: {ex.Message}"); }
    }

    private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch { } }

    public static bool German => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
    public static string Text(string de, string en) => German ? de : en;
}
