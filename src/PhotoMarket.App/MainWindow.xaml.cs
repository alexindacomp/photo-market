using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PhotoMarket.Core;
using Windows.Graphics;

namespace PhotoMarket.App;

public sealed partial class MainWindow : Window
{
    private const int MaxSelected = 300;

    private readonly Sandbox _sandbox = new(Environment.GetEnvironmentVariable("PHOTOMARKET_SANDBOX") ?? Sandbox.DefaultRoot);
    private readonly Ffmpeg _ffmpeg = Ffmpeg.Locate();
    private readonly AiModelStore _models = new(AiModelStore.DefaultFolder);
    private readonly WindowsSecrets _secrets = new();
    private readonly Gmail _gmail;
    private readonly GoogleFiles _google;
    private readonly Updater _updater;
    private readonly DriveMonitor _drives = new();
    private readonly PhoneMonitor _phones = new();
    private readonly DeviceChangeHook _deviceHook;
    private readonly FileSharing _sharing;
    private readonly SandboxWatcher _watcher;
    private PhotoEditorView? _editor;
    private bool _draggingOwnItems;

    public MainWindow()
    {
        ViewModel = new MainViewModel(_sandbox, new MediaCompressor(_sandbox, _ffmpeg), _models);
        _gmail = new Gmail(_secrets);
        _google = new GoogleFiles(_secrets, _sandbox);
        _updater = new Updater(AppContext.BaseDirectory, AppVersion.Current, source: Updater.CustomSource);
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "PhotoMarket.ico")); // For the taskbar and Alt+Tab.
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
        _drives.Changed += drives => DispatcherQueue.TryEnqueue(() => ShowDevices<ExternalDrive>([.. drives.Select(Describe)]));
        _phones.Changed += phones => DispatcherQueue.TryEnqueue(() => ShowDevices<Phone>([.. phones.Select(Describe)]));
        _drives.Start();
        _phones.Start();

        _watcher = new SandboxWatcher(_sandbox.Root, DispatcherQueue, ViewModel.AddNewFiles);

        ViewModel.SelectRequested += SelectItems;
        ViewModel.SandboxOpened += FollowSandbox;
        ViewModel.PropertyChanged += OnViewModelChanged;
        Sources.Chosen += OnSourceChosen;
        Sources.OpenRequested += source => Nav.SelectedItem = _deviceItems.FirstOrDefault(d => d.Device.Source == source).Item ?? SandboxItem;
        Sources.AddAllRequested += source => _ = ViewModel.ImportDeviceAsync(source);
        Sources.ShowDevices([]);
        Closed += (_, _) =>
        {
            ViewModel.CancelOperation();
            _updateTimer.Stop();
            _deviceHook.Dispose();
            _drives.Dispose();
            _phones.Dispose();
            _watcher.Dispose();
            _gmail.Dispose();
            _google.Dispose();
            _editor?.Abandon();
        };
        Nav.SelectedItem = SandboxItem;
        StartUpdateChecks();
    }

    public MainViewModel ViewModel { get; }

    private double GetDpiScale() =>
        NativeMethods.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;

    private void SelectItems(IReadOnlyList<MediaItem> items)
    {
        foreach (var item in items.Take(MaxSelected)) // Selecting thousands of tiles one by one freezes the window.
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

    /// <summary>A photo opens in the editor of the program, video and audio in the system player.</summary>
    private async void OnTileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not MediaTile { Item: { } item })
            return;
        if (item.PhoneFile is not null)
            ViewModel.Notify("Сначала добавьте файл в сендбокс: с телефона он не открывается.", InfoBarSeverity.Informational);
        else if (item.Kind == MediaKind.Photo)
            await OpenEditorAsync(item);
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

    private async void OnImport(object sender, RoutedEventArgs e) => await ViewModel.ImportSelectionAsync();

    private async void OnCompress(object sender, RoutedEventArgs e)
    {
        var dialog = new CompressDialog(ViewModel.Selection) { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.CompressSelectionAsync(dialog.Options);
    }

    private async Task OpenMenuWindowAsync(object item)
    {
        if (ReferenceEquals(item, ConnectItem))
            await new ConnectAiDialog(GetServerEnvironment()) { XamlRoot = Root.XamlRoot }.ShowAsync();
        else if (ReferenceEquals(item, AccountsItem))
            await ShowAccountsAsync();
        else if (ReferenceEquals(item, ModelsItem))
            await new ModelsDialog(_models) { XamlRoot = Root.XamlRoot }.ShowAsync();
        else
            await OpenUpdateAsync();
    }

    /// <summary>Settings that make the MCP server work with the same folders as the window.</summary>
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

    private async Task ShowAccountsAsync() =>
        await new AccountsDialog(_secrets, _gmail, _google, AppWindow.Id) { XamlRoot = Root.XamlRoot }.ShowAsync();

    /// <summary>Returns the key. If there is none yet, opens the settings window first.</summary>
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
        var model = _models.Current(request.Tool);
        if (!_models.IsInstalled(model))
        {
            if (!await ModelQuestion.AskAsync(Root.XamlRoot, model))
                return;
            await ViewModel.DownloadModelAsync(model);
            if (!_models.IsInstalled(model))
                return;
        }
        await ViewModel.UseAiAsync(title, photos, request);
        CollectGarbage();
    }

    /// <summary>Full-size frames take hundreds of megabytes, and the runtime would be slow to return them to the system.</summary>
    private static void CollectGarbage() =>
        Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));

    private async void OnEdit(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CanEdit)
            await OpenEditorAsync(ViewModel.Selection[0]);
    }

    private async Task OpenEditorAsync(MediaItem photo)
    {
        if (EditorHost.Child is not null)
            return;
        PhotoEditorView editor;
        try
        {
            editor = await PhotoEditorView.OpenAsync(new EditorServices(_sandbox, _models, ViewModel.Ai, ViewModel.Images, GetKeyAsync), photo);
        }
        catch (Exception ex) when (ex is MediaProcessingException or IOException or UnauthorizedAccessException)
        {
            ViewModel.Notify($"Не удалось открыть фото. {ex.Message}", InfoBarSeverity.Error);
            return;
        }
        if (EditorHost.Child is not null) // The photo was opened twice in a row.
        {
            editor.Abandon();
            return;
        }
        editor.Finished += async path =>
        {
            EditorHost.Child = _editor = null;
            Nav.Visibility = Visibility.Visible;
            CollectGarbage();
            if (path is null)
                return;
            await ViewModel.ShowInSandboxAsync([path]);
            ViewModel.Notify("Копия с правками сохранена в сендбокс.", InfoBarSeverity.Success);
        };
        Nav.Visibility = Visibility.Collapsed;
        EditorHost.Child = _editor = editor;
        editor.Focus(FocusState.Programmatic);
    }

    private void OnCancelOperation(object sender, RoutedEventArgs e) => ViewModel.CancelOperation();

    private void OnShowInFolder(object sender, RoutedEventArgs e) =>
        Start(new ProcessStartInfo("explorer.exe", $"/select,\"{ViewModel.Selection[0].Path}\""));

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
