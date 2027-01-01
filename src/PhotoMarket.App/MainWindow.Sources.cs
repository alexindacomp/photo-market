using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>The menu on the left and everything that adds files to the sandbox.</summary>
public sealed partial class MainWindow
{
    // Our own lists and not the tags of menu items: in a Native AOT build casts of objects returned by WinUI are unreliable.
    private readonly List<(NavigationViewItem Item, ConnectedDevice Device)> _deviceItems = [];
    private readonly List<(NavigationViewItem Item, string Name)> _folderItems = [];
    private bool _followingSandbox;
    private bool _loadingFolders;

    private static ConnectedDevice Describe(ExternalDrive drive) => drive.Kind == DriveKind.SdCard
        ? new(drive, new MediaSource(drive.DisplayName, drive.Root), "nav-card", "card", "SD-карта")
        : new(drive, new MediaSource(drive.DisplayName, drive.Root), "nav-card", "usb", "USB-накопитель");

    private static ConnectedDevice Describe(Phone phone) =>
        new(phone, new MediaSource(phone.Name, "", Phone: phone), "nav-phone", "phone", "Телефон или камера по USB");

    /// <summary>Brings the menu items of one kind of device in line with the list of connected ones.</summary>
    private void ShowDevices<T>(IReadOnlyList<ConnectedDevice> devices) where T : class
    {
        foreach (var shown in _deviceItems.Where(i => i.Device.Key is T && !devices.Any(d => d.Key.Equals(i.Device.Key))).ToList())
        {
            var wasOpen = ReferenceEquals(Nav.SelectedItem, shown.Item);
            _deviceItems.Remove(shown);
            Nav.MenuItems.Remove(shown.Item);
            if (!wasOpen)
                continue;
            ViewModel.Notify($"Устройство «{shown.Device.Source.Title}» отключено.", InfoBarSeverity.Informational);
            Nav.SelectedItem = SandboxItem;
        }
        foreach (var device in devices.Where(d => !_deviceItems.Any(i => i.Device.Key.Equals(d.Key))))
        {
            var item = new NavigationViewItem { Content = device.Source.Title, Icon = Icons.Create(device.MenuIcon) };
            _deviceItems.Add((item, device));
            Nav.MenuItems.Add(item);
        }
        NoDevicesItem.Visibility = _deviceItems.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        Sources.ShowDevices([.. _deviceItems.Select(i => i.Device)]);
    }

    /// <summary>Shows added folders under the sandbox item.</summary>
    private async Task RefreshFoldersAsync()
    {
        if (_loadingFolders)
            return;
        _loadingFolders = true;
        try
        {
            var names = await Task.Run(_sandbox.GetFolders);
            foreach (var gone in _folderItems.Where(f => !names.Contains(f.Name)).ToList())
            {
                if (ReferenceEquals(Nav.SelectedItem, gone.Item))
                    Nav.SelectedItem = SandboxItem;
                _folderItems.Remove(gone);
                SandboxItem.MenuItems.Remove(gone.Item);
            }
            var hadFolders = _folderItems.Count > 0;
            for (var i = 0; i < names.Count; i++)
            {
                if (_folderItems.Any(f => f.Name == names[i]))
                    continue;
                var item = new NavigationViewItem { Content = names[i], Icon = Icons.Create("nav-folder") };
                _folderItems.Insert(i, (item, names[i]));
                SandboxItem.MenuItems.Insert(i, item);
            }
            if (!hadFolders && _folderItems.Count > 0)
                SandboxItem.IsExpanded = true; // Has no effect while there is nothing to expand.
        }
        finally
        {
            _loadingFolders = false;
        }
    }

    private async void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsBusy) && !ViewModel.IsBusy
            || e.PropertyName == nameof(MainViewModel.IsScanning) && !ViewModel.IsScanning && ViewModel.Source.IsSandbox)
            await RefreshFoldersAsync();
    }

    private object? _page; // The menu item of the page that is open.

    private async void OnSourceSelected(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var selected = args.SelectedItem;
        if (Nav.FooterMenuItems.Contains(selected))
        {
            // These items open a window over the current page, so the selection goes back. It cannot be changed inside this event.
            DispatcherQueue.TryEnqueue(async () =>
            {
                _followingSandbox = true;
                Nav.SelectedItem = _page;
                _followingSandbox = false;
                await OpenMenuWindowAsync(selected);
            });
            return;
        }
        _page = selected;
        ViewModel.IsAdding = ReferenceEquals(selected, AddItem);
        if (_followingSandbox || ViewModel.IsAdding)
            return;
        if (ReferenceEquals(selected, SandboxItem))
            await ViewModel.OpenSandboxAsync();
        else if (_folderItems.FirstOrDefault(f => ReferenceEquals(f.Item, selected)) is { Item: not null } folder)
            await ViewModel.OpenSandboxFolderAsync(folder.Name);
        else if (_deviceItems.FirstOrDefault(d => ReferenceEquals(d.Item, selected)) is { Item: not null } device)
            await ViewModel.OpenAsync(device.Device.Source);
    }

    /// <summary>The sandbox is already loaded, so the menu item changes without reading the folder again.</summary>
    private async void FollowSandbox(MediaSource source)
    {
        await RefreshFoldersAsync();
        _followingSandbox = true;
        Nav.SelectedItem = _folderItems.FirstOrDefault(f => f.Name == source.Title && source.Root != _sandbox.Root).Item ?? SandboxItem;
        _followingSandbox = false;
    }

    private void OnOpenSources(object sender, RoutedEventArgs e) => Nav.SelectedItem = AddItem;

    private async void OnImportShown(object sender, RoutedEventArgs e) => await ViewModel.ImportShownAsync();

    private async void OnSourceChosen(SourceAction action)
    {
        switch (action)
        {
            case SourceAction.Files:
                var files = await new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { "*" }, CommitButtonText = "В сендбокс" }.PickMultipleFilesAsync();
                if (files.Count > 0)
                    await ViewModel.ImportAsync([.. files.Select(f => f.Path)]);
                break;
            case SourceAction.Folders:
                var folders = await new FolderPicker(AppWindow.Id) { CommitButtonText = "В сендбокс" }.PickMultipleFoldersAsync();
                if (folders.Count > 0)
                    await ViewModel.ImportAsync([.. folders.Select(f => f.Path)]);
                break;
            case SourceAction.Wifi:
                await OpenPhoneTransferAsync([]);
                break;
            case SourceAction.Bluetooth:
                var received = await new BluetoothDialog(_sandbox) { XamlRoot = Root.XamlRoot }.RunAsync();
                if (received.Count > 0)
                    await ViewModel.ShowInSandboxAsync(received);
                break;
            case SourceAction.GoogleDrive:
                if (await GetGoogleClientAsync() is { } driveClient)
                    await ViewModel.AddFromDriveAsync(_google, driveClient, OpenBrowser);
                break;
            case SourceAction.GooglePhotos:
                if (await GetGoogleClientAsync() is { } photosClient)
                    await ViewModel.AddFromPhotosAsync(_google, photosClient, OpenBrowser);
                break;
        }
    }

    /// <summary>Returns the Google client. If there is none yet, opens the settings window first.</summary>
    private async Task<GoogleClient?> GetGoogleClientAsync()
    {
        if (GoogleClient.From(_secrets) is null)
            await ShowAccountsAsync();
        return GoogleClient.From(_secrets);
    }

    private async Task OpenPhoneTransferAsync(IReadOnlyList<MediaItem> shared)
    {
        var received = await new PhoneTransferDialog(_sandbox, shared) { XamlRoot = Root.XamlRoot }.RunAsync();
        if (received.Count > 0)
            await ViewModel.ShowInSandboxAsync(received);
    }

    private static void OpenBrowser(Uri address) => Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
}
