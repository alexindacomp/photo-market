namespace PhotoMarket.Core;

public enum CropCorner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>A crop in fractions of the size of the already rotated photo: from 0 to 1.</summary>
public readonly record struct CropRect(double X, double Y, double Width, double Height)
{
    public const double MinSize = 0.05;

    public static CropRect Full => new(0, 0, 1, 1);

    public double Right => X + Width;
    public double Bottom => Y + Height;

    /// <param name="aspect">The ratio of width to height in fractions, not in pixels.</param>
    public static CropRect Largest(double aspect)
    {
        var (width, height) = aspect >= 1 ? (1.0, 1 / aspect) : (aspect, 1.0);
        return new CropRect((1 - width) / 2, (1 - height) / 2, width, height);
    }

    public CropRect Move(double dx, double dy) =>
        this with { X = Math.Clamp(X + dx, 0, 1 - Width), Y = Math.Clamp(Y + dy, 0, 1 - Height) };

    /// <summary>Drags a corner to the point (x, y). The opposite corner stays in place.</summary>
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

/// <param name="X">The center of the label in fractions of the rotated photo's width.</param>
/// <param name="Y">The center of the label in fractions of the height.</param>
/// <param name="Size">The font height in fractions of the short side.</param>
/// <param name="Color">ARGB color.</param>
public sealed record PhotoCaption(string Text, double X, double Y, double Size, uint Color);

/// <summary>A set of edits. The source photo does not change, the edits are applied when a copy is saved.</summary>
/// <remarks>Sliders go from −100 to 100, zero changes nothing.</remarks>
public sealed record PhotoEdit
{
    /// <summary>Clockwise rotations by 90°. The flip is applied after them.</summary>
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
        // Rotating a flipped photo to the right equals rotating the source to the left.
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