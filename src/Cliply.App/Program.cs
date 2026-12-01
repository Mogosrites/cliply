using Cliply.Core.Diagnostics;
using Cliply.Core.Platform;
using Cliply.Core.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Cliply.App;

/// <summary>
/// Custom entry point: forwards command-line actions (e.g. --save-clip from a Stream Deck)
/// to the running instance and enforces a single instance per user session.
/// </summary>
public static class Program
{
    private static readonly string[] ForwardedCommands =
        ["--save-clip", "--toggle-pause", "--pause", "--resume", "--start", "--stop", "--toggle-recording", "--clip-length", "--cycle-length", "--toggle-voice", "--voice-on", "--voice-off", "--status", "--show", "--quit"];

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            return Uninstaller.Run(silent: args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase)));

        string? command = args.FirstOrDefault(a => ForwardedCommands.Contains(a, StringComparer.OrdinalIgnoreCase));
        using var instance = new SingleInstance();

        if (command != null)
        {
            string forwarded = command.TrimStart('-');
            int idx = Array.FindIndex(args, a => a.Equals(command, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out int n)) forwarded += " " + n;
            if (forwarded == "save-clip") forwarded = "save";
            if (!instance.IsFirst)
            {
                string? reply = CommandServer.Send(forwarded, 15000);
                if (command.Equals("--status", StringComparison.OrdinalIgnoreCase)) Console.WriteLine(reply ?? "not running");
                return reply?.StartsWith("error", StringComparison.Ordinal) == true ? 1 : 0;
            }
            if (!command.Equals("--start", StringComparison.OrdinalIgnoreCase) && !command.Equals("--show", StringComparison.OrdinalIgnoreCase))
                return 2; // nothing running that could execute the command
        }
        else if (!instance.IsFirst)
        {
            CommandServer.Send("show");
            return 0;
        }

        Log.Initialize(Path.Combine(SettingsStore.LocalDataDirectory, "logs"));
        Log.Info("App", $"Cliply {typeof(Program).Assembly.GetName().Version} starting (args: {string.Join(' ', args)}) on Windows {Environment.OSVersion.Version}");
        // Privacy: should Cliply ever crash, a Windows error report must not contain memory contents –
        // the replay buffer (screen and sound) lives in memory.
        try { WerSetFlags(WerFaultReportingFlagNoHeap); } catch (Exception ex) { Log.Warn("App", $"WerSetFlags failed: {ex.Message}"); }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("App", "Unhandled exception", e.ExceptionObject as Exception);
            Log.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("App", "Unobserved task exception", e.Exception);
            e.SetObserved();
        };

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(args);
        });
        return 0;
    }

    /// <summary>WER_FAULT_REPORTING_FLAG_NOHEAP: crash reports of this process contain no heap memory.</summary>
    private const uint WerFaultReportingFlagNoHeap = 1;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", PreserveSig = false)]
    private static extern void WerSetFlags(uint flags);
}
