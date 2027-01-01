namespace PhotoMarket.Core;

/// <summary>Removes objects: cuts out a square around the painted area, lets the model fill it in and puts it back.</summary>
public static class PhotoInpainting
{
    internal const int Side = 512; // The only size the models accept.
    private const int Spread = 2; // Extra pixels around the painted area hide the edge of the object.

    /// <summary>Turns lines painted over the edited photo into a mask of the source photo.</summary>
    public static byte[] ToMask(PhotoEdit edit, IReadOnlyList<PhotoStroke> strokes, int width, int height)
    {
        var (shownWidth, shownHeight) = edit.SwapsSides ? (height, width) : (width, height);
        var (a, b) = (PhotoEditor.ToSource(edit, new(0.5, 0.5), width, height), PhotoEditor.ToSource(edit, new(0.6, 0.5), width, height));
        double dx = (b.X - a.X) * width, dy = (b.Y - a.Y) * height;
        var scale = Math.Sqrt(dx * dx + dy * dy) / (0.1 * shownWidth); // Straightening enlarges the photo.

        var mask = new byte[width * height];
        foreach (var stroke in strokes)
        {
            var points = stroke.Points.Select(p => PhotoEditor.ToSource(edit, p, width, height)).Select(p => (p.X * width, p.Y * height)).ToList();
            var radius = stroke.Width * Math.Min(shownWidth, shownHeight) / 2 * scale;
            var coverage = PhotoDrawing.Cover(points, radius, width, height, out var area);
            for (var y = 0; y < area.Height; y++)
            {
                for (var x = 0; x < area.Width; x++)
                {
                    if (coverage[y * area.Width + x] > 0)
                        mask[(area.Top + y) * width + area.Left + x] = 255;
                }
            }
        }
        return mask;
    }

    /// <param name="mask">One byte for each pixel of the photo, not zero where the object is.</param>
    /// <param name="model">Takes an RGB square from 0 to 1 and a mask, returns an RGB square from 0 to 255.</param>
    internal static PixelImage Remove(PixelImage source, byte[] mask, Func<float[], float[], float[]> model)
    {
        var (left, top, side) = FindSquare(mask, source.Width, source.Height);
        var columns = Enumerable.Range(left, side).Select(x => Reflect(x, source.Width)).ToArray();
        var rows = Enumerable.Range(top, side).Select(y => Reflect(y, source.Height)).ToArray();

        var hole = Spreaded(AiPixels.Resize(Cut(i => mask[i]), side, side, Side, Side));
        var input = new float[3 * Side * Side];
        for (var c = 0; c < 3; c++)
        {
            var (channel, plane) = (2 - c, c * Side * Side);
            var small = AiPixels.Resize(Cut(i => source.Pixels[i * 4 + channel]), side, side, Side, Side);
            for (var i = 0; i < small.Length; i++)
                input[plane + i] = hole[i] > 0 ? 0 : small[i] / 255;
        }

        var output = model(input, hole);

        var result = (byte[])source.Pixels.Clone();
        var share = AiPixels.Resize(hole, Side, Side, side, side); // Fades out over the added pixels, so there is no visible seam.
        for (var c = 0; c < 3; c++)
        {
            var channel = 2 - c;
            var filled = AiPixels.Resize(output[(c * Side * Side)..((c + 1) * Side * Side)], Side, Side, side, side);
            Parallel.For(Math.Max(0, -top), Math.Min(side, source.Height - top), y =>
            {
                for (var x = Math.Max(0, -left); x < Math.Min(side, source.Width - left); x++)
                {
                    var (from, to) = (y * side + x, ((top + y) * source.Width + left + x) * 4 + channel);
                    if (share[from] > 0)
                        result[to] = AiPixels.ToByte(source.Pixels[to] * (1 - share[from]) + filled[from] * share[from]);
                }
            });
        }
        return source with { Pixels = result };

        float[] Cut(Func<int, byte> read)
        {
            var square = new float[side * side];
            Parallel.For(0, side, y =>
            {
                for (var x = 0; x < side; x++)
                    square[y * side + x] = read(rows[y] * source.Width + columns[x]);
            });
            return square;
        }
    }

    /// <summary>A square with the painted area in the middle and enough surroundings for the model to continue them.</summary>
    private static (int Left, int Top, int Side) FindSquare(byte[] mask, int width, int height)
    {
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
        {
            var row = mask.AsSpan(y * width, width);
            var first = row.IndexOfAnyExcept((byte)0);
            if (first < 0)
                continue;
            (left, right) = (Math.Min(left, first), Math.Max(right, row.LastIndexOfAnyExcept((byte)0)));
            (top, bottom) = (Math.Min(top, y), y);
        }
        if (right < 0)
            throw new MediaProcessingException("Закрасьте кистью то, что нужно убрать.");

        var side = Math.Max(Side, 2 * Math.Max(right - left + 1, bottom - top + 1));
        return (Place(left, right, width), Place(top, bottom, height), side);

        int Place(int from, int to, int size)
        {
            var start = (from + to + 1 - side) / 2;
            return side >= size ? (size - side) / 2 : Math.Clamp(start, 0, size - side);
        }
    }

    /// <summary>Continues the photo beyond its edge as in a mirror: the model fills better next to a picture than next to emptiness.</summary>
    private static int Reflect(int position, int size)
    {
        var period = 2 * size;
        position = (position % period + period) % period;
        return position < size ? position : period - 1 - position;
    }

    private static float[] Spreaded(float[] mask)
    {
        var result = new float[mask.Length];
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                if (mask[y * Side + x] <= 0)
                    continue;
                for (var v = Math.Max(0, y - Spread); v <= Math.Min(Side - 1, y + Spread); v++)
                    result.AsSpan(v * Side).Slice(Math.Max(0, x - Spread), Math.Min(Side - 1, x + Spread) - Math.Max(0, x - Spread) + 1).Fill(1);
            }
        }
        return result;
    }
}
