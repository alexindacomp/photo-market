using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace PhotoMarket.App;

/// <summary>A connected card, drive or phone on the page with sources.</summary>
public sealed partial class DeviceCard : UserControl
{
    private readonly Action<MediaSource> _open;
    private readonly Action<MediaSource> _addAll;

    public DeviceCard(ConnectedDevice device, Action<MediaSource> open, Action<MediaSource> addAll)
    {
        Source = device.Source;
        _open = open;
        _addAll = addAll;
        InitializeComponent();
        Picture.Source = Icons.Load(device.CardIcon);
        TitleText.Text = device.Source.Title;
        HintText.Text = device.Hint;
        AutomationProperties.SetName(OpenButton, $"Выбрать файлы: {device.Source.Title}");
        AutomationProperties.SetName(AddButton, $"Добавить всё: {device.Source.Title}");
    }

    public MediaSource Source { get; }

    private void OnOpen(object sender, RoutedEventArgs e) => _open(Source);

    private void OnAddAll(object sender, RoutedEventArgs e) => _addAll(Source);
}
