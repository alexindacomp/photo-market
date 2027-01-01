using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace PhotoMarket.Core;

/// <param name="Pixels">BGRA по 8 бит, прозрачность не умножена на цвет.</param>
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

/// <summary>Чтение и запись фото средствами Windows.</summary>
public static class PhotoCodec
{
    private const string DateTaken = "System.Photo.DateTaken";
    private const int WincodecErrorFacility = unchecked((int)0x88980000);

    /// <summary>Читает фото с учётом поворота по EXIF.</summary>
    /// <param name="maxSide">Предел длинной стороны, null оставляет исходный размер.</param>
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

    /// <summary>Размер фото в пикселях с учётом поворота по EXIF.</summary>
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
    /// Записывает фото и возвращает расширение: .png для прозрачных картинок, иначе .jpg.
    /// Из метаданных исходника переносится только дата съёмки, поэтому координаты в копию не попадают.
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

        // Масштаб задаётся до поворота по EXIF, а пиксели приходят уже повёрнутыми.
        if (decoder.OrientedPixelWidth != decoder.PixelWidth)
            (width, height) = (height, width);
        return new PixelImage((int)width, (int)height, provider.DetachPixelData());
    }

    // BitmapDecoder.GetPropertiesAsync здесь не годится: он принимает коллекцию строк,
    // а сборка Native AOT не может передать её в Windows API.
    private static async Task<DateTimeOffset?> ReadDateTakenAsync(string source)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(source));
        var taken = (await file.Properties.GetImagePropertiesAsync()).DateTaken;
        return taken.Year > 1800 ? taken : null; // Без EXIF Windows возвращает 1601 год.
    }
}