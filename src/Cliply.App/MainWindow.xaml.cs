using Cliply.App.Infrastructure;
using Cliply.App.Views;
using Cliply.Core.Engine;
using Cliply.Core.Interop;
using Cliply.Core.Settings;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;

namespace Cliply.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly IntPtr _hwnd;

    public MainWindow()
    {
        InitializeComponent();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppHost.AssetsDirectory, "cliply.ico"));
        AppWindow.Title = "Cliply";
        double scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1240 * scale), (int)(820 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = (int)(980 * scale);
            p.PreferredMinimumHeight = (int)(640 * scale);
        }
        CenterOnScreen();
        ApplyTheme();

        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        AppHost.Engine.StateChanged += OnEngineStateChanged;
        AppHost.Message += ShowMessage;
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.IsOpen = false; };
        UpdateStatus(AppHost.Engine.State);

        Nav.SelectedItem = NavDashboard;
    }

    public void ShowAndActivate()
    {
        AppWindow.Show(true);
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        Native.SetForegroundWindow(_hwnd);
    }

    public void NavigateTo(string tag, object? parameter = null)
    {
        Type page = tag switch
        {
            "library" => typeof(LibraryPage),
            "settings" => typeof(SettingsPage),
            "player" => typeof(PlayerPage),
            _ => typeof(DashboardPage),
        };
        var target = tag switch { "library" => NavLibrary, "settings" => NavSettings, "player" => null, _ => NavDashboard };
        if (target != null && !ReferenceEquals(Nav.SelectedItem, target))
        {
            Nav.SelectedItem = target; // triggers navigation
            if (parameter == null) return;
        }
        ContentFrame.Navigate(page, parameter, new EntranceNavigationTransitionInfo());
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            Type page = tag switch { "library" => typeof(LibraryPage), "settings" => typeof(SettingsPage), _ => typeof(DashboardPage) };
            if (ContentFrame.CurrentSourcePageType != page)
                ContentFrame.Navigate(page, null, new EntranceNavigationTransitionInfo());
        }
    }

    public void ApplyTheme()
    {
        var mode = AppHost.Settings.Current.General.Theme;
        Root.RequestedTheme = mode switch { ThemeMode.Light => ElementTheme.Light, ThemeMode.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
        bool dark = Root.ActualTheme == ElementTheme.Dark || (mode == ThemeMode.Dark);
        if (mode == ThemeMode.System) dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        tb.ButtonInactiveForegroundColor = dark ? ColorHelper.FromArgb(0x99, 0xFF, 0xFF, 0xFF) : ColorHelper.FromArgb(0x99, 0, 0, 0);
        tb.ButtonHoverBackgroundColor = dark ? ColorHelper.FromArgb(0x1A, 0xFF, 0xFF, 0xFF) : ColorHelper.FromArgb(0x1A, 0, 0, 0);
        tb.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
        tb.ButtonPressedBackgroundColor = dark ? ColorHelper.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : ColorHelper.FromArgb(0x26, 0, 0, 0);
    }

    private void CenterOnScreen()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var size = AppWindow.Size;
        AppWindow.Move(new PointInt32(area.X + Math.Max(0, (area.Width - size.Width) / 2), area.Y + Math.Max(0, (area.Height - size.Height) / 2)));
    }

    private void OnEngineStateChanged(EngineState state) => DispatcherQueue.TryEnqueue(() => UpdateStatus(state));

    private void UpdateStatus(EngineState state)
    {
        StatusText.Text = Strings.Get(state switch
        {
            EngineState.Recording => "State.Recording",
            EngineState.Paused => "State.Paused",
            EngineState.Starting => "State.Starting",
            EngineState.Error => "State.Error",
            _ => "State.Stopped",
        });
        string brush = state switch
        {
            EngineState.Recording => "CliplyRecordingBrush",
            EngineState.Paused or EngineState.Starting => "CliplyPausedBrush",
            EngineState.Error => "CliplyRecordingBrush",
            _ => "CliplyStoppedBrush",
        };
        if (Root.Resources.TryGetValue(brush, out var b) || Application.Current.Resources.TryGetValue(brush, out b))
            StatusDot.Fill = (Brush)b;
        StatusDot.Fill = ThemeBrush(brush);
    }

    public Brush ThemeBrush(string key)
    {
        var dict = Application.Current.Resources.ThemeDictionaries;
        string theme = Root.ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        if (dict.TryGetValue(theme, out var d) && d is ResourceDictionary rd && rd.TryGetValue(key, out var v)) return (Brush)v;
        return (Brush)Application.Current.Resources[key];
    }

    private void ShowMessage(AppHost.InfoSeverity severity, string title, string text)
    {
        Toast.Severity = severity switch
        {
            AppHost.InfoSeverity.Success => InfoBarSeverity.Success,
            AppHost.InfoSeverity.Warning => InfoBarSeverity.Warning,
            AppHost.InfoSeverity.Error => InfoBarSeverity.Error,
            _ => InfoBarSeverity.Informational,
        };
        Toast.Title = title;
        Toast.Message = text;
        Toast.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(severity is AppHost.InfoSeverity.Success ? 3.5 : 8);
        _toastTimer.Start();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.Current.IsExiting) return;
        if (AppHost.Settings.Current.General.MinimizeToTrayOnClose && AppHost.Tray != null)
        {
            // The window is destroyed (freeing UI memory); recording continues in the background.
            AppHost.ShowBackgroundHintOnce();
        }
        else
        {
            args.Cancel = true;
            App.Current.ExitApplication();
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        AppHost.Engine.StateChanged -= OnEngineStateChanged;
        AppHost.Message -= ShowMessage;
        _toastTimer.Stop();
        if (ContentFrame.Content is IDisposable d) d.Dispose();
    }
}
