using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace PhotoMarket.App;

/// <summary>A numbered step of an instruction.</summary>
[ContentProperty(Name = nameof(Body))]
public sealed partial class GuideStep : UserControl
{
    public GuideStep() => InitializeComponent();

    public string Number { get => NumberText.Text; set => NumberText.Text = value; }

    public string Title { get => TitleText.Text; set => TitleText.Text = value; }

    public UIElement Body { get => Details.Child; set => Details.Child = value; }
}
