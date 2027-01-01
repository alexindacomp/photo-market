using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoMarket.Core;
using Windows.Foundation;
using Windows.UI;

namespace PhotoMarket.App;

public sealed partial class PhotoEditorView : UserControl
{
    private const int PreviewSide = 1600;
    private const double StagePadding = 24;
    private const double HandleReach = 18;

    private enum Drag { None, Frame, Caption, Corner }

    // In the same order as the list items in the markup. Zero means the proportions of the photo itself.
    private static readonly double?[] Ratios = [null, 0, 1, 4.0 / 5, 9.0 / 16, 16.0 / 9, 4.0 / 3];
    private static readonly uint[] Colors = [0xFFFFFFFF, 0xFF000000, 0xFFFFD60A, 0xFFE5322D];

    private readonly Sandbox _sandbox;
    private readonly MediaItem _item;
    private readonly PixelImage _source;
    private readonly bool _transparent;
    private PhotoEdit _edit = new();
    private PixelImage _turned;
    private (int, bool) _turnedBy = (0, false);
    private bool _dirty;
    private bool _rendering;
    private bool _resetting;

    private Rect _photo;
    private Drag _drag;
    private CropCorner _corner;
    private Point _dragStart;
    private PhotoEdit _dragEdit = new();

    private PhotoEditorView(Sandbox sandbox, MediaItem item, PixelImage preview)
    {
        _sandbox = sandbox;
        _item = item;
        _source = _turned = preview;
        _transparent = preview.HasTransparency();
        InitializeComponent();
        FileName.Text = item.Name;
        Loaded += (_, _) => CaptionSource.Text = "";
        Render();
    }

    /// <summary>The editor has finished. The path of the saved copy, or null if the edits were cancelled.</summary>
    public event Action<string?>? Finished;

    public static async Task<PhotoEditorView> OpenAsync(Sandbox sandbox, MediaItem item) =>
        new(sandbox, item, await Task.Run(() => PhotoCodec.DecodeAsync(item.Path, PreviewSide)));

    private double PhotoAspect => _edit.SwapsSides ? (double)_source.Height / _source.Width : (double)_source.Width / _source.Height;

    /// <summary>The selected aspect ratio in fractions of the photo: the crop works in fractions, not pixels.</summary>
    private double? CropAspect => Ratios[Math.Max(0, Ratio.SelectedIndex)] is { } ratio
        ? (ratio == 0 ? 1 : ratio / PhotoAspect)
        : null;

    /// <summary>Recalculates the image in the background. Intermediate values are skipped while a slider is dragged.</summary>
    private async void Render()
    {
        _dirty = true;
        if (_rendering)
            return;
        _rendering = true;
        try
        {
            var buffer = new byte[_source.Pixels.Length];
            WriteableBitmap? bitmap = null;
            while (_dirty)
            {
                _dirty = false;
                var edit = _edit;
                await Task.Run(() =>
                {
                    if (_turnedBy != (edit.QuarterTurns, edit.Mirrored))
                    {
                        _turned = PhotoEditor.Transform(_source, edit, CropRect.Full);
                        _turnedBy = (edit.QuarterTurns, edit.Mirrored);
                    }
                    PhotoEditor.Adjust(_turned, buffer, edit);
                    if (_transparent)
                        Bitmaps.Premultiply(buffer);
                });
                if (bitmap is null || bitmap.PixelWidth != _turned.Width || bitmap.PixelHeight != _turned.Height)
                    bitmap = new WriteableBitmap(_turned.Width, _turned.Height);
                Bitmaps.Write(bitmap, buffer);
                Photo.Source = bitmap;
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            ShowFailure("Не удалось показать правки. Подробности в " + ErrorLog.FilePath);
        }
        finally
        {
            _rendering = false;
        }
    }

    private void Arrange()
    {
        var width = Math.Max(1, Stage.ActualWidth - 2 * StagePadding);
        var height = Math.Max(1, Stage.ActualHeight - 2 * StagePadding);
        var (photoWidth, photoHeight) = width / height > PhotoAspect ? (height * PhotoAspect, height) : (width, width / PhotoAspect);
        _photo = new Rect((Stage.ActualWidth - photoWidth) / 2, (Stage.ActualHeight - photoHeight) / 2, photoWidth, photoHeight);
        Place(Photo, _photo.X, _photo.Y, _photo.Width, _photo.Height);

        var crop = _edit.Crop;
        double left = _photo.X + crop.X * _photo.Width, top = _photo.Y + crop.Y * _photo.Height;
        double frameWidth = crop.Width * _photo.Width, frameHeight = crop.Height * _photo.Height;
        Place(Frame, left, top, frameWidth, frameHeight);
        Place(ShadeTop, _photo.X, _photo.Y, _photo.Width, top - _photo.Y);
        Place(ShadeBottom, _photo.X, top + frameHeight, _photo.Width, _photo.Bottom - top - frameHeight);
        Place(ShadeLeft, _photo.X, top, left - _photo.X, frameHeight);
        Place(ShadeRight, left + frameWidth, top, _photo.Right - left - frameWidth, frameHeight);
        PlaceHandle(HandleTopLeft, left, top);
        PlaceHandle(HandleTopRight, left + frameWidth, top);
        PlaceHandle(HandleBottomLeft, left, top + frameHeight);
        PlaceHandle(HandleBottomRight, left + frameWidth, top + frameHeight);

        CaptionClip.Rect = _photo;
        ArrangeCaption();
    }

    private void ArrangeCaption()
    {
        CaptionPreview.Visibility = _edit.Caption is null ? Visibility.Collapsed : Visibility.Visible;
        if (_edit.Caption is not { } caption)
            return;
        CaptionPreview.Text = caption.Text;
        CaptionPreview.FontSize = Math.Max(1, caption.Size * Math.Min(_photo.Width, _photo.Height));
        CaptionPreview.Foreground = Brush(caption.Color);
        Canvas.SetLeft(CaptionPreview, _photo.X + caption.X * _photo.Width - CaptionPreview.ActualWidth / 2);
        Canvas.SetTop(CaptionPreview, _photo.Y + caption.Y * _photo.Height - CaptionPreview.ActualHeight / 2);
    }

    private static void Place(FrameworkElement element, double left, double top, double width, double height)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        element.Width = Math.Max(0, width);
        element.Height = Math.Max(0, height);
    }

    private static void PlaceHandle(FrameworkElement handle, double x, double y)
    {
        Canvas.SetLeft(handle, x - handle.Width / 2);
        Canvas.SetTop(handle, y - handle.Height / 2);
    }

    private static SolidColorBrush Brush(uint argb) =>
        new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    private void OnCaptionSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeCaption();

    private (Drag Drag, CropCorner Corner) HitTest(Point point)
    {
        var crop = _edit.Crop;
        foreach (var corner in Enum.GetValues<CropCorner>())
        {
            var (x, y) = CornerOf(crop, corner);
            if (Math.Abs(point.X - _photo.X - x * _photo.Width) <= HandleReach && Math.Abs(point.Y - _photo.Y - y * _photo.Height) <= HandleReach)
                return (Drag.Corner, corner);
        }
        if (_edit.Caption is { } caption
            && Math.Abs(point.X - _photo.X - caption.X * _photo.Width) <= CaptionPreview.ActualWidth / 2
            && Math.Abs(point.Y - _photo.Y - caption.Y * _photo.Height) <= CaptionPreview.ActualHeight / 2)
            return (Drag.Caption, default);
        double px = (point.X - _photo.X) / _photo.Width, py = (point.Y - _photo.Y) / _photo.Height;
        return px >= crop.X && px <= crop.Right && py >= crop.Y && py <= crop.Bottom && crop != CropRect.Full
            ? (Drag.Frame, default)
            : (Drag.None, default);
    }

    private static (double X, double Y) CornerOf(CropRect crop, CropCorner corner) => (
        corner is CropCorner.TopLeft or CropCorner.BottomLeft ? crop.X : crop.Right,
        corner is CropCorner.TopLeft or CropCorner.TopRight ? crop.Y : crop.Bottom);

    private void OnStagePressed(object sender, PointerRoutedEventArgs e)
    {
        if (Saving.IsActive)
            return;
        _dragStart = e.GetCurrentPoint(Stage).Position;
        (_drag, _corner) = HitTest(_dragStart);
        _dragEdit = _edit;
        if (_drag != Drag.None)
            Stage.CapturePointer(e.Pointer);
    }

    private void OnStageMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Stage).Position;
        if (_drag == Drag.None)
        {
            var (drag, corner) = HitTest(point);
            ProtectedCursor = InputSystemCursor.Create(drag switch
            {
                Drag.Corner when corner is CropCorner.TopLeft or CropCorner.BottomRight => InputSystemCursorShape.SizeNorthwestSoutheast,
                Drag.Corner => InputSystemCursorShape.SizeNortheastSouthwest,
                Drag.Frame or Drag.Caption => InputSystemCursorShape.SizeAll,
                _ => InputSystemCursorShape.Arrow,
            });
            return;
        }

        double dx = (point.X - _dragStart.X) / _photo.Width, dy = (point.Y - _dragStart.Y) / _photo.Height;
        var (x, y) = CornerOf(_dragEdit.Crop, _corner);
        _edit = _drag switch
        {
            Drag.Corner => _edit with { Crop = _dragEdit.Crop.Resize(_corner, x + dx, y + dy, CropAspect) },
            Drag.Frame => _edit with { Crop = _dragEdit.Crop.Move(dx, dy) },
            _ => _edit with
            {
                Caption = _dragEdit.Caption! with
                {
                    X = Math.Clamp(_dragEdit.Caption.X + dx, 0, 1),
                    Y = Math.Clamp(_dragEdit.Caption.Y + dy, 0, 1),
                },
            },
        };
        Arrange();
    }

    private void OnStageReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == Drag.None)
            return;
        _drag = Drag.None;
        Stage.ReleasePointerCapture(e.Pointer);
    }

    private void OnStageExited(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == Drag.None)
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    }

    private void OnRotateLeft(object sender, RoutedEventArgs e) => Turn(_edit.RotateLeft());

    private void OnRotateRight(object sender, RoutedEventArgs e) => Turn(_edit.RotateRight());

    private void OnMirror(object sender, RoutedEventArgs e)
    {
        _edit = _edit.Mirror();
        Arrange();
        Render();
    }

    private void Turn(PhotoEdit edit)
    {
        _edit = edit;
        // The selected aspect ratio applies to the result, so the crop is rebuilt after a rotation.
        if (CropAspect is { } aspect)
            _edit = _edit with { Crop = CropRect.Largest(aspect) };
        Arrange();
        Render();
    }

    private void OnRatioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_resetting || !IsLoaded)
            return;
        if (CropAspect is { } aspect)
            _edit = _edit with { Crop = CropRect.Largest(aspect) };
        Arrange();
    }

    private void OnColorChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_resetting || !IsLoaded)
            return;
        _edit = _edit with
        {
            Brightness = Brightness.Value,
            Contrast = Contrast.Value,
            Saturation = Saturation.Value,
            Warmth = Warmth.Value,
        };
        Render();
    }

    private void OnCaptionTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = CaptionText.Text;
        var crop = _edit.Crop;
        _edit = _edit with
        {
            Caption = string.IsNullOrWhiteSpace(text) ? null
                : _edit.Caption is { } caption ? caption with { Text = text }
                : new PhotoCaption(text, crop.X + crop.Width / 2, crop.Y + crop.Height * 0.85, CaptionSize.Value / 100,
                    Colors[Math.Max(0, CaptionColor.SelectedIndex)]),
        };
        CaptionTools.Visibility = _edit.Caption is null ? Visibility.Collapsed : Visibility.Visible;
        Arrange();
    }

    private void OnCaptionSizeValueChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        ChangeCaption(c => c with { Size = CaptionSize.Value / 100 });

    private void OnCaptionColorChanged(object sender, SelectionChangedEventArgs e) =>
        ChangeCaption(c => c with { Color = Colors[Math.Max(0, CaptionColor.SelectedIndex)] });

    private void ChangeCaption(Func<PhotoCaption, PhotoCaption> change)
    {
        if (_edit.Caption is not { } caption)
            return;
        _edit = _edit with { Caption = change(caption) };
        Arrange();
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        _resetting = true;
        Ratio.SelectedIndex = 0;
        Brightness.Value = Contrast.Value = Saturation.Value = Warmth.Value = 0;
        CaptionText.Text = "";
        _resetting = false;
        _edit = new PhotoEdit();
        CaptionTools.Visibility = Visibility.Collapsed;
        Arrange();
        Render();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Finished?.Invoke(null);

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        Failure.IsOpen = false;
        SetSaving(true);
        string path;
        try
        {
            path = await PhotoEditor.SaveAsync(_sandbox, _item, _edit, RenderCaptionAsync);
        }
        catch (Exception ex)
        {
            SetSaving(false);
            if (ex is MediaProcessingException or IOException or UnauthorizedAccessException)
            {
                ShowFailure($"Не удалось сохранить копию. {ex.Message}");
                return;
            }
            ErrorLog.Write(ex);
            ShowFailure($"Не удалось сохранить копию. Подробности в {ErrorLog.FilePath}");
            return;
        }
        Finished?.Invoke(path);
    }

    private void SetSaving(bool saving)
    {
        Saving.IsActive = saving;
        Tools.IsEnabled = ResetButton.IsEnabled = CancelButton.IsEnabled = SaveButton.IsEnabled = !saving;
    }

    private void ShowFailure(string text)
    {
        Failure.Message = text;
        Failure.IsOpen = true;
    }

    private async Task<PixelImage> RenderCaptionAsync(PhotoCaption caption, double fontPixels)
    {
        CaptionSource.Text = caption.Text;
        CaptionSource.FontSize = Math.Max(1, fontPixels / XamlRoot.RasterizationScale);
        CaptionSource.Foreground = Brush(caption.Color);
        CaptionSource.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(CaptionSource);
        var pixels = await bitmap.GetPixelsAsync();
        return new PixelImage(bitmap.PixelWidth, bitmap.PixelHeight, pixels.ToArray());
    }
}