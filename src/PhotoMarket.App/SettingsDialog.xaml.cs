using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PhotoMarket.App;

/// <summary>A settings page over the current one, for when something has to be set up in the middle of a task.</summary>
public sealed partial class SettingsDialog : ContentDialog
{
    public SettingsDialog(string title, UIElement page)
    {
        InitializeComponent();
        Title = title;
        Body.Child = page;
    }
}
