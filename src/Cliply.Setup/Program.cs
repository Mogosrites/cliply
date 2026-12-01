namespace Cliply.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Silent mode for automation: Cliply-Setup.exe /S [/D=folder] [/desktop|/nodesktop] [/autostart|/noautostart]
        // Without a switch, a new installation gets both; an update keeps the current state.
        // "/S /update" is used by Cliply's in-app update (with automatic return to the previous version if the
        // new one cannot start); "/simulatefail" tests that path.
        if (args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase)))
        {
            bool Has(string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);
            string folder = args.FirstOrDefault(a => a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))?[3..] is { Length: > 0 } d
                ? d : Installer.DefaultFolder;
            var options = new InstallOptions(folder,
                DesktopShortcut: Has("/nodesktop") ? false : Has("/desktop") || Installer.DefaultDesktopShortcut,
                Autostart: Has("/noautostart") ? false : Has("/autostart") || Installer.DefaultAutostart,
                Launch: false);
            if (Has("/update")) return UpdateApplier.Run(options, simulateFailure: Has("/simulatefail"));
            try
            {
                Installer.Install(options, new Progress<(double, string)>());
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
        return 0;
    }
}
