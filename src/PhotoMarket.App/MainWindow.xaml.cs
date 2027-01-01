using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using PhotoMarket.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace PhotoMarket.App;

public sealed partial class MainWindow : Window
{
    private readonly Sandbox _sandbox = new(Environment.GetEnvironmentVariable("PHOTOMARKET_SANDBOX") ?? Sandbox.DefaultRoot);
    private readonly Ffmpeg _ffmpeg = Ffmpeg.Locate();
    private readonly AiModelStore _models = new(AiModelStore.DefaultFolder);
    private readonly WindowsSecrets _secrets = new();
    private readonly Gmail _gmail;
    private readonly Updater _updater;
    private readonly DriveMonitor _drives = new();
    private readonly PhoneMonitor _phones = new();
    private readonly DeviceChangeHook _deviceHook;
    private readonly FileSharing _sharing;
    private readonly SandboxWatcher _watcher;
    private bool _draggingOwnItems;
    private bool _openedByViewModel;

    public MainWindow()
    {
        ViewModel = new MainViewModel(_sandbox, new MediaCompressor(_sandbox, _ffmpeg), _models);
        _gmail = new Gmail(_secrets);
        _updater = new Updater(AppContext.BaseDirectory, _secrets, AppVersion.Current, source: Updater.CustomSource);
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        var scale = GetDpiScale();
        AppWindow.Resize(new SizeInt32((int)(1200 * scale), (int)(780 * scale)));
        var presenter = OverlappedPresenter.Create();
        presenter.PreferredMinimumWidth = (int)(960 * scale);
        presenter.PreferredMinimumHeight = (int)(520 * scale);
        AppWindow.SetPresenter(presenter);

        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _sharing = new FileSharing(handle);
        _deviceHook = new DeviceChangeHook(handle, () =>
        {
            _ = _drives.RefreshAsync();
            _ = Task.Run(_phones.Refresh);
        });
        _drives.Changed += drives => DispatcherQueue.TryEnqueue(() => ShowDevices(drives, d => d.DisplayName,
            d => d.Kind == DriveKind.SdCard ? "\uE7F1" : "\uE88E"));
        _phones.Changed += phones => DispatcherQueue.TryEnqueue(() => ShowDevices(phones, p => p.Name, _ => "\uE8EA"));
        _drives.Start();
        _phones.Start();

        _watcher = new SandboxWatcher(_sandbox.Root, DispatcherQueue, ViewModel.AddNewFiles);

        ViewModel.SelectRequested += SelectItems;
        Closed += (_, _) =>
        {
            ViewModel.CancelOperation();
            _updateTimer.Stop();
            _deviceHook.Dispose();
            _drives.Dispose();
            _phones.Dispose();
            _watcher.Dispose();
            _gmail.Dispose();
        };
        Nav.SelectedItem = SandboxItem;
        StartUpdateChecks();
    }

    public MainViewModel ViewModel { get; }

    private double GetDpiScale() =>
        NativeMethods.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;

    /// <summary>Приводит пункты меню одного вида устройств к списку подключённых.</summary>
    private void ShowDevices<T>(IReadOnlyList<T> devices, Func<T, string> name, Func<T, string> glyph) where T : class
    {
        var shown = Nav.MenuItems.OfType<NavigationViewItem>().Where(i => i.Tag is T).ToList();
        foreach (var item in shown.Where(i => !devices.Contains((T)i.Tag)))
        {
            var wasOpen = ReferenceEquals(Nav.SelectedItem, item);
            Nav.MenuItems.Remove(item);
            if (!wasOpen)
                continue;
            ViewModel.Notify($"Устройство «{item.Content}» отключено.", InfoBarSeverity.Informational);
            Nav.SelectedItem = SandboxItem;
        }
        foreach (var device in devices.Where(d => !shown.Any(i => d.Equals(i.Tag))))
        {
            Nav.MenuItems.Add(new NavigationViewItem
            {
                Content = name(device),
                Tag = device,
                Icon = new FontIcon { Glyph = glyph(device) },
            });
        }
        NoDevicesItem.Visibility = Nav.MenuItems.OfType<NavigationViewItem>().Any(i => i.Tag is ExternalDrive or Phone)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnSourceSelected(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: ExternalDrive drive })
            await ViewModel.OpenAsync(new MediaSource(drive.DisplayName, drive.Root));
        else if (args.SelectedItem is NavigationViewItem { Tag: Phone phone })
            await ViewModel.OpenAsync(new MediaSource(phone.Name, "", Phone: phone));
        else if (ReferenceEquals(args.SelectedItem, SandboxItem) && !_openedByViewModel)
            await ViewModel.OpenSandboxAsync();
    }

    private void SelectItems(IReadOnlyList<MediaItem> items)
    {
        // Сендбокс уже загружен, поэтому пункт меню меняется без повторного чтения папки.
        _openedByViewModel = true;
        Nav.SelectedItem = SandboxItem;
        _openedByViewModel = false;

        foreach (var item in items)
            Gallery.SelectedItems.Add(item);
        Gallery.ScrollIntoView(items[0]);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.Selection = [.. Gallery.SelectedItems.OfType<MediaItem>()];

    private void OnFilterChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) =>
        ViewModel.Filter = sender.SelectedItem?.Tag as MediaKind?;

    private async void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is MediaTile tile)
            await tile.ShowAsync(args.InRecycleQueue ? null : args.Item as MediaItem);
    }

    private void OnTileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not MediaTile { Item: { } item })
            return;
        if (item.PhoneFile is not null)
            ViewModel.Notify("Сначала добавьте файл в сендбокс: с телефона он не открывается.", InfoBarSeverity.Informational);
        else
            Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await ViewModel.ReloadAsync();

    private async void OnRefreshKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (EditorHost.Child is null)
            await ViewModel.ReloadAsync();
    }

    private async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { "*" }, CommitButtonText = "В сендбокс" };
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0)
            await ViewModel.ImportAsync([.. files.Select(f => f.Path)]);
    }

    private async void OnImport(object sender, RoutedEventArgs e) => await ViewModel.ImportSelectionAsync();

    private async void OnCompress(object sender, RoutedEventArgs e)
    {
        var dialog = new CompressDialog(ViewModel.Selection) { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.CompressSelectionAsync(dialog.Options);
    }

    private async void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (ReferenceEquals(args.InvokedItemContainer, ConnectItem))
            await new ConnectAiDialog(GetServerEnvironment()) { XamlRoot = Root.XamlRoot }.ShowAsync();
        else if (ReferenceEquals(args.InvokedItemContainer, AccountsItem))
            await ShowAccountsAsync();
        else if (ReferenceEquals(args.InvokedItemContainer, VersionItem))
            await OpenUpdateAsync();
    }

    /// <summary>Настройки для MCP-сервера, чтобы он работал с теми же папками, что и окно.</summary>
    private Dictionary<string, string> GetServerEnvironment()
    {
        var environment = new Dictionary<string, string>
        {
            ["PHOTOMARKET_SANDBOX"] = _sandbox.Root,
            ["PHOTOMARKET_MODELS"] = AiModelStore.DefaultFolder,
        };
        if (_ffmpeg.Executable is { } ffmpeg)
            environment["PHOTOMARKET_FFMPEG"] = ffmpeg;
        return environment;
    }

    private async Task ShowAccountsAsync()
    {
        var token = _secrets[Secret.GitHubToken];
        await new AccountsDialog(_secrets, _gmail, AppWindow.Id) { XamlRoot = Root.XamlRoot }.ShowAsync();
        if (_secrets[Secret.GitHubToken] == token)
            return;
        UpdateBar.IsOpen = false;
        _ = CheckForUpdatesAsync();
    }

    /// <summary>Возвращает ключ, а если его ещё нет, сначала открывает окно настройки.</summary>
    private async Task<string?> GetKeyAsync(Secret secret)
    {
        if (_secrets[secret] is null)
            await ShowAccountsAsync();
        return _secrets[secret];
    }

    private async void OnAskClaude(object sender, RoutedEventArgs e)
    {
        if (await GetKeyAsync(Secret.ClaudeKey) is { } key)
            await new AssistantDialog(key, GetServerEnvironment(), ViewModel.CanSend ? ViewModel.Selection : []) { XamlRoot = Root.XamlRoot }.RunAsync();
    }

    private async void OnDescribe(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit)
            return;
        var photo = ViewModel.Selection[0];
        if (await GetKeyAsync(Secret.OpenAiKey) is not { } key)
            return;
        var dialog = new DescribeDialog { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        await ViewModel.DescribeAsync(key, photo, dialog.Description);
        CollectGarbage();
    }

    private async void OnMail(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanSend)
            return;
        var files = ViewModel.Selection;
        if (_gmail.Address is null)
            await ShowAccountsAsync();
        if (_gmail.Address is null)
            return;
        var dialog = new MailDialog(_gmail, files) { XamlRoot = Root.XamlRoot };
        await dialog.ShowAsync();
        if (dialog.IsSent)
            ViewModel.Notify("Письмо отправлено.", InfoBarSeverity.Success);
        else if (dialog.IsInterrupted)
            ViewModel.Notify("Отправка прервана. Проверьте папку «Отправленные»: письмо могло успеть уйти.", InfoBarSeverity.Warning);
    }

    private async void OnReceiveByBluetooth(object sender, RoutedEventArgs e)
    {
        var received = await new BluetoothDialog(_sandbox) { XamlRoot = Root.XamlRoot }.RunAsync();
        if (received.Count > 0)
            await ViewModel.ShowInSandboxAsync(received);
    }

    private async void OnRemoveBackground(object sender, RoutedEventArgs e) =>
        await UseAiAsync("Удаление фона", new AiRequest(AiTool.RemoveBackground));

    private async void OnUpscaleTwice(object sender, RoutedEventArgs e) =>
        await UseAiAsync("Увеличение", new AiRequest(AiTool.Upscale, Scale: 2));

    private async void OnUpscaleFourTimes(object sender, RoutedEventArgs e) =>
        await UseAiAsync("Увеличение", new AiRequest(AiTool.Upscale, Scale: 4));

    private async void OnDenoiseSlightly(object sender, RoutedEventArgs e) =>
        await UseAiAsync("Шумоподавление", new AiRequest(AiTool.Denoise, Strength: 40));

    private async void OnDenoise(object sender, RoutedEventArgs e) =>
        await UseAiAsync("Шумоподавление", new AiRequest(AiTool.Denoise, Strength: 70));

    private async void OnDenoiseStrongly(object sender, RoutedEventArgs e) =>
        await UseAiAsync("Шумоподавление", new AiRequest(AiTool.Denoise, Strength: 100));

    private async Task UseAiAsync(string title, AiRequest request)
    {
        if (!ViewModel.CanUseAi)
            return;
        var photos = ViewModel.Selection.Where(i => i.Kind == MediaKind.Photo).ToList();
        var model = PhotoAi.ModelFor(request.Tool);
        if (!_models.IsInstalled(model))
        {
            var question = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "Скачать модель?",
                Content = new TextBlock
                {
                    Text = $"Для этого инструмента нужна модель: {FileSize.Format(model.Size)} с сайта {model.Url.Host}. "
                        + "Она скачивается один раз. Фото обрабатываются на этом компьютере и никуда не отправляются.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Скачать",
                CloseButtonText = "Отмена",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await question.ShowAsync() != ContentDialogResult.Primary)
                return;
            await ViewModel.DownloadModelAsync(model);
            if (!_models.IsInstalled(model))
                return;
        }
        await ViewModel.UseAiAsync(title, photos, request);
        CollectGarbage();
    }

    /// <summary>Кадры полного размера занимают сотни мегабайт, и сама среда вернула бы их системе нескоро.</summary>
    private static void CollectGarbage() =>
        Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));

    private async void OnEdit(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit || EditorHost.Child is not null)
            return;
        PhotoEditorView editor;
        try
        {
            editor = await PhotoEditorView.OpenAsync(_sandbox, ViewModel.Selection[0]);
        }
        catch (Exception ex) when (ex is MediaProcessingException or IOException or UnauthorizedAccessException)
        {
            ViewModel.Notify($"Не удалось открыть фото. {ex.Message}", InfoBarSeverity.Error);
            return;
        }
        if (EditorHost.Child is not null) // Кнопку успели нажать дважды.
            return;
        editor.Finished += async path =>
        {
            EditorHost.Child = null;
            Nav.Visibility = Visibility.Visible;
            CollectGarbage();
            if (path is null)
                return;
            await ViewModel.ShowInSandboxAsync([path]);
            ViewModel.Notify("Копия с правками сохранена в сендбокс.", InfoBarSeverity.Success);
        };
        Nav.Visibility = Visibility.Collapsed;
        EditorHost.Child = editor;
    }

    private async void OnReceiveFromPhone(object sender, RoutedEventArgs e) => await OpenPhoneTransferAsync([]);

    private async void OnSendToPhone(object sender, RoutedEventArgs e) => await OpenPhoneTransferAsync(ViewModel.Selection);

    private async Task OpenPhoneTransferAsync(IReadOnlyList<MediaItem> shared)
    {
        var received = await new PhoneTransferDialog(_sandbox, shared) { XamlRoot = Root.XamlRoot }.RunAsync();
        if (received.Count > 0)
            await ViewModel.ShowInSandboxAsync(received);
    }

    private void OnCancelOperation(object sender, RoutedEventArgs e) => ViewModel.CancelOperation();

    private void OnShowInFolder(object sender, RoutedEventArgs e) =>
        Start(new ProcessStartInfo("explorer.exe", $"/select,\"{ViewModel.Selection[0].Path}\""));

    private async void OnCopy(object sender, RoutedEventArgs e) => await CopyAsync();

    private async void OnCopyKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (EditorHost.Child is not null)
            return;
        args.Handled = true;
        await CopyAsync();
    }

    private Task CopyAsync() => SendAsync(async files =>
    {
        await _sharing.CopyAsync(files);
        ViewModel.Notify("Скопировано. Вставьте в чат или письмо через Ctrl+V.", InfoBarSeverity.Success);
    });

    private async void OnShare(object sender, RoutedEventArgs e) => await SendAsync(_sharing.ShareAsync);

    private async Task SendAsync(Func<IReadOnlyList<MediaItem>, Task> send)
    {
        if (!ViewModel.CanSend)
            return;
        var files = ViewModel.Selection;
        ViewModel.IsNoticeOpen = false;
        try
        {
            await send(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            ViewModel.Notify($"Не удалось передать файлы. {ex.Message} (код 0x{ex.HResult:X8})", InfoBarSeverity.Error);
        }
    }

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (!ViewModel.CanSend)
        {
            e.Cancel = true;
            return;
        }
        try
        {
            // У события нет отсрочки, а мессенджеры ждут готовые файлы сразу, поэтому ждём здесь.
            var files = e.Items.OfType<MediaItem>().ToList();
            e.Data.SetStorageItems(Task.Run(() => FileSharing.ToStorageFilesAsync(files)).GetAwaiter().GetResult());
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            _draggingOwnItems = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            e.Cancel = true;
            ViewModel.Notify($"Не удалось перетащить файлы: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => _draggingOwnItems = false;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_draggingOwnItems || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Добавить в сендбокс";
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_draggingOwnItems || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        var items = await e.DataView.GetStorageItemsAsync();
        await ViewModel.ImportAsync([.. items.Select(i => i.Path).Where(p => p.Length > 0)]);
    }

    private void Start(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ViewModel.Notify($"Не удалось открыть: {ex.Message}", InfoBarSeverity.Error);
        }
    }
}
