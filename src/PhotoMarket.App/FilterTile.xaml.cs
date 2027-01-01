using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>A filter with the open photo as its sample. null is the photo without a filter.</summary>
public sealed partial class FilterTile : UserControl
{
    public FilterTile(PhotoFilter? filter)
    {
        InitializeComponent();
        Filter = filter;
        TitleText.Text = filter?.Name ?? "Без фильтра";
        AutomationProperties.SetName(this, TitleText.Text);
    }

    public PhotoFilter? Filter { get; }

    public void Show(PixelImage sample) => Picture.Source = Bitmaps.Create(sample);
}
