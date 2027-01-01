using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using PhotoMarket.Core;
using Windows.Foundation;

namespace PhotoMarket.App;

/// <summary>The picture in the editor: drawing, zoom and everything done with the mouse.</summary>
public sealed partial class PhotoEditorView
{
    private const double StagePadding = 24;
    private const double HandleReach = 18;
    private const double MaxZoom = 8;
    private const double StrokeUnits = 1000; // The short side of the photo in the coordinates of the layer with lines.

    private enum Drag { None, Frame, Caption, Corner, Draw, Erase, Paint, Pan }

    private readonly PreviewRenderer _renderer = new();
    private WriteableBitmap? _bitmap;
    private bool _dirty;
    private bool _rendering;

    private Rect _photo; // The whole photo on the stage, including the parts hidden by cropping.
    private Rect _view; // The visible part of it.
    private double _zoom = 1;
    private Point _pan;

    private IReadOnlyList<PhotoStroke>? _shownStrokes;
    private double _shownAspect;
    private Polyline? _ink;
    private readonly List<PhotoPoint> _inkPoints = [];
    private readonly List<PhotoStroke> _painted = []; // What the user wants to remove from the photo.

    private Drag _drag;
    private CropCorner _corner;
    private Point _dragStart;
    private Point _panStart;
    private PhotoEdit _dragEdit = new();

    private bool IsComparing => CompareButton.IsChecked == true;
    private bool IsCropping => CurrentPanel == Panel.Crop && !IsComparing;

    private double AspectOf(PhotoEdit edit)
    {
        var preview = _session.Current.Base.Preview;
        return edit.SwapsSides ? (double)preview.Height / preview.Width : (double)preview.Width / preview.Height;
    }

    /// <summary>Recalculates the image in the background. Intermediate values are skipped while a slider is dragged.</summary>
    private async void Render()
    {
        _dirty = true;
        if (_rendering)
            return;
        _rendering = true;
        try
        {
            byte[]? buffer = null;
            while (_dirty)
            {
                _dirty = false;
                var state = _session.Current;
                if (IsComparing) // The original keeps the crop and rotation, so that the same place is compared.
                {
                    state = new EditState(new EditBase(_session.Original, 0, 0), new PhotoEdit
                    {
                        QuarterTurns = state.Edit.QuarterTurns, Mirrored = state.Edit.Mirrored, Straighten = state.Edit.Straighten,
                    });
                }
                var image = await Task.Run(() =>
                {
                    var result = _renderer.Render(state, buffer);
                    Bitmaps.Premultiply(result.Pixels);
                    return result;
                });
                buffer = image.Pixels;
                if (_bitmap is null || _bitmap.PixelWidth != image.Width || _bitmap.PixelHeight != image.Height)
                    _bitmap = new WriteableBitmap(image.Width, image.Height);
                Bitmaps.Write(_bitmap, buffer);
                Photo.Source = _bitmap;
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

    /// <summary>Places the photo and everything over it. While cropping the whole photo is visible, otherwise only the result.</summary>
    private void Arrange()
    {
        var edit = Edit;
        var aspect = AspectOf(edit);
        var crop = IsCropping ? CropRect.Full : edit.Crop;
        var viewAspect = aspect * crop.Width / crop.Height;
        double stageWidth = Stage.ActualWidth, stageHeight = Stage.ActualHeight;
        var width = Math.Max(1, stageWidth - 2 * StagePadding);
        var height = Math.Max(1, stageHeight - 2 * StagePadding);
        var (viewWidth, viewHeight) = width / height > viewAspect ? (height * viewAspect, height) : (width, width / viewAspect);
        (viewWidth, viewHeight) = (viewWidth * _zoom, viewHeight * _zoom);
        double slackX = Math.Max(0, (viewWidth - width) / 2), slackY = Math.Max(0, (viewHeight - height) / 2);
        _pan = new Point(Math.Clamp(_pan.X, -slackX, slackX), Math.Clamp(_pan.Y, -slackY, slackY));
        _view = new Rect((stageWidth - viewWidth) / 2 + _pan.X, (stageHeight - viewHeight) / 2 + _pan.Y, viewWidth, viewHeight);
        double photoWidth = viewWidth / crop.Width, photoHeight = viewHeight / crop.Height;
        _photo = new Rect(_view.X - crop.X * photoWidth, _view.Y - crop.Y * photoHeight, photoWidth, photoHeight);

        StageClip.Rect = new Rect(0, 0, stageWidth, stageHeight);
        PhotoClip.Rect = _view;
        Place(Photo, _photo.X, _photo.Y, _photo.Width, _photo.Height);
        StrokesPlace.ScaleX = StrokesPlace.ScaleY = Math.Min(_photo.Width, _photo.Height) / StrokeUnits;
        StrokesPlace.TranslateX = _photo.X;
        StrokesPlace.TranslateY = _photo.Y;
        PaintedPlace.ScaleX = PaintedPlace.ScaleY = StrokesPlace.ScaleX;
        PaintedPlace.TranslateX = StrokesPlace.TranslateX;
        PaintedPlace.TranslateY = StrokesPlace.TranslateY;
        Strokes.Visibility = Painted.Visibility = Show(!IsComparing);

        CropLayer.Visibility = Show(IsCropping);
        if (IsCropping)
            ArrangeFrame(edit.Crop);
        ArrangeCaption();
    }

    private void ArrangeFrame(CropRect crop)
    {
        double left = _photo.X + crop.X * _photo.Width, top = _photo.Y + crop.Y * _photo.Height;
        double width = crop.Width * _photo.Width, height = crop.Height * _photo.Height;
        Place(Frame, left, top, width, height);
        Place(ShadeTop, _photo.X, _photo.Y, _photo.Width, top - _photo.Y);
        Place(ShadeBottom, _photo.X, top + height, _photo.Width, _photo.Bottom - top - height);
        Place(ShadeLeft, _photo.X, top, left - _photo.X, height);
        Place(ShadeRight, left + width, top, _photo.Right - left - width, height);
        Place(ThirdLeft, left + width / 3, top, 1, height);
        Place(ThirdRight, left + width * 2 / 3, top, 1, height);
        Place(ThirdTop, left, top + height / 3, width, 1);
        Place(ThirdBottom, left, top + height * 2 / 3, width, 1);
        PlaceHandle(HandleTopLeft, left, top);
        PlaceHandle(HandleTopRight, left + width, top);
        PlaceHandle(HandleBottomLeft, left, top + height);
        PlaceHandle(HandleBottomRight, left + width, top + height);
    }

    private void ArrangeCaption()
    {
        CaptionPreview.Visibility = Show(Edit.Caption is not null && !IsComparing);
        if (Edit.Caption is not { } caption)
            return;
        CaptionPreview.Text = caption.Text;
        CaptionPreview.FontSize = Math.Max(1, caption.Size * Math.Min(_photo.Width, _photo.Height));
        CaptionPreview.Foreground = ColorRow.ToBrush(caption.Color);
        Canvas.SetLeft(CaptionPreview, _photo.X + caption.X * _photo.Width - CaptionPreview.ActualWidth / 2);
        Canvas.SetTop(CaptionPreview, _photo.Y + caption.Y * _photo.Height - CaptionPreview.ActualHeight / 2);
    }

    /// <summary>Rebuilds the lines if they have changed. Zoom and size do not matter: the whole layer is scaled.</summary>
    private void DrawStrokes()
    {
        var (strokes, aspect) = (Edit.Strokes, AspectOf(Edit));
        if (ReferenceEquals(strokes, _shownStrokes) && aspect == _shownAspect)
            return;
        (_shownStrokes, _shownAspect) = (strokes, aspect);
        Strokes.Children.Clear();
        foreach (var stroke in strokes)
            Strokes.Children.Add(CreateLine(stroke, aspect));
    }

    private void ClearPainted()
    {
        _painted.Clear();
        Painted.Children.Clear();
        RemoveObjectButton.IsEnabled = ClearObjectButton.IsEnabled = false;
    }

    private static Polyline CreateLine(PhotoStroke stroke, double aspect)
    {
        var line = new Polyline
        {
            Stroke = ColorRow.ToBrush(stroke.Color),
            StrokeThickness = stroke.Width * StrokeUnits,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        };
        SetPoints(line, stroke.Points, aspect);
        return line;
    }

    private static void SetPoints(Polyline line, IReadOnlyList<PhotoPoint> points, double aspect)
    {
        line.Points.Clear();
        foreach (var point in points)
            line.Points.Add(ToUnits(point, aspect));
        if (points.Count == 1) // One point is not drawn without a second one.
            line.Points.Add(new Point(line.Points[0].X + 0.1, line.Points[0].Y));
    }

    private static Point ToUnits(PhotoPoint point, double aspect) => new(
        point.X * StrokeUnits * Math.Max(1, aspect), point.Y * StrokeUnits * Math.Max(1, 1 / aspect));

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

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    private void OnCaptionSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeCaption();

    private void ResetZoom() => (_zoom, _pan) = (1, default);

    private void OnStageWheel(object sender, PointerRoutedEventArgs e)
    {
        if (IsCropping || _drag != Drag.None)
            return;
        var point = e.GetCurrentPoint(Stage);
        var zoom = Math.Clamp(_zoom * Math.Pow(1.2, point.Properties.MouseWheelDelta / 120.0), 1, MaxZoom);
        // The place under the cursor stays where it is.
        double fromCenterX = point.Position.X - Stage.ActualWidth / 2, fromCenterY = point.Position.Y - Stage.ActualHeight / 2;
        _pan = new Point(fromCenterX - (fromCenterX - _pan.X) * zoom / _zoom, fromCenterY - (fromCenterY - _pan.Y) * zoom / _zoom);
        _zoom = zoom;
        Arrange();
        e.Handled = true;
    }

    private PhotoPoint ToPhoto(Point point) => new((point.X - _photo.X) / _photo.Width, (point.Y - _photo.Y) / _photo.Height);

    private (Drag Drag, CropCorner Corner) HitTest(Point point)
    {
        if (IsComparing)
            return (_zoom > 1 ? Drag.Pan : Drag.None, default);
        var edit = Edit;
        if (IsCropping)
        {
            foreach (var corner in Enum.GetValues<CropCorner>())
            {
                var (x, y) = CornerOf(edit.Crop, corner);
                if (Math.Abs(point.X - _photo.X - x * _photo.Width) <= HandleReach && Math.Abs(point.Y - _photo.Y - y * _photo.Height) <= HandleReach)
                    return (Drag.Corner, corner);
            }
        }
        if (edit.Caption is { } caption && CurrentPanel is Panel.Crop or Panel.Draw
            && Math.Abs(point.X - _photo.X - edit.Caption!.X * _photo.Width) <= CaptionPreview.ActualWidth / 2
            && Math.Abs(point.Y - _photo.Y - edit.Caption.Y * _photo.Height) <= CaptionPreview.ActualHeight / 2)
            return (Drag.Caption, default);
        var inside = _view.Contains(point);
        if (CurrentPanel == Panel.Draw)
            return (!inside ? Drag.None : Eraser.IsChecked == true ? Drag.Erase : Drag.Draw, default);
        if (CurrentPanel == Panel.Ai && ObjectBrush.IsChecked == true && inside)
            return (Drag.Paint, default);
        if (!IsCropping)
            return (_zoom > 1 ? Drag.Pan : Drag.None, default);
        var (px, py) = ToPhoto(point);
        var crop = edit.Crop;
        return px >= crop.X && px <= crop.Right && py >= crop.Y && py <= crop.Bottom && crop != CropRect.Full
            ? (Drag.Frame, default)
            : (Drag.None, default);
    }

    private static (double X, double Y) CornerOf(CropRect crop, CropCorner corner) => (
        corner is CropCorner.TopLeft or CropCorner.BottomLeft ? crop.X : crop.Right,
        corner is CropCorner.TopLeft or CropCorner.TopRight ? crop.Y : crop.Bottom);

    private void OnStagePressed(object sender, PointerRoutedEventArgs e)
    {
        if (_busy is not null || _drag != Drag.None)
            return;
        var pointer = e.GetCurrentPoint(Stage);
        _dragStart = pointer.Position;
        _panStart = _pan;
        (_drag, _corner) = pointer.Properties.IsMiddleButtonPressed || pointer.Properties.IsRightButtonPressed
            ? (_zoom > 1 ? Drag.Pan : Drag.None, default)
            : HitTest(_dragStart);
        _dragEdit = _session.Edit;
        if (_drag == Drag.None)
            return;
        Stage.CapturePointer(e.Pointer);
        if (_drag is Drag.Draw or Drag.Paint)
        {
            _inkPoints.Clear();
            _inkPoints.Add(ToPhoto(_dragStart));
            _ink = CreateLine(new PhotoStroke([.. _inkPoints], InkWidth, InkColor), AspectOf(Edit));
            (_drag == Drag.Paint ? Painted : Strokes).Children.Add(_ink);
        }
        else if (_drag == Drag.Erase)
            EraseAt(_dragStart);
    }

    private double InkWidth => _drag == Drag.Paint ? ObjectBrushWidth.Value / 100 : PenWidth.Value / StrokeUnits * (Marker.IsChecked == true ? 4 : 1);

    private uint InkColor => _drag == Drag.Paint ? 0xFFFF2D78 : Marker.IsChecked == true ? PenColor.Selected & 0x00FFFFFF | 0x73000000 : PenColor.Selected;

    private PhotoShape? InkShape =>
        _drag == Drag.Paint ? null
        : Line.IsChecked == true ? PhotoShape.Line
        : Arrow.IsChecked == true ? PhotoShape.Arrow
        : Box.IsChecked == true ? PhotoShape.Rectangle
        : Oval.IsChecked == true ? PhotoShape.Ellipse
        : null;

    private void OnStageMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Stage).Position;
        if (_drag == Drag.None)
        {
            ShowCursor(point);
            return;
        }

        double dx = (point.X - _dragStart.X) / _photo.Width, dy = (point.Y - _dragStart.Y) / _photo.Height;
        switch (_drag)
        {
            case Drag.Corner:
                var (x, y) = CornerOf(_dragEdit.Crop, _corner);
                _live = _dragEdit with { Crop = _dragEdit.Crop.Resize(_corner, x + dx, y + dy, CropAspectFor(_dragEdit)) };
                break;
            case Drag.Frame:
                _live = _dragEdit with { Crop = _dragEdit.Crop.Move(dx, dy) };
                break;
            case Drag.Caption:
                _live = _dragEdit with
                {
                    Caption = _dragEdit.Caption! with { X = Math.Clamp(_dragEdit.Caption.X + dx, 0, 1), Y = Math.Clamp(_dragEdit.Caption.Y + dy, 0, 1) },
                };
                break;
            case Drag.Pan:
                _pan = new Point(_panStart.X + point.X - _dragStart.X, _panStart.Y + point.Y - _dragStart.Y);
                break;
            case Drag.Erase:
                EraseAt(point);
                return;
            case Drag.Draw or Drag.Paint:
                DrawTo(ToPhoto(point));
                return;
        }
        Arrange();
    }

    private void DrawTo(PhotoPoint point)
    {
        if (_ink is null)
            return;
        var aspect = AspectOf(Edit);
        if (InkShape is { } shape)
        {
            _inkPoints.Clear();
            _inkPoints.AddRange(PhotoDrawing.Outline(shape, ToPhoto(_dragStart), point, aspect));
            SetPoints(_ink, _inkPoints, aspect);
            return;
        }
        var last = _inkPoints[^1];
        if (Math.Abs(point.X - last.X) * _photo.Width + Math.Abs(point.Y - last.Y) * _photo.Height < 1.5)
            return;
        _inkPoints.Add(point);
        _ink.Points.Add(ToUnits(point, aspect));
    }

    private void EraseAt(Point point)
    {
        var found = PhotoDrawing.FindStroke(Edit.Strokes, ToPhoto(point), AspectOf(Edit), 8 / Math.Min(_photo.Width, _photo.Height));
        if (found < 0)
            return;
        _live = Edit with { Strokes = [.. Edit.Strokes.Where((_, i) => i != found)] };
        DrawStrokes();
    }

    private void OnStageReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == Drag.None)
            return;
        if (_drag == Drag.Paint)
        {
            _painted.Add(new PhotoStroke([.. _inkPoints], InkWidth, InkColor));
            _ink = null; // The line stays on the screen until the object is removed.
            RemoveObjectButton.IsEnabled = ClearObjectButton.IsEnabled = true;
        }
        var drag = _drag;
        _drag = Drag.None; // Releasing the capture raises this event once more.
        Stage.ReleasePointerCapture(e.Pointer);

        var edit = _live;
        if (drag == Drag.Draw && _ink is not null)
        {
            Strokes.Children.Remove(_ink);
            _ink = null;
            if (InkShape is null || _inkPoints.Count > 1)
                edit = _session.Edit with { Strokes = [.. _session.Edit.Strokes, new PhotoStroke([.. _inkPoints], InkWidth, InkColor)] };
        }
        _live = null;
        if (edit is not null)
            Change(_ => edit);
    }

    private void ShowCursor(Point point)
    {
        var (drag, corner) = HitTest(point);
        ProtectedCursor = InputSystemCursor.Create(drag switch
        {
            Drag.Corner when corner is CropCorner.TopLeft or CropCorner.BottomRight => InputSystemCursorShape.SizeNorthwestSoutheast,
            Drag.Corner => InputSystemCursorShape.SizeNortheastSouthwest,
            Drag.Frame or Drag.Caption => InputSystemCursorShape.SizeAll,
            Drag.Draw or Drag.Paint => InputSystemCursorShape.Cross,
            Drag.Erase or Drag.Pan => InputSystemCursorShape.Hand,
            _ => InputSystemCursorShape.Arrow,
        });
    }

    private void OnStageExited(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == Drag.None)
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    }
}
