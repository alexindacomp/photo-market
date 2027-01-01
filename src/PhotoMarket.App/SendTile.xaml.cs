using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace PhotoMarket.App;

/// <summary>One destination in the window for sending files.</summary>
public sealed partial class SendTile : UserControl
{
    public SendTile() => InitializeComponent();

    public event RoutedEventHandler? Click;

    /// <summary>The name of a file in Assets\Icons.</summary>
    public string Icon { get; set { field = value; Picture.Source = Icons.Load(value); } } = "";

    public string Title
    {
        get => TitleText.Text;
        set
        {
            TitleText.Text = value;
            AutomationProperties.SetName(Tile, value);
        }
    }

    public string Hint
    {
        get => HintText.Text;
        set
        {
            HintText.Text = value;
            AutomationProperties.SetHelpText(Tile, value);
        }
    }

    private void OnClick(object sender, RoutedEventArgs e) => Click?.Invoke(this, e);
}
