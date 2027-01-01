namespace PhotoMarket.Core;

/// <summary>Automatic correction found from the photo itself: levels, midtones and white balance.</summary>
public sealed record AutoTone(double Black, double White, double Gamma, double Red, double Green, double Blue)
{
    private const double Middle = 0.46;

    /// <summary>Looks at the distribution of brightness. A photo that is already good is barely changed.</summary>
    public static AutoTone Find(PixelImage image)
    {
        var histogram = new long[256];
        double red = 0, green = 0, blue = 0;
        long count = 0;
        var step = Math.Max(1, image.Width * image.Height / 200_000);
        for (var i = 0; i < image.Width * image.Height; i += step)
        {
            var p = i * 4;
            if (image.Pixels[p + 3] < 128)
                continue;
            int b = image.Pixels[p], g = image.Pixels[p + 1], r = image.Pixels[p + 2];
            histogram[(54 * r + 183 * g + 19 * b) >> 8]++;
            (red, green, blue, count) = (red + r, green + g, blue + b, count + 1);
        }
        if (count == 0)
            return new AutoTone(0, 1, 1, 1, 1, 1);

        var black = Math.Min(Percentile(0.005), 0.15);
        var white = Math.Max(Percentile(0.995), 0.7);
        var median = Math.Clamp((Percentile(0.5) - black) / (white - black), 0.05, 0.95);
        // Half of the way to the middle: a night photo must stay a night photo.
        var gamma = Math.Clamp(Math.Sqrt(Math.Log(Middle) / Math.Log(median)), 0.65, 1.3);
        var gray = (red + green + blue) / 3;
        return new AutoTone(black, white, gamma, Gain(red), Gain(green), Gain(blue));

        double Gain(double channel) => channel <= 0 ? 1 : Math.Clamp(1 + 0.35 * (gray / channel - 1), 0.92, 1.08);

        double Percentile(double share)
        {
            long sum = 0;
            for (var i = 0; i < 256; i++)
            {
                sum += histogram[i];
                if (sum >= share * count)
                    return i / 255.0;
            }
            return 1;
        }
    }

    public double Apply(double value, int channel) =>
        Math.Pow(Math.Clamp((value - Black) / (White - Black), 0, 1), Gamma) * (channel switch { 0 => Blue, 1 => Green, _ => Red });
}

/// <summary>A color added to dark or light areas, from −1 to 1 for each channel.</summary>
public readonly record struct Toning(double Red, double Green, double Blue)
{
    public double this[int channel] => channel switch { 0 => Blue, 1 => Green, _ => Red };
}

/// <param name="Saturation">1 keeps the colors, 0 makes the photo black and white.</param>
/// <param name="Contrast">1 keeps the contrast.</param>
/// <param name="Fade">Raises black, as on an old print: from 0 to 1.</param>
public sealed record PhotoFilter(string Name, double Saturation, double Contrast, double Fade, Toning Shadows, Toning Highlights)
{
    public static IReadOnlyList<PhotoFilter> All { get; } =
    [
        new("Яркий", 1.35, 1.12, 0, default, new(0.02, 0.01, 0)),
        new("Чёткий", 1.08, 1.3, 0, default, default),
        new("Мягкий", 0.92, 0.85, 0.05, new(0.02, 0.01, 0.02), new(0.03, 0.02, 0.01)),
        new("Золотой час", 1.15, 1.05, 0.02, new(0.05, 0.01, -0.04), new(0.08, 0.03, -0.1)),
        new("Кино", 1.05, 1.15, 0.02, new(-0.05, 0.02, 0.08), new(0.07, 0.02, -0.06)),
        new("Плёнка", 0.85, 0.95, 0.09, new(0.02, 0.03, 0.01), new(0.05, 0.03, -0.05)),
        new("Прохлада", 0.95, 1.05, 0.01, new(-0.03, 0.01, 0.06), new(-0.05, 0, 0.06)),
        new("Вечер", 1.1, 1.1, 0.03, new(0.03, -0.03, 0.1), new(0.06, -0.02, 0.03)),
        new("Выцветший", 0.6, 0.85, 0.12, new(0.02, 0.02, 0.05), new(0.02, 0.02, -0.02)),
        new("Сепия", 0, 1, 0.04, new(0.05, 0.01, -0.04), new(0.08, 0.02, -0.14)),
        new("Ч/б", 0, 1.05, 0, default, default),
        new("Нуар", 0, 1.5, 0, new(-0.02, -0.02, -0.02), default),
    ];

    public double Apply(double value, int channel)
    {
        value = Math.Clamp((value - 0.5) * Contrast + 0.5, 0, 1);
        value = Fade + value * (1 - Fade);
        return value + Shadows[channel] * (1 - value) * (1 - value) + Highlights[channel] * value * value;
    }

    public override string ToString() => Name;
}

/// <summary>Light and color of a set of edits, turned into tables and ready to be applied to pixels.</summary>
internal sealed class ToneMap
{
    private readonly byte[][] _before = new byte[3][]; // Blue, green, red: before the saturation.
    private readonly byte[][] _after = new byte[3][];
    private readonly int _saturation;

    public ToneMap(PhotoEdit edit)
    {
        var filterShare = edit.Filter is null ? 0 : edit.FilterIntensity / 100;
        var autoShare = edit.Auto is null ? 0 : edit.AutoIntensity / 100;
        var saturation = (1 + edit.Saturation / 100) * (1 + 0.08 * autoShare) * (1 + ((edit.Filter?.Saturation ?? 1) - 1) * filterShare);
        _saturation = (int)Math.Round(saturation * 256);
        for (var channel = 0; channel < 3; channel++)
        {
            var (before, after) = (_before[channel] = new byte[256], _after[channel] = new byte[256]);
            for (var i = 0; i < 256; i++)
            {
                var value = i / 255.0;
                before[i] = ToByte(Light(edit, autoShare, value, channel));
                after[i] = edit.Filter is { } filter ? ToByte(value + (filter.Apply(value, channel) - value) * filterShare) : (byte)i;
            }
        }
        ChangesNothing = _saturation == 256 && _before.Concat(_after).All(table => table.Select((v, i) => v == i).All(same => same));
    }

    public bool ChangesNothing { get; }

    public void Apply(ReadOnlySpan<byte> source, Span<byte> target)
    {
        byte[] blue = _before[0], green = _before[1], red = _before[2], blueAfter = _after[0], greenAfter = _after[1], redAfter = _after[2];
        for (var i = 0; i < source.Length; i += 4)
        {
            int b = blue[source[i]], g = green[source[i + 1]], r = red[source[i + 2]];
            if (_saturation != 256)
            {
                var gray = (54 * r + 183 * g + 19 * b) >> 8;
                b = Math.Clamp(gray + ((b - gray) * _saturation >> 8), 0, 255);
                g = Math.Clamp(gray + ((g - gray) * _saturation >> 8), 0, 255);
                r = Math.Clamp(gray + ((r - gray) * _saturation >> 8), 0, 255);
            }
            target[i] = blueAfter[b];
            target[i + 1] = greenAfter[g];
            target[i + 2] = redAfter[r];
            target[i + 3] = source[i + 3];
        }
    }

    private static double Light(PhotoEdit edit, double autoShare, double value, int channel)
    {
        if (edit.Auto is { } auto)
            value += (auto.Apply(value, channel) - value) * autoShare;
        value = Math.Clamp(value * Math.Pow(2, 1.5 * edit.Exposure / 100), 0, 1);
        // Brightness changes the gamma: black and white stay in place and details in the highlights are not lost.
        value = Math.Pow(value, Math.Pow(2, -edit.Brightness / 100));
        // Each slider bends only its own end of the curve. The limits keep the curve rising.
        double dark = edit.Shadows / 100, light = edit.Highlights / 100;
        value += dark * (dark > 0 ? 2.5 : 0.95) * value * Math.Pow(1 - value, 3);
        value += light * (light > 0 ? 0.95 : 2.5) * (1 - value) * Math.Pow(value, 3);
        double warmth = edit.Warmth / 100, tint = edit.Tint / 100; // Tint goes from green to magenta.
        value *= channel switch
        {
            0 => 1 - 0.25 * warmth + 0.06 * tint,
            1 => 1 - 0.15 * tint,
            _ => 1 + 0.25 * warmth + 0.06 * tint,
        };
        var contrast = edit.Contrast >= 0 ? 1 + edit.Contrast / 100 : 1 + 0.7 * edit.Contrast / 100;
        return (value - 0.5) * contrast + 0.5;
    }

    private static byte ToByte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
}
