using Cliply.App.Infrastructure;
using Cliply.Core.Clips;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Cliply.App.Views;

public sealed partial class PlayerPage : Page
{
    private ClipEntry? _clip;

    public PlayerPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        string? path = e.Parameter as string;
        _clip = AppHost.Library.Clips.FirstOrDefault(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (_clip == null && path != null && File.Exists(path))
            _clip = new ClipEntry(path, Path.GetFileNameWithoutExtension(path), "", File.GetCreationTime(path), new FileInfo(path).Length, 0, 0, 0, 0, "", 0);
        if (_clip == null) { GoBack(); return; }
        ShowInfo();
        try
        {
            var player = new MediaPlayer { Source = MediaSource.CreateFromUri(new Uri(_clip.Path)), AutoPlay = true };
            player.MediaFailed += (_, args) =>
            {
                Log.Warn("Player", $"Playback failed: {args.Error} {args.ErrorMessage}");
                DispatcherQueue.TryEnqueue(() => ErrorBar.IsOpen = true);
            };
            Player.SetMediaPlayer(player);
        }
        catch (Exception ex)
        {
            Log.Warn("Player", ex.Message);
            ErrorBar.IsOpen = true;
        }
    }

    private void ShowInfo()
    {
        if (_clip == null) return;
        TitleText.Text = _clip.Title;
        var parts = new List<string> { Fmt.Date(_clip.Created) };
        if (!string.IsNullOrEmpty(_clip.Game)) parts.Insert(0, _clip.Game);
        if (_clip.Height > 0) parts.Add($"{_clip.Resolution} · {_clip.Fps:0} FPS · {_clip.Codec}");
        if (_clip.DurationSeconds > 0) parts.Add(Fmt.Duration(_clip.DurationSeconds));
        parts.Add(Fmt.Bytes(_clip.SizeBytes));
        MetaText.Text = string.Join("  ·  ", parts);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => StopPlayback();

    private void StopPlayback()
    {
        var mp = Player.MediaPlayer;
        if (mp == null) return;
        try { mp.Pause(); } catch { }
        Player.SetMediaPlayer(null);
        mp.Dispose();
    }

    private void GoBack()
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else App.Current.MainWindow?.NavigateTo("library");
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => GoBack();

    private void OnExplorerClick(object sender, RoutedEventArgs e)
    {
        if (_clip != null) Native.ShowInExplorer(_clip.Path);
    }

    private void OnExternalClick(object sender, RoutedEventArgs e)
    {
        if (_clip == null) return;
        Player.MediaPlayer?.Pause();
        AppHost.OpenExternally(_clip.Path);
    }

    private async void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (_clip == null) return;
        // The file is in use while playing – release it, rename, then reload.
        var position = Player.MediaPlayer?.PlaybackSession.Position ?? TimeSpan.Zero;
        StopPlayback();
        var renamed = await ClipDialogs.RenameAsync(XamlRoot, _clip);
        if (renamed != null) _clip = renamed;
        ShowInfo();
        var player = new MediaPlayer { Source = MediaSource.CreateFromUri(new Uri(_clip.Path)) };
        player.PlaybackSession.Position = position;
        Player.SetMediaPlayer(player);
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_clip == null) return;
        Player.MediaPlayer?.Pause();
        StopPlayback();
        if (await ClipDialogs.DeleteAsync(XamlRoot, _clip)) GoBack();
        else Player.SetMediaPlayer(new MediaPlayer { Source = MediaSource.CreateFromUri(new Uri(_clip.Path)) });
    }
}
