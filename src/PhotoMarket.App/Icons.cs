using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace PhotoMarket.App;

/// <summary>The icon set of the program from Assets\Icons.</summary>
internal static class Icons
{
    public static SvgImageSource Load(string name) => new(new Uri($"ms-appx:///Assets/Icons/{name}.svg"));

    public static ImageIcon Create(string name) => new() { Source = Load(name) };
}
