using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PhotoMarket.App;

public enum SourceAction { Files, Folders, Wifi, Bluetooth, GoogleDrive, GooglePhotos }

/// <summary>A connected card, drive or phone.</summary>
/// <param name="MenuIcon">An icon from Assets\Icons for the menu.</param>
/// <param name="CardIcon">An icon from Assets\Icons for the page with sources.</param>
public sealed record ConnectedDevice(object Key, MediaSource Source, string MenuIcon, string CardIcon, string Hint);

/// <summary>All the ways to add files in one place.</summary>
public sealed partial class SourcesView : UserControl
{
    public SourcesView()
    {
        InitializeComponent();
        FilesPicture.Source = Icons.Load("files");
        FolderPicture.Source = Icons.Load("folder");
    }

    public event Action<SourceAction>? Chosen;
    public event Action<MediaSource>? OpenRequested;
    public event Action<MediaSource>? AddAllRequested;

    public void ShowDevices(IReadOnlyList<ConnectedDevice> devices)
    {
        Devices.Children.Clear();
        foreach (var device in devices)
            Devices.Children.Add(new DeviceCard(device, s => OpenRequested?.Invoke(s), s => AddAllRequested?.Invoke(s)));
        NoDevices.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFiles(object sender, RoutedEventArgs e) => Chosen?.Invoke(SourceAction.Files);

    private void OnFolders(object sender, RoutedEventArgs e) => Chosen?.Invoke(SourceAction.Folders);

    private void OnWifi(object sender, RoutedEventArgs e) => Chosen?.Invoke(SourceAction.Wifi);

    private void OnBluetooth(object sender, RoutedEventArgs e) => Chosen?.Invoke(SourceAction.Bluetooth);

    private void OnDrive(object sender, RoutedEventArgs e) => Chosen?.Invoke(SourceAction.GoogleDrive);

    private void OnPhotos(object sender, RoutedEventArgs e) => Chosen?.Invoke(SourceAction.GooglePhotos);
}
