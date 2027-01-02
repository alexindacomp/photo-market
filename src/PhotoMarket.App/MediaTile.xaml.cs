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

    // Without a limit, requests of tiles that were scrolled past hold up the ones on the screen.
    private static readonly SemaphoreSlim Slots = new(4);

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
            // This method is called while WinUI lays the gallery out. A Windows call for a file, made right here, lets mouse
            // events through while it waits, and WinUI closes the program when they arrive during layout (0xC000027B).
            // The error cannot be caught, so everything about the file is done on a background thread.
            using var pixels = await Task.Run(() => ReadPreviewAsync(item));
            if (pixels is null || !ReferenceEquals(Item, item)) // The tile was already scrolled away and given to another file.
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

    /// <returns>null if there is no preview or the tile no longer needs it.</returns>
    private async Task<SoftwareBitmap?> ReadPreviewAsync(MediaItem item)
    {
        await Slots.WaitAsync();
        try
        {
            if (!ReferenceEquals(Item, item))
                return null;
            var file = item.PhoneFile ?? await StorageFile.GetFileFromPathAsync(item.Path);
            var mode = item.Kind == MediaKind.Audio ? ThumbnailMode.MusicView : ThumbnailMode.SingleItem;
            using var thumbnail = await file.GetThumbnailAsync(mode, PreviewSize, ThumbnailOptions.ResizeThumbnail);
            if (thumbnail is null || !ReferenceEquals(Item, item))
                return null;
            var decoder = await BitmapDecoder.CreateAsync(thumbnail);
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            Slots.Release();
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
