using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Windows.Storage;
using Xunit;

namespace PhotoMarket.Core.Tests;

public sealed class CropTests
{
    [Fact]
    public void Move_stays_inside_the_photo()
    {
        var crop = new CropRect(0.2, 0.2, 0.5, 0.5);

        Assert.Equal(new CropRect(0.5, 0, 0.5, 0.5), crop.Move(5, -5));
    }

    [Theory]
    [InlineData(CropCorner.TopLeft, 0.1, 0.1)]
    [InlineData(CropCorner.TopRight, 0.9, 0.1)]
    [InlineData(CropCorner.BottomLeft, 0.1, 0.9)]
    [InlineData(CropCorner.BottomRight, 0.9, 0.9)]
    public void Free_resize_follows_the_pointer(CropCorner corner, double x, double y)
    {
        var start = new CropRect(0.3, 0.3, 0.4, 0.4);

        var crop = start.Resize(corner, x, y, null);

        Assert.Equal(0.6, crop.Width, 6);
        Assert.Equal(0.6, crop.Height, 6);
        Assert.Equal(Math.Min(x, 0.3), crop.X, 6);
        Assert.Equal(Math.Min(y, 0.3), crop.Y, 6);
    }

    [Fact]
    public void Resize_keeps_the_proportion_and_stays_inside()
    {
        foreach (var corner in Enum.GetValues<CropCorner>())
        {
            foreach (var (x, y) in new[] { (-3.0, -3.0), (4.0, 4.0), (0.5, 0.5), (0.0, 1.0), (1.0, 0.0) })
            {
                var crop = new CropRect(0.3, 0.2, 0.4, 0.2).Resize(corner, x, y, 2);

                Assert.Equal(2, crop.Width / crop.Height, 6);
                Assert.True(crop is { X: >= -1e-9, Y: >= -1e-9, Right: <= 1 + 1e-9, Bottom: <= 1 + 1e-9, Width: > 0 }, $"{corner} {x} {y}: {crop}");
            }
        }
    }

    [Theory]
    [InlineData(2, 1, 0.5)]
    [InlineData(0.5, 0.5, 1)]
    public void Largest_crop_is_centered(double aspect, double width, double height) =>
        Assert.Equal(new CropRect((1 - width) / 2, (1 - height) / 2, width, height), CropRect.Largest(aspect));
}

public sealed class PhotoEditorTests : TempFolderTest
{
    // Each pixel of the 3×2 image gets its number in the blue channel:  0 1 2 / 3 4 5
    private static readonly PixelImage Numbered = new(3, 2, [.. Enumerable.Range(0, 6).SelectMany(i => new byte[] { (byte)i, 0, 0, 255 })]);

    public static TheoryData<string, int[], int> Turns => new()
    {
        { "", [0, 1, 2, 3, 4, 5], 3 },
        { "R", [3, 0, 4, 1, 5, 2], 2 },
        { "RR", [5, 4, 3, 2, 1, 0], 3 },
        { "L", [2, 5, 1, 4, 0, 3], 2 },
        { "M", [2, 1, 0, 5, 4, 3], 3 },
        { "MR", [5, 2, 4, 1, 3, 0], 2 },
        { "RM", [0, 3, 1, 4, 2, 5], 2 },
        { "ML", [0, 3, 1, 4, 2, 5], 2 },
        { "MRM", [2, 5, 1, 4, 0, 3], 2 },
        { "RRRR", [0, 1, 2, 3, 4, 5], 3 },
    };

    [Theory]
    [MemberData(nameof(Turns))]
    public void Rotation_and_mirror_combine_in_order(string steps, int[] expected, int width)
    {
        var edit = Apply(steps);

        var result = PhotoEditor.Transform(Numbered, edit, CropRect.Full);

        Assert.Equal(width, result.Width);
        Assert.Equal(expected, result.Pixels.Where((_, i) => i % 4 == 0).Select(b => (int)b));
    }

    [Theory]
    [InlineData("R")]
    [InlineData("L")]
    [InlineData("M")]
    [InlineData("MR")]
    [InlineData("RML")]
    public void Crop_follows_the_same_part_of_the_photo(string steps)
    {
        var start = new PhotoEdit { Crop = new CropRect(2.0 / 3, 0, 1.0 / 3, 0.5) }; // pixel number 2

        var edit = Apply(steps, start);
        var result = PhotoEditor.Transform(Numbered, edit, edit.Crop);

        Assert.Equal((1, 1, 2), (result.Width, result.Height, result.Pixels[0]));
    }

    [Fact]
    public void Default_edit_changes_nothing()
    {
        var image = Noise(64, 48);

        Assert.Equal(image.Pixels, Adjusted(image, new PhotoEdit()));
    }

    [Fact]
    public void Sliders_move_colors_in_the_expected_direction()
    {
        PixelImage gray = Solid(100, 100, 100), color = Solid(60, 100, 180), dark = Solid(60, 60, 60);

        Assert.True(Adjusted(gray, new PhotoEdit { Brightness = 50 })[0] > 100);
        Assert.True(Adjusted(gray, new PhotoEdit { Brightness = -50 })[0] < 100);
        Assert.True(Adjusted(dark, new PhotoEdit { Contrast = 50 })[0] < 60);
        Assert.True(Adjusted(dark, new PhotoEdit { Contrast = -50 })[0] > 60);
        var warm = Adjusted(gray, new PhotoEdit { Warmth = 50 });
        Assert.True(warm[2] > 100 && warm[0] < 100);
        var mono = Adjusted(color, new PhotoEdit { Saturation = -100 });
        Assert.True(mono[0] == mono[1] && mono[1] == mono[2]);
        var vivid = Adjusted(color, new PhotoEdit { Saturation = 50 });
        Assert.True(vivid[2] > 180 && vivid[0] < 60);
    }

    [Fact]
    public void Brightness_keeps_black_and_white()
    {
        foreach (var value in new byte[] { 0, 255 })
            Assert.Equal(value, Adjusted(Solid(value, value, value), new PhotoEdit { Brightness = 100 })[0]);
    }

    [Fact]
    public void Overlay_blends_and_is_cut_at_the_edges()
    {
        var target = Solid(0, 0, 0, 4, 4);
        var half = new PixelImage(3, 3, [.. Enumerable.Repeat(new byte[] { 128, 128, 128, 128 }, 9).SelectMany(p => p)]);

        PhotoEditor.Overlay(target, half, -1, -1);
        PhotoEditor.Overlay(target, half, 3, 3);

        int At(int x, int y) => target.Pixels[(y * 4 + x) * 4];
        Assert.Equal([128, 128, 0, 128], new[] { At(0, 0), At(1, 1), At(2, 2), At(3, 3) });
        Assert.Equal(255, target.Pixels[3]);
    }

    [Fact]
    public async Task Save_writes_an_edited_copy_in_full_size()
    {
        var source = Path.Combine(Device, "photo.jpg");
        await PhotoCodec.EncodeAsync(Solid(40, 40, 40, 1200, 800), await EmptyPhotoAsync(), source, 95);
        var before = File.ReadAllBytes(source);
        var edit = new PhotoEdit
        {
            Crop = new CropRect(0.5, 0, 0.5, 1),
            Caption = new PhotoCaption("x", 0.75, 0.5, 0.1, 0xFFFFFFFF),
        };
        var fontSize = 0.0;

        var path = await PhotoEditor.SaveAsync(Sandbox, MediaItem.FromPath(source)!, edit, (_, size) =>
        {
            fontSize = size;
            return Task.FromResult(Solid(255, 255, 255, 100, 60));
        });

        var result = await PhotoCodec.DecodeAsync(path, null);
        Assert.Equal((600, 800), (result.Width, result.Height));
        Assert.Equal(80, fontSize);
        Assert.Equal("photo (правка).jpg", Path.GetFileName(path));
        int At(int x, int y) => result.Pixels[(y * 600 + x) * 4];
        Assert.InRange(At(300, 400), 245, 255); // The label is in the center of the crop.
        Assert.InRange(At(300, 200), 35, 45);
        Assert.Equal(before, File.ReadAllBytes(source));
    }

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

    private async Task<string> EmptyPhotoAsync()
    {
        var path = Path.Combine(Device, "blank.png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
        return path;
    }

    private static PhotoEdit Apply(string steps, PhotoEdit? start = null) =>
        steps.Aggregate(start ?? new PhotoEdit(), (e, s) => s switch { 'R' => e.RotateRight(), 'L' => e.RotateLeft(), _ => e.Mirror() });

    private static byte[] Adjusted(PixelImage image, PhotoEdit edit)
    {
        var result = new byte[image.Pixels.Length];
        PhotoEditor.Adjust(image, result, edit);
        return result;
    }

    private static PixelImage Solid(byte blue, byte green, byte red, int width = 1, int height = 1) =>
        new(width, height, [.. Enumerable.Repeat(new[] { blue, green, red, (byte)255 }, width * height).SelectMany(p => p)]);

    private static PixelImage Noise(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        new Random(1).NextBytes(pixels);
        return new PixelImage(width, height, pixels);
    }
}

/// <summary>An ordinary folder stands in for the phone: the code works with the same StorageFolder that a device gives.</summary>
public sealed class PhoneTests : TempFolderTest
{
    [Fact]
    public async Task Scan_starts_with_camera_and_skips_system_folders()
    {
        WriteDeviceFile(@"Internal\Android\data\cache.jpg", "1");
        WriteDeviceFile(@"Internal\Android\media\whatsapp.jpg", "2");
        WriteDeviceFile(@"Internal\.thumbnails\t.jpg", "3");
        WriteDeviceFile(@"Internal\Alarms\a.mp3", "4");
        WriteDeviceFile(@"Internal\DCIM\Camera\photo.jpg", "55555");
        WriteDeviceFile(@"Internal\notes.txt", "6");

        var items = await ScanAsync();

        Assert.Equal(["a.mp3", "photo.jpg", "whatsapp.jpg"], items.Select(i => i.Name).Order());
        Assert.True(items.FindIndex(i => i.Name == "photo.jpg") < items.FindIndex(i => i.Name == "whatsapp.jpg"));
        var photo = items.Single(i => i.Name == "photo.jpg");
        Assert.Equal(5, photo.Size);
        Assert.NotNull(photo.PhoneFile);
    }

    [Fact]
    public async Task Phone_files_are_imported_once_with_their_date()
    {
        var source = WriteDeviceFile(@"DCIM\photo.jpg", "data");
        var date = new DateTime(2024, 5, 6, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, date);
        var items = await ScanAsync();

        var first = Assert.Single(await Sandbox.ImportAsync(items));
        var second = Assert.Single(await Sandbox.ImportAsync(items));

        Assert.Equal((ImportStatus.Imported, null), (first.Status, first.Error));
        Assert.Equal(ImportStatus.Duplicate, second.Status);
        Assert.Equal("data", File.ReadAllText(first.Path!));
        Assert.Equal(date, File.GetLastWriteTimeUtc(first.Path!));
        Assert.Single(SandboxFiles());
    }

    [Fact]
    public async Task File_that_disappeared_from_the_phone_is_reported()
    {
        var source = WriteDeviceFile("photo.jpg", "data");
        var items = await ScanAsync();
        File.Delete(source);

        var result = Assert.Single(await Sandbox.ImportAsync(items));

        Assert.Equal(ImportStatus.Failed, result.Status);
        Assert.Empty(SandboxFiles());
    }

    [Fact]
    public void Monitor_starts_and_stops_without_devices()
    {
        using var monitor = new PhoneMonitor();
        monitor.Start();
        monitor.Refresh();
    }

    private async Task<List<MediaItem>> ScanAsync()
    {
        var items = new List<MediaItem>();
        await foreach (var batch in PhoneScanner.ScanAsync(await StorageFolder.GetFolderFromPathAsync(Device)))
            items.AddRange(batch);
        return items;
    }
}

public sealed class PhoneTransferTests : TempFolderTest
{
    private static readonly HttpClient Http = new();

    [Fact]
    public async Task Uploaded_file_lands_in_the_sandbox_once()
    {
        await using var server = Start();
        var received = new List<ImportResult>();
        server.Received += received.Add;
        var body = new byte[3_000_000];
        new Random(1).NextBytes(body);
        var modified = new DateTimeOffset(2024, 5, 6, 12, 0, 0, TimeSpan.Zero);
        var target = new Uri(server.Url, $"upload?name={Uri.EscapeDataString("Отпуск & море.jpg")}&modified={modified.ToUnixTimeMilliseconds()}");

        var first = await Http.PutAsync(target, new ByteArrayContent(body));
        var second = await Http.PutAsync(target, new ByteArrayContent(body));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("Уже есть на компьютере", await second.Content.ReadAsStringAsync());
        Assert.Equal([ImportStatus.Imported, ImportStatus.Duplicate], received.Select(r => r.Status));
        var file = Assert.Single(SandboxFiles());
        Assert.Equal("Отпуск & море.jpg", Path.GetFileName(file));
        Assert.Equal(body, File.ReadAllBytes(file));
        Assert.Equal(modified.UtcDateTime, File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public async Task Selected_files_can_be_downloaded()
    {
        var item = MediaItem.FromPath(WriteDeviceFile("Фото <1>.jpg".Replace("<", "(").Replace(">", ")"), "picture"))!;
        await using var server = Start(item);

        var page = await Http.GetStringAsync(server.Url);
        var response = await Http.GetAsync(new Uri(server.Url, "file/0"));

        Assert.Contains("Фото (1).jpg", WebUtility.HtmlDecode(page));
        Assert.Equal("picture", await response.Content.ReadAsStringAsync());
        Assert.Equal("Фото (1).jpg", response.Content.Headers.ContentDisposition!.FileNameStar);
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync(new Uri(server.Url, "file/1"))).StatusCode);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/00000000000000000000000000000000/")]
    [InlineData("/upload?name=a.jpg")]
    public async Task Nothing_is_served_without_the_key(string path)
    {
        await using var server = Start();

        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync(new Uri(server.Url, path))).StatusCode);
    }

    [Fact]
    public async Task Files_that_are_not_media_are_rejected()
    {
        await using var server = Start();

        var response = await Http.PutAsync(new Uri(server.Url, "upload?name=virus.exe"), new ByteArrayContent([1, 2, 3]));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(SandboxFiles());
    }

    [Theory]
    [InlineData(@"..\..\evil.jpg", "evil.jpg")]
    [InlineData("../../evil.jpg", "evil.jpg")]
    [InlineData(@"C:\Windows\a.jpg", "a.jpg")]
    [InlineData("a:b?.jpg", "a_b_.jpg")]
    [InlineData("CON.jpg", "_CON.jpg")]
    [InlineData("com1.jpg", "_com1.jpg")]
    public async Task Name_from_the_network_cannot_leave_the_sandbox(string name, string expected)
    {
        await using var server = Start();

        var response = await Http.PutAsync(
            new Uri(server.Url, $"upload?name={Uri.EscapeDataString(name)}"), new ByteArrayContent([1, 2, 3]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, Path.GetFileName(Assert.Single(SandboxFiles())));
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var clock = Stopwatch.StartNew(); !condition(); await Task.Delay(20))
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "Не дождались");
    }

    [Fact]
    public async Task Interrupted_upload_leaves_nothing()
    {
        await using var server = Start();
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, server.Url.Port);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"PUT {server.Url.AbsolutePath}upload?name=a.jpg HTTP/1.1\r\nContent-Length: 1000\r\n\r\npart"));
            await WaitAsync(() => SandboxFiles().Any()); // The upload has started.
        }

        await WaitAsync(() => !SandboxFiles().Any());
        Assert.Equal(HttpStatusCode.OK, (await Http.GetAsync(server.Url)).StatusCode);
    }

    [Fact]
    public async Task Client_that_waits_for_continue_is_served()
    {
        await using var server = Start();
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(server.Url, "upload?name=a.jpg")) { Content = new ByteArrayContent([1]) };
        request.Headers.ExpectContinue = true;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));

        Assert.Equal(HttpStatusCode.OK, (await Http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Server_stops_when_the_window_closes()
    {
        var server = Start();
        await server.DisposeAsync();

        await Assert.ThrowsAsync<HttpRequestException>(() => Http.GetAsync(server.Url));
    }

    [Fact]
    public async Task Qr_code_contains_the_address()
    {
        Assert.SkipUnless(Ffmpeg.Locate().IsAvailable, "ffmpeg не установлен");
        const string url = "http://192.168.100.100:65535/0123456789abcdef0123456789abcdef/";
        var image = QrImage.Create(url, 8);
        var path = Path.Combine(Device, "qr.jpg");
        await PhotoCodec.EncodeAsync(image, WriteDeviceFile("blank.txt", ""), path, 95);

        using var process = Process.Start(new ProcessStartInfo("ffmpeg", $"-hide_banner -i \"{path}\" -vf quirc,metadata=print -f null -")
        {
            RedirectStandardError = true,
            CreateNoWindow = true,
        })!;
        var output = await process.StandardError.ReadToEndAsync();

        Assert.Contains(url, output);
    }

    private PhoneTransferServer Start(params MediaItem[] shared) => new(Sandbox, IPAddress.Loopback, shared);
}
