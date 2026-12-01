using Cliply.App.ViewModels;
using Cliply.Core.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Cliply.App.Views;

public sealed partial class DashboardPage : Page
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private EngineState? _lastState;

    public DashboardViewModel VM { get; } = new();

    public DashboardPage()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Refresh();
    }

    public Visibility InvertVisibility(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        AppHost.ClipsChanged += OnClipsChanged;
        AppHost.HotkeysChanged += Refresh;
        Refresh();
        _timer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _timer.Stop();
        AppHost.ClipsChanged -= OnClipsChanged;
        AppHost.HotkeysChanged -= Refresh;
    }

    private void OnClipsChanged() => VM.RefreshRecent();

    private void Refresh()
    {
        VM.Update();
        if (_lastState != VM.State)
        {
            _lastState = VM.State;
            if (App.Current.MainWindow is { } w) HeroDot.Fill = w.ThemeBrush(VM.StateBrushKey);
            if (VM.State == EngineState.Recording) PulseStoryboard.Begin();
            else { PulseStoryboard.Stop(); HeroDot.Opacity = 1; }
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        try { await AppHost.SaveClipAsync(); }
        finally { SaveButton.IsEnabled = VM.IsActive; }
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        AppHost.TogglePause();
        Refresh();
    }

    private async void OnStartStopClick(object sender, RoutedEventArgs e)
    {
        await AppHost.ToggleRecordingAsync();
        Refresh();
    }

    private void OnShowAllClick(object sender, RoutedEventArgs e) => App.Current.MainWindow?.NavigateTo("library");

    private void OnVoiceSettingsClick(object sender, RoutedEventArgs e) => App.Current.MainWindow?.NavigateTo("settings", "triggers");

    private void OnWelcomeClosed(InfoBar sender, InfoBarClosedEventArgs args) => VM.DismissWelcome();

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipItem item }) App.Current.MainWindow?.NavigateTo("player", item.Entry.Path);
    }
}
