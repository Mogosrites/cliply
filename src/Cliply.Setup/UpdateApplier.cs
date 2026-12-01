using System.ComponentModel;
using System.Diagnostics;

namespace Cliply.Setup;

/// <summary>
/// Update mode, started by Cliply itself ("/S /update"): keeps the installed version aside, installs the new
/// one and starts it. If Windows does not let the new version run (e.g. Smart App Control blocks unsigned
/// programs) or it ends right away, the previous version is restored and started again – an update can never
/// leave you without a working Cliply. Steps are written to %LOCALAPPDATA%\Cliply\logs\update.log.
/// </summary>
internal static class UpdateApplier
{
    public static int Run(InstallOptions options, bool simulateFailure)
    {
        string folder = Installer.ResolveFolder(options.Folder);
        string backup = folder + ".previous";
        string? previousVersion = Installer.ReadInstalledVersion(folder);
        Log($"update {previousVersion ?? "?"} -> {Installer.Version} in {folder}");

        Installer.StopRunningCliply();
        TryDeleteDirectory(backup);

        bool hadInstall = File.Exists(Path.Combine(folder, "Cliply.exe"));
        if (hadInstall)
        {
            var moveError = Retry(() => Directory.Move(folder, backup));
            if (moveError != null)
            {
                // A file or the folder is in use (e.g. open in Explorer) – change nothing, keep the current version.
                Log($"could not set the current version aside: {moveError}");
                StartCliply(folder, $"--background --update-failed \"{Clean(moveError)}\"");
                return 3;
            }
        }

        string? failure;
        try
        {
            Installer.Install(options, new Progress<(double, string)>());
            failure = simulateFailure
                ? "Test: blockierter Start simuliert"
                : StartAndWatch(folder, $"--background --updated {Installer.Version}");
        }
        catch (Exception ex) { failure = ex.Message; }

        if (failure == null)
        {
            Log("new version is running - update complete");
            TryDeleteDirectory(backup);
            return 0;
        }

        Log($"update failed: {failure}");
        if (!hadInstall) return 2;
        foreach (var p in Process.GetProcessesByName("Cliply")) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
        var restoreError = Retry(() =>
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.Move(backup, folder);
        });
        if (restoreError != null) { Log($"restore failed: {restoreError}"); return 4; }
        if (previousVersion != null) Installer.SetDisplayVersion(previousVersion);
        Log($"restored version {previousVersion}");
        StartCliply(folder, $"--background --update-failed \"{Clean(failure)}\"");
        return 2;
    }

    /// <summary>Starts the new version; null = it is running, otherwise the reason why not.</summary>
    private static string? StartAndWatch(string folder, string arguments)
    {
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(Path.Combine(folder, "Cliply.exe"), arguments)
                { UseShellExecute = false, WorkingDirectory = folder })!;
        }
        catch (Win32Exception ex) { return $"Windows hat die neue Version blockiert ({ex.Message})"; }
        // a blocked library or a crash ends the new version within seconds
        return process.WaitForExit(12_000) ? $"Die neue Version wurde sofort beendet (Code {process.ExitCode})" : null;
    }

    private static void StartCliply(string folder, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(folder, "Cliply.exe"), arguments) { UseShellExecute = false, WorkingDirectory = folder });
        }
        catch (Exception ex) { Log($"could not start Cliply: {ex.Message}"); }
    }

    /// <summary>Virus scanners may briefly hold new files – try a few times.</summary>
    private static string? Retry(Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { action(); return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5) return ex.Message;
                Thread.Sleep(1000);
            }
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) { Log($"could not delete {dir}: {ex.Message}"); }
    }

    private static string Clean(string s) => (s.Length > 200 ? s[..200] : s).Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');

    private static void Log(string line)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cliply", "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "update.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch { }
    }
}
