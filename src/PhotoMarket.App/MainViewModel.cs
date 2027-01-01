using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>The sandbox or a folder in it, a drive or a phone. A phone has no folder path, so its <paramref name="Root"/> is empty.</summary>
public sealed record MediaSource(string Title, string Root, bool IsSandbox = false, Phone? Phone = null);

public sealed partial class MainViewModel : ObservableObject
{
    private readonly Sandbox _sandbox;
    private readonly MediaCompressor _compressor;
    private readonly AiModelStore _models;
    private readonly PhotoAi _ai;
    private readonly OpenAiImages _images;
    private readonly MediaSource _sandboxSource;
    private readonly List<MediaItem> _all = [];
    private IReadOnlyList<MediaItem> _selection = [];
    private CancellationTokenSource? _scan;
    private CancellationTokenSource? _operation;

    public MainViewModel(Sandbox sandbox, MediaCompressor compressor, AiModelStore models)
    {
        _sandbox = sandbox;
        _compressor = compressor;
        _models = models;
        _ai = new PhotoAi(sandbox, models);
        _images = new OpenAiImages(sandbox);
        _sandboxSource = new MediaSource("Сендбокс", sandbox.Root, IsSandbox: true);
        Source = _sandboxSource;
    }

    /// <summary>Asks the window to select files, for example the ones just compressed.</summary>
    public event Action<IReadOnlyList<MediaItem>>? SelectRequested;

    /// <summary>A sandbox source was opened by the program itself, and the menu has to follow.</summary>
    public event Action<MediaSource>? SandboxOpened;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanImport), nameof(IsDevice), nameof(CanSend), nameof(CanCompress), nameof(CanEdit), nameof(CanUseAi), nameof(ShowSources), nameof(ShowGallery), nameof(ShowEmptyText), nameof(ShowCommands))]
    public partial MediaSource Source { get; private set; }

    /// <summary>The page with all the ways to add files is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSources), nameof(ShowGallery), nameof(ShowEmptyText), nameof(ShowCommands))]
    public partial bool IsAdding { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSources), nameof(ShowGallery), nameof(ShowEmptyText), nameof(ShowCommands))]
    public partial bool IsInSettings { get; set; }

    [ObservableProperty] public partial ObservableCollection<MediaItem> Items { get; private set; } = [];
    [ObservableProperty] public partial string CountText { get; private set; } = "";
    [ObservableProperty] public partial string SelectionText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanImport), nameof(CanSend), nameof(CanCompress), nameof(CanUseAi), nameof(ShowCommands))]
    public partial bool HasSelection { get; private set; }

    [ObservableProperty] public partial bool IsScanning { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSources), nameof(ShowGallery), nameof(ShowEmptyText), nameof(CanImportAll))]
    public partial bool IsEmpty { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanImport), nameof(CanCompress), nameof(CanUseAi), nameof(IsIdle), nameof(CanImportAll))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty] public partial string BusyText { get; private set; } = "";
    [ObservableProperty] public partial double BusyPercent { get; private set; }

    /// <summary>An operation is running, but how much is left is unknown.</summary>
    [ObservableProperty] public partial bool IsProgressUnknown { get; private set; }

    [ObservableProperty] public partial bool IsNoticeOpen { get; set; }
    [ObservableProperty] public partial string NoticeText { get; private set; } = "";
    [ObservableProperty] public partial InfoBarSeverity NoticeSeverity { get; private set; }

    /// <summary>Models are heavy, so the whole program works through one instance.</summary>
    public PhotoAi Ai => _ai;
    public OpenAiImages Images => _images;

    public bool IsIdle => !IsBusy;

    /// <summary>An empty sandbox has nothing to show, so it offers to add files at once.</summary>
    public bool ShowSources => !IsInSettings && (IsAdding || (IsEmpty && _all.Count == 0 && Source == _sandboxSource));
    public bool ShowGallery => !ShowSources && !IsInSettings;
    public bool ShowEmptyText => IsEmpty && ShowGallery;
    public bool ShowCommands => HasSelection && ShowGallery;
    public bool CanImportAll => !IsBusy && !IsEmpty;
    public bool CanImport => HasSelection && !IsBusy && !Source.IsSandbox;
    public bool IsDevice => !Source.IsSandbox;

    /// <summary>Other programs cannot read files directly from a phone, they have to be copied first.</summary>
    public bool CanSend => HasSelection && Source.Phone is null;
    public bool CanCompress => CanSend && !IsBusy;
    public bool CanEdit => CanSend && _selection is [{ Kind: MediaKind.Photo }];
    public bool CanUseAi => CanCompress && _selection.Any(i => i.Kind == MediaKind.Photo);

    public string EmptyText => _all.Count > 0
        ? "Файлов этого типа здесь нет."
        : Source.IsSandbox
            ? "В этой папке пока нет файлов."
            : Source.Phone is not null
                ? "Телефон не показал файлы. Разблокируйте его, разрешите доступ (на Android выберите «Передача файлов») и нажмите F5."
                : "На этом устройстве нет фото, видео и аудио.";

    public MediaKind? Filter
    {
        get;
        set
        {
            field = value;
            Rebuild();
        }
    }

    public IReadOnlyList<MediaItem> Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            HasSelection = value.Count > 0;
            SelectionText = $"Выбрано: {value.Count} · {FileSize.Format(value.Sum(i => i.Size))}";
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanUseAi));
        }
    }

    public Task OpenSandboxAsync() => OpenAsync(_sandboxSource);

    /// <param name="folder">The name of a folder inside the sandbox.</param>
    public Task OpenSandboxFolderAsync(string folder) => OpenAsync(SourceOf(folder));

    public Task ReloadAsync() => OpenAsync(Source);

    public async Task OpenAsync(MediaSource source)
    {
        _scan?.Cancel();
        using var scan = new CancellationTokenSource();
        _scan = scan;
        Source = source;
        _all.Clear();
        Rebuild();
        IsScanning = true;
        try
        {
            await foreach (var batch in ScanAsync(source, scan.Token))
            {
                if (scan.IsCancellationRequested)
                    return;
                _all.AddRange(batch);
                foreach (var item in batch.Where(Matches))
                    Items.Add(item);
                UpdateCount();
            }
            _all.Sort((a, b) => b.ModifiedUtc.CompareTo(a.ModifiedUtc));
            if (!HasSelection) // Sorting again would reset a selection made during loading.
                Rebuild();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            if (_scan == scan)
                Notify($"Не удалось прочитать «{source.Title}»: {ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            if (_scan == scan)
            {
                _scan = null;
                IsScanning = false;
                UpdateCount();
            }
        }
    }

    public Task ImportSelectionAsync()
    {
        var items = Selection;
        return RunAsync("Импорт", async (progress, ct) => await ShowImportedAsync(await _sandbox.ImportAsync(items, progress, ct)));
    }

    /// <summary>Copies everything that is shown on the open device, taking the filter into account.</summary>
    public Task ImportShownAsync()
    {
        IReadOnlyList<MediaItem> items = [.. Items];
        return RunAsync("Импорт", async (progress, ct) =>
        {
            CheckFreeSpace(items.Sum(i => i.Size));
            await ShowImportedAsync(await _sandbox.ImportAsync(items, progress, ct));
        });
    }

    /// <summary>Copies everything from a device without opening it.</summary>
    public Task ImportDeviceAsync(MediaSource source) => RunAsync("Импорт", async (progress, ct) =>
    {
        var items = new List<MediaItem>();
        await foreach (var batch in ScanAsync(source, ct))
        {
            items.AddRange(batch);
            BusyText = $"Ищу файлы на «{source.Title}»: {items.Count}";
        }
        ct.ThrowIfCancellationRequested();
        if (items.Count == 0)
        {
            Notify(source.Phone is null ? $"На «{source.Title}» нет фото, видео и аудио."
                : "Телефон не показал файлы. Разблокируйте его и разрешите доступ к файлам.", InfoBarSeverity.Warning);
            return;
        }
        CheckFreeSpace(items.Sum(i => i.Size));
        await ShowImportedAsync(await _sandbox.ImportAsync(items, progress, ct));
    });

    /// <summary>Imports files and folders. A folder keeps its name and subfolders, anything that is not media is skipped.</summary>
    public Task ImportAsync(IReadOnlyList<string> paths) => RunAsync("Импорт", async (progress, ct) =>
    {
        BusyText = "Ищу фото, видео и аудио…";
        var (files, size) = await Task.Run(() =>
        {
            var found = new List<ImportSource>();
            foreach (var source in paths.SelectMany(ImportSource.Expand))
            {
                ct.ThrowIfCancellationRequested();
                if (!_sandbox.Contains(source.Path)) // The added folder may have the sandbox inside.
                    found.Add(source);
            }
            return (found, found.Sum(f => new FileInfo(f.Path) is { Exists: true } file ? file.Length : 0));
        }, ct);
        if (files.Count == 0)
        {
            Notify("Здесь нет новых фото, видео или аудио.", InfoBarSeverity.Warning);
            return;
        }
        CheckFreeSpace(size);
        await ShowImportedAsync(await _sandbox.ImportAsync(files, progress, ct));
    });

    public Task AddFromDriveAsync(GoogleFiles google, GoogleClient client, Action<Uri> openBrowser) => RunAsync("Google Диск", async (progress, ct) =>
    {
        BusyText = "Google Диск: войдите и выберите файлы в браузере… " + GoogleHelp.TestUsers;
        await ShowImportedAsync(await google.AddFromDriveAsync(client, openBrowser, progress, ct));
    });

    public Task AddFromPhotosAsync(GoogleFiles google, GoogleClient client, Action<Uri> openBrowser) => RunAsync("Google Фото", async (progress, ct) =>
    {
        BusyText = "Google Фото: войдите в браузере… " + GoogleHelp.TestUsers;
        await ShowImportedAsync(await google.AddFromPhotosAsync(client, openBrowser, progress,
            () => BusyText = "Google Фото: выберите снимки в браузере и нажмите «Готово»…", ct));
    });

    private void CheckFreeSpace(long needed)
    {
        if (_sandbox.GetFreeSpace() is { } free && needed > free)
            throw new IOException($"на диске с сендбоксом не хватает места: нужно {FileSize.Format(needed)}, свободно {FileSize.Format(free)}.");
    }

    private async Task ShowImportedAsync(IReadOnlyList<ImportResult> results)
    {
        var imported = results.Count(r => r.Status == ImportStatus.Imported);
        var duplicates = results.Count(r => r.Status == ImportStatus.Duplicate);
        var failed = results.Where(r => r.Status == ImportStatus.Failed).ToList();
        var text = $"Добавлено в сендбокс: {imported}.";
        if (duplicates > 0)
            text += $" Уже были там: {duplicates}.";
        if (failed.Count > 0)
            text += $" Не скопировано: {failed.Count}. {Path.GetFileName(failed[0].Source)}: {failed[0].Error}";
        Notify(text, failed.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);

        if (Source.IsSandbox || IsAdding)
            await ShowInSandboxAsync(results.Select(r => r.Path), openFolder: true);
    }

    public Task CompressSelectionAsync(CompressionOptions options)
    {
        var items = Selection;
        return RunAsync("Сжатие", async (progress, ct) =>
        {
            var results = await _compressor.CompressAsync(items, options, progress, ct);
            var done = results.Where(r => r.Status == CompressionStatus.Compressed).ToList();
            var notSmaller = results.Count(r => r.Status == CompressionStatus.NotSmaller);
            var failed = results.Where(r => r.Status == CompressionStatus.Failed).ToList();

            var parts = new List<string>();
            if (done.Count > 0)
            {
                var before = done.Sum(r => r.Source.Size);
                var after = done.Sum(r => r.ResultSize);
                parts.Add($"Было {FileSize.Format(before)}, стало {FileSize.Format(after)} (−{100 - 100 * after / before}%).");
            }
            if (notSmaller > 0)
                parts.Add($"Уже сжаты, копия не создана: {notSmaller}.");
            if (failed.Count > 0)
                parts.Add($"Не удалось: {failed.Count}. {failed[0].Source.Name}: {failed[0].Error}");
            Notify(string.Join(" ", parts),
                failed.Count > 0 ? InfoBarSeverity.Warning
                : done.Count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational);

            if (done.Count > 0)
                await ShowInSandboxAsync(done.Select(r => r.Path));
        });
    }

    public Task DownloadModelAsync(AiModel model) => RunAsync("Скачивание модели", (progress, ct) =>
        _models.DownloadAsync(model, new Progress<double>(f =>
            progress.Report(new OperationProgress(0, 1, FileSize.Format(model.Size), f))), ct));

    /// <summary>Processes the selected photos. Video and audio in the selection are skipped.</summary>
    public Task UseAiAsync(string title, IReadOnlyList<MediaItem> photos, AiRequest request) => RunAsync(title, async (progress, ct) =>
    {
        var results = await _ai.ProcessAsync(photos, request, progress, ct);
        var done = results.Where(r => r.Path is not null).ToList();
        var failed = results.Where(r => r.Error is not null).ToList();
        var text = done.Count > 0 ? $"{title}: готово, копий в сендбоксе: {done.Count}." : "";
        if (failed.Count > 0)
            text += $" Не удалось: {failed.Count}. {failed[0].Source.Name}: {failed[0].Error}";
        Notify(text.Trim(), failed.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        if (done.Count > 0)
            await ShowInSandboxAsync(done.Select(r => r.Path));
    });

    public Task DescribeAsync(string apiKey, MediaItem photo, string description) => RunAsync("Изменение по описанию", async (_, ct) =>
    {
        var path = await _images.EditAsync(apiKey, photo, description, ct);
        await ShowInSandboxAsync([path]);
        Notify("Изменённая копия сохранена в сендбокс.", InfoBarSeverity.Success);
    });

    /// <summary>Adds files created by another program to the open sandbox. The selection and scroll position are kept.</summary>
    /// <returns>false if the list is changing right now and the call should be repeated later.</returns>
    public bool AddNewFiles(IReadOnlyList<MediaItem> files)
    {
        if (IsBusy || IsScanning)
            return false;
        if (!Source.IsSandbox)
            return true; // The list will be read again when the sandbox is opened.
        files = [.. files.Where(f => IsInside(Source, f.Path))];
        var known = _all.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(f => known.Add(f.Path)))
        {
            _all.Insert(0, file);
            if (Matches(file))
                Items.Insert(0, file);
        }
        UpdateCount();
        return true;
    }

    public void CancelOperation() => _operation?.Cancel();

    public void Notify(string text, InfoBarSeverity severity)
    {
        NoticeText = text;
        NoticeSeverity = severity;
        IsNoticeOpen = true;
    }

    /// <summary>Opens the sandbox and selects these files in it.</summary>
    /// <param name="openFolder">Shows files from one added folder in that folder and not among all the files.</param>
    public async Task ShowInSandboxAsync(IEnumerable<string?> paths, bool openFolder = false)
    {
        var wanted = paths.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        Selection = [];
        var source = Source.IsSandbox && wanted.Count > 0 && wanted.All(p => IsInside(Source, p)) ? Source : _sandboxSource;
        var folders = wanted.Select(p => Path.GetRelativePath(_sandbox.Root, p).Split(Path.DirectorySeparatorChar)[0])
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        if (openFolder && folders is [var folder] && await Task.Run(() => _sandbox.GetFolders().Contains(folder, StringComparer.OrdinalIgnoreCase)))
            source = SourceOf(folder);
        IsAdding = false;
        await OpenAsync(source);
        SandboxOpened?.Invoke(source);
        var items = Items.Where(i => wanted.Contains(i.Path)).ToList();
        if (items.Count > 0)
            SelectRequested?.Invoke(items);
    }

    private MediaSource SourceOf(string folder) => new(folder, Path.Combine(_sandbox.Root, folder), IsSandbox: true);

    private static bool IsInside(MediaSource source, string path) =>
        source.Root.Length > 0 && path.StartsWith(source.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static IAsyncEnumerable<IReadOnlyList<MediaItem>> ScanAsync(MediaSource source, CancellationToken ct) =>
        source.Phone is { } phone ? PhoneScanner.ScanAsync(phone.Root, ct) : MediaScanner.ScanAsync(source.Root, ct);

    private async Task RunAsync(string title, Func<IProgress<OperationProgress>, CancellationToken, Task> action)
    {
        if (IsBusy)
        {
            Notify("Дождитесь окончания текущей операции или отмените её.", InfoBarSeverity.Informational);
            return;
        }
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsNoticeOpen = false;
        BusyText = $"{title}…";
        BusyPercent = 0;
        IsProgressUnknown = true;
        IsBusy = true;
        try
        {
            await action(new Progress<OperationProgress>(p =>
            {
                BusyText = $"{title}: {p.Done + 1} из {p.Total} · {p.CurrentName}";
                BusyPercent = p.Fraction * 100;
                IsProgressUnknown = false;
            }), operation.Token);
        }
        catch (OperationCanceledException)
        {
            Notify($"{title}: отменено. Готовые файлы остались в сендбоксе.", InfoBarSeverity.Informational);
            if (Source.IsSandbox)
                await ReloadAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MediaProcessingException or ServiceException)
        {
            Notify($"{title}: {ex.Message}", InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            // An error in one file must not close the program along with the rest of the work.
            ErrorLog.Write(ex);
            Notify($"{title}: непредвиденная ошибка. Подробности в {ErrorLog.FilePath}", InfoBarSeverity.Error);
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }

    private bool Matches(MediaItem item) => Filter is null || item.Kind == Filter;

    private void Rebuild()
    {
        Items = new ObservableCollection<MediaItem>(_all.Where(Matches));
        UpdateCount();
    }

    private void UpdateCount()
    {
        CountText = Items.Count == 0 ? "" : $"{Items.Count} · {FileSize.Format(Items.Sum(i => i.Size))}";
        IsEmpty = Items.Count == 0 && !IsScanning;
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(ShowSources));
        OnPropertyChanged(nameof(ShowGallery));
        OnPropertyChanged(nameof(ShowEmptyText));
        OnPropertyChanged(nameof(ShowCommands));
    }
}
