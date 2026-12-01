using Cliply.App.Infrastructure;
using Cliply.Core.Diagnostics;
using Cliply.Core.Media;
using Cliply.Core.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Cliply.App;

public partial class App : Application
{
    private readonly string[] _args;
    private bool _exiting;

    public static new App Current => (App)Application.Current;
    public MainWindow? MainWindow { get; private set; }
    public bool IsExiting => _exiting;

    public App(string[] args)
    {
        _args = args;
        InitializeComponent();
        // The app lives in the tray: closing the last window must not end the process.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            Log.Error("UI", "Unhandled UI exception", e.Exception);
            e.Handled = true; // a UI glitch must never stop the recording
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs e)
    {
        var settings = new SettingsStore();
        Strings.SetLanguage(settings.Current.General.Language);
        try
        {
            FFmpegRuntime.Initialize();
        }
        catch (Exception ex)
        {
            Log.Error("App", "FFmpeg missing", ex);
            await FatalAsync("FFmpeg konnte nicht geladen werden. Bitte Cliply neu installieren.\n\n" + ex.Message);
            return;
        }

        AppHost.Initialize(DispatcherQueue.GetForCurrentThread(), settings);
        bool background = _args.Contains("--background", StringComparer.OrdinalIgnoreCase) && settings.Current.General.StartInBackground;
        if (!background) ShowMainWindow();
        if (settings.Current.General.RecordOnStartup || _args.Contains("--start", StringComparer.OrdinalIgnoreCase))
            await AppHost.Engine.StartAsync();
        AppHost.UpdateTray();
        AppHost.RunStartupSelfTest();
        AppHost.StartUpdateChecks(_args);
    }

    public void ShowMainWindow()
    {
        if (_exiting) return;
        if (MainWindow == null)
        {
            MainWindow = new MainWindow();
            MainWindow.Closed += (_, _) => MainWindow = null;
        }
        MainWindow.ShowAndActivate();
    }

    public void ApplyTheme() => MainWindow?.ApplyTheme();

    public void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        try { MainWindow?.Close(); } catch { }
        AppHost.Shutdown();
        Exit();
    }

    private async Task FatalAsync(string message)
    {
        var w = new Window { Title = "Cliply" };
        w.Content = new Microsoft.UI.Xaml.Controls.Grid();
        w.Activate();
        var dlg = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = "Cliply", Content = message, CloseButtonText = "OK", XamlRoot = w.Content.XamlRoot,
        };
        await Task.Delay(300);
        dlg.XamlRoot = w.Content.XamlRoot;
        await dlg.ShowAsync();
        Exit();
    }
}
