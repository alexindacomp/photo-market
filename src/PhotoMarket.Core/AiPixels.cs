namespace PhotoMarket.Core;

/// <summary>Prepares pixels for the models and assembles a photo from their output.</summary>
internal static class AiPixels
{
    public const int TileSide = 512;
    public const int ModelScale = 4;
    private const int Overlap = 32; // A margin around each tile that hides the seams.
    private const int Inner = TileSide - 2 * Overlap;

    /// <summary>
    /// Runs a photo through a model that enlarges a 512×512 tile four times.
    /// A smaller <paramref name="scale"/> is produced by averaging; at 1 only the noise reduction remains.
    /// </summary>
    /// <param name="strength">The share of the model's result, the rest comes from the source. Applies when scale = 1.</param>
    public static PixelImage Enhance(
        PixelImage source, int scale, double strength, Func<float[], float[]> model, Action<double> report, CancellationToken ct)
    {
        int width = source.Width * scale, height = source.Height * scale, shrink = ModelScale / scale;
        var result = new byte[width * height * 4];
        int columns = (source.Width + Inner - 1) / Inner, rows = (source.Height + Inner - 1) / Inner;
        var input = new float[3 * TileSide * TileSide];

        for (var tile = 0; tile < columns * rows; tile++)
        {
            ct.ThrowIfCancellationRequested();
            report((double)tile / (columns * rows));
            int left = tile % columns * Inner, top = tile / columns * Inner;
            FillTile(source, left - Overlap, top - Overlap, input);
            var output = model(input);

            const int side = TileSide * ModelScale;
            var tileWidth = Math.Min(Inner, source.Width - left) * scale;
            var tileHeight = Math.Min(Inner, source.Height - top) * scale;
            Parallel.For(0, tileHeight, y =>
            {
                for (var x = 0; x < tileWidth; x++)
                {
                    var to = ((top * scale + y) * width + left * scale + x) * 4;
                    for (var c = 0; c < 3; c++)
                    {
                        var sum = 0f;
                        for (var dy = 0; dy < shrink; dy++)
                        {
                            var from = c * side * side + (Overlap * ModelScale + y * shrink + dy) * side + Overlap * ModelScale + x * shrink;
                            for (var dx = 0; dx < shrink; dx++)
                                sum += output[from + dx];
                        }
                        var value = sum / (shrink * shrink) * 255;
                        if (scale == 1)
                            value = (float)(source.Pixels[to + 2 - c] * (1 - strength) + value * strength);
                        result[to + 2 - c] = ToByte(value);
                    }
                }
            });
        }

        CopyAlpha(source, result, width, height);
        return new PixelImage(width, height, result);
    }

    /// <summary>Input of the background removal model: RGB at the given size with ImageNet normalization.</summary>
    public static float[] ToNormalized(PixelImage source, int side)
    {
        ReadOnlySpan<float> mean = [0.485f, 0.456f, 0.406f], deviation = [0.229f, 0.224f, 0.225f];
        var result = new float[3 * side * side];
        for (var c = 0; c < 3; c++)
        {
            var plane = Resize(Plane(source, 2 - c), source.Width, source.Height, side, side);
            for (var i = 0; i < plane.Length; i++)
                result[c * side * side + i] = (plane[i] / 255 - mean[c]) / deviation[c];
        }
        return result;
    }

    /// <summary>Leaves only the subject visible.</summary>
    /// <param name="logits">Model output before the sigmoid, a square with side <paramref name="side"/>.</param>
    public static PixelImage CutOut(PixelImage source, float[] logits, int side)
    {
        var mask = new float[side * side];
        for (var i = 0; i < mask.Length; i++)
            mask[i] = 1 / (1 + MathF.Exp(-logits[i]));
        if (mask.Average() < 0.001)
            throw new MediaProcessingException("На фото не нашёлся главный объект, вырезать нечего.");

        var alpha = Resize(mask, side, side, source.Width, source.Height);
        var result = source.Pixels.ToArray();
        for (var i = 0; i < alpha.Length; i++)
            result[i * 4 + 3] = ToByte(result[i * 4 + 3] * alpha[i]);
        return source with { Pixels = result };
    }

    /// <summary>Resizes with a triangle filter: it averages when shrinking and smooths when enlarging.</summary>
    public static float[] Resize(float[] source, int width, int height, int newWidth, int newHeight)
    {
        var horizontal = Weights(width, newWidth);
        var middle = new float[newWidth * height];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < newWidth; x++)
            {
                var (start, weights) = horizontal[x];
                var sum = 0f;
                for (var i = 0; i < weights.Length; i++)
                    sum += source[y * width + start + i] * weights[i];
                middle[y * newWidth + x] = sum;
            }
        });

        var vertical = Weights(height, newHeight);
        var result = new float[newWidth * newHeight];
        Parallel.For(0, newHeight, y =>
        {
            var (start, weights) = vertical[y];
            for (var i = 0; i < weights.Length; i++)
            {
                for (var x = 0; x < newWidth; x++)
                    result[y * newWidth + x] += middle[(start + i) * newWidth + x] * weights[i];
            }
        });
        return result;
    }

    private static (int Start, float[] Weights)[] Weights(int from, int to)
    {
        var step = (double)from / to;
        var radius = Math.Max(1, step);
        var result = new (int, float[])[to];
        for (var i = 0; i < to; i++)
        {
            var center = (i + 0.5) * step - 0.5;
            var start = Math.Max(0, (int)Math.Ceiling(center - radius));
            var end = Math.Min(from - 1, (int)Math.Floor(center + radius));
            var weights = new float[end - start + 1];
            for (var j = 0; j < weights.Length; j++)
                weights[j] = (float)Math.Max(0, 1 - Math.Abs(start + j - center) / radius);
            var sum = weights.Sum();
            for (var j = 0; j < weights.Length; j++)
                weights[j] /= sum;
            result[i] = (start, weights);
        }
        return result;
    }

    private static void FillTile(PixelImage source, int left, int top, float[] input) =>
        Parallel.For(0, TileSide, y =>
        {
            var row = Math.Clamp(top + y, 0, source.Height - 1) * source.Width;
            for (var x = 0; x < TileSide; x++)
            {
                var from = (row + Math.Clamp(left + x, 0, source.Width - 1)) * 4;
                for (var c = 0; c < 3; c++)
                    input[(c * TileSide + y) * TileSide + x] = source.Pixels[from + 2 - c] / 255f;
            }
        });

    private static void CopyAlpha(PixelImage source, byte[] result, int width, int height)
    {
        var alpha = source.HasTransparency()
            ? Resize(Plane(source, 3), source.Width, source.Height, width, height)
            : null;
        for (var i = 0; i < width * height; i++)
            result[i * 4 + 3] = alpha is null ? (byte)255 : ToByte(alpha[i]);
    }

    private static float[] Plane(PixelImage source, int channel)
    {
        var plane = new float[source.Width * source.Height];
        for (var i = 0; i < plane.Length; i++)
            plane[i] = source.Pixels[i * 4 + channel];
        return plane;
    }

    private static byte ToByte(float value) => (byte)Math.Clamp(value + 0.5f, 0, 255);
}