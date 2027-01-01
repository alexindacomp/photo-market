using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoMarket.Core;

namespace PhotoMarket.App;

internal static class Bitmaps
{
    public static WriteableBitmap Create(PixelImage image)
    {
        var bitmap = new WriteableBitmap(image.Width, image.Height);
        Write(bitmap, image.Pixels);
        return bitmap;
    }

    /// <param name="pixels">BGRA с цветами, умноженными на прозрачность: так их ждёт WinUI.</param>
    public static void Write(WriteableBitmap bitmap, byte[] pixels)
    {
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(pixels);
        bitmap.Invalidate();
    }

    public static void Premultiply(byte[] bgra)
    {
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var alpha = bgra[i + 3];
            if (alpha == 255)
                continue;
            for (var c = i; c < i + 3; c++)
                bgra[c] = (byte)(bgra[c] * alpha / 255);
        }
    }
}