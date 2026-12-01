using System.Diagnostics;
using Cliply.App.Infrastructure;
using Cliply.App.ViewModels;
using Cliply.Core.Hotkeys;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace Cliply.App.Views;

public sealed partial class SettingsPage : Page
{
    private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private static int _lastCategory;

    public SettingsViewModel VM { get; } = new();

    public SettingsPage()
    {
        InitializeComponent();
        HkSave.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.SaveClip, g);
        HkPause.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.TogglePause, g);
        HkToggle.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.ToggleRecording, g);
        HkLength.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.CycleClipLength, g);
        HkVoice.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.ToggleVoice, g);
        HkSave2.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.SaveClip, g);
        HkVoice2.DuplicateCheck = g => VM.FindDuplicate(HotkeyAction.ToggleVoice, g);
        _liveTimer.Tick += (_, _) => VM.UpdateLive();
    }

    /// <summary>Opens the settings directly on a category (e.g. "triggers").</summary>
    public static int IndexOf(string tag) => tag switch
    {
        "general" => 0, "triggers" => 1, "capture" => 2, "audio" => 3, "hotkeys" => 4, "storage" => 5, "performance" => 6, "about" => 7, _ => 0,
    };

    private bool _phrasesLoaded;

    private async void OnAddPhrase(object sender, RoutedEventArgs e) => await VM.AddPhraseAsync();

    private async void OnPhraseKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        if (sender is TextBox tb) VM.NewPhrase = tb.Text;
        await VM.AddPhraseAsync();
    }

    private void OnRemovePhrase(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VoicePhraseItem item }) VM.RemovePhrase(item);
    }

    private void OnInstallPlugin(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(SettingsViewModel.StreamDeckPluginPath) { UseShellExecute = true }); }
        catch (Exception ex) { Cliply.Core.Diagnostics.Log.Warn("StreamDeck", $"Plugin could not be opened: {ex.Message}"); }
    }

    private void OnShowPluginFile(object sender, RoutedEventArgs e) => Cliply.Core.Interop.Native.ShowInExplorer(SettingsViewModel.StreamDeckPluginPath);

    public Visibility HasText(string? s) => string.IsNullOrWhiteSpace(s) ? Visibility.Collapsed : Visibility.Visible;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        Categories.SelectedIndex = e.Parameter is int i ? i : e.Parameter is string tag ? IndexOf(tag) : _lastCategory;
        VM.UpdateLive();
        _liveTimer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => _liveTimer.Stop();

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        string tag = (Categories.SelectedItem as ListViewItem)?.Tag as string ?? "general";
        _lastCategory = Categories.SelectedIndex;
        PanelGeneral.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        PanelTriggers.Visibility = tag == "triggers" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "triggers" && !_phrasesLoaded) { _phrasesLoaded = true; _ = VM.LoadPhrasesAsync(); }
        PanelCapture.Visibility = tag == "capture" ? Visibility.Visible : Visibility.Collapsed;
        PanelAudio.Visibility = tag == "audio" ? Visibility.Visible : Visibility.Collapsed;
        PanelHotkeys.Visibility = tag == "hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        PanelStorage.Visibility = tag == "storage" ? Visibility.Visible : Visibility.Collapsed;
        PanelPerformance.Visibility = tag == "performance" ? Visibility.Visible : Visibility.Collapsed;
        PanelAbout.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ChangeView(null, 0, null, true);
    }

    private void OnRefreshWindows(object sender, RoutedEventArgs e) => VM.RefreshWindows();

    private void OnOpenFolder(object sender, RoutedEventArgs e) => AppHost.OpenClipsFolder();

    private async void OnBrowseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        picker.FileTypeFilter.Add("*");
        if (App.Current.MainWindow is { } w)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(w));
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) VM.SetClipsFolder(folder.Path);
    }

    private async void OnRunProbe(object sender, RoutedEventArgs e) => await VM.RunEncoderTestAsync();

    private void OnVoiceTest(object sender, RoutedEventArgs e) => VM.ToggleVoiceTest();

    private async void OnUpdateButton(object sender, RoutedEventArgs e) => await VM.CheckOrInstallUpdateAsync();

    private void OnShowLicenses(object sender, RoutedEventArgs e)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "licenses");
        string notices = Path.Combine(folder, "THIRD-PARTY-NOTICES.txt");
        if (File.Exists(notices)) Process.Start(new ProcessStartInfo(notices) { UseShellExecute = true });
        else if (Directory.Exists(folder)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(VM.LogFolder)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{VM.LogFolder}\"") { UseShellExecute = true });
    }

    private async void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(VM.BuildDiagnostics());
        Clipboard.SetContent(package);
        CopyDiagButton.Content = Strings.Get("Set.Copied") + " ✓";
        await Task.Delay(2000);
        CopyDiagButton.Content = Strings.Get("Set.CopyDiagnostics");
    }
}
