using Cliply.App.Infrastructure;
using Cliply.Core.Clips;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Cliply.App.ViewModels;

/// <summary>A clip as shown in the library / recent list.</summary>
public sealed class ClipItem : ObservableObject
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRequested;

    public ClipItem(ClipEntry entry) => Entry = entry;

    public ClipEntry Entry { get; private set; }
    public string Title => Entry.Title;
    public string Game => Entry.Game;
    public string DateText => Fmt.Date(Entry.Created);
    public string DurationText => Fmt.Duration(Entry.DurationSeconds);
    public string QualityText => Entry.ShortQuality;
    public string SizeText => Fmt.Bytes(Entry.SizeBytes);
    public string MetaText => string.Join(" · ", new[] { DateText, QualityText, SizeText }.Where(s => !string.IsNullOrEmpty(s)));
    public string Tooltip => $"{Entry.FileName}\n{Entry.Resolution} · {Entry.Fps:0} FPS · {Entry.Codec} · {SizeText}";

    public ImageSource? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested) { _thumbnailRequested = true; _ = LoadThumbnailAsync(); }
            return _thumbnail;
        }
        private set => Set(ref _thumbnail, value);
    }

    public void Update(ClipEntry entry)
    {
        bool thumbChanged = entry.Path != Entry.Path || entry.SizeBytes != Entry.SizeBytes;
        Entry = entry;
        if (thumbChanged) { _thumbnailRequested = false; _thumbnail = null; }
        RaiseAll();
    }

    private async Task LoadThumbnailAsync()
    {
        try
        {
            string? path = await AppHost.Library.GetThumbnailAsync(Entry);
            if (path != null) Thumbnail = new BitmapImage(new Uri(path)) { DecodePixelWidth = 400 };
        }
        catch { /* placeholder stays */ }
    }
}
