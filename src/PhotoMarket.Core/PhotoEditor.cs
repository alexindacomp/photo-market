using System.Runtime.InteropServices;

namespace PhotoMarket.Core;

/// <summary>Applies edits to pixels. Runs on all processor threads and does not need a graphics card.</summary>
public static class PhotoEditor
{
    private const int JpegQuality = 92;
    private const double DetailSide = 1600; // Sharpness works on details of one pixel at this long side.

    /// <summary>Rotates, flips, straightens and crops in one pass.</summary>
    public static PixelImage Transform(PixelImage source, PhotoEdit edit, CropRect crop)
    {
        var (fullWidth, fullHeight) = SizeOf(source, edit);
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
        var tilt = new Tilt(edit.Straighten, fullWidth, fullHeight);
        Parallel.For(0, height, y =>
        {
            var from = MemoryMarshal.Cast<byte, uint>(source.Pixels);
            var to = MemoryMarshal.Cast<byte, uint>(result.AsSpan(y * width * 4, width * 4));
            if (edit.Straighten == 0)
            {
                var index = origin + (top + y) * stepY + left * stepX;
                for (var x = 0; x < to.Length; x++, index += stepX)
                    to[x] = from[index];
                return;
            }
            for (var x = 0; x < to.Length; x++)
            {
                var (u, v) = tilt.ToSource(left + x + 0.5, top + y + 0.5);
                (u, v) = (Math.Clamp(u - 0.5, 0, fullWidth - 1), Math.Clamp(v - 0.5, 0, fullHeight - 1));
                int x0 = (int)u, y0 = (int)v;
                int x1 = Math.Min(x0 + 1, fullWidth - 1), y1 = Math.Min(y0 + 1, fullHeight - 1);
                to[x] = Interpolate(
                    from[origin + y0 * stepY + x0 * stepX], from[origin + y0 * stepY + x1 * stepX],
                    from[origin + y1 * stepY + x0 * stepX], from[origin + y1 * stepY + x1 * stepX],
                    (float)(u - x0), (float)(v - y0));
            }
        });
        return new PixelImage(width, height, result);
    }

    /// <summary>Finds the place on the source photo that is shown at a point of the edited one. Both are fractions from 0 to 1.</summary>
    public static PhotoPoint ToSource(PhotoEdit edit, PhotoPoint point, int sourceWidth, int sourceHeight)
    {
        var (width, height) = edit.SwapsSides ? (sourceHeight, sourceWidth) : (sourceWidth, sourceHeight);
        var (u, v) = new Tilt(edit.Straighten, width, height).ToSource(point.X * width, point.Y * height);
        var (x, y) = (u / width, v / height);
        if (edit.Mirrored)
            x = 1 - x;
        return edit.QuarterTurns switch
        {
            0 => new(x, y),
            1 => new(y, 1 - x),
            2 => new(1 - x, 1 - y),
            _ => new(1 - y, x),
        };
    }

    /// <summary>Applies light, color and details. <paramref name="source"/> and <paramref name="target"/> may be the same.</summary>
    /// <param name="frame">The part of the image that stays after cropping: the vignette follows it. null means the whole image.</param>
    /// <param name="fullSide">The long side of the photo before cropping. Keeps sharpness the same in a preview and in a copy.</param>
    public static void Adjust(PixelImage source, byte[] target, PhotoEdit edit, CropRect? frame = null, int? fullSide = null)
    {
        var tone = new ToneMap(edit);
        var stride = source.Width * 4;
        if (!tone.ChangesNothing)
            Parallel.For(0, source.Height, y => tone.Apply(source.Pixels.AsSpan(y * stride, stride), target.AsSpan(y * stride, stride)));
        else if (!ReferenceEquals(source.Pixels, target))
            source.Pixels.CopyTo(target, 0);

        if (edit.Sharpness != 0)
            Sharpen(target, source.Width, source.Height, edit.Sharpness / 100, (fullSide ?? Math.Max(source.Width, source.Height)) / DetailSide);
        if (edit.Vignette != 0)
            Vignette(target, source.Width, source.Height, edit.Vignette / 100, frame ?? CropRect.Full);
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
    public static Task<string> SaveAsync(
        Sandbox sandbox, MediaItem item, PhotoEdit edit,
        Func<PhotoCaption, double, Task<PixelImage>> renderCaption, CancellationToken ct = default) =>
        SaveAsync(sandbox, item, () => PhotoCodec.DecodeAsync(item.Path, null, ct), null, edit, renderCaption, ct);

    /// <param name="open">Opens the photo to edit: the file itself or a version already changed by an AI tool.</param>
    internal static async Task<string> SaveAsync(
        Sandbox sandbox, MediaItem item, Func<Task<PixelImage>> open, SubjectMask? mask, PhotoEdit edit,
        Func<PhotoCaption, double, Task<PixelImage>> renderCaption, CancellationToken ct)
    {
        var source = await Task.Run(open, ct);
        var (fullWidth, fullHeight) = SizeOf(source, edit);
        var caption = edit.Caption is { } c ? await renderCaption(c, c.Size * Math.Min(fullWidth, fullHeight)) : null;

        return await Task.Run(async () =>
        {
            if (mask is not null && edit.Background is { } background)
                source = PhotoBackground.Apply(source, mask, background);
            var result = Transform(source, edit, edit.Crop);
            Adjust(result, result.Pixels, edit, null, Math.Max(fullWidth, fullHeight));
            double left = Math.Round(edit.Crop.X * fullWidth), top = Math.Round(edit.Crop.Y * fullHeight);
            PhotoDrawing.Draw(result, edit.Strokes, fullWidth, fullHeight, (int)left, (int)top);
            if (caption is not null)
                Overlay(result, caption,
                    (int)Math.Round(edit.Caption!.X * fullWidth - left - caption.Width / 2.0),
                    (int)Math.Round(edit.Caption.Y * fullHeight - top - caption.Height / 2.0));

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

    private static (int Width, int Height) SizeOf(PixelImage source, PhotoEdit edit) =>
        edit.SwapsSides ? (source.Height, source.Width) : (source.Width, source.Height);

    private static void Sharpen(byte[] pixels, int width, int height, double amount, double detail)
    {
        // A negative value softens, and softening needs a wider radius to be visible.
        var radius = Math.Max(1, (int)Math.Round(detail * (amount < 0 ? 2 : 1)));
        var image = new PixelImage(width, height, pixels);
        var share = (float)(amount > 0 ? -1.5 * amount : -amount); // Moving away from the blurred copy sharpens.
        for (var channel = 0; channel < 3; channel++)
        {
            var (c, plane) = (channel, AiPixels.Plane(image, channel));
            var blurred = PhotoBlur.Box(PhotoBlur.Box(plane, width, height, radius), width, height, radius);
            Parallel.For(0, height, y =>
            {
                for (var i = y * width; i < (y + 1) * width; i++)
                    pixels[i * 4 + c] = AiPixels.ToByte(plane[i] + (blurred[i] - plane[i]) * share);
            });
        }
    }

    /// <summary>Darkens the corners, or lightens them if the amount is negative.</summary>
    private static void Vignette(byte[] pixels, int width, int height, double amount, CropRect frame)
    {
        var strength = (float)(Math.Abs(amount) * 0.85);
        var goal = amount > 0 ? 0f : 255f;
        Parallel.For(0, height, y =>
        {
            var dy = ((y + 0.5) / height - frame.Y - frame.Height / 2) / (frame.Height / 2);
            for (var x = 0; x < width; x++)
            {
                var dx = ((x + 0.5) / width - frame.X - frame.Width / 2) / (frame.Width / 2);
                var t = Math.Clamp((Math.Sqrt((dx * dx + dy * dy) / 2) - 0.35) / 0.7, 0, 1);
                var share = (float)(t * t * (3 - 2 * t)) * strength;
                if (share <= 0)
                    continue;
                var i = (y * width + x) * 4;
                for (var c = i; c < i + 3; c++)
                    pixels[c] = AiPixels.ToByte(pixels[c] + (goal - pixels[c]) * share);
            }
        });
    }

    private static uint Interpolate(uint a, uint b, uint c, uint d, float x, float y)
    {
        float wa = (1 - x) * (1 - y), wb = x * (1 - y), wc = (1 - x) * y, wd = x * y;
        // Invisible pixels have arbitrary colors, so they must not take part in the mix.
        wa *= a >> 24;
        wb *= b >> 24;
        wc *= c >> 24;
        wd *= d >> 24;
        var alpha = wa + wb + wc + wd;
        if (alpha < 0.5f)
            return 0;
        uint Mix(int shift) => (uint)(((byte)(a >> shift) * wa + (byte)(b >> shift) * wb + (byte)(c >> shift) * wc + (byte)(d >> shift) * wd) / alpha + 0.5f);
        return (uint)(alpha + 0.5f) << 24 | Mix(16) << 16 | Mix(8) << 8 | Mix(0);
    }

    /// <summary>A rotation around the center together with the enlargement that hides the empty corners.</summary>
    private readonly struct Tilt
    {
        private readonly double _cos, _sin, _centerX, _centerY;

        public Tilt(double degrees, int width, int height)
        {
            var angle = degrees * Math.PI / 180;
            var scale = Math.Cos(angle) + Math.Max((double)width / height, (double)height / width) * Math.Abs(Math.Sin(angle));
            (_cos, _sin, _centerX, _centerY) = (Math.Cos(angle) / scale, Math.Sin(angle) / scale, width / 2.0, height / 2.0);
        }

        public (double X, double Y) ToSource(double x, double y)
        {
            double dx = x - _centerX, dy = y - _centerY;
            return (_cos * dx + _sin * dy + _centerX, _cos * dy - _sin * dx + _centerY);
        }
    }
}
