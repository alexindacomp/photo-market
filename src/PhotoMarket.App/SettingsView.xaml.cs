using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PhotoMarket.App;

/// <summary>The frame around a settings page: its heading and scrolling.</summary>
public sealed partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    public void Show(string title, string hint, UIElement page)
    {
        TitleText.Text = title;
        HintText.Text = hint;
        Body.Child = page;
        Scroller.ChangeView(null, 0, null, disableAnimation: true);
    }
}
