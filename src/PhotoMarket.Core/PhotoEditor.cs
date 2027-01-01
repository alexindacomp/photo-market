namespace PhotoMarket.Core;

/// <summary>Applies edits to pixels. Runs on all processor threads and does not need a graphics card.</summary>
public static class PhotoEditor
{
    private const int JpegQuality = 92;

    /// <summary>Rotates, flips and crops in one pass.</summary>
    public static PixelImage Transform(PixelImage source, PhotoEdit edit, CropRect crop)
    {
        var (fullWidth, fullHeight) = edit.SwapsSides ? (source.Height, source.Width) : (source.Width, source.Height);
        var left = Math.Clamp((int)Math.Round(crop.X * fullWidth), 0, fullWidth - 1);
        var top = Math.Clamp((int)Math.Round(crop.Y * fullHeight), 0, fullHeight - 1);
        var width = Math.Clamp((int)Math.Round(crop.Right * fullWidth) - left, 1, fullWidth - left);
        var height = Math.Clamp((int)Math.Round(crop.Bottom * fullHeight) - top, 1, fullHeight - top);

        // The index of a source pixel is linear in the x and y of the result, so an origin and two steps are enough.
        int Index(int x, int y)
        {
            if (edit.Mirrored)
                x = fullWidth - 1 - x;
            var (sx, sy) = edit.QuarterTurns switch
            {
                0 => (x, y),
                1 => (y, source.Height - 1 - x),
                2 => (source.Width - 1 - x, source.Height - 1 - y),
                _ => (source.Width - 1 - y, x),
            };
            return sy * source.Width + sx;
        }

        var origin = Index(0, 0);
        var stepX = fullWidth > 1 ? Index(1, 0) - origin : 0;
        var stepY = fullHeight > 1 ? Index(0, 1) - origin : 0;
        var result = new byte[width * height * 4];
        Parallel.For(0, height, y =>
        {
            var from = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(source.Pixels);
            var to = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.AsSpan(y * width * 4, width * 4));
            var index = origin + (top + y) * stepY + left * stepX;
            for (var x = 0; x < to.Length; x++, index += stepX)
                to[x] = from[index];
        });
        return new PixelImage(width, height, result);
    }

    /// <summary>Applies light and color. <paramref name="source"/> and <paramref name="target"/> may be the same.</summary>
    public static void Adjust(PixelImage source, byte[] target, PhotoEdit edit)
    {
        var red = BuildCurve(edit, 1 + 0.25 * edit.Warmth / 100);
        var green = BuildCurve(edit, 1);
        var blue = BuildCurve(edit, 1 - 0.25 * edit.Warmth / 100);
        var saturation = (int)Math.Round((1 + edit.Saturation / 100) * 256);
        var pixels = source.Pixels;
        var stride = source.Width * 4;
        Parallel.For(0, source.Height, y =>
        {
            var end = (y + 1) * stride;
            for (var i = y * stride; i < end; i += 4)
            {
                int b = blue[pixels[i]], g = green[pixels[i + 1]], r = red[pixels[i + 2]];
                if (saturation != 256)
                {
                    var gray = (54 * r + 183 * g + 19 * b) >> 8;
                    b = gray + ((b - gray) * saturation >> 8);
                    g = gray + ((g - gray) * saturation >> 8);
                    r = gray + ((r - gray) * saturation >> 8);
                }
                target[i] = (byte)Math.Clamp(b, 0, 255);
                target[i + 1] = (byte)Math.Clamp(g, 0, 255);
                target[i + 2] = (byte)Math.Clamp(r, 0, 255);
                target[i + 3] = pixels[i + 3];
            }
        });
    }

    /// <summary>Overlays an image whose colors are already premultiplied by alpha. Parts outside the photo are cut off.</summary>
    public static void Overlay(PixelImage target, PixelImage premultiplied, int left, int top)
    {
        for (var y = Math.Max(0, -top); y < premultiplied.Height && top + y < target.Height; y++)
        {
            for (var x = Math.Max(0, -left); x < premultiplied.Width && left + x < target.Width; x++)
            {
                var from = (y * premultiplied.Width + x) * 4;
                var alpha = premultiplied.Pixels[from + 3];
                if (alpha == 0)
                    continue;
                var to = ((top + y) * target.Width + left + x) * 4;
                var baseAlpha = target.Pixels[to + 3];
                var outAlpha = alpha + baseAlpha * (255 - alpha) / 255;
                for (var c = 0; c < 3; c++)
                {
                    var color = premultiplied.Pixels[from + c] + target.Pixels[to + c] * baseAlpha * (255 - alpha) / (255 * 255);
                    target.Pixels[to + c] = (byte)Math.Min(255, color * 255 / outAlpha);
                }
                target.Pixels[to + 3] = (byte)outAlpha;
            }
        }
    }

    /// <summary>Saves an edited copy at full size and returns its path.</summary>
    /// <param name="renderCaption">
    /// Draws the label with a font of the given height in pixels. Called on the caller's thread: the interface draws the text.
    /// </param>
    public static async Task<string> SaveAsync(
        Sandbox sandbox, MediaItem item, PhotoEdit edit,
        Func<PhotoCaption, double, Task<PixelImage>> renderCaption, CancellationToken ct = default)
    {
        var source = await Task.Run(() => PhotoCodec.DecodeAsync(item.Path, null, ct), ct);
        var (fullWidth, fullHeight) = edit.SwapsSides ? (source.Height, source.Width) : (source.Width, source.Height);
        var caption = edit.Caption is { } c ? await renderCaption(c, c.Size * Math.Min(fullWidth, fullHeight)) : null;

        return await Task.Run(async () =>
        {
            var result = Transform(source, edit, edit.Crop);
            Adjust(result, result.Pixels, edit);
            if (caption is not null)
            {
                var left = edit.Caption!.X * fullWidth - Math.Round(edit.Crop.X * fullWidth) - caption.Width / 2.0;
                var top = edit.Caption.Y * fullHeight - Math.Round(edit.Crop.Y * fullHeight) - caption.Height / 2.0;
                Overlay(result, caption, (int)Math.Round(left), (int)Math.Round(top));
            }

            var temp = sandbox.NewTempPath();
            try
            {
                var extension = await PhotoCodec.EncodeAsync(result, item.Path, temp, JpegQuality, ct);
                return sandbox.CommitResult(temp, ResultKind.Edited, item.Name, extension, item.ModifiedUtc);
            }
            finally
            {
                await Sandbox.DeleteTempAsync(temp);
            }
        }, ct);
    }

    private static byte[] BuildCurve(PhotoEdit edit, double gain)
    {
        // Brightness changes the gamma: black and white stay in place and details in the highlights are not lost.
        var gamma = Math.Pow(2, -edit.Brightness / 100);
        var contrast = edit.Contrast >= 0 ? 1 + edit.Contrast / 100 : 1 + 0.7 * edit.Contrast / 100;
        var curve = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            var value = Math.Pow(i / 255.0, gamma) * gain;
            value = (value - 0.5) * contrast + 0.5;
            curve[i] = (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
        }
        return curve;
    }
}