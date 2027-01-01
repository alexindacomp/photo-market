using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoMarket.Core;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace PhotoMarket.App;

/// <summary>
/// Плитка файла в галерее. Это отдельный элемент, а не разметка в шаблоне списка: в сборке Native AOT
/// приведения вида «корень шаблона is Grid» всегда ложны, а собственный тип распознаётся надёжно.
/// </summary>
public sealed partial class MediaTile : UserControl
{
    private const uint PreviewSize = 256;

    public MediaTile() => InitializeComponent();

    public MediaItem? Item { get; private set; }

    /// <summary>Показывает файл. null освобождает плитку, которую прокрутили за край экрана.</summary>
    public async Task ShowAsync(MediaItem? item)
    {
        Item = item;
        Preview.Source = null;
        FileName.Text = item?.Name ?? "";
        SizeLabel.Text = item?.SizeText ?? "";
        ToolTipService.SetToolTip(this, item?.Name);
        if (item is null)
            return;

        try
        {
            var file = item.PhoneFile ?? await StorageFile.GetFileFromPathAsync(item.Path);
            if (!ReferenceEquals(Item, item)) // Плитку уже прокрутили и отдали другому файлу.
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
            // Файл исчез или превью нет: плитка остаётся с именем, это не повод прерывать работу.
            Debug.WriteLine($"Превью {item.Path}: {ex.Message}");
        }
    }
}