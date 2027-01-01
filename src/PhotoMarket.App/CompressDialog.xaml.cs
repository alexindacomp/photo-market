using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

public sealed partial class CompressDialog : ContentDialog
{
    // In the same order as the list items in the markup.
    private static readonly int?[] MaxSides = [null, 2560, 1920, 1280];

    public CompressDialog(IReadOnlyList<MediaItem> items)
    {
        InitializeComponent();
        PhotoPanel.Visibility = Show(items.Any(i => i.Kind == MediaKind.Photo));
        Level.Visibility = Show(items.Any(i => i.Kind != MediaKind.Photo));
    }

    public CompressionOptions Options => new(
        (int)Quality.Value,
        MaxSides[Math.Max(0, MaxSide.SelectedIndex)],
        (CompressionLevel)Math.Max(0, Level.SelectedIndex));

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
