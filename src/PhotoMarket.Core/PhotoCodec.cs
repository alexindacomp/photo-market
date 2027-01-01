using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace PhotoMarket.Core;

/// <param name="Pixels">BGRA with 8 bits per channel, colors are not premultiplied by alpha.</param>
public sealed record PixelImage(int Width, int Height, byte[] Pixels)
{
    public bool HasTransparency()
    {
        foreach (var pixel in MemoryMarshal.Cast<byte, uint>(Pixels))
        {
            if (pixel >> 24 != 0xFF)
                return true;
        }
        return false;
    }
}

/// <summary>Reads and writes photos with Windows components.</summary>
public static class PhotoCodec
{
    private const string DateTaken = "System.Photo.DateTaken";
    private const int WincodecErrorFacility = unchecked((int)0x88980000);

    /// <summary>Reads a photo and applies its EXIF rotation.</summary>
    /// <param name="maxSide">Limit for the long side, null keeps the original size.</param>
    public static async Task<PixelImage> DecodeAsync(string source, int? maxSide, CancellationToken ct = default)
    {
        try
        {
            return await DecodeCoreAsync(source, maxSide, ct);
        }
        catch (COMException ex) when (IsCodecError(ex))
        {
            throw Unreadable(ex);
        }
    }

    /// <summary>The size of a photo in pixels with its EXIF rotation applied.</summary>
    public static async Task<(int Width, int Height)> ReadSizeAsync(string source, CancellationToken ct = default)
    {
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var inputStream = input.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(inputStream).AsTask(ct);
            return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        }
        catch (COMException ex) when (IsCodecError(ex))
        {
            throw Unreadable(ex);
        }
    }

    private static bool IsCodecError(COMException ex) => (ex.HResult & unchecked((int)0xFFFF0000)) == WincodecErrorFacility;

    private static MediaProcessingException Unreadable(COMException ex) =>
        new("Windows не может прочитать это изображение. Возможно, нужен кодек HEIF или RAW из Microsoft Store.", ex);

    /// <summary>
    /// Writes a photo and returns the extension: .png for transparent images, otherwise .jpg.
    /// Only the date taken is carried over from the source metadata, so coordinates do not get into the copy.
    /// </summary>
    public static async Task<string> EncodeAsync(
        PixelImage image, string metadataSource, string target, int quality, CancellationToken ct = default)
    {
        var transparent = image.HasTransparency();
        using var output = new FileStream(target, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var outputStream = output.AsRandomAccessStream();
        var encoder = transparent
            ? await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream).AsTask(ct)
            : await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outputStream, new BitmapPropertySet
            {
                ["ImageQuality"] = new BitmapTypedValue(Math.Clamp(quality, 1, 100) / 100f, PropertyType.Single),
            }).AsTask(ct);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8, transparent ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,
            (uint)image.Width, (uint)image.Height, 96, 96, image.Pixels);

        if (!transparent && await ReadDateTakenAsync(metadataSource) is { } taken)
            await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
            {
                [DateTaken] = new BitmapTypedValue(taken, PropertyType.DateTime),
            }).AsTask(ct);

        await encoder.FlushAsync().AsTask(ct);
        return transparent ? ".png" : ".jpg";
    }

    private static async Task<PixelImage> DecodeCoreAsync(string source, int? maxSide, CancellationToken ct)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var inputStream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(inputStream).AsTask(ct);

        var codec = decoder.DecoderInformation.CodecId;
        if (decoder.FrameCount > 1 &&
            (codec == BitmapDecoder.GifDecoderId || codec == BitmapDecoder.WebpDecoderId || codec == BitmapDecoder.TiffDecoderId))
            throw new MediaProcessingException("Анимация и многостраничные изображения пока не поддерживаются.");

        var longSide = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        var scale = maxSide is { } limit && limit < longSide ? (double)limit / longSide : 1;
        var width = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale));
        var height = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale));
        var transform = new BitmapTransform
        {
            ScaledWidth = width,
            ScaledHeight = height,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var provider = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(ct);

        // The scale is set before the EXIF rotation, but the pixels arrive already rotated.
        if (decoder.OrientedPixelWidth != decoder.PixelWidth)
            (width, height) = (height, width);
        return new PixelImage((int)width, (int)height, provider.DetachPixelData());
    }

    // BitmapDecoder.GetPropertiesAsync does not work here: it takes a collection of strings,
    // and a Native AOT build cannot pass one to the Windows API.
    private static async Task<DateTimeOffset?> ReadDateTakenAsync(string source)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(source));
        var taken = (await file.Properties.GetImagePropertiesAsync()).DateTaken;
        return taken.Year > 1800 ? taken : null; // Without EXIF Windows returns the year 1601.
    }
}