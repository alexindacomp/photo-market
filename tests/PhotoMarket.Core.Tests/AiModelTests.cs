using PhotoMarket.Core;
using Xunit;

namespace PhotoMarket.Core.Tests;

public sealed class AiModelVersionTests : TempFolderTest
{
    private static readonly AiModel Recommended = AiModels.Recommended(AiModelKind.Objects);
    private static readonly AiModel Older = AiModels.Of(AiModelKind.Objects).Last();

    [Fact]
    public void Every_kind_has_a_choice_of_pinned_versions()
    {
        Assert.All(Enum.GetValues<AiModelKind>(), kind => Assert.True(AiModels.Of(kind).Count() >= 2));
        Assert.Equal(AiModels.All.Count, AiModels.All.Select(m => m.FileName).Distinct().Count());
        Assert.All(AiModels.All, m =>
        {
            Assert.Matches("/resolve/[0-9a-f]{40}/", m.Url.AbsolutePath);
            Assert.Matches("^[0-9a-f]{64}$", m.Sha256);
            Assert.NotEmpty(m.Description);
        });
    }

    [Fact]
    public void Chosen_version_is_used_and_can_be_changed_back()
    {
        var store = new AiModelStore(Device);
        Assert.Equal(Recommended, store.Current(AiModelKind.Objects));

        Install(store, Older);
        Assert.Equal(Older, store.Current(AiTool.RemoveObject)); // The only one on disk works without a choice.
        Install(store, Recommended);
        Assert.Equal(Recommended, store.Current(AiModelKind.Objects));
        store.Use(Older);
        store.Use(AiModels.Of(AiModelKind.Background).Last()); // Another kind does not reset this one.

        Assert.Equal(Older, new AiModelStore(Device).Current(AiModelKind.Objects));
        store.Use(Recommended);
        Assert.Equal(Recommended, store.Current(AiModelKind.Objects));
    }

    [Fact]
    public void Deleting_the_chosen_version_switches_to_another()
    {
        var store = new AiModelStore(Device);
        Install(store, Older);
        Install(store, Recommended);
        store.Use(Older);

        store.Delete(Older);

        Assert.False(store.IsInstalled(Older));
        Assert.Equal(Recommended, store.Current(AiModelKind.Objects));
        store.Delete(Older); // Nothing happens if the file is already gone.
    }

    private void Install(AiModelStore store, AiModel model)
    {
        Directory.CreateDirectory(Device);
        using var file = File.Create(store.PathOf(model));
        file.SetLength(model.Size);
    }
}

public sealed class ObjectRemovalTests : TempFolderTest
{
    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(1, false, 0)]
    [InlineData(3, true, 0)]
    [InlineData(2, true, 20)]
    public void Painted_place_is_found_on_the_source(int turns, bool mirrored, double straighten)
    {
        const int width = 400, height = 300;
        var source = new PixelImage(width, height, new byte[width * height * 4]);
        for (var y = 180; y < 200; y++)
        {
            for (var x = 120; x < 140; x++)
                source.Pixels.AsSpan((y * width + x) * 4, 4).Fill(255);
        }
        var edit = new PhotoEdit { QuarterTurns = turns, Mirrored = mirrored, Straighten = straighten };
        var shown = PhotoEditor.Transform(source, edit, CropRect.Full);
        var bright = Enumerable.Range(0, shown.Width * shown.Height).Where(i => shown.Pixels[i * 4] > 128).ToList();
        var center = new PhotoPoint(bright.Average(i => i % shown.Width + 0.5) / shown.Width, bright.Average(i => i / shown.Width + 0.5) / shown.Height);

        var mask = PhotoInpainting.ToMask(edit, [new PhotoStroke([center], 40.0 / 300, 0xFFFFFFFF)], width, height);

        var marked = Enumerable.Range(0, mask.Length).Where(i => mask[i] > 0).ToList();
        Assert.InRange(marked.Average(i => i % width + 0.5), 129, 131);
        Assert.InRange(marked.Average(i => i / width + 0.5), 189, 191);
        if (straighten == 0)
            Assert.InRange(marked.Count, Math.PI * 20 * 20 * 0.95, Math.PI * 21 * 21 * 1.05);
        else
            Assert.True(marked.Count < Math.PI * 20 * 20 * 0.8); // The photo is enlarged, so the same brush covers less of it.
    }

    [Theory]
    [InlineData(1000, 700, 500, 300)]
    [InlineData(1000, 700, 5, 690)] // In the corner.
    [InlineData(200, 100, 150, 50)] // Smaller than the model's square.
    public void Only_the_painted_place_changes(int width, int height, int x, int y)
    {
        var source = Gradient(width, height);
        var before = (byte[])source.Pixels.Clone();
        var mask = PhotoInpainting.ToMask(new PhotoEdit(), [new PhotoStroke([new((double)x / width, (double)y / height)], 20.0 / Math.Min(width, height), 0)], width, height);

        var result = PhotoInpainting.Remove(source, mask, (image, hole) =>
        {
            Assert.True(hole.Any(v => v == 1) && image.Where((_, i) => hole[i % hole.Length] == 1).All(v => v == 0));
            return [.. Enumerable.Repeat(200f, image.Length)];
        });

        Assert.Equal(before, source.Pixels);
        Assert.Equal(200, result.Pixels[(y * width + x) * 4]);
        for (var i = 0; i < width * height; i++)
        {
            var far = Math.Abs(i % width - x) > 20 || Math.Abs(i / width - y) > 20;
            if (far && !result.Pixels.AsSpan(i * 4, 4).SequenceEqual(before.AsSpan(i * 4, 4)))
                Assert.Fail($"Changed at {i % width}, {i / width}");
        }
    }

    [Fact]
    public void Nothing_painted_is_explained()
    {
        var error = Assert.Throws<MediaProcessingException>(() => PhotoInpainting.Remove(Gradient(50, 50), new byte[2500], (_, _) => []));

        Assert.Contains("Закрасьте", error.Message);
    }

    [Fact]
    public async Task Model_continues_the_surroundings()
    {
        var models = new AiModelStore(AiModelStore.DefaultFolder);
        Assert.SkipUnless(models.IsInstalled(models.Current(AiTool.RemoveObject)), "Модель не скачана");
        var source = Gradient(800, 600);
        var clean = (byte[])source.Pixels.Clone();
        for (var y = 280; y < 320; y++)
            source.Pixels.AsSpan((y * 800 + 380) * 4, 40 * 4).Fill(255);
        var ai = new PhotoAi(Sandbox, models);

        var result = await ai.RemoveObjectAsync(source, PhotoInpainting.ToMask(new PhotoEdit(), [new PhotoStroke([new(0.5, 0.5)], 0.12, 0)], 800, 600));
        await ai.ReleaseAsync();

        var center = (300 * 800 + 400) * 4;
        for (var c = 0; c < 3; c++)
            Assert.InRange(result.Pixels[center + c], clean[center + c] - 15, clean[center + c] + 15);
    }

    private static PixelImage Gradient(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) =
                ((byte)(i % width * 120 / width), (byte)(i / width * 120 / height), 90, 255);
        return new PixelImage(width, height, pixels);
    }
}
