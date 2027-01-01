using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoMarket.Core;
using Windows.Graphics.Imaging;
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

    private SoftwareBitmapSource? _bitmap;

    public MediaTile() => InitializeComponent();

    public MediaItem? Item { get; private set; }

    /// <summary>Shows a file. null frees a tile that was scrolled off the screen.</summary>
    public async Task ShowAsync(MediaItem? item)
    {
        Item = item;
        Show(null);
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
            // Not BitmapImage: with it WinUI closes the program with 0xC000027B on some large folders, and the error cannot be caught.
            var decoder = await BitmapDecoder.CreateAsync(thumbnail);
            using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            if (!ReferenceEquals(Item, item))
                return;
            var bitmap = new SoftwareBitmapSource();
            await bitmap.SetBitmapAsync(pixels);
            if (ReferenceEquals(Item, item))
                Show(bitmap);
            else
                bitmap.Dispose();
        }
        catch (Exception ex)
        {
            // The file is gone or has no preview: the tile keeps its name, this is no reason to stop.
            Debug.WriteLine($"Превью {item.Path}: {ex.Message}");
        }
    }

    // The pixels are outside the .NET heap, so without Dispose they would pile up while thousands of files are scrolled.
    private void Show(SoftwareBitmapSource? bitmap)
    {
        Preview.Source = bitmap;
        _bitmap?.Dispose();
        _bitmap = bitmap;
    }
}
