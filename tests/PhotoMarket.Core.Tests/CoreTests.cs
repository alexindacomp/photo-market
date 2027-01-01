using System.Diagnostics;
using System.Security.Cryptography;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Xunit;

namespace PhotoMarket.Core.Tests;

public abstract class TempFolderTest : IDisposable
{
    private readonly string _base = Directory.CreateTempSubdirectory("PhotoMarketTests-").FullName;

    protected TempFolderTest()
    {
        Device = Directory.CreateDirectory(Path.Combine(_base, "device")).FullName;
        Sandbox = new Sandbox(Path.Combine(_base, "sandbox"));
    }

    protected string Device { get; }
    protected Sandbox Sandbox { get; }

    protected string WriteDeviceFile(string name, string content)
    {
        var path = Path.Combine(Device, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    protected string[] SandboxFiles() => Directory.GetFiles(Sandbox.Root, "*", SearchOption.AllDirectories);

    public void Dispose()
    {
        Directory.Delete(_base, recursive: true);
        GC.SuppressFinalize(this);
    }
}

public sealed class MediaTests : TempFolderTest
{
    [Theory]
    [InlineData("a.JPG", MediaKind.Photo)]
    [InlineData("a.heic", MediaKind.Photo)]
    [InlineData("a.MOV", MediaKind.Video)]
    [InlineData("a.flac", MediaKind.Audio)]
    [InlineData("a.txt", null)]
    [InlineData("noextension", null)]
    public void Kind_is_detected_by_extension(string name, MediaKind? expected) =>
        Assert.Equal(expected, MediaTypes.KindOf(name));

    [Theory]
    [InlineData(500, "500 Б")]
    [InlineData(2048, "2 КБ")]
    [InlineData(1572864, "1,5 МБ")]
    [InlineData(1610612736, "1,50 ГБ")]
    public void Size_is_formatted(long bytes, string expected) => Assert.Equal(expected, FileSize.Format(bytes));

    [Fact]
    public async Task Scan_finds_nested_media_and_skips_hidden_and_other_files()
    {
        WriteDeviceFile(@"DCIM\100\one.jpg", "1");
        WriteDeviceFile("two.mp4", "2");
        WriteDeviceFile("notes.txt", "3");
        File.SetAttributes(WriteDeviceFile("hidden.jpg", "4"), FileAttributes.Hidden);

        var found = new List<MediaItem>();
        await foreach (var batch in MediaScanner.ScanAsync(Device))
            found.AddRange(batch);

        Assert.Equal(["one.jpg", "two.mp4"], found.Select(f => f.Name).Order());
    }

    [Fact]
    public async Task Scan_returns_every_file_when_there_are_several_batches()
    {
        for (var i = 0; i < 1000; i++)
            WriteDeviceFile($"{i}.jpg", "x");

        var count = 0;
        await foreach (var batch in MediaScanner.ScanAsync(Device))
            count += batch.Count;

        Assert.Equal(1000, count);
    }

    [Fact]
    public async Task Scan_of_a_missing_drive_reports_the_error() =>
        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var _ in MediaScanner.ScanAsync(Path.Combine(Device, "gone"))) { }
        });
}

public sealed class SandboxTests : TempFolderTest
{
    [Fact]
    public async Task Import_copies_file_and_keeps_source_and_date()
    {
        var source = WriteDeviceFile("photo.jpg", "data");
        var date = new DateTime(2024, 5, 6, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, date);

        var result = Assert.Single(await Sandbox.ImportAsync([source]));

        Assert.Equal(ImportStatus.Imported, result.Status);
        Assert.Equal(Path.Combine(Sandbox.Root, "2024-05", "photo.jpg"), result.Path);
        Assert.Equal("data", File.ReadAllText(result.Path!));
        Assert.Equal(date, File.GetLastWriteTimeUtc(result.Path!));
        Assert.True(File.Exists(source));
        Assert.Single(SandboxFiles());
    }

    [Fact]
    public async Task Importing_same_content_again_creates_no_copy()
    {
        var source = WriteDeviceFile("photo.jpg", "data");
        var renamed = WriteDeviceFile("other name.jpg", "data");
        var first = Assert.Single(await Sandbox.ImportAsync([source]));

        var second = await Sandbox.ImportAsync([source, renamed]);

        Assert.All(second, r => Assert.Equal((ImportStatus.Duplicate, first.Path), (r.Status, r.Path)));
        Assert.Single(SandboxFiles());
    }

    [Fact]
    public async Task Duplicates_inside_one_import_are_copied_once()
    {
        var results = await Sandbox.ImportAsync([WriteDeviceFile("a.jpg", "same"), WriteDeviceFile("b.jpg", "same")]);

        Assert.Equal([ImportStatus.Imported, ImportStatus.Duplicate], results.Select(r => r.Status));
        Assert.Single(SandboxFiles());
    }

    [Fact]
    public async Task Same_name_with_different_content_does_not_overwrite()
    {
        var first = WriteDeviceFile(@"A\IMG_1.jpg", "aaaa");
        var second = WriteDeviceFile(@"B\IMG_1.jpg", "bbbb");

        var results = await Sandbox.ImportAsync([first, second]);

        Assert.Equal(["aaaa", "bbbb"], results.Select(r => File.ReadAllText(r.Path!)));
        Assert.Equal("IMG_1 (2).jpg", Path.GetFileName(results[1].Path));
    }

    [Fact]
    public async Task One_missing_file_does_not_stop_the_rest()
    {
        var results = await Sandbox.ImportAsync([Path.Combine(Device, "gone.jpg"), WriteDeviceFile("ok.jpg", "1")]);

        Assert.Equal([ImportStatus.Failed, ImportStatus.Imported], results.Select(r => r.Status));
        Assert.Single(SandboxFiles());
    }

    [Fact]
    public async Task Cancelled_import_leaves_no_partial_files()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Sandbox.ImportAsync([WriteDeviceFile("a.jpg", "1")], null, cts.Token));
        Assert.Empty(SandboxFiles());
    }

    [Fact]
    public void Only_old_temp_files_are_removed_on_start()
    {
        string old = Sandbox.NewTempPath(), inUse = Sandbox.NewTempPath();
        File.WriteAllText(old, "partial");
        File.WriteAllText(inUse, "partial");
        File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-2));

        _ = new Sandbox(Sandbox.Root);

        Assert.Equal([inUse], SandboxFiles());
    }
}

public sealed class DriveMonitorTests
{
    private static readonly ExternalDrive Card = new(@"E:\", "", DriveKind.SdCard, 100);

    [Fact]
    public async Task Changed_fires_only_when_the_list_changes()
    {
        IReadOnlyList<ExternalDrive> drives = [];
        using var monitor = new DriveMonitor(() => [.. drives]);
        var seen = new List<int>();
        monitor.Changed += d => seen.Add(d.Count);

        await monitor.RefreshAsync();
        drives = [Card];
        await monitor.RefreshAsync();
        await monitor.RefreshAsync();
        drives = [];
        await monitor.RefreshAsync();

        Assert.Equal([1, 0], seen);
    }

    [Fact]
    public async Task Inserted_card_is_noticed_within_two_and_a_half_seconds_without_events()
    {
        IReadOnlyList<ExternalDrive> drives = [];
        using var monitor = new DriveMonitor(() => drives);
        var noticed = new TaskCompletionSource();
        monitor.Changed += _ => noticed.TrySetResult();
        monitor.Start();
        await monitor.RefreshAsync();

        drives = [Card];

        await noticed.Task.WaitAsync(TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public void Unnamed_card_gets_a_readable_name() => Assert.Equal("SD-карта (E:)", Card.DisplayName);

    [Fact]
    public void Real_probe_does_not_list_the_system_drive()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        Assert.DoesNotContain(ExternalDrives.GetAll(), d => d.Root == system);
    }
}

public sealed class PhotoCompressionTests : TempFolderTest
{
    private MediaCompressor Compressor => new(Sandbox, new Ffmpeg(null));

    [Fact]
    public async Task Photo_is_resized_and_original_is_untouched()
    {
        var source = await WriteImageAsync("photo.jpg", 1200, 800);
        var before = SHA256.HashData(File.ReadAllBytes(source));

        var result = await CompressAsync(source, new CompressionOptions(70, 600));

        Assert.Equal(CompressionStatus.Compressed, result.Status);
        Assert.Equal("photo (сжато).jpg", Path.GetFileName(result.Path));
        Assert.True(result.ResultSize < new FileInfo(source).Length);
        Assert.Equal((600u, 400u), await SizeOfAsync(result.Path!));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(source)));
    }

    [Fact]
    public async Task Exif_rotation_is_applied_to_pixels()
    {
        // Левая половина красная. После поворота на 90° по часовой стрелке красным должен стать верх.
        var source = await WriteImageAsync("rotated.jpg", 1200, 800, orientation: 6, splitColors: true);

        var result = await CompressAsync(source, new CompressionOptions(90, 600));

        Assert.Equal((400u, 600u), await SizeOfAsync(result.Path!));
        var pixels = await PixelsOfAsync(result.Path!);
        int top = (50 * 400 + 200) * 4, bottom = (550 * 400 + 200) * 4;
        Assert.True(pixels[top + 2] > 150 && pixels[top] < 100, "верх должен быть красным");
        Assert.True(pixels[bottom] > 150 && pixels[bottom + 2] < 100, "низ должен быть синим");
    }

    [Fact]
    public async Task Date_taken_is_kept()
    {
        var taken = new DateTimeOffset(2023, 7, 8, 9, 10, 11, TimeSpan.Zero);
        var source = await WriteImageAsync("dated.jpg", 1200, 800, taken: taken);

        var result = await CompressAsync(source, new CompressionOptions(70, 600));

        Assert.Equal(taken, await DateTakenOfAsync(result.Path!));
    }

    [Fact]
    public async Task Photo_without_date_gets_no_invented_date()
    {
        var source = await WriteImageAsync("undated.jpg", 1200, 800);

        var result = await CompressAsync(source, new CompressionOptions(70, 600));

        Assert.True((await DateTakenOfAsync(result.Path!)).Year < 1800);
    }

    [Fact]
    public async Task Transparent_png_stays_png()
    {
        var source = await WriteImageAsync("logo.png", 800, 800, alpha: 120);

        var result = await CompressAsync(source, new CompressionOptions(80, 200));

        Assert.Equal(".png", Path.GetExtension(result.Path));
        Assert.Equal(120, (await PixelsOfAsync(result.Path!))[3]);
    }

    [Fact]
    public async Task Result_that_is_not_smaller_is_not_saved()
    {
        var source = await WriteImageAsync("small.jpg", 300, 200, quality: 0.1f);

        var result = await CompressAsync(source, new CompressionOptions(100, null));

        Assert.Equal(CompressionStatus.NotSmaller, result.Status);
        Assert.Empty(SandboxFiles());
    }

    [Fact]
    public async Task Broken_image_fails_with_a_message_and_leaves_nothing()
    {
        var result = await CompressAsync(WriteDeviceFile("broken.jpg", "not an image"), new CompressionOptions());

        Assert.Equal(CompressionStatus.Failed, result.Status);
        Assert.Contains("не может прочитать", result.Error);
        Assert.Empty(SandboxFiles());
    }

    private async Task<CompressionResult> CompressAsync(string source, CompressionOptions options) =>
        Assert.Single(await Compressor.CompressAsync([MediaItem.FromPath(source)!], options));

    private async Task<string> WriteImageAsync(
        string name, int width, int height, byte alpha = 255, float quality = 0.95f, ushort orientation = 1, bool splitColors = false,
        DateTimeOffset? taken = null)
    {
        var pixels = new byte[width * height * 4];
        new Random(1).NextBytes(pixels);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (splitColors)
            {
                var left = i / 4 % width < width / 2;
                (pixels[i], pixels[i + 1], pixels[i + 2]) = left ? ((byte)0, (byte)0, (byte)255) : ((byte)255, (byte)0, (byte)0);
            }
            pixels[i + 3] = alpha;
        }

        var path = Path.Combine(Device, name);
        var jpeg = name.EndsWith(".jpg", StringComparison.Ordinal);
        using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var stream = file.AsRandomAccessStream();
        var encoder = jpeg
            ? await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream,
                new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, PropertyType.Single) })
            : await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, jpeg ? BitmapAlphaMode.Ignore : BitmapAlphaMode.Straight,
            (uint)width, (uint)height, 96, 96, pixels);
        if (orientation != 1)
            await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
            {
                ["System.Photo.Orientation"] = new BitmapTypedValue(orientation, PropertyType.UInt16),
            });
        if (taken is { } date)
            await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
            {
                ["System.Photo.DateTaken"] = new BitmapTypedValue(date, PropertyType.DateTime),
            });
        await encoder.FlushAsync();
        return path;
    }

    private static async Task<DateTimeOffset> DateTakenOfAsync(string path)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        return (await file.Properties.GetImagePropertiesAsync()).DateTaken;
    }

    private static async Task<(uint, uint)> SizeOfAsync(string path)
    {
        using var file = File.OpenRead(path);
        var decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
        return (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
    }

    private static async Task<byte[]> PixelsOfAsync(string path)
    {
        using var file = File.OpenRead(path);
        var decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
        return (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
    }
}

public sealed class VideoCompressionTests : TempFolderTest
{
    private static readonly Ffmpeg Tool = Ffmpeg.Locate();

    [Fact]
    public async Task Portrait_video_with_sound_is_compressed()
    {
        var source = Generate("clip.mp4", "-f lavfi -i testsrc2=s=1080x1920:r=30:d=2 -f lavfi -i sine=d=2 -c:v mpeg4 -q:v 2 -c:a aac");
        var progress = new List<double>();

        var result = await CompressAsync(source, CompressionLevel.Balanced, new SyncProgress(p => progress.Add(p.Fraction)));

        Assert.Equal(CompressionStatus.Compressed, result.Status);
        Assert.Equal(".mp4", Path.GetExtension(result.Path));
        Assert.True(result.ResultSize < new FileInfo(source).Length);
        var info = Inspect(result.Path!);
        Assert.Contains("720x1280", info);
        Assert.Contains("Audio: aac", info);
        Assert.Contains(progress, p => p > 0);
    }

    [Fact]
    public async Task Video_without_sound_is_compressed()
    {
        var source = Generate("silent.mp4", "-f lavfi -i testsrc2=s=641x361:r=30:d=1 -c:v mpeg4 -q:v 1");

        var result = await CompressAsync(source, CompressionLevel.Smallest);

        Assert.Equal((CompressionStatus.Compressed, null), (result.Status, result.Error));
    }

    [Fact]
    public async Task Wav_is_compressed_to_m4a()
    {
        var source = Generate("voice.wav", "-f lavfi -i sine=d=3");

        var result = await CompressAsync(source, CompressionLevel.Balanced);

        Assert.Equal(CompressionStatus.Compressed, result.Status);
        Assert.Equal(".m4a", Path.GetExtension(result.Path));
    }

    [Fact]
    public async Task Cancelling_stops_ffmpeg_and_leaves_nothing()
    {
        var source = Generate("long.mp4", "-f lavfi -i testsrc2=s=1920x1080:r=60:d=20 -c:v mpeg4 -q:v 5 -preset ultrafast");
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Fraction > 0) cts.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CompressAsync(source, CompressionLevel.Quality, progress, cts.Token));
        Assert.Empty(SandboxFiles());
    }

    [Fact]
    public async Task Missing_ffmpeg_is_explained()
    {
        var item = MediaItem.FromPath(WriteDeviceFile("a.mp4", "x"))!;

        var result = Assert.Single(await new MediaCompressor(Sandbox, new Ffmpeg(null)).CompressAsync([item], new CompressionOptions()));

        Assert.Equal(CompressionStatus.Failed, result.Status);
        Assert.Contains("FFmpeg", result.Error);
    }

    private async Task<CompressionResult> CompressAsync(
        string source, CompressionLevel level, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        Assert.Single(await new MediaCompressor(Sandbox, Tool).CompressAsync(
            [MediaItem.FromPath(source)!], new CompressionOptions(AvLevel: level), progress, ct));

    private string Generate(string name, string arguments)
    {
        Assert.SkipUnless(Tool.IsAvailable, "ffmpeg не установлен");
        var path = Path.Combine(Device, name);
        RunFfmpeg($"-y {arguments} \"{path}\"");
        Assert.True(File.Exists(path));
        return path;
    }

    private static string Inspect(string path) => RunFfmpeg($"-i \"{path}\"");

    private static string RunFfmpeg(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("ffmpeg", $"-hide_banner -nostdin {arguments}")
        {
            RedirectStandardError = true,
            CreateNoWindow = true,
        })!;
        var output = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private sealed class SyncProgress(Action<OperationProgress> action) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => action(value);
    }
}
