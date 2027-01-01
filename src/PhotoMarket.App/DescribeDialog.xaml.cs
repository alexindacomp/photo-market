using Microsoft.UI.Xaml.Controls;

namespace PhotoMarket.App;

public sealed partial class DescribeDialog : ContentDialog
{
    public DescribeDialog() => InitializeComponent();

    public string Description => Prompt.Text.Trim();

    private void OnPromptChanged(object sender, TextChangedEventArgs e) => IsPrimaryButtonEnabled = Description.Length > 0;
}
