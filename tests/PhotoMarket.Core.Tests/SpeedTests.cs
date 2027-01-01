using System.Diagnostics;
using PhotoMarket.Core;
using Xunit;

namespace PhotoMarket.Core.Tests;

/// <summary>These tests run alone: others, such as the ones with AI models, take all the processor cores and spoil the measurement.</summary>
[CollectionDefinition(nameof(SpeedTests), DisableParallelization = true)]
[Collection(nameof(SpeedTests))]
public sealed class SpeedTests
{
    [Fact]
    public void Adjusting_a_preview_is_fast_enough_for_dragging_a_slider()
    {
        // A shared build server is slower than any computer the limit is meant for, and its speed changes from run to run.
        Assert.SkipWhen(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "Скорость проверяется только на своём компьютере");

        var image = Noise(1600, 1200);
        var target = new byte[image.Pixels.Length];
        var edit = new PhotoEdit { Brightness = 10, Saturation = 20 };
        PhotoEditor.Adjust(image, target, edit);

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
            PhotoEditor.Adjust(image, target, edit);

        Assert.True(clock.ElapsedMilliseconds / 10 < 100, $"{clock.ElapsedMilliseconds / 10} мс на кадр");
    }

    [Fact]
    public void Preview_keeps_up_with_a_slider()
    {
        // A shared build server is slower than any computer the limit is meant for, and its speed changes from run to run.
        Assert.SkipWhen(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "Скорость проверяется только на своём компьютере");

        var state = new EditState(new EditBase(Noise(1600, 1200), 1600, 1200), new PhotoEdit { Straighten = 5, Filter = PhotoFilter.All[0], Vignette = 30, Sharpness = 30 });
        var renderer = new PreviewRenderer();
        var buffer = renderer.Render(state).Pixels;

        var clock = Stopwatch.StartNew();
        for (var i = 1; i <= 5; i++)
            renderer.Render(state with { Edit = state.Edit with { Brightness = i } }, buffer);

        Assert.True(clock.ElapsedMilliseconds / 5 < 250, $"{clock.ElapsedMilliseconds / 5} мс на кадр");
    }

    private static PixelImage Noise(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        new Random(1).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        return new PixelImage(width, height, pixels);
    }
}
