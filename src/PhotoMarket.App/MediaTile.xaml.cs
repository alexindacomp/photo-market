using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoMarket.Core;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace PhotoMarket.App;

/// <summary>
/// A file tile in the gallery. It is a separate control and not markup in the list template: in a Native AOT build
/// casts like "template root is Grid" are always false, while a type of our own is recognized reliably.
/// </summary>
public sealed partial class MediaTile : UserControl
{
    private const uint PreviewSize = 256;

    public MediaTile() => InitializeComponent();

    public MediaItem? Item { get; private set; }

    /// <summary>Shows a file. null frees a tile that was scrolled off the screen.</summary>
    public async Task ShowAsync(MediaItem? item)
    {
        Item = item;
        Preview.Source = null;
        FileName.Text = item?.Name ?? "";
        SizeLabel.Text = item?.SizeText ?? "";
        ToolTipService.SetToolTip(this, item?.Name);
        Badge.Visibility = item is null || item.Kind == MediaKind.Photo ? Visibility.Collapsed : Visibility.Visible;
        BadgeIcon.Glyph = item?.Kind == MediaKind.Audio ? "\uE8D6" : "\uE768";
        if (item is null)
            return;

        try
        {
            var file = item.PhoneFile ?? await StorageFile.GetFileFromPathAsync(item.Path);
            if (!ReferenceEquals(Item, item)) // The tile was already scrolled away and given to another file.
                return;
            var mode = item.Kind == MediaKind.Audio ? ThumbnailMode.MusicView : ThumbnailMode.SingleItem;
            using var thumbnail = await file.GetThumbnailAsync(mode, PreviewSize, ThumbnailOptions.ResizeThumbnail);
            if (thumbnail is null || !ReferenceEquals(Item, item))
                return;
            var bitmap = new BitmapImage();
            Preview.Source = bitmap;
            await bitmap.SetSourceAsync(thumbnail);
        }
        catch (Exception ex)
        {
            // The file is gone or has no preview: the tile keeps its name, this is no reason to stop.
            Debug.WriteLine($"Превью {item.Path}: {ex.Message}");
        }
    }
}