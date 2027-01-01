namespace PhotoMarket.Core;

public enum PhotoShape { Line, Arrow, Rectangle, Ellipse }

/// <summary>Draws lines over pixels. The interface shows the same lines with its own means, so both must have round ends.</summary>
public static class PhotoDrawing
{
    /// <summary>Turns a shape between two points into a line that can be drawn without lifting the pen.</summary>
    /// <param name="aspect">The ratio of the photo's width to its height.</param>
    public static IReadOnlyList<PhotoPoint> Outline(PhotoShape shape, PhotoPoint from, PhotoPoint to, double aspect)
    {
        switch (shape)
        {
            case PhotoShape.Rectangle:
                return [from, new(to.X, from.Y), to, new(from.X, to.Y), from];
            case PhotoShape.Ellipse:
                const int steps = 72;
                return [.. Enumerable.Range(0, steps + 1).Select(i => new PhotoPoint(
                    (from.X + to.X + (to.X - from.X) * Math.Cos(Math.Tau * i / steps)) / 2,
                    (from.Y + to.Y + (to.Y - from.Y) * Math.Sin(Math.Tau * i / steps)) / 2))];
            case PhotoShape.Arrow:
                double dx = (to.X - from.X) * aspect, dy = to.Y - from.Y;
                var head = Math.Min(Math.Sqrt(dx * dx + dy * dy) * 0.35, 0.08 * Math.Max(1, aspect));
                var angle = Math.Atan2(dy, dx);
                PhotoPoint Wing(double turn) => new(to.X - head * Math.Cos(angle + turn) / aspect, to.Y - head * Math.Sin(angle + turn));
                return [from, to, Wing(0.5), to, Wing(-0.5)];
            default:
                return [from, to];
        }
    }

    /// <summary>The index of the topmost line under a point, or −1.</summary>
    /// <param name="reach">How close the point has to be, in fractions of the short side.</param>
    public static int FindStroke(IReadOnlyList<PhotoStroke> strokes, PhotoPoint point, double aspect, double reach)
    {
        double scaleX = aspect >= 1 ? aspect : 1, scaleY = aspect >= 1 ? 1 : 1 / aspect; // The short side becomes one.
        for (var i = strokes.Count - 1; i >= 0; i--)
        {
            var points = strokes[i].Points;
            for (var j = 0; j < points.Count; j++)
            {
                var (a, b) = (points[Math.Max(0, j - 1)], points[j]);
                if (Distance(point.X * scaleX, point.Y * scaleY, a.X * scaleX, a.Y * scaleY, b.X * scaleX, b.Y * scaleY) <= strokes[i].Width / 2 + reach)
                    return i;
            }
        }
        return -1;
    }

    /// <param name="fullWidth">The size of the whole photo, which the lines are measured in.</param>
    /// <param name="left">The position of <paramref name="target"/> inside the whole photo.</param>
    public static void Draw(PixelImage target, IReadOnlyList<PhotoStroke> strokes, int fullWidth, int fullHeight, int left, int top)
    {
        foreach (var stroke in strokes)
        {
            var points = stroke.Points.Select(p => (X: p.X * fullWidth - left, Y: p.Y * fullHeight - top)).ToList();
            var coverage = Cover(points, stroke.Width * Math.Min(fullWidth, fullHeight) / 2, target.Width, target.Height, out var area);
            Blend(target, coverage, area, stroke.Color);
        }
    }

    /// <summary>How much each pixel near a line is covered by it, from 0 to 255.</summary>
    internal static byte[] Cover(
        IReadOnlyList<(double X, double Y)> points, double radius, int width, int height, out (int Left, int Top, int Width, int Height) area)
    {
        radius = Math.Max(0.5, radius);
        var reach = radius + 1;
        int left = Math.Clamp((int)(points.Min(p => p.X) - reach), 0, width), right = Math.Clamp((int)(points.Max(p => p.X) + reach) + 1, 0, width);
        int top = Math.Clamp((int)(points.Min(p => p.Y) - reach), 0, height), bottom = Math.Clamp((int)(points.Max(p => p.Y) + reach) + 1, 0, height);
        var (areaWidth, areaHeight) = (Math.Max(0, right - left), Math.Max(0, bottom - top));
        area = (left, top, areaWidth, areaHeight);
        var coverage = new byte[areaWidth * areaHeight];
        Parallel.For(top, top + areaHeight, y =>
        {
            for (var i = 0; i < points.Count; i++)
            {
                var (a, b) = (points[Math.Max(0, i - 1)], points[i]);
                if (y + 0.5 < Math.Min(a.Y, b.Y) - reach || y + 0.5 > Math.Max(a.Y, b.Y) + reach)
                    continue;
                var from = Math.Max(left, (int)(Math.Min(a.X, b.X) - reach));
                var to = Math.Min(left + areaWidth - 1, (int)(Math.Max(a.X, b.X) + reach));
                for (var x = from; x <= to; x++)
                {
                    var value = (byte)(Math.Clamp(radius + 0.5 - Distance(x + 0.5, y + 0.5, a.X, a.Y, b.X, b.Y), 0, 1) * 255);
                    ref var cell = ref coverage[(y - top) * areaWidth + x - left];
                    cell = Math.Max(cell, value);
                }
            }
        });
        return coverage;
    }

    private static void Blend(PixelImage target, byte[] coverage, (int Left, int Top, int Width, int Height) area, uint color)
    {
        var opacity = (color >> 24) / 255.0;
        for (var y = 0; y < area.Height; y++)
        {
            for (var x = 0; x < area.Width; x++)
            {
                var alpha = coverage[y * area.Width + x] / 255.0 * opacity;
                if (alpha <= 0)
                    continue;
                var to = ((area.Top + y) * target.Width + area.Left + x) * 4;
                var under = target.Pixels[to + 3] / 255.0 * (1 - alpha);
                for (var c = 0; c < 3; c++)
                    target.Pixels[to + c] = (byte)Math.Round(((byte)(color >> 8 * c) * alpha + target.Pixels[to + c] * under) / (alpha + under));
                target.Pixels[to + 3] = (byte)Math.Round((alpha + under) * 255);
            }
        }
    }

    private static double Distance(double x, double y, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((x - ax) * dx + (y - ay) * dy) / length, 0, 1);
        double ex = ax + t * dx - x, ey = ay + t * dy - y;
        return Math.Sqrt(ex * ex + ey * ey);
    }
}
