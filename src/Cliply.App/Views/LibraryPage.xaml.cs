using Cliply.App.Infrastructure;
using Cliply.App.ViewModels;
using Cliply.Core.Interop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Cliply.App.Views;

public sealed partial class LibraryPage : Page
{
    public LibraryViewModel VM { get; } = new();

    public LibraryPage()
    {
        InitializeComponent();
    }

    public Visibility ToVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        AppHost.ClipsChanged += VM.Refresh;
        VM.Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => AppHost.ClipsChanged -= VM.Refresh;

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ClipItem item) App.Current.MainWindow?.NavigateTo("player", item.Entry.Path);
    }

    private static ClipItem? ItemOf(object sender) => (sender as FrameworkElement)?.Tag as ClipItem;

    private void OnPlayMenu(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) App.Current.MainWindow?.NavigateTo("player", item.Entry.Path);
    }

    private void OnExplorerMenu(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) Native.ShowInExplorer(item.Entry.Path);
    }

    private void OnExternalMenu(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) AppHost.OpenExternally(item.Entry.Path);
    }

    private async void OnRenameMenu(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) await ClipDialogs.RenameAsync(XamlRoot, item.Entry);
    }

    private async void OnDeleteMenu(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) await ClipDialogs.DeleteAsync(XamlRoot, item.Entry);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await AppHost.Library.RefreshAsync();

    private void OnOpenFolderClick(object sender, RoutedEventArgs e) => AppHost.OpenClipsFolder();
}

/// <summary>Rename/delete dialogs shared by the library and the player.</summary>
public static class ClipDialogs
{
    public static async Task<Cliply.Core.Clips.ClipEntry?> RenameAsync(XamlRoot root, Cliply.Core.Clips.ClipEntry clip)
    {
        var box = new TextBox { Text = clip.Title, SelectionStart = 0, SelectionLength = clip.Title.Length, MinWidth = 380 };
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(box);
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            Title = Strings.Get("Lib.RenameTitle"), Content = panel, PrimaryButtonText = Strings.Get("Lib.Save"),
            CloseButtonText = Strings.Get("Lib.Cancel"), DefaultButton = ContentDialogButton.Primary, XamlRoot = root,
            RequestedTheme = (root.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default,
        };
        Cliply.Core.Clips.ClipEntry? result = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(box.Text)) { args.Cancel = true; return; }
                result = AppHost.Library.Rename(clip, box.Text.Trim());
            }
            catch (Exception ex) { error.Text = ex.Message; args.Cancel = true; }
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        await dialog.ShowAsync();
        return result;
    }

    public static async Task<bool> DeleteAsync(XamlRoot root, Cliply.Core.Clips.ClipEntry clip)
    {
        var dialog = new ContentDialog
        {
            Title = Strings.Get("Lib.DeleteTitle"), Content = Strings.Format("Lib.DeleteText", clip.Title),
            PrimaryButtonText = Strings.Get("Lib.Delete"), CloseButtonText = Strings.Get("Lib.Cancel"),
            DefaultButton = ContentDialogButton.Close, XamlRoot = root,
            RequestedTheme = (root.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        return AppHost.Library.Delete(clip);
    }
}
