using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <param name="GetKey">Returns an API key and asks the user for it if there is none yet.</param>
public sealed record EditorServices(
    Sandbox Sandbox, AiModelStore Models, PhotoAi Ai, OpenAiImages Images, Func<Secret, Task<string?>> GetKey);

/// <summary>The photo editor: panels with tools, history and saving. The picture itself is in the other part of the class.</summary>
public sealed partial class PhotoEditorView : UserControl
{
    private const int PreviewSide = 1600;
    private const int SampleSide = 160;

    private enum Panel { Crop, Light, Filters, Draw, Ai }

    private static readonly (string Title, string Icon)[] PanelTitles =
        [("Кадр", "tool-crop"), ("Свет", "tool-light"), ("Фильтры", "tool-filter"), ("Рисунок", "tool-draw"), ("AI", "tool-ai")];

    // In the same order as the list items in the markup. Zero means the proportions of the photo itself.
    private static readonly double?[] Ratios = [null, 0, 1, 4.0 / 5, 9.0 / 16, 16.0 / 9, 4.0 / 3, 3.0 / 2];

    private readonly EditorServices _services;
    private readonly EditSession _session;
    private readonly List<FilterTile> _filters = [];
    private readonly ToggleButton[] _pens;
    private PixelImage? _sampledFrom;
    private CancellationTokenSource? _busy;
    private PhotoEdit? _live;
    private bool _syncing;

    private PhotoEditorView(EditorServices services, EditSession session)
    {
        _services = services;
        _session = session;
        InitializeComponent();
        FileName.Text = session.Item.Name;
        _pens = [Pen, Marker, Line, Arrow, Box, Oval, Eraser];
        PenColor.Selected = 0xFFE5322D;

        foreach (var (title, icon) in PanelTitles)
        {
            var content = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new Image { Width = 26, Height = 26, Source = Icons.Load(icon) });
            content.Children.Add(new TextBlock { Text = title, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center });
            var item = new ListViewItem { Content = content };
            AutomationProperties.SetName(item, title);
            Rail.Items.Add(item);
        }
        foreach (var filter in PhotoFilter.All.Prepend(null))
        {
            var tile = new FilterTile(filter);
            _filters.Add(tile);
            Filters.Items.Add(tile);
        }

        Bind(Brightness, (e, v) => e with { Brightness = v });
        Bind(Exposure, (e, v) => e with { Exposure = v });
        Bind(Contrast, (e, v) => e with { Contrast = v });
        Bind(Highlights, (e, v) => e with { Highlights = v });
        Bind(Shadows, (e, v) => e with { Shadows = v });
        Bind(Vignette, (e, v) => e with { Vignette = v });
        Bind(Saturation, (e, v) => e with { Saturation = v });
        Bind(Warmth, (e, v) => e with { Warmth = v });
        Bind(Tint, (e, v) => e with { Tint = v });
        Bind(Sharpness, (e, v) => e with { Sharpness = v });
        Bind(Straighten, (e, v) => e with { Straighten = v });
        Bind(AutoIntensity, (e, v) => e with { AutoIntensity = v });
        Bind(FilterIntensity, (e, v) => e with { FilterIntensity = v });
        Bind(BlurStrength, (e, v) => e.Background is { } b ? e with { Background = b with { Blur = v } } : e);
        Bind(CaptionSize, (e, v) => e.Caption is { } c ? e with { Caption = c with { Size = v / 100 } } : e);
        CaptionColor.Changed += color => Change(e => e.Caption is { } c ? e with { Caption = c with { Color = color } } : e);
        BackgroundColor.Changed += color => Change(e => e.Background is { } b ? e with { Background = b with { Color = color } } : e);

        Rail.SelectedIndex = (int)Panel.Crop;
        Loaded += (_, _) => Update();
    }

    /// <summary>The editor has finished. The path of the saved copy, or null if the edits were cancelled.</summary>
    public event Action<string?>? Finished;

    /// <summary>The edit that is on the screen, including the one still being dragged.</summary>
    private PhotoEdit Edit => _live ?? _session.Edit;

    private Panel CurrentPanel => (Panel)Math.Max(0, Rail.SelectedIndex);

    public static async Task<PhotoEditorView> OpenAsync(EditorServices services, MediaItem item) =>
        new(services, await EditSession.OpenAsync(services.Sandbox, item, PreviewSide));

    /// <summary>Stops the work and deletes temporary files.</summary>
    public async void Abandon()
    {
        _busy?.Cancel();
        await _session.DisposeAsync();
        await _services.Ai.ReleaseAsync();
    }

    private void Bind(EditSlider slider, Func<PhotoEdit, double, PhotoEdit> change) =>
        slider.Changed += (_, value) => Change(e => change(e, value), slider.Name);

    private void Change(Func<PhotoEdit, PhotoEdit> change, string? key = null)
    {
        if (_syncing || _busy is not null)
            return;
        CompareButton.IsChecked = false;
        _session.Commit(change(_session.Edit), key);
        Update();
    }

    /// <summary>Shows the current state everywhere: in the panels, on the buttons and in the picture.</summary>
    private void Update()
    {
        _syncing = true;
        var edit = Edit;
        Brightness.Value = edit.Brightness;
        Exposure.Value = edit.Exposure;
        Contrast.Value = edit.Contrast;
        Highlights.Value = edit.Highlights;
        Shadows.Value = edit.Shadows;
        Vignette.Value = edit.Vignette;
        Saturation.Value = edit.Saturation;
        Warmth.Value = edit.Warmth;
        Tint.Value = edit.Tint;
        Sharpness.Value = edit.Sharpness;
        Straighten.Value = edit.Straighten;
        Auto.IsChecked = edit.Auto is not null;
        AutoIntensity.Value = edit.AutoIntensity;
        AutoIntensity.Visibility = Show(edit.Auto is not null);
        Filters.SelectedIndex = _filters.FindIndex(f => f.Filter == edit.Filter);
        FilterIntensity.Value = edit.FilterIntensity;
        FilterIntensity.Visibility = Show(edit.Filter is not null);

        BackgroundKeep.IsChecked = edit.Background is null;
        BackgroundBlur.IsChecked = edit.Background?.Mode == BackgroundMode.Blur;
        BackgroundRemove.IsChecked = edit.Background?.Mode == BackgroundMode.Remove;
        BackgroundReplace.IsChecked = edit.Background?.Mode == BackgroundMode.Replace;
        BlurStrength.Visibility = Show(edit.Background?.Mode == BackgroundMode.Blur);
        BackgroundColor.Visibility = Show(edit.Background?.Mode == BackgroundMode.Replace);
        if (edit.Background is { } background)
        {
            BlurStrength.Value = background.Blur;
            BackgroundColor.Selected = background.Color;
        }

        CaptionTools.Visibility = Show(edit.Caption is not null);
        if (CaptionText.Text.ReplaceLineEndings("\n") != (edit.Caption?.Text ?? "").ReplaceLineEndings("\n")
            && !(edit.Caption is null && string.IsNullOrWhiteSpace(CaptionText.Text)))
            CaptionText.Text = edit.Caption?.Text ?? "";
        if (edit.Caption is { } caption)
        {
            CaptionSize.Value = caption.Size * 100;
            CaptionColor.Selected = caption.Color;
        }
        _syncing = false;

        var (width, height) = _session.ResultSize;
        SizeText.Text = $"{width} × {height}";
        UndoButton.IsEnabled = _session.CanUndo;
        RedoButton.IsEnabled = _session.CanRedo;
        ResetButton.IsEnabled = CompareButton.IsEnabled = _session.IsChanged;
        DrawStrokes();
        Arrange();
        Render();
        ShowSamples();
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void OnPanelChanged(object sender, SelectionChangedEventArgs e)
    {
        CropPanel.Visibility = Show(CurrentPanel == Panel.Crop);
        LightPanel.Visibility = Show(CurrentPanel == Panel.Light);
        FilterPanel.Visibility = Show(CurrentPanel == Panel.Filters);
        DrawPanel.Visibility = Show(CurrentPanel == Panel.Draw);
        AiPanel.Visibility = Show(CurrentPanel == Panel.Ai);
        Tools.ChangeView(null, 0, null, true);
        ResetZoom();
        ClearPainted();
        Arrange();
        ShowSamples();
    }

    // Crop

    /// <summary>The selected aspect ratio in fractions of the photo: the crop works in fractions, not pixels.</summary>
    private double? CropAspectFor(PhotoEdit edit) => Ratios[Math.Max(0, Ratio.SelectedIndex)] is { } ratio
        ? (ratio == 0 ? 1 : ratio / AspectOf(edit))
        : null;

    private void OnRatioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            Change(FitToRatio);
    }

    // The selected aspect ratio applies to the result, so the crop is rebuilt after a rotation.
    private PhotoEdit FitToRatio(PhotoEdit edit) => CropAspectFor(edit) is { } aspect ? edit with { Crop = CropRect.Largest(aspect) } : edit;

    private void OnRotateLeft(object sender, RoutedEventArgs e) => Change(edit => FitToRatio(edit.RotateLeft()));

    private void OnRotateRight(object sender, RoutedEventArgs e) => Change(edit => FitToRatio(edit.RotateRight()));

    private void OnMirror(object sender, RoutedEventArgs e) => Change(edit => edit.Mirror());

    private void OnFlipVertically(object sender, RoutedEventArgs e) => Change(edit => edit.Mirror().RotateRight().RotateRight());

    // Light and filters

    private void OnAuto(object sender, RoutedEventArgs e)
    {
        var preview = _session.Current.Base.Preview;
        Change(edit => edit with { Auto = edit.Auto is null ? AutoTone.Find(preview) : null, AutoIntensity = 100 });
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && Filters.SelectedIndex >= 0)
            Change(edit => edit with { Filter = _filters[Filters.SelectedIndex].Filter });
    }

    /// <summary>Shows the filters on the open photo. The samples are redrawn only when the photo itself changes.</summary>
    private async void ShowSamples()
    {
        var source = _session.Current.Base.Preview;
        if (CurrentPanel != Panel.Filters || ReferenceEquals(source, _sampledFrom))
            return;
        _sampledFrom = source;
        var samples = await Task.Run(() =>
        {
            var small = source.Shrink(SampleSide);
            return _filters.Select(f =>
            {
                var image = small with { Pixels = new byte[small.Pixels.Length] };
                PhotoEditor.Adjust(small, image.Pixels, new PhotoEdit { Filter = f.Filter });
                Bitmaps.Premultiply(image.Pixels);
                return image;
            }).ToList();
        });
        for (var i = 0; i < samples.Count; i++)
            _filters[i].Show(samples[i]);
    }

    // Drawing and text

    private void OnPen(object sender, RoutedEventArgs e)
    {
        foreach (var pen in _pens)
            pen.IsChecked = ReferenceEquals(pen, sender);
    }

    private void OnCaptionTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = CaptionText.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_session.Edit.Caption is not null)
                Change(edit => edit with { Caption = null }, nameof(CaptionText));
        }
        else if (_session.Edit.Caption?.Text != text) // The event comes later than the change, when the text may be already applied.
        {
            Change(edit => edit with
            {
                Caption = edit.Caption is { } caption ? caption with { Text = text }
                    : new PhotoCaption(text, edit.Crop.X + edit.Crop.Width / 2, edit.Crop.Y + edit.Crop.Height * 0.85,
                        CaptionSize.Value / 100, CaptionColor.Selected),
            }, nameof(CaptionText));
        }
    }

    // AI

    private void OnKeepBackground(object sender, RoutedEventArgs e) => Change(edit => edit with { Background = null });

    private async void OnBlurBackground(object sender, RoutedEventArgs e) => await ChangeBackgroundAsync(BackgroundMode.Blur);

    private async void OnRemoveBackground(object sender, RoutedEventArgs e) => await ChangeBackgroundAsync(BackgroundMode.Remove);

    private async void OnReplaceBackground(object sender, RoutedEventArgs e) => await ChangeBackgroundAsync(BackgroundMode.Replace);

    private async Task ChangeBackgroundAsync(BackgroundMode mode)
    {
        if (_session.Current.Base.Subject is null && await EnsureModelAsync(AiTool.RemoveBackground))
        {
            await RunAsync("Ищу главный объект", async (_, ct) =>
                _session.SetSubject(await _services.Ai.FindSubjectAsync(_session.Current.Base.Preview, ct)));
        }
        if (_session.Current.Base.Subject is not null)
            Change(edit => edit with { Background = new BackgroundEdit(mode, BlurStrength.Value, BackgroundColor.Selected) });
        Update(); // The pressed button goes back if nothing has changed.
    }

    private void OnObjectBrush(object sender, RoutedEventArgs e)
    {
        ObjectTools.Visibility = Show(ObjectBrush.IsChecked == true);
        ClearPainted();
    }

    private void OnClearObject(object sender, RoutedEventArgs e) => ClearPainted();

    private async void OnRemoveObject(object sender, RoutedEventArgs e)
    {
        if (_painted.Count == 0 || !await EnsureModelAsync(AiTool.RemoveObject))
            return;
        var (edit, strokes) = (_session.Edit, _painted.ToArray());
        if (await RunAsync("Убираю объект", (_, ct) => _session.ApplyAsync((image, token) =>
                _services.Ai.RemoveObjectAsync(image, PhotoInpainting.ToMask(edit, strokes, image.Width, image.Height), token), ct: ct)))
            ClearPainted();
    }

    private async void OnUpscaleTwice(object sender, RoutedEventArgs e) => await EnhanceAsync("Увеличиваю фото", new AiRequest(AiTool.Upscale, Scale: 2));

    private async void OnUpscaleFourTimes(object sender, RoutedEventArgs e) => await EnhanceAsync("Увеличиваю фото", new AiRequest(AiTool.Upscale, Scale: 4));

    private async void OnDenoise(object sender, RoutedEventArgs e) =>
        await EnhanceAsync("Убираю шум", new AiRequest(AiTool.Denoise, Strength: (int)NoiseStrength.Value));

    private async Task EnhanceAsync(string title, AiRequest request)
    {
        if (await EnsureModelAsync(request.Tool))
            await RunAsync(title, (progress, ct) => _session.ApplyAsync((image, token) => _services.Ai.ApplyAsync(image, request, progress, token), ct: ct));
    }

    private void OnPromptChanged(object sender, TextChangedEventArgs e) => RedrawButton.IsEnabled = Prompt.Text.Trim().Length > 0;

    private async void OnRedraw(object sender, RoutedEventArgs e)
    {
        var prompt = Prompt.Text.Trim();
        if (prompt.Length == 0 || _busy is not null || await _services.GetKey(Secret.OpenAiKey) is not { } key)
            return;
        await RunAsync("OpenAI рисует фото. Это занимает до двух минут", (_, ct) =>
            _session.ApplyAsync((image, token) => _services.Images.RedrawAsync(key, image, _session.Item, prompt, token), redrawn: true, ct));
    }

    private async Task<bool> EnsureModelAsync(AiTool tool)
    {
        var model = _services.Models.Current(tool);
        if (_busy is not null)
            return false;
        if (!_services.Models.IsInstalled(model) && await ModelQuestion.AskAsync(XamlRoot, model))
            await RunAsync($"Скачиваю модель, {FileSize.Format(model.Size)}", (progress, ct) => _services.Models.DownloadAsync(model, progress, ct));
        return _services.Models.IsInstalled(model);
    }

    /// <summary>Runs a long operation. Everything except the cancel button is disabled meanwhile.</summary>
    /// <returns>true if it was finished.</returns>
    private async Task<bool> RunAsync(string title, Func<IProgress<double>, CancellationToken, Task> action, bool canCancel = true)
    {
        if (_busy is not null)
            return false;
        using var busy = _busy = new CancellationTokenSource();
        Failure.IsOpen = false;
        CompareButton.IsChecked = false;
        BusyText.Text = title + "…";
        BusyProgress.IsIndeterminate = true;
        BusyCancel.Visibility = Show(canCancel);
        SetBusy(true);
        try
        {
            await action(new Progress<double>(f =>
            {
                BusyProgress.IsIndeterminate = false;
                BusyProgress.Value = f;
            }), busy.Token);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is MediaProcessingException or ServiceException or IOException or UnauthorizedAccessException)
        {
            ShowFailure(ex.Message);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            ShowFailure($"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}");
        }
        finally
        {
            _busy = null;
            SetBusy(false);
            Update();
        }
        return false;
    }

    private void SetBusy(bool busy)
    {
        Busy.Visibility = Show(busy);
        BusyRing.IsActive = busy;
        TopBarIsEnabled(!busy);
        Tools.IsEnabled = Rail.IsEnabled = !busy;

        void TopBarIsEnabled(bool enabled) =>
            UndoButton.IsEnabled = RedoButton.IsEnabled = CompareButton.IsEnabled = ResetButton.IsEnabled = SaveButton.IsEnabled = enabled;
    }

    private void OnCancelBusy(object sender, RoutedEventArgs e) => _busy?.Cancel();

    private void ShowFailure(string text)
    {
        Failure.Message = text;
        Failure.IsOpen = true;
    }

    // History and saving

    private void OnUndo(object sender, RoutedEventArgs e) => Travel(_session.Undo);

    private void OnRedo(object sender, RoutedEventArgs e) => Travel(_session.Redo);

    private void OnUndoKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Travel(_session.Undo);
    }

    private void OnRedoKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Travel(_session.Redo);
    }

    private void OnReset(object sender, RoutedEventArgs e) => Travel(() =>
    {
        Ratio.SelectedIndex = 0;
        _session.Reset();
    });

    private void Travel(Action step)
    {
        if (_busy is not null || _live is not null)
            return;
        CompareButton.IsChecked = false;
        ClearPainted();
        step();
        Update();
    }

    private void OnCompare(object sender, RoutedEventArgs e)
    {
        Arrange();
        Render();
    }

    private async void OnBack(object sender, RoutedEventArgs e)
    {
        _busy?.Cancel();
        if (_session.IsChanged)
        {
            var answer = await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Сохранить правки?",
                Content = "Оригинал не изменится, в сендбоксе появится копия.",
                PrimaryButtonText = "Сохранить копию",
                SecondaryButtonText = "Не сохранять",
                CloseButtonText = "Остаться",
                DefaultButton = ContentDialogButton.Primary,
            }.ShowAsync();
            if (answer == ContentDialogResult.Primary)
                await SaveAsync();
            if (answer != ContentDialogResult.Secondary)
                return;
        }
        Finish(null);
    }

    private async void OnSave(object sender, RoutedEventArgs e) => await SaveAsync();

    private async void OnSaveKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SaveAsync();
    }

    private async Task SaveAsync()
    {
        string? path = null;
        if (await RunAsync("Сохраняю копию", async (_, _) => path = await _session.SaveAsync(RenderCaptionAsync), canCancel: false))
            Finish(path);
    }

    private void Finish(string? path)
    {
        Abandon();
        Finished?.Invoke(path);
    }

    private async Task<PixelImage> RenderCaptionAsync(PhotoCaption caption, double fontPixels)
    {
        CaptionSource.Text = caption.Text;
        CaptionSource.FontSize = Math.Max(1, fontPixels / XamlRoot.RasterizationScale);
        CaptionSource.Foreground = ColorRow.ToBrush(caption.Color);
        CaptionSource.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(CaptionSource);
        var pixels = await bitmap.GetPixelsAsync();
        CaptionSource.Text = "";
        return new PixelImage(bitmap.PixelWidth, bitmap.PixelHeight, pixels.ToArray());
    }
}
