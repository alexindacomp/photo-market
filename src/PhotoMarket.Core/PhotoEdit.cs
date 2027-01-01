namespace PhotoMarket.Core;

public enum CropCorner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>Кадр в долях от размера уже повёрнутого фото: от 0 до 1.</summary>
public readonly record struct CropRect(double X, double Y, double Width, double Height)
{
    public const double MinSize = 0.05;

    public static CropRect Full => new(0, 0, 1, 1);

    public double Right => X + Width;
    public double Bottom => Y + Height;

    /// <param name="aspect">Отношение ширины к высоте в долях, а не в пикселях.</param>
    public static CropRect Largest(double aspect)
    {
        var (width, height) = aspect >= 1 ? (1.0, 1 / aspect) : (aspect, 1.0);
        return new CropRect((1 - width) / 2, (1 - height) / 2, width, height);
    }

    public CropRect Move(double dx, double dy) =>
        this with { X = Math.Clamp(X + dx, 0, 1 - Width), Y = Math.Clamp(Y + dy, 0, 1 - Height) };

    /// <summary>Тянет угол в точку (x, y). Противоположный угол остаётся на месте.</summary>
    public CropRect Resize(CropCorner corner, double x, double y, double? aspect)
    {
        var left = corner is CropCorner.TopLeft or CropCorner.BottomLeft;
        var top = corner is CropCorner.TopLeft or CropCorner.TopRight;
        var anchorX = left ? Right : X;
        var anchorY = top ? Bottom : Y;
        var maxWidth = left ? anchorX : 1 - anchorX;
        var maxHeight = top ? anchorY : 1 - anchorY;
        var width = Math.Clamp(left ? anchorX - x : x - anchorX, Math.Min(MinSize, maxWidth), maxWidth);
        var height = Math.Clamp(top ? anchorY - y : y - anchorY, Math.Min(MinSize, maxHeight), maxHeight);
        if (aspect is { } ratio)
        {
            width = Math.Min(Math.Max(width, height * ratio), Math.Min(maxWidth, maxHeight * ratio));
            height = width / ratio;
        }
        return new CropRect(left ? anchorX - width : anchorX, top ? anchorY - height : anchorY, width, height);
    }
}

/// <param name="X">Центр надписи в долях ширины повёрнутого фото.</param>
/// <param name="Y">Центр надписи в долях высоты.</param>
/// <param name="Size">Высота шрифта в долях короткой стороны.</param>
/// <param name="Color">Цвет ARGB.</param>
public sealed record PhotoCaption(string Text, double X, double Y, double Size, uint Color);

/// <summary>Набор правок. Исходное фото не меняется, правки применяются при сохранении копии.</summary>
/// <remarks>Ползунки от −100 до 100, ноль ничего не меняет.</remarks>
public sealed record PhotoEdit
{
    /// <summary>Повороты на 90° по часовой стрелке. Отражение применяется после них.</summary>
    public int QuarterTurns { get; init; }
    public bool Mirrored { get; init; }
    public CropRect Crop { get; init; } = CropRect.Full;
    public double Brightness { get; init; }
    public double Contrast { get; init; }
    public double Saturation { get; init; }
    public double Warmth { get; init; }
    public PhotoCaption? Caption { get; init; }

    public bool SwapsSides => QuarterTurns % 2 != 0;

    public PhotoEdit RotateRight() => this with
    {
        // Поворот отражённого фото вправо равен повороту исходного влево.
        QuarterTurns = (QuarterTurns + (Mirrored ? 3 : 1)) % 4,
        Crop = new CropRect(1 - Crop.Bottom, Crop.X, Crop.Height, Crop.Width),
        Caption = Caption is { } c ? c with { X = 1 - c.Y, Y = c.X } : null,
    };

    public PhotoEdit RotateLeft() => RotateRight().RotateRight().RotateRight();

    public PhotoEdit Mirror() => this with
    {
        Mirrored = !Mirrored,
        Crop = Crop with { X = 1 - Crop.Right },
        Caption = Caption is { } c ? c with { X = 1 - c.X } : null,
    };
}