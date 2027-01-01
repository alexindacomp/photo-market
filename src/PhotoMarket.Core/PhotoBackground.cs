namespace PhotoMarket.Core;

/// <summary>Where the main subject of a photo is: a square mask stretched over the whole source photo.</summary>
/// <param name="Values">From 0 (background) to 255 (subject), row by row.</param>
public sealed record SubjectMask(int Side, byte[] Values);

/// <summary>Changes everything around the subject.</summary>
internal static class PhotoBackground
{
    private const int BlurSide = 800; // A blurred picture has no fine details, so a small copy gives the same result faster.

    public static PixelImage Apply(PixelImage source, SubjectMask mask, BackgroundEdit edit)
    {
        var (width, height) = (source.Width, source.Height);
        var share = AiPixels.Resize([.. mask.Values.Select(v => v / 255f)], mask.Side, mask.Side, width, height);
        var result = source.Pixels.ToArray();
        switch (edit.Mode)
        {
            case BackgroundMode.Remove:
                Parallel.For(0, height, y =>
                {
                    for (var i = y * width; i < (y + 1) * width; i++)
                        result[i * 4 + 3] = AiPixels.ToByte(result[i * 4 + 3] * share[i]);
                });
                break;
            case BackgroundMode.Replace:
                Mix((_, c) => (byte)(edit.Color >> 8 * c));
                break;
            default:
                var planes = Blur(source, mask, edit.Blur / 100);
                Mix((i, c) => planes[c][i]);
                break;
        }
        return source with { Pixels = result };

        void Mix(Func<int, int, float> background) => Parallel.For(0, height, y =>
        {
            for (var i = y * width; i < (y + 1) * width; i++)
            {
                if (share[i] >= 1)
                    continue;
                for (var c = 0; c < 3; c++)
                    result[i * 4 + c] = AiPixels.ToByte(result[i * 4 + c] * share[i] + background(i, c) * (1 - share[i]));
                if (edit.Mode == BackgroundMode.Replace) // A color also fills transparent places.
                    result[i * 4 + 3] = AiPixels.ToByte(result[i * 4 + 3] * share[i] + 255 * (1 - share[i]));
            }
        });
    }

    /// <summary>Blurs only the background pixels, otherwise the subject would leave a glow around itself.</summary>
    private static float[][] Blur(PixelImage source, SubjectMask mask, double strength)
    {
        var small = source.Shrink(BlurSide);
        var (width, height) = (small.Width, small.Height);
        var weights = AiPixels.Resize([.. mask.Values.Select(v => 1 - v / 255f)], mask.Side, mask.Side, width, height);
        for (var i = 0; i < weights.Length; i++)
            weights[i] = weights[i] * weights[i] + 1e-4f;
        var radius = Math.Max(1, (int)Math.Round(strength * 0.03 * Math.Max(width, height)));
        var total = PhotoBlur.Soft(weights, width, height, radius);
        return [.. Enumerable.Range(0, 3).Select(c =>
        {
            var plane = AiPixels.Plane(small, c);
            for (var i = 0; i < plane.Length; i++)
                plane[i] *= weights[i];
            plane = PhotoBlur.Soft(plane, width, height, radius);
            for (var i = 0; i < plane.Length; i++)
                plane[i] /= total[i];
            return AiPixels.Resize(plane, width, height, source.Width, source.Height);
        })];
    }
}

internal static class PhotoBlur
{
    /// <summary>Three box blurs in a row look like a Gaussian one and take the same time at any radius.</summary>
    public static float[] Soft(float[] plane, int width, int height, int radius)
    {
        for (var pass = 0; pass < 3; pass++)
            plane = Box(plane, width, height, radius);
        return plane;
    }

    public static float[] Box(float[] plane, int width, int height, int radius)
    {
        var middle = new float[plane.Length];
        Parallel.For(0, height, y =>
        {
            var row = plane.AsSpan(y * width, width);
            var sum = row[0] * (radius + 1);
            for (var i = 1; i <= radius; i++)
                sum += row[Math.Min(i, width - 1)];
            for (var x = 0; x < width; x++)
            {
                middle[y * width + x] = sum / (2 * radius + 1);
                sum += row[Math.Min(x + radius + 1, width - 1)] - row[Math.Max(x - radius, 0)];
            }
        });
        var result = new float[plane.Length];
        const int band = 64; // Columns are processed in bands: jumping between rows for one column is slow.
        Parallel.For(0, (width + band - 1) / band, part =>
        {
            int left = part * band, count = Math.Min(band, width - left);
            Span<float> sums = stackalloc float[band];
            for (var x = 0; x < count; x++)
            {
                sums[x] = middle[left + x] * (radius + 1);
                for (var i = 1; i <= radius; i++)
                    sums[x] += middle[Math.Min(i, height - 1) * width + left + x];
            }
            for (var y = 0; y < height; y++)
            {
                int add = Math.Min(y + radius + 1, height - 1) * width + left, remove = Math.Max(y - radius, 0) * width + left;
                for (var x = 0; x < count; x++)
                {
                    result[y * width + left + x] = sums[x] / (2 * radius + 1);
                    sums[x] += middle[add + x] - middle[remove + x];
                }
            }
        });
        return result;
    }
}
