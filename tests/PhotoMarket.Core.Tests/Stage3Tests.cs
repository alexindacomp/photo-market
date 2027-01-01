using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhotoMarket.Mcp;
using Xunit;

namespace PhotoMarket.Core.Tests;

public sealed class AiPixelsTests
{
    [Theory]
    [InlineData(700, 30)]
    [InlineData(448, 448)]
    [InlineData(5, 900)]
    public void Tiles_join_without_seams(int width, int height)
    {
        var source = Noise(width, height);

        var same = AiPixels.Enhance(source, 1, 1, FakeModel, _ => { }, default);
        var twice = AiPixels.Enhance(source, 2, 1, FakeModel, _ => { }, default);

        Assert.Equal(source.Pixels, same.Pixels);
        Assert.Equal((width * 2, height * 2), (twice.Width, twice.Height));
        for (var y = 0; y < twice.Height; y++)
        {
            for (var x = 0; x < twice.Width; x++)
                Assert.Equal(source.Pixels[(y / 2 * width + x / 2) * 4 + 1], twice.Pixels[(y * twice.Width + x) * 4 + 1]);
        }
    }

    [Fact]
    public void Strength_mixes_the_result_with_the_source()
    {
        var gray = new PixelImage(2, 2, [.. Enumerable.Repeat(new byte[] { 100, 100, 100, 255 }, 4).SelectMany(p => p)]);

        var result = AiPixels.Enhance(gray, 1, 0.5, _ => new float[3 * 2048 * 2048], _ => { }, default);

        Assert.Equal([50, 50, 50, 255], result.Pixels[..4]);
    }

    [Fact]
    public void Transparency_survives_upscaling()
    {
        var source = new PixelImage(2, 1, [10, 10, 10, 0, 10, 10, 10, 255]);

        var result = AiPixels.Enhance(source, 4, 1, FakeModel, _ => { }, default);

        Assert.Equal((0, 255), (result.Pixels[3], result.Pixels[7 * 4 + 3]));
    }

    [Fact]
    public void Cut_out_hides_the_background_only()
    {
        var source = Noise(40, 20);
        var logits = Enumerable.Range(0, 64 * 64).Select(i => i % 64 < 32 ? 20f : -20f).ToArray(); // The subject is on the left.

        var result = PhotoBackground.Apply(source, AiPixels.ToMask(logits, 64), new BackgroundEdit(BackgroundMode.Remove));

        Assert.Equal(255, result.Pixels[(10 * 40 + 5) * 4 + 3]);
        Assert.Equal(0, result.Pixels[(10 * 40 + 35) * 4 + 3]);
        Assert.Equal(source.Pixels[(10 * 40 + 5) * 4], result.Pixels[(10 * 40 + 5) * 4]);
    }

    [Fact]
    public void Photo_without_an_object_is_reported() =>
        Assert.Throws<MediaProcessingException>(() => AiPixels.ToMask([.. Enumerable.Repeat(-20f, 16)], 4));

    [Theory]
    [InlineData(3000, 7)]
    [InlineData(7, 3000)]
    [InlineData(5, 5)]
    public void Resize_keeps_a_flat_color(int from, int to) =>
        Assert.All(AiPixels.Resize([.. Enumerable.Repeat(0.7f, from * 3)], from, 3, to, 2), v => Assert.Equal(0.7f, v, 4));

    /// <summary>Repeats each pixel 4×4 times, like a model that adds no detail of its own.</summary>
    private static float[] FakeModel(float[] input)
    {
        const int from = 512, to = 2048;
        var output = new float[3 * to * to];
        Parallel.For(0, 3 * to, row =>
        {
            int channel = row / to, y = row % to / 4;
            for (var x = 0; x < to; x++)
                output[row * to + x] = input[(channel * from + y) * from + x / 4];
        });
        return output;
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

public sealed class AiModelStoreTests : TempFolderTest
{
    private static readonly byte[] Content = [.. Enumerable.Range(0, 600_000).Select(i => (byte)i)];

    private static readonly AiModel Model = new(
        "test.onnx", new Uri("https://example.test/model"), Content.Length, Convert.ToHexStringLower(SHA256.HashData(Content)));

    [Fact]
    public async Task Downloaded_model_is_installed()
    {
        var store = Store(Content);
        Assert.False(store.IsInstalled(Model));

        await store.DownloadAsync(Model);

        Assert.True(store.IsInstalled(Model));
        Assert.Equal(Content, File.ReadAllBytes(store.PathOf(Model)));
    }

    [Theory]
    [InlineData(600_000)] // The size is right, the content is not.
    [InlineData(900_000)]
    [InlineData(100)]
    public async Task Wrong_file_is_rejected(int size)
    {
        var store = Store(new byte[size]);

        await Assert.ThrowsAsync<MediaProcessingException>(() => store.DownloadAsync(Model));

        Assert.Empty(Directory.GetFiles(Device));
    }

    [Fact]
    public async Task Server_error_is_reported()
    {
        var store = Store([], HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<MediaProcessingException>(() => store.DownloadAsync(Model));
    }

    [Fact]
    public async Task Tool_without_a_model_explains_what_to_do()
    {
        var ai = new PhotoAi(Sandbox, new AiModelStore(Device));

        var error = await Assert.ThrowsAsync<MediaProcessingException>(() => ai.ProcessAsync([], new AiRequest(AiTool.Upscale)));

        Assert.Contains("скачайте", error.Message);
    }

    private AiModelStore Store(byte[] body, HttpStatusCode status = HttpStatusCode.OK) => new(Device, new FakeServer(body, status));

    private sealed class FakeServer(byte[] body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
    }
}

/// <summary>Real models. Skipped if they are not on the computer.</summary>
public sealed class AiToolsTests : TempFolderTest
{
    private static readonly AiModelStore Models = new(AiModelStore.DefaultFolder);

    [Fact]
    public async Task Upscaling_doubles_the_photo()
    {
        Assert.SkipUnless(Models.IsInstalled(Models.Current(AiTool.Upscale)), "Модель не скачана");
        var photo = await TestPhotos.CreateAsync(Device, "photo.jpg", 600, 300);

        var result = Assert.Single(await new PhotoAi(Sandbox, Models).ProcessAsync([photo], new AiRequest(AiTool.Upscale)));

        Assert.Null(result.Error);
        Assert.Equal("photo (увеличено).jpg", Path.GetFileName(result.Path));
        Assert.Equal((1200, 600), await PhotoCodec.ReadSizeAsync(result.Path!));
    }

    [Fact]
    public void Processor_replaces_a_video_card_without_memory()
    {
        Assert.SkipUnless(Models.IsInstalled(Models.Current(AiTool.Upscale)), "Модель не скачана");
        var path = Models.PathOf(Models.Current(AiTool.Upscale));
        var random = new Random(1);
        var input = Enumerable.Range(0, 3 * 64 * 64).Select(_ => random.NextSingle()).ToArray();
        using var usual = new AiSession(path, new AiNeeds(0, 0, 0));
        using var processor = new AiSession(path, new AiNeeds(GpuCommit: long.MaxValue, 0, 0));

        var expected = usual.Run(input, [1, 3, 64, 64], default);
        var actual = processor.Run(input, [1, 3, 64, 64], default);

        Assert.Equal(3 * 256 * 256, actual.Length);
        Assert.True(expected.Zip(actual, (a, b) => Math.Abs(a - b)).Max() < 0.02);
    }

    [Fact]
    public void Lack_of_memory_is_explained()
    {
        var error = Assert.Throws<MediaProcessingException>(() => new AiSession("", new AiNeeds(long.MaxValue, long.MaxValue, 0)));

        Assert.Contains("памяти", error.Message);
    }

    [Fact]
    public async Task Huge_result_is_refused()
    {
        Assert.SkipUnless(Models.IsInstalled(Models.Current(AiTool.Upscale)), "Модель не скачана");
        var photo = await TestPhotos.CreateAsync(Device, "photo.jpg", 3000, 2200);

        var result = Assert.Single(await new PhotoAi(Sandbox, Models).ProcessAsync([photo], new AiRequest(AiTool.Upscale, Scale: 4)));

        Assert.Contains("мегапикселей", result.Error);
        Assert.Empty(SandboxFiles());
    }
}

public sealed class McpServerTests : TempFolderTest
{
    [Fact]
    public async Task Tools_are_described_for_the_model()
    {
        await using var session = await StartAsync();

        var tools = await session.Client.ListToolsAsync();

        Assert.Equal(
            ["compress_files", "edit_photo", "import_files", "list_devices", "list_files", "reduce_noise", "remove_background", "upscale_photos", "view_photo"],
            tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.False(string.IsNullOrEmpty(t.Description)));
        Assert.All(tools, t => Assert.False(t.ProtocolTool.Annotations!.DestructiveHint));
        var schema = tools.Single(t => t.Name == "edit_photo").JsonSchema.GetProperty("properties");
        Assert.Equal("number", schema.GetProperty("cropLeft").GetProperty("type").GetString());
        Assert.False(schema.TryGetProperty("ct", out _));
    }

    [Fact]
    public async Task Photo_is_found_viewed_and_edited()
    {
        var photo = await TestPhotos.CreateAsync(Path.Combine(Sandbox.Root, "2026-01"), "кот.jpg", 1600, 800);
        await using var session = await StartAsync();

        var list = await session.CallAsync("list_files", ("kind", "Photo"), ("search", "КОТ"));
        var view = await session.CallAsync("view_photo", ("path", photo.Path));
        var edit = await session.CallAsync("edit_photo", ("path", @"2026-01\кот.jpg"), ("rotate", 90), ("cropHeight", 50));

        Assert.Contains(photo.Path, Text(list));
        Assert.Contains("1600×800", Text(view));
        var image = Assert.Single(view.Content.OfType<ImageContentBlock>());
        Assert.Equal("image/jpeg", image.MimeType);
        Assert.Equal([0xFF, 0xD8], image.DecodedData.ToArray()[..2]);
        var saved = Path.Combine(Sandbox.Root, "Изменённое", "кот (правка).jpg");
        Assert.Contains(saved, Text(edit));
        Assert.Equal((800, 800), await PhotoCodec.ReadSizeAsync(saved));
    }

    [Fact]
    public async Task Files_are_imported_from_a_drive_and_compressed()
    {
        var photo = await TestPhotos.CreateAsync(Device, "photo.jpg", 3000, 2000, quality: 100);
        await using var session = await StartAsync(Device);

        var import = await session.CallAsync("import_files", ("paths", new[] { photo.Path }));
        var compress = await session.CallAsync("compress_files", ("paths", new[] { photo.Path }), ("level", "Smallest"));

        Assert.StartsWith("Добавлен", Text(import));
        Assert.StartsWith("Сжат", Text(compress));
        Assert.Equal(2, SandboxFiles().Length);
    }

    [Theory]
    [InlineData("list_files", "folder")]
    [InlineData("view_photo", "path")]
    [InlineData("edit_photo", "path")]
    [InlineData("import_files", "paths")]
    [InlineData("compress_files", "paths")]
    [InlineData("remove_background", "paths")]
    public async Task Nothing_outside_the_sandbox_is_available(string tool, string parameter)
    {
        var secret = await TestPhotos.CreateAsync(Device, "secret.jpg", 10, 10);
        await using var session = await StartAsync(Device + "2"); // A similar folder name must not open the neighboring folder.
        var relative = Path.GetRelativePath(Sandbox.Root, secret.Path);

        foreach (var path in new[] { secret.Path, relative, @"\\server\share\a.jpg", @"C:\Windows\Web\Screen\img100.jpg", $"{Sandbox.Root}2\\a.jpg" })
        {
            var result = await session.CallAsync(tool, (parameter, parameter == "paths" ? new[] { path } : path));

            Assert.True(result.IsError, $"{tool} {path}");
            Assert.Contains("Доступны только сендбокс", Text(result));
        }
        Assert.Empty(SandboxFiles());
    }

    [Theory]
    [InlineData("rotate", 45, "rotate может быть")]
    [InlineData("cropLeft", 60, "Кадр выходит за края")]
    [InlineData("brightness", 500, "от -100 до 100")]
    public async Task Wrong_edit_values_are_explained(string parameter, int value, string explanation)
    {
        var photo = await TestPhotos.CreateAsync(Sandbox.Root, "photo.jpg", 20, 20);
        await using var session = await StartAsync();

        var result = await session.CallAsync("edit_photo", ("path", photo.Path), (parameter, value));

        Assert.True(result.IsError);
        Assert.Contains(explanation, Text(result));
        Assert.Single(SandboxFiles());
    }

    [Fact]
    public async Task Missing_model_is_explained()
    {
        var photo = await TestPhotos.CreateAsync(Sandbox.Root, "photo.jpg", 20, 20);
        await using var session = await StartAsync();

        var result = await session.CallAsync("upscale_photos", ("paths", new[] { photo.Path }), ("scale", 4));

        Assert.True(result.IsError);
        Assert.Contains("скачайте", Text(result));
    }

    private static string Text(CallToolResult result) => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private async Task<Session> StartAsync(params string[] drives)
    {
        var tools = new PhotoTools(Sandbox, Ffmpeg.Locate(), new PhotoAi(Sandbox, new AiModelStore(Path.Combine(Device, "models"))),
            () => [.. drives.Select(d => new ExternalDrive(d, "Карта", DriveKind.SdCard, 1))]);
        Pipe toServer = new(), toClient = new();
        var server = McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), PhotoServer.CreateOptions(tools));
        var running = server.RunAsync();
        var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
        return new Session(client, server, running);
    }

    private sealed record Session(McpClient Client, McpServer Server, Task Running) : IAsyncDisposable
    {
        public async Task<CallToolResult> CallAsync(string tool, params (string Name, object? Value)[] arguments) =>
            await Client.CallToolAsync(tool, arguments.ToDictionary(a => a.Name, a => a.Value));

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
            await Running;
        }
    }
}

public sealed class ClaudeExtensionTests : TempFolderTest
{
    [Fact]
    public void Extension_contains_the_server_and_its_settings()
    {
        Directory.CreateDirectory(Device);
        foreach (var name in new[] { ClaudeExtension.ServerFileName, "onnxruntime.dll", "DirectML.dll" })
            File.WriteAllText(Path.Combine(Device, name), name);
        var target = Path.Combine(Device, "test.mcpb");

        ClaudeExtension.Create(Device, target, new Dictionary<string, string> { ["PHOTOMARKET_SANDBOX"] = @"C:\Фото" });

        using var zip = System.IO.Compression.ZipFile.OpenRead(target);
        Assert.Equal(
            ["manifest.json", "server/DirectML.dll", "server/PhotoMarket.Mcp.exe", "server/onnxruntime.dll"],
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        using var manifest = System.Text.Json.JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
        var server = manifest.RootElement.GetProperty("server");
        Assert.NotNull(zip.GetEntry(server.GetProperty("entry_point").GetString()!));
        Assert.Equal(@"C:\Фото", server.GetProperty("mcp_config").GetProperty("env").GetProperty("PHOTOMARKET_SANDBOX").GetString());
        Assert.False(File.Exists(target + ".part"));
    }
}

internal static class TestPhotos
{
    public static async Task<MediaItem> CreateAsync(string folder, string name, int width, int height, int quality = 90)
    {
        Directory.CreateDirectory(folder);
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)(i / 4 % width), (byte)(i / 4 / width), (byte)(i * 31 / 7), 255);
        var path = Path.Combine(folder, name);
        var blank = Path.Combine(folder, "blank.txt");
        await File.WriteAllTextAsync(blank, "");
        await PhotoCodec.EncodeAsync(new PixelImage(width, height, pixels), blank, path, quality);
        File.Delete(blank);
        return MediaItem.FromPath(path)!;
    }
}
